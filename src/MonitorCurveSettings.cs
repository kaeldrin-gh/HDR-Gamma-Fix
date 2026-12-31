using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SystemTrayApp
{
    /// <summary>
    /// Optional per-monitor Gamma and Black Floor overrides. Null fields inherit the global setting.
    /// </summary>
    public readonly record struct MonitorCurveOverride(double? Gamma, double? BlackFloor)
    {
        public bool IsEmpty => Gamma == null && BlackFloor == null;
    }

    public readonly record struct EffectiveCurveParameters(double Gamma, double BlackFloor);

    /// <summary>
    /// Pure resolution and serialization helpers for per-monitor Gamma Curve overrides.
    /// </summary>
    public static class MonitorCurveSettings
    {
        public static EffectiveCurveParameters Resolve(
            string? hardwareId,
            double globalGamma,
            double globalBlackFloor,
            IReadOnlyDictionary<string, MonitorCurveOverride>? overrides)
        {
            if (!string.IsNullOrEmpty(hardwareId)
                && overrides != null
                && overrides.TryGetValue(hardwareId, out var ov))
            {
                return new EffectiveCurveParameters(
                    ov.Gamma ?? globalGamma,
                    ov.BlackFloor ?? globalBlackFloor);
            }

            return new EffectiveCurveParameters(globalGamma, globalBlackFloor);
        }

        /// <summary>
        /// Serializes an override to a compact registry string (e.g. "Gamma=2.4;BlackFloor=0.2"),
        /// or null when both fields inherit defaults.
        /// </summary>
        public static string? Format(MonitorCurveOverride ov)
        {
            var parts = new List<string>(2);
            if (ov.Gamma is double g)
            {
                parts.Add($"Gamma={g.ToString("0.0", CultureInfo.InvariantCulture)}");
            }
            if (ov.BlackFloor is double f)
            {
                parts.Add($"BlackFloor={f.ToString("0.0", CultureInfo.InvariantCulture)}");
            }
            return parts.Count > 0 ? string.Join(";", parts) : null;
        }

        /// <summary>
        /// Parses a serialized override string, keeping only values present in the allowed option lists.
        /// Returns an empty override if the input is null, empty, or contains no valid entries.
        /// </summary>
        public static MonitorCurveOverride Parse(
            string? raw,
            IReadOnlyCollection<double> validGammas,
            IReadOnlyCollection<double> validBlackFloors)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return default;
            }

            double? gamma = null;
            double? blackFloor = null;

            foreach (string part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0 || eq >= part.Length - 1)
                {
                    continue;
                }

                string key = part.Substring(0, eq).Trim();
                string valueText = part.Substring(eq + 1).Trim();
                if (!double.TryParse(valueText, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                {
                    continue;
                }

                if (string.Equals(key, "Gamma", StringComparison.OrdinalIgnoreCase)
                    && validGammas.Contains(value))
                {
                    gamma = value;
                }
                else if (string.Equals(key, "BlackFloor", StringComparison.OrdinalIgnoreCase)
                    && validBlackFloors.Contains(value))
                {
                    blackFloor = value;
                }
            }

            return new MonitorCurveOverride(gamma, blackFloor);
        }

        /// <summary>Short summary for menu readouts, e.g. "Gamma 2.4, 0.2 nits floor", or null if default.</summary>
        public static string? FormatDisplaySummary(MonitorCurveOverride ov)
        {
            if (ov.IsEmpty)
            {
                return null;
            }

            var parts = new List<string>(2);
            if (ov.Gamma is double g)
            {
                parts.Add($"Gamma {g.ToString("0.0", CultureInfo.InvariantCulture)}");
            }
            if (ov.BlackFloor is double f)
            {
                string floorLabel = f == 0 ? "0 nits" : $"{f.ToString("0.0", CultureInfo.InvariantCulture)} nits";
                parts.Add($"{floorLabel} floor");
            }
            return string.Join(", ", parts);
        }
    }
}
