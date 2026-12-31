using System;
using System.IO;
using SystemTrayApp;

namespace HDRGammaFix.Tests
{
    public class LutGeneratorTests
    {
        [Fact]
        public void SliderAndNitsRoundTrip()
        {
            Assert.Near(80.0, LutGenerator.SliderToNits(0), 1e-9);
            Assert.Near(300.0, LutGenerator.SliderToNits(55), 1e-9);
            Assert.Near(480.0, LutGenerator.SliderToNits(100), 1e-9);
            Assert.Near(55.0, LutGenerator.NitsToSlider(300), 1e-9);
        }

        [Fact]
        public void GenerateGammaRamp_AllSupportedParametersValidAndFinite()
        {
            double[] whites = { 80, 200, 300, 480 };
            double[] gammas = { 2.2, 2.4 };
            double[] floors = { 0, 0.1, 0.2, 0.3, 0.5, 1.0 };

            foreach (LutMethod method in new[] { LutMethod.Nvidia, LutMethod.Amd })
            foreach (double white in whites)
            foreach (double gamma in gammas)
            foreach (double floor in floors)
            {
                ushort[] ramp = LutGenerator.GenerateGammaRamp(white, floor, gamma, method);
                Assert.Equal(DisplayState.GammaRampLength, ramp.Length);
                Assert.Equal((ushort)0, ramp[0], $"Start not 0 for {method} w={white} g={gamma} f={floor}");
                Assert.Equal((ushort)65535, ramp[255], $"End not 65535 for {method} w={white} g={gamma} f={floor}");
                Assert.False(DisplayState.IsIdentityRamp(ramp), $"Ramp should not be identity for {method}");

                for (int i = 0; i < 256; i++)
                {
                    Assert.Equal(ramp[i], ramp[256 + i]);
                    Assert.Equal(ramp[i], ramp[512 + i]);
                    if (floor == 0 && i > 0)
                    {
                        Assert.True(ramp[i] >= ramp[i - 1], $"Non-monotonic at {i} for {method} w={white} g={gamma}");
                    }
                }
            }
        }

        [Fact]
        public void AmdWithRaisedBlackFloor_DoesNotProduceNaNAtPeakWhite()
        {
            // Regression test for Eetf 0/0 when lmax == lw and input == 1.0 on AMD.
            double[] lut = LutGenerator.GenerateNormalizedLut(300, 0.5, 2.2, LutMethod.Amd, 1024);
            Assert.Equal(1024, lut.Length);
            Assert.Near(0.0, lut[0], 1e-9);
            Assert.Near(1.0, lut[^1], 1e-9);
            foreach (double v in lut)
            {
                Assert.InRange(v, 0.0, 1.0);
            }
        }

        [Fact]
        public void NvidiaMethod_LeavesLuminanceAboveSdrWhiteAtIdentity()
        {
            double[] lut = LutGenerator.GenerateNormalizedLut(200, 0, 2.2, LutMethod.Nvidia, 1024);
            // PQ 0.75 is well above 200 nits (~1000+ nits), so it must remain untouched.
            int idx = (int)Math.Round(0.75 * 1023);
            double input = idx / 1023.0;
            Assert.Near(input, lut[idx], 1e-9);
        }

        [Fact]
        public void BundledLutCal_MatchesGeneratedRampWithinOneLsb()
        {
            string calPath = Path.Combine(AppContext.BaseDirectory, "Resources", "lut.cal");
            Assert.True(File.Exists(calPath), $"Missing bundled lut.cal at {calPath}");

            string calText = File.ReadAllText(calPath);
            string generatedCal = LutGenerator.GenerateCal(
                LutGenerator.BundledWhiteLevel,
                LutGenerator.BundledBlackLevel,
                LutGenerator.BundledGamma,
                LutGenerator.BundledMethod);
            Assert.True(LutGenerator.CalDataEquivalent(calText, generatedCal), "Bundled lut.cal diverged from generator");

            ushort[] parsedRamp = Assert.NotNull(LutGenerator.ParseCalToGammaRamp(calText));
            ushort[] generatedRamp = LutGenerator.GenerateGammaRamp(
                LutGenerator.BundledWhiteLevel,
                LutGenerator.BundledBlackLevel,
                LutGenerator.BundledGamma,
                LutGenerator.BundledMethod);

            int maxDiff = 0;
            for (int i = 0; i < DisplayState.GammaRampLength; i++)
            {
                maxDiff = Math.Max(maxDiff, Math.Abs(parsedRamp[i] - generatedRamp[i]));
            }
            Assert.True(maxDiff <= 1, $"Expected <= 1 LSB diff, got {maxDiff}");
        }

        [Fact]
        public void ParseCalToNormalizedLut_SupportsPerChannelRgbAndComments()
        {
            string cal = """
                CAL
                NUMBER_OF_FIELDS 4
                BEGIN_DATA_FORMAT
                RGB_I RGB_R RGB_G RGB_B
                END_DATA_FORMAT
                NUMBER_OF_SETS 3
                BEGIN_DATA
                # leading comment
                0.0 0.0 0.0 0.0
                0.5 0.4 0.5 0.6 # inline comment
                1.0 1.0 0.9 0.8
                END_DATA
                """;

            var parsed = LutGenerator.ParseCalToNormalizedLut(cal, 256);
            Assert.True(parsed.HasValue);
            var (r, g, b) = parsed!.Value;
            Assert.Near(0.0, r[0], 1e-6);
            Assert.Near(1.0, r[255], 1e-6);
            Assert.Near(0.9, g[255], 1e-6);
            Assert.Near(0.8, b[255], 1e-6);
            // Midpoint index 128 is 128/255 ≈ 0.50196
            Assert.True(r[128] < g[128] && g[128] < b[128], "Expected R < G < B at midpoint");
        }

        [Fact]
        public void ParseCalToGammaRamp_RejectsMalformedInput()
        {
            Assert.Null(LutGenerator.ParseCalToGammaRamp(""));
            Assert.Null(LutGenerator.ParseCalToGammaRamp("not a cal file"));
            Assert.Null(LutGenerator.ParseCalToGammaRamp("BEGIN_DATA\n0.0 0.0 0.0 0.0\nEND_DATA")); // < 2 rows
            Assert.Null(LutGenerator.ParseCalToGammaRamp("BEGIN_DATA\n0.0 abc 0.0 0.0\n1.0 1.0 1.0 1.0\nEND_DATA"));
        }

        [Fact]
        public void IdentityRamp_CreatedAndRecognized()
        {
            ushort[] id = DisplayState.CreateIdentityRamp();
            Assert.Equal(DisplayState.GammaRampLength, id.Length);
            Assert.Equal((ushort)0, id[0]);
            Assert.Equal((ushort)65535, id[255]);
            Assert.True(DisplayState.IsIdentityRamp(id));
            Assert.True(DisplayState.RampsEqual(id, DisplayState.CreateIdentityRamp()));
        }
    }
}
