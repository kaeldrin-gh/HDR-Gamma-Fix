using System;
using System.Globalization;
using System.Text;

namespace SystemTrayApp
{
    /// <summary>
    /// How the GPU applies the vcgt LUT in HDR mode, which decides how the LUT must be built.
    /// </summary>
    public enum LutMethod
    {
        Nvidia,
        Amd
    }

    /// <summary>
    /// Generates the sRGB-to-gamma LUT (.cal) in-process. A direct port of dylanraga's generator
    /// (https://dylanraga.github.io/gen-srgb-to-gamma-lut/, script.js), so that for the same inputs
    /// it produces the same file the website does.
    /// </summary>
    public static class LutGenerator
    {
        public const int Entries = 1024;

        /// <summary>The parameters the bundled Resources\lut.cal was generated with.</summary>
        public const double BundledWhiteLevel = 300;
        public const double BundledBlackLevel = 0;
        public const double BundledGamma = 2.2;
        public const LutMethod BundledMethod = LutMethod.Nvidia;

        /// <summary>
        /// Windows' "SDR content brightness" slider (0-100) maps linearly to the SDR white level.
        /// </summary>
        public static double SliderToNits(double slider) => 80 + slider * 4;
        public static double NitsToSlider(double nits) => (nits - 80) / 4;

        /// <summary>
        /// Builds a normalized [0.0, 1.0] single-channel LUT with the requested number of entries
        /// (e.g. 1024 for an MHC2 ICC profile). Uses PQ space (LutMethod.Nvidia) for Windows MHC2.
        /// </summary>
        public static double[] GenerateNormalizedLut(double whiteLevel, double blackLevel, double gamma, LutMethod method, int entries = Entries)
        {
            var lut = new double[entries];
            for (int i = 0; i < entries; i++)
            {
                double input = i / (double)(entries - 1);
                double output = TransformToGamma(input, whiteLevel, blackLevel, gamma, method);
                lut[i] = double.IsFinite(output) ? Math.Clamp(output, 0.0, 1.0) : 0.0;
            }
            return lut;
        }

