using SystemTrayApp;

namespace HDRGammaFix.Tests
{
    public class HotkeySettingsTests
    {
        [Fact]
        public void FormatAndTryParse_RoundTripAllModifierAndKeyTypes()
        {
            uint mods = HotkeySettings.MOD_ALT | HotkeySettings.MOD_CONTROL | HotkeySettings.MOD_SHIFT;
            Assert.Equal("Alt+Ctrl+Shift+F12", HotkeySettings.Format(mods, 0x7B));
            Assert.True(HotkeySettings.TryParse("Alt+Ctrl+Shift+F12", out uint parsedMod, out uint parsedVk));
            Assert.Equal(mods, parsedMod);
            Assert.Equal(0x7Bu, parsedVk);

            Assert.True(HotkeySettings.TryParse("win+g", out parsedMod, out parsedVk));
            Assert.Equal(HotkeySettings.MOD_WIN, parsedMod);
            Assert.Equal((uint)'G', parsedVk);
        }

        [Fact]
        public void IsBoundAndFormat_HandleUnboundHotkeys()
        {
            Assert.False(HotkeySettings.IsBound(0, 0));
            Assert.False(HotkeySettings.IsBound(HotkeySettings.MOD_ALT, 0));
            Assert.False(HotkeySettings.IsBound(0, 0x70));
            Assert.Equal("None", HotkeySettings.Format(0, 0));

            Assert.True(HotkeySettings.IsBound(HotkeySettings.MOD_ALT, 0x70));
            Assert.Equal("Alt+F1", HotkeySettings.Format(HotkeySettings.MOD_ALT, 0x70));
        }

        [Fact]
        public void TryParse_RejectsInvalidInputs()
        {
            Assert.False(HotkeySettings.TryParse(null, out _, out _));
            Assert.False(HotkeySettings.TryParse("", out _, out _));
            Assert.False(HotkeySettings.TryParse("None", out _, out _));
            Assert.False(HotkeySettings.TryParse("F1", out _, out _));          // missing modifier
            Assert.False(HotkeySettings.TryParse("Meta+F1", out _, out _));     // unknown modifier
            Assert.False(HotkeySettings.TryParse("Alt+F13", out _, out _));     // out of range F-key
        }

        [Fact]
        public void DuplicateHotkeyValidation_DetectsConflictsAndAllowsUnboundSlots()
        {
            var distinct = new HotkeyConfigValues(true, HotkeySettings.MOD_ALT, 0x70, HotkeySettings.MOD_ALT, 0x71, HotkeySettings.MOD_ALT, 0x72);
            Assert.Null(HotkeyConfigDialog.FindDuplicateHotkeyError(distinct));

            var toggleOnly = new HotkeyConfigValues(true, 0, 0, 0, 0, HotkeySettings.MOD_ALT, 0x70);
            Assert.Null(HotkeyConfigDialog.FindDuplicateHotkeyError(toggleOnly));

            var allUnbound = new HotkeyConfigValues(true, 0, 0, 0, 0, 0, 0);
            Assert.Null(HotkeyConfigDialog.FindDuplicateHotkeyError(allUnbound));

            var applyEqualsRevert = new HotkeyConfigValues(true, HotkeySettings.MOD_ALT, 0x70, HotkeySettings.MOD_ALT, 0x70, 0, 0);
            Assert.NotNull(HotkeyConfigDialog.FindDuplicateHotkeyError(applyEqualsRevert));

            var applyEqualsToggle = new HotkeyConfigValues(true, HotkeySettings.MOD_ALT, 0x70, 0, 0, HotkeySettings.MOD_ALT, 0x70);
            Assert.NotNull(HotkeyConfigDialog.FindDuplicateHotkeyError(applyEqualsToggle));
        }
    }
}
