using System;
using System.Collections.Generic;
using SystemTrayApp;

namespace HDRGammaFix.Tests
{
    public class MonitorCurveSettingsTests
    {
        private static readonly double[] ValidGammas = { 2.2, 2.4 };
        private static readonly double[] ValidFloors = { 0, 0.1, 0.2, 0.3, 0.5, 1.0 };

        [Fact]
        public void Resolve_UsesGlobalWhenNoOverrideOrPartialOverride()
        {
            var overrides = new Dictionary<string, MonitorCurveOverride>(StringComparer.OrdinalIgnoreCase)
            {
                ["MON_OLED"] = new MonitorCurveOverride(2.4, null),
                ["MON_IPS"] = new MonitorCurveOverride(null, 0.3),
                ["MON_BOTH"] = new MonitorCurveOverride(2.4, 0.5)
            };

            var fallback = MonitorCurveSettings.Resolve("MON_OTHER", 2.2, 0.1, overrides);
            Assert.Equal(2.2, fallback.Gamma);
            Assert.Equal(0.1, fallback.BlackFloor);

            var oled = MonitorCurveSettings.Resolve("MON_OLED", 2.2, 0.1, overrides);
            Assert.Equal(2.4, oled.Gamma);
            Assert.Equal(0.1, oled.BlackFloor);

            var ips = MonitorCurveSettings.Resolve("MON_IPS", 2.2, 0.1, overrides);
            Assert.Equal(2.2, ips.Gamma);
            Assert.Equal(0.3, ips.BlackFloor);

            var both = MonitorCurveSettings.Resolve("MON_BOTH", 2.2, 0.1, overrides);
            Assert.Equal(2.4, both.Gamma);
            Assert.Equal(0.5, both.BlackFloor);
        }

        [Fact]
        public void FormatAndParse_RoundTripAndRejectOutOfRangeValues()
        {
            Assert.Null(MonitorCurveSettings.Format(default));

            var both = new MonitorCurveOverride(2.4, 0.2);
            string serialized = Assert.NotNull(MonitorCurveSettings.Format(both));
            Assert.Equal("Gamma=2.4;BlackFloor=0.2", serialized);

            var parsed = MonitorCurveSettings.Parse(serialized, ValidGammas, ValidFloors);
            Assert.Equal(both, parsed);

            // Unknown or invalid values are ignored while valid ones survive.
            var mixed = MonitorCurveSettings.Parse("Gamma=9.9;BlackFloor=0.5;Extra=123", ValidGammas, ValidFloors);
            Assert.Null(mixed.Gamma);
            Assert.Equal(0.5, mixed.BlackFloor);

            Assert.True(MonitorCurveSettings.Parse("garbage", ValidGammas, ValidFloors).IsEmpty);
        }

        [Fact]
        public void FormatDisplaySummary_DescribesActiveOverrides()
        {
            Assert.Null(MonitorCurveSettings.FormatDisplaySummary(default));
            Assert.Equal("Gamma 2.4", MonitorCurveSettings.FormatDisplaySummary(new MonitorCurveOverride(2.4, null)));
            Assert.Equal("0.2 nits floor", MonitorCurveSettings.FormatDisplaySummary(new MonitorCurveOverride(null, 0.2)));
            Assert.Equal("Gamma 2.4, 0 nits floor", MonitorCurveSettings.FormatDisplaySummary(new MonitorCurveOverride(2.4, 0)));
        }
    }
}