        /// <summary>
        /// Parses an Argyll .cal file and linearly resamples it to normalized [0.0, 1.0] R, G, B
        /// arrays of the requested length (e.g. 1024 for MHC2 or 256 for SetDeviceGammaRamp).
        /// Returns null if the file is malformed.
        /// </summary>
        public static (double[] R, double[] G, double[] B)? ParseCalToNormalizedLut(string cal, int entries = Entries)
        {
            if (string.IsNullOrWhiteSpace(cal) || entries < 2)
            {
                return null;
            }

            // Locate column indices from BEGIN_DATA_FORMAT if present (defaults to RGB_I RGB_R RGB_G RGB_B).
            int idxI = 0, idxR = 1, idxG = 2, idxB = 3, fieldCount = 4;
            int fmtStart = IndexOfKeywordLine(cal, "BEGIN_DATA_FORMAT");
            if (fmtStart >= 0)
            {
                int fmtEnd = cal.IndexOf("END_DATA_FORMAT", fmtStart, StringComparison.Ordinal);
                if (fmtEnd > fmtStart)
                {
                    string[] columns = cal.Substring(fmtStart + "BEGIN_DATA_FORMAT".Length, fmtEnd - fmtStart - "BEGIN_DATA_FORMAT".Length)
                        .Split(new[] { '\t', ' ', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    if (columns.Length >= 4)
                    {
                        fieldCount = columns.Length;
                        idxI = Array.IndexOf(columns, "RGB_I");
                        idxR = Array.IndexOf(columns, "RGB_R");
                        idxG = Array.IndexOf(columns, "RGB_G");
                        idxB = Array.IndexOf(columns, "RGB_B");
                        if (idxI < 0 || idxR < 0 || idxG < 0 || idxB < 0)
                        {
                            return null;
                        }
                    }
                }
            }

            int dataStart = IndexOfKeywordLine(cal, "BEGIN_DATA");
            if (dataStart < 0)
            {
                return null;
            }
            int dataEnd = cal.IndexOf("END_DATA", dataStart + "BEGIN_DATA".Length, StringComparison.Ordinal);
            if (dataEnd < 0)
            {
                return null;
            }

            string dataBlock = cal.Substring(dataStart + "BEGIN_DATA".Length, dataEnd - dataStart - "BEGIN_DATA".Length);
            var rows = new List<(double X, double R, double G, double B)>();

            var flatTokens = new List<string>();
            foreach (string rawLine in dataBlock.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int commentIdx = rawLine.IndexOf('#');
                string line = commentIdx >= 0 ? rawLine.Substring(0, commentIdx) : rawLine;
                string[] tokens = line.Split(new[] { '\t', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (tokens.Length == 0)
                {
                    continue;
                }
                flatTokens.AddRange(tokens);
            }

            if (flatTokens.Count < fieldCount * 2 || flatTokens.Count % fieldCount != 0)
            {
                return null;
            }

            for (int offset = 0; offset < flatTokens.Count; offset += fieldCount)
            {
                if (!double.TryParse(flatTokens[offset + idxI], NumberStyles.Float, CultureInfo.InvariantCulture, out double x)
                    || !double.TryParse(flatTokens[offset + idxR], NumberStyles.Float, CultureInfo.InvariantCulture, out double r)
                    || !double.TryParse(flatTokens[offset + idxG], NumberStyles.Float, CultureInfo.InvariantCulture, out double g)
                    || !double.TryParse(flatTokens[offset + idxB], NumberStyles.Float, CultureInfo.InvariantCulture, out double b)
                    || !double.IsFinite(x) || !double.IsFinite(r) || !double.IsFinite(g) || !double.IsFinite(b))
                {
                    return null;
                }
                rows.Add((x, r, g, b));
            }

            rows.Sort((a, b) => a.X.CompareTo(b.X));

            var outR = new double[entries];
            var outG = new double[entries];
            var outB = new double[entries];
            int cursor = 0;
            for (int i = 0; i < entries; i++)
            {
                double target = i / (double)(entries - 1);

                while (cursor < rows.Count - 2 && rows[cursor + 1].X < target)
                {
                    cursor++;
                }

                double r, g, b;
                if (target <= rows[0].X)
                {
                    (_, r, g, b) = rows[0];
                }
                else if (target >= rows[^1].X)
                {
                    (_, r, g, b) = rows[^1];
                }
                else
                {
                    var lo = rows[cursor];
                    var hi = rows[cursor + 1];
                    double span = hi.X - lo.X;
                    double t = span > 0 ? Math.Clamp((target - lo.X) / span, 0.0, 1.0) : 0.0;
                    r = lo.R + (hi.R - lo.R) * t;
                    g = lo.G + (hi.G - lo.G) * t;
                    b = lo.B + (hi.B - lo.B) * t;
                }

                outR[i] = Math.Clamp(r, 0.0, 1.0);
                outG[i] = Math.Clamp(g, 0.0, 1.0);
                outB[i] = Math.Clamp(b, 0.0, 1.0);
            }

            return (outR, outG, outB);
        }

        /// <summary>Builds a 256-entry RGB gamma ramp (768 ushorts) directly for SetDeviceGammaRamp.</summary>
        public static ushort[] GenerateGammaRamp(double whiteLevel, double blackLevel, double gamma, LutMethod method)
        {
            double[] lut = GenerateNormalizedLut(whiteLevel, blackLevel, gamma, method, DisplayState.GammaRampEntries);
            var ramp = new ushort[DisplayState.GammaRampLength];
            for (int i = 0; i < DisplayState.GammaRampEntries; i++)
            {
                ushort value = ToRampWord(lut[i]);
                ramp[i] = value;
                ramp[DisplayState.GammaRampEntries + i] = value;
                ramp[DisplayState.GammaRampEntries * 2 + i] = value;
            }
            return ramp;
        }

        /// <summary>
        /// Parses an Argyll .cal file (any sample count, including per-channel R/G/B curves) and
        /// linearly resamples it to a 256-entry RGB gamma ramp (768 ushorts) for SetDeviceGammaRamp.
        /// Returns null if the file is malformed.
        /// </summary>
        public static ushort[]? ParseCalToGammaRamp(string cal)
        {
            var parsed = ParseCalToNormalizedLut(cal, DisplayState.GammaRampEntries);
            if (parsed == null)
            {
                return null;
            }

            var (r, g, b) = parsed.Value;
            var ramp = new ushort[DisplayState.GammaRampLength];
            for (int i = 0; i < DisplayState.GammaRampEntries; i++)
            {
                ramp[i] = ToRampWord(r[i]);
                ramp[DisplayState.GammaRampEntries + i] = ToRampWord(g[i]);
                ramp[DisplayState.GammaRampEntries * 2 + i] = ToRampWord(b[i]);
            }
            return ramp;
        }

        private static int IndexOfKeywordLine(string text, string keyword)
        {
            int idx = 0;
            while ((idx = text.IndexOf(keyword, idx, StringComparison.Ordinal)) >= 0)
            {
                bool startOk = idx == 0 || text[idx - 1] == '\n' || text[idx - 1] == '\r';
                int after = idx + keyword.Length;
                bool endOk = after == text.Length || text[after] == '\n' || text[after] == '\r';
                if (startOk && endOk)
                {
                    return idx;
                }
                idx = after;
            }
            return -1;
        }

        private static ushort ToRampWord(double value)
        {
            if (!double.IsFinite(value))
            {
                return 0;
            }
            return (ushort)Math.Round(Math.Clamp(value, 0.0, 1.0) * 65535.0);
        }

        /// <summary>Builds the .cal file contents for the given SDR white level (nits).</summary>
        public static string GenerateCal(double whiteLevel, double blackLevel, double gamma, LutMethod method)
        {
            var contents = new StringBuilder();
            contents.Append("CAL\n\nORIGINATOR \"vcgt\"\nDEVICE_CLASS \"DISPLAY\"\nCOLOR_REP \"RGB\"\n\n")
                .Append("NUMBER_OF_FIELDS 4\nBEGIN_DATA_FORMAT\nRGB_I RGB_R RGB_G RGB_B\nEND_DATA_FORMAT\n\n")
                .Append("NUMBER_OF_SETS ").Append(Entries).Append("\nBEGIN_DATA");

            for (int i = 0; i < Entries; i++)
            {
                double input = i / (double)(Entries - 1);
                string output = ToFixed14(TransformToGamma(input, whiteLevel, blackLevel, gamma, method));
                contents.Append('\n').Append(ToFixed14(input))
                    .Append('\t').Append(output)
                    .Append('\t').Append(output)
                    .Append('\t').Append(output);
            }

            contents.Append("\nEND_DATA\n");
            return contents.ToString();
        }

        /// <summary>
        /// True if two .cal files hold the same LUT data. Compared numerically rather than as
        /// text: .NET's and JavaScript's pow() can differ in the last bit, which shows up in the
        /// 14th decimal - far below the GPU LUT's 16-bit precision - and line endings may differ.
        /// </summary>
        public static bool CalDataEquivalent(string a, string b)
        {
            double[]? rowsA = ParseCalData(a);
            double[]? rowsB = ParseCalData(b);
            if (rowsA == null || rowsB == null || rowsA.Length != rowsB.Length)
            {
                return false;
            }

            for (int i = 0; i < rowsA.Length; i++)
            {
                if (!(Math.Abs(rowsA[i] - rowsB[i]) <= 1e-9))
                {
                    return false;
                }
            }
            return true;
        }

        // All numbers between BEGIN_DATA and END_DATA, in order; null if the file isn't a .cal.
        private static double[]? ParseCalData(string cal)
        {
            int begin = cal.IndexOf("BEGIN_DATA\n", StringComparison.Ordinal);
            int beginCrLf = cal.IndexOf("BEGIN_DATA\r\n", StringComparison.Ordinal);
            int start = begin >= 0 ? begin : beginCrLf;
            int end = cal.IndexOf("END_DATA", Math.Max(start, 0) + "BEGIN_DATA".Length, StringComparison.Ordinal);
            if (start < 0 || end < 0)
            {
                return null;
            }

            string data = cal.Substring(start + "BEGIN_DATA".Length, end - start - "BEGIN_DATA".Length);
            var values = new List<double>();
            foreach (string token in data.Split(new[] { '\t', ' ', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                {
                    return null;
                }
                values.Add(value);
            }
            return values.ToArray();
        }

        // Matches JavaScript's Number.prototype.toFixed(14) for the values produced here.
        private static string ToFixed14(double value) =>
            double.IsNaN(value) ? "NaN" : value.ToString("F14", CultureInfo.InvariantCulture);

        private static double TransformToGamma(double input, double whiteLevel, double blackLevel, double gamma, LutMethod method)
        {
            if (input == 0)
            {
                return 0;
            }

            double output;
            switch (method)
            {
                case LutMethod.Nvidia:
                {
                    double luminanceOriginal = PqEotf(input);

                    // Above SDR white is HDR content: leave it untouched.
                    if (luminanceOriginal > whiteLevel)
                    {
                        return input;
                    }

                    double inputSrgb = SrgbInvEotf(luminanceOriginal / whiteLevel);
                    double gammaLuminance = (whiteLevel - blackLevel) * Math.Pow(inputSrgb, gamma) + blackLevel;

                    output = PqInvEotf(gammaLuminance);
                    if (blackLevel > 0)
                    {
                        output = Eetf(output, 0, 10000, blackLevel, 10000);
                    }
                    break;
                }

                case LutMethod.Amd:
                {
                    double gammaLuminance = (whiteLevel - blackLevel) * Math.Pow(input, gamma) + blackLevel;
                    output = SrgbInvEotf(gammaLuminance / whiteLevel);

                    if (blackLevel > 0)
                    {
                        output = Eetf(output, 0, 10000, blackLevel, 10000);
                    }
                    break;
                }

                default:
                    throw new ArgumentOutOfRangeException(nameof(method));
            }

            return output;
        }

        // BT.2390 EETF, used here only to lift the black floor.
        private static double Eetf(double v, double lb, double lw, double lmin, double lmax)
        {
            double pqLb = PqInvEotf(lb);
            double pqLw = PqInvEotf(lw);

            double e1 = (v - pqLb) / (pqLw - pqLb);
            double minLum = (PqInvEotf(lmin) - pqLb) / (pqLw - pqLb);
            double maxLum = (PqInvEotf(lmax) - pqLb) / (pqLw - pqLb);

            double ks = 1.5 * maxLum - 0.5;
            double b = minLum;

            double T(double a) => (a - ks) / (1 - ks);
            double P(double x)
            {
                double t = T(x);
                return (2 * t * t * t - 3 * t * t + 1) * ks
                    + (t * t * t - 2 * t * t + t) * (1 - ks)
                    + (-2 * t * t * t + 3 * t * t) * maxLum;
            }

            double e2 = double.NaN, e3 = double.NaN;
            if (ks >= 1.0)
            {
                // No highlight roll-off knee when lmax == lw; avoids 0/0 in T(1.0) when e1 == 1.0.
                e2 = Math.Clamp(e1, 0.0, 1.0);
            }
            else if (e1 < ks)
            {
                e2 = e1;
            }
            else if (e1 <= 1)
            {
                e2 = P(e1);
            }
            if (0 <= e2 && e2 <= 1)
            {
                e3 = e2 + b * Math.Pow(1 - e2, 4);
            }

            return e3 * (pqLw - pqLb) + pqLb;
        }

        // SMPTE ST 2084 (PQ) constants
        private const double M1 = 0.1593017578125;
        private const double M2 = 78.84375;
        private const double C1 = 0.8359375;
        private const double C2 = 18.8515625;
        private const double C3 = 18.6875;

        private static double PqEotf(double v)
        {
            double vp = Math.Pow(v, 1 / M2);
            return 10000 * Math.Pow(Math.Max(vp - C1, 0) / (C2 - C3 * vp), 1 / M1);
        }

        private static double PqInvEotf(double l)
        {
            double lp = Math.Pow(l / 10000, M1);
            return Math.Pow((C1 + C2 * lp) / (1 + C3 * lp), M2);
        }

        private const double SrgbLinearThreshold = 0.00313066844250063;

        private static double SrgbInvEotf(double l) =>
            l <= SrgbLinearThreshold ? l * 12.92 : 1.055 * Math.Pow(l, 1 / 2.4) - 0.055;
    }
}
