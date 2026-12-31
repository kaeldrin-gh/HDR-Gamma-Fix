using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace SystemTrayApp
{
    /// <summary>
    /// Generates Windows MHC2 (Microsoft Hardware Calibration 2) ICC v4 display profiles and
    /// manages their per-user Advanced Color (HDR) display association via Windows Color System
    /// (mscms.dll). When an existing HDR calibration profile (e.g. from Windows HDR Calibration)
    /// is active, its primaries, luminance limits, and MHC2 color matrix are preserved while
    /// injecting the sRGB-to-gamma 1D LUT, and the original profile is restored on revert.
    /// </summary>
    internal static class Mhc2ProfileManager
    {
        private const string ProfilePrefix = "HDRGammaFix_";
        private const string SavedProfilesSubKey = @"SOFTWARE\HDRGammaFix\SavedHdrProfiles";

        private const int WCS_PROFILE_MANAGEMENT_SCOPE_SYSTEM_WIDE = 0;
        private const int WCS_PROFILE_MANAGEMENT_SCOPE_CURRENT_USER = 1;
        private const int CPT_ICC = 0;
        private const int CPST_EXTENDED_DISPLAY_COLOR_MODE = 8;
        private const int WCS_CAPABILITIES_MHC2 = 2;
        private const uint CLASS_MONITOR = 0x6D6E7472; // 'mntr'

        [StructLayout(LayoutKind.Sequential)]
        private struct WCS_DEVICE_MHC2_CAPABILITIES
        {
            public uint Size;
            public int SupportsMhc2;
            public uint RegammaLutEntryCount;
            public uint CscXyzMatrixRows;
            public uint CscXyzMatrixColumns;
        }

        [DllImport("mscms.dll", CharSet = CharSet.Unicode)]
        private static extern int ColorProfileAddDisplayAssociation(
            int scope,
            string profileName,
            DisplayState.LUID targetAdapterID,
            uint sourceID,
            [MarshalAs(UnmanagedType.Bool)] bool setAsDefault,
            [MarshalAs(UnmanagedType.Bool)] bool associateAsAdvancedColor);

        [DllImport("mscms.dll", CharSet = CharSet.Unicode)]
        private static extern int ColorProfileRemoveDisplayAssociation(
            int scope,
            string profileName,
            DisplayState.LUID targetAdapterID,
            uint sourceID,
            [MarshalAs(UnmanagedType.Bool)] bool dissociateAdvancedColor);

        [DllImport("mscms.dll", CharSet = CharSet.Unicode)]
        private static extern int ColorProfileSetDisplayDefaultAssociation(
            int scope,
            string profileName,
            int profileType,
            int profileSubType,
            DisplayState.LUID targetAdapterID,
            uint sourceID);

        [DllImport("mscms.dll", CharSet = CharSet.Unicode)]
        private static extern int ColorProfileGetDisplayDefault(
            int scope,
            DisplayState.LUID targetAdapterID,
            uint sourceID,
            int profileType,
            int profileSubType,
            out IntPtr profileName);

        [DllImport("mscms.dll")]
        private static extern int ColorProfileGetDisplayUserScope(
            DisplayState.LUID targetAdapterID,
            uint sourceID,
            out int scope);

        [DllImport("mscms.dll")]
        private static extern int ColorProfileGetDeviceCapabilities(
            int scope,
            DisplayState.LUID targetAdapterID,
            uint sourceID,
            int capsType,
            ref WCS_DEVICE_MHC2_CAPABILITIES outputCapabilities);

        [DllImport("mscms.dll", CharSet = CharSet.Unicode)]
        private static extern bool WcsSetUsePerUserProfiles(
            string pDeviceName,
            uint dwDeviceClass,
            [MarshalAs(UnmanagedType.Bool)] bool usePerUserProfiles);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);

        private static string ColorDirectory =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "spool", "drivers", "color");

        /// <summary>
        /// True if Windows exposes the modern WCS display association APIs (Windows 10 1809+ / Windows 11).
        /// </summary>
        public static bool IsSupportedOnOs()
        {
            try
            {
                if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
                {
                    return false;
                }

                // Probe the mscms.dll entry point without mutating any display state.
                IntPtr module = NativeLibrary.Load("mscms.dll");
                try
                {
                    return NativeLibrary.TryGetExport(module, "ColorProfileAddDisplayAssociation", out _)
                        && NativeLibrary.TryGetExport(module, "ColorProfileRemoveDisplayAssociation", out _)
                        && NativeLibrary.TryGetExport(module, "ColorProfileGetDisplayDefault", out _);
                }
                finally
                {
                    NativeLibrary.Free(module);
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Queries whether the given display target supports MHC2 hardware 1D LUTs and returns the
        /// maximum supported LUT entry count (0 if unsupported or unknown).
        /// </summary>
        public static bool SupportsMhc2(DisplayState.DisplayTargetIdentity target, out int maxLutEntries)
        {
            maxLutEntries = LutGenerator.Entries;
            try
            {
                int scope = GetEffectiveScope(target);
                var caps = new WCS_DEVICE_MHC2_CAPABILITIES
                {
                    Size = (uint)Marshal.SizeOf<WCS_DEVICE_MHC2_CAPABILITIES>()
                };
                int hr = ColorProfileGetDeviceCapabilities(
                    scope, target.TargetAdapterId, target.SourceId, WCS_CAPABILITIES_MHC2, ref caps);
                if (hr == 0)
                {
                    if (caps.RegammaLutEntryCount >= 256)
                    {
                        maxLutEntries = (int)Math.Min(caps.RegammaLutEntryCount, (uint)LutGenerator.Entries);
                    }
                    return caps.SupportsMhc2 != 0;
                }

                // On Windows 10 builds prior to Windows 11 where ColorProfileGetDeviceCapabilities
                // isn't supported, allow attempting MHC2 association if the APIs exist.
                return true;
            }
            catch (EntryPointNotFoundException)
            {
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error querying MHC2 capabilities: {ex}");
                return false;
            }
        }

        /// <summary>
        /// Returns the active default HDR (Advanced Color) profile filename for a display, or null
        /// if none is assigned.
        /// </summary>
        public static string? GetDefaultHdrProfile(DisplayState.DisplayTargetIdentity target)
        {
            try
            {
                int scope = GetEffectiveScope(target);
                int hr = ColorProfileGetDisplayDefault(
                    scope, target.TargetAdapterId, target.SourceId,
                    CPT_ICC, CPST_EXTENDED_DISPLAY_COLOR_MODE, out IntPtr namePtr);
                if (hr != 0 || namePtr == IntPtr.Zero)
                {
                    return null;
                }
                try
                {
                    return Marshal.PtrToStringUni(namePtr);
                }
                finally
                {
                    LocalFree(namePtr);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error querying default HDR profile: {ex}");
                return null;
            }
        }

        public static bool IsManagedProfile(string? profileName) =>
            !string.IsNullOrEmpty(profileName)
            && profileName.StartsWith(ProfilePrefix, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Returns a short display summary of the base HDR profile that MHC2 mode clones (or will
        /// clone) for the given display, e.g. "hdr_1450.icc (0-1450 nits)", or null if none.
        /// </summary>
        public static string? GetBaseHdrProfileSummary(string hardwareId, DisplayState.DisplayTargetIdentity target)
        {
            string? baseName = null;
            if (TryReadSavedOriginalHdrProfile(hardwareId, out string? saved) && !string.IsNullOrEmpty(saved))
            {
                baseName = saved;
            }
            else
            {
                string? current = GetDefaultHdrProfile(target);
                if (!string.IsNullOrEmpty(current) && !IsManagedProfile(current))
                {
                    baseName = current;
                }
            }

            if (string.IsNullOrEmpty(baseName))
            {
                return null;
            }

            try
            {
                string path = Path.Combine(ColorDirectory, baseName);
                if (File.Exists(path)
                    && TryParseIccProfile(File.ReadAllBytes(path), out _, out var tags))
                {
                    foreach (var (sig, data) in tags)
                    {
                        if (sig == "MHC2")
                        {
                            double minNits = 0, maxNits = 0;
                            var mat = new double[12];
                            TryParseMhc2Tag(data, ref minNits, ref maxNits, mat, out _, out _, out _);
                            if (maxNits > minNits)
                            {
                                string minText = minNits < 0.01 ? "0" : minNits.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
                                string maxText = maxNits.ToString("0", System.Globalization.CultureInfo.InvariantCulture);
                                return $"{baseName} ({minText}–{maxText} nits)";
                            }
                            break;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error summarizing base HDR profile {baseName}: {ex}");
            }

            return baseName;
        }

        /// <summary>
        /// Generates an MHC2 ICC profile with the given normalized [0..1] RGB 1D LUTs, writes it to
        /// Windows' color directory using an alternating A/B filename (so DWM reloads immediately),
        /// associates it as the display's Advanced Color (HDR) default, and cleans up the previous slot.
        /// </summary>
        public static bool ApplyProfile(
            string hardwareId,
            string monitorDeviceKey,
            DisplayState.DisplayTargetIdentity target,
            double[] lutR,
            double[] lutG,
            double[] lutB,
            string description,
            out string? appliedProfileName)
        {
            appliedProfileName = null;
            try
            {
                int scope = EnsureCurrentUserScope(target, monitorDeviceKey, hardwareId);
                string? currentDefault = GetDefaultHdrProfile(target);

                // Remember the user's original HDR profile (if any) before we replace it.
                string? baseProfileName = GetOrRecordOriginalHdrProfile(hardwareId, currentDefault);

                // Alternate between _a.icm and _b.icm so Windows never serves a cached LUT by filename.
                string token = MakeSafeToken(hardwareId);
                string slotA = $"{ProfilePrefix}{token}_a.icm";
                string slotB = $"{ProfilePrefix}{token}_b.icm";
                string nextFileName = string.Equals(currentDefault, slotA, StringComparison.OrdinalIgnoreCase)
                    ? slotB
                    : slotA;
                string otherFileName = nextFileName == slotA ? slotB : slotA;

                // If the user had an existing HDR profile (e.g. from Windows HDR Calibration),
                // clone its primaries, min/max luminance, and MHC2 color matrix.
                byte[]? baseBytes = null;
                if (!string.IsNullOrEmpty(baseProfileName))
                {
                    string basePath = Path.Combine(ColorDirectory, baseProfileName);
                    if (File.Exists(basePath))
                    {
                        try
                        {
                            baseBytes = File.ReadAllBytes(basePath);
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"Could not read base HDR profile {baseProfileName}: {ex}");
                        }
                    }
                }

                byte[] iccBytes = BuildMhc2IccProfile(baseBytes, lutR, lutG, lutB, description);

                string targetPath = Path.Combine(ColorDirectory, nextFileName);
                File.WriteAllBytes(targetPath, iccBytes);

                int hrAdd = ColorProfileAddDisplayAssociation(
                    scope, nextFileName, target.TargetAdapterId, target.SourceId,
                    setAsDefault: true, associateAsAdvancedColor: true);
                if (hrAdd != 0)
                {
                    Debug.WriteLine($"ColorProfileAddDisplayAssociation({nextFileName}) failed: 0x{hrAdd:X8}");
                    TryDeleteFile(targetPath);
                    return false;
                }

                // Explicitly set as default for Extended Display Color Mode (HDR).
                int hrDefault = ColorProfileSetDisplayDefaultAssociation(
                    scope, nextFileName, CPT_ICC, CPST_EXTENDED_DISPLAY_COLOR_MODE,
                    target.TargetAdapterId, target.SourceId);
                if (hrDefault != 0)
                {
                    Debug.WriteLine($"ColorProfileSetDisplayDefaultAssociation({nextFileName}) returned 0x{hrDefault:X8}");
                }

                // Remove the other A/B slot now that the new profile is active.
                ColorProfileRemoveDisplayAssociation(
                    scope, otherFileName, target.TargetAdapterId, target.SourceId, dissociateAdvancedColor: true);
                TryDeleteFile(Path.Combine(ColorDirectory, otherFileName));

                appliedProfileName = nextFileName;
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error applying MHC2 profile for {hardwareId}: {ex}");
                return false;
            }
        }

        /// <summary>
        /// Removes any HDR Gamma Fix MHC2 profile associated with the display, restores the user's
        /// saved original HDR profile (if one was recorded), and deletes our temporary .icm files.
        /// </summary>
        public static bool RevertProfile(
            string hardwareId,
            DisplayState.DisplayTargetIdentity target)
        {
            try
            {
                int effectiveScope = GetEffectiveScope(target);
                int primaryScope = WCS_PROFILE_MANAGEMENT_SCOPE_CURRENT_USER;
                string token = MakeSafeToken(hardwareId);
                string slotA = $"{ProfilePrefix}{token}_a.icm";
                string slotB = $"{ProfilePrefix}{token}_b.icm";

                // Restore the original HDR profile first (if one was saved and still exists),
                // so the transition back is atomic without dropping to uncalibrated in between.
                if (TryReadSavedOriginalHdrProfile(hardwareId, out string? originalProfile)
                    && !string.IsNullOrEmpty(originalProfile)
                    && !IsManagedProfile(originalProfile)
                    && File.Exists(Path.Combine(ColorDirectory, originalProfile)))
                {
                    int hr = ColorProfileSetDisplayDefaultAssociation(
                        effectiveScope, originalProfile, CPT_ICC, CPST_EXTENDED_DISPLAY_COLOR_MODE,
                        target.TargetAdapterId, target.SourceId);
                    if (hr != 0)
                    {
                        ColorProfileAddDisplayAssociation(
                            effectiveScope, originalProfile, target.TargetAdapterId, target.SourceId,
                            setAsDefault: true, associateAsAdvancedColor: true);
                    }
                }

                // Disassociate managed slots from CURRENT_USER (and effectiveScope if different).
                string? current = GetDefaultHdrProfile(target);
                var slotsToRemove = new List<string> { slotA, slotB };
                if (IsManagedProfile(current)
                    && !slotsToRemove.Contains(current!, StringComparer.OrdinalIgnoreCase))
                {
                    slotsToRemove.Add(current!);
                }

                foreach (string slot in slotsToRemove)
                {
                    ColorProfileRemoveDisplayAssociation(
                        primaryScope, slot, target.TargetAdapterId, target.SourceId, dissociateAdvancedColor: true);
                    if (effectiveScope != primaryScope)
                    {
                        ColorProfileRemoveDisplayAssociation(
                            effectiveScope, slot, target.TargetAdapterId, target.SourceId, dissociateAdvancedColor: true);
                    }
                    TryDeleteFile(Path.Combine(ColorDirectory, slot));
                }

                DeleteSavedOriginalHdrProfile(hardwareId);

                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error reverting MHC2 profile for {hardwareId}: {ex}");
                return false;
            }
        }

        private static int GetEffectiveScope(DisplayState.DisplayTargetIdentity target)
        {
            int hr = ColorProfileGetDisplayUserScope(target.TargetAdapterId, target.SourceId, out int scope);
            return hr == 0 ? scope : WCS_PROFILE_MANAGEMENT_SCOPE_CURRENT_USER;
        }

        private static int EnsureCurrentUserScope(
            DisplayState.DisplayTargetIdentity target,
            string monitorDeviceKey,
            string hardwareId)
        {
            int scope = GetEffectiveScope(target);
            if (scope == WCS_PROFILE_MANAGEMENT_SCOPE_CURRENT_USER)
            {
                return scope;
            }

            // Switch this monitor to per-user scope so non-admin profile associations take effect.
            // Both monitor DeviceKey and PnP DeviceID (hardwareId) are accepted by WCS for CLASS_MONITOR.
            string deviceName = !string.IsNullOrEmpty(monitorDeviceKey) ? monitorDeviceKey : hardwareId;
            if (!string.IsNullOrEmpty(deviceName))
            {
                try
                {
                    WcsSetUsePerUserProfiles(deviceName, CLASS_MONITOR, true);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"WcsSetUsePerUserProfiles failed: {ex}");
                }
            }

            return WCS_PROFILE_MANAGEMENT_SCOPE_CURRENT_USER;
        }

        private static string MakeSafeToken(string hardwareId)
        {
            string edid = "";
            if (hardwareId.StartsWith(@"MONITOR\", StringComparison.OrdinalIgnoreCase))
            {
                string[] parts = hardwareId.Split('\\');
                if (parts.Length > 1)
                {
                    edid = new string(parts[1].Where(char.IsLetterOrDigit).ToArray());
                }
            }

            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(hardwareId.ToUpperInvariant()));
            string suffix = Convert.ToHexString(hash, 0, 4);
            return string.IsNullOrEmpty(edid) ? suffix : $"{edid}_{suffix}";
        }

        private static string? GetOrRecordOriginalHdrProfile(string hardwareId, string? currentDefault)
        {
            if (TryReadSavedOriginalHdrProfile(hardwareId, out string? saved))
            {
                return string.IsNullOrEmpty(saved) ? null : saved;
            }

            // Never record one of our own managed profiles as the original.
            string toSave = IsManagedProfile(currentDefault) ? "" : (currentDefault ?? "");
            SaveOriginalHdrProfile(hardwareId, toSave);
            return string.IsNullOrEmpty(toSave) ? null : toSave;
        }

        private static bool TryReadSavedOriginalHdrProfile(string hardwareId, out string? profileName)
        {
            profileName = null;
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(SavedProfilesSubKey, false);
                if (key?.GetValue(hardwareId) is string value)
                {
                    profileName = value;
                    return true;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error reading saved HDR profile for {hardwareId}: {ex}");
            }
            return false;
        }

        private static void SaveOriginalHdrProfile(string hardwareId, string profileName)
        {
            try
            {
                using RegistryKey key = Registry.CurrentUser.CreateSubKey(SavedProfilesSubKey);
                key?.SetValue(hardwareId, profileName);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error saving original HDR profile for {hardwareId}: {ex}");
            }
        }

        private static void DeleteSavedOriginalHdrProfile(string hardwareId)
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(SavedProfilesSubKey, true);
                key?.DeleteValue(hardwareId, false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error deleting saved HDR profile for {hardwareId}: {ex}");
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Could not delete {path}: {ex.Message}");
            }
        }

        // =========================================================================
        // ICC v4 + MHC2 Binary Builder (with existing HDR profile cloning support)
        // =========================================================================

        /// <summary>
        /// Builds a complete ICC v4.3 display profile containing an MHC2 tag with the supplied
        /// normalized [0..1] RGB 1D LUTs. If <paramref name="baseProfileBytes"/> is a valid ICC
        /// profile, its colorimetric tags and MHC2 luminance/matrix metadata are preserved.
        /// </summary>
        internal static byte[] BuildMhc2IccProfile(
            byte[]? baseProfileBytes,
            double[] lutR,
            double[] lutG,
            double[] lutB,
            string description)
        {
            if (lutR.Length != lutG.Length || lutR.Length != lutB.Length || lutR.Length < 2)
            {
                throw new ArgumentException("RGB LUT arrays must have matching lengths >= 2.");
            }

            byte[]? baseHeader = null;
            var tags = new List<(string Sig, byte[] Data)>();

            // Defaults used when no base HDR profile is present.
            double minNits = 0.0;
            double maxNits = 1000.0;
            double[] matrix = new double[]
            {
                1, 0, 0, 0,
                0, 1, 0, 0,
                0, 0, 1, 0
            };
            double[]? existingLutR = null;
            double[]? existingLutG = null;
            double[]? existingLutB = null;

            if (baseProfileBytes != null && TryParseIccProfile(baseProfileBytes, out var parsedHeader, out var parsedTags))
            {
                baseHeader = parsedHeader;
                bool hasBaseMhc2 = false;
                double? baseLumiY = null;

                foreach (var (sig, data) in parsedTags)
                {
                    if (sig == "desc")
                    {
                        continue; // Replaced with our description
                    }
                    if (sig == "MHC2")
                    {
                        hasBaseMhc2 = true;
                        TryParseMhc2Tag(data, ref minNits, ref maxNits, matrix,
                            out existingLutR, out existingLutG, out existingLutB);
                        continue; // Replaced with our updated MHC2 tag
                    }
                    if (sig == "lumi" && data.Length >= 20 && Encoding.ASCII.GetString(data, 0, 4) == "XYZ ")
                    {
                        double y = ReadS15Fixed16BE(data, 12);
                        if (y >= 80.0 && y <= 10000.0)
                        {
                            baseLumiY = y;
                        }
                    }
                    tags.Add((sig, data));
                }

                // If the base profile was a non-MHC2 ICC profile with a lumi tag, preserve its peak nits.
                if (!hasBaseMhc2 && baseLumiY is double lumiPeak)
                {
                    maxNits = lumiPeak;
                }
            }
            else
            {
                // Build standard ICC v4 display tags from scratch (sRGB/BT.709 D50-adapted).
                tags.Add(("cprt", BuildMlucTag("Generated by HDR Gamma Fix")));
                tags.Add(("wtpt", BuildXyzTag(0.9642, 1.0000, 0.8249)));
                tags.Add(("chad", BuildSf32Tag(new double[]
                {
                     1.0478112,  0.0228866, -0.0501270,
                     0.0295424,  0.9904844, -0.0170491,
                    -0.0092345,  0.0150436,  0.7521316
                })));
                tags.Add(("rXYZ", BuildXyzTag(0.4360747, 0.2225045, 0.0139322)));
                tags.Add(("gXYZ", BuildXyzTag(0.3850649, 0.7168786, 0.0971045)));
                tags.Add(("bXYZ", BuildXyzTag(0.1430804, 0.0606169, 0.7141733)));
                byte[] srgbTrc = BuildSrgbParaTag();
                tags.Add(("rTRC", srgbTrc));
                tags.Add(("gTRC", srgbTrc));
                tags.Add(("bTRC", srgbTrc));
                tags.Add(("lumi", BuildXyzTag(0.0, maxNits, 0.0)));
            }

            // If the base profile already had a non-identity 1D LUT (e.g. from DisplayCAL),
            // compose existingLut(ourLut(x)) so its calibration is preserved.
            double[] finalR = ComposeWithExistingLut(lutR, existingLutR);
            double[] finalG = ComposeWithExistingLut(lutG, existingLutG);
            double[] finalB = ComposeWithExistingLut(lutB, existingLutB);

            tags.Add(("desc", BuildMlucTag(description)));
            tags.Add(("MHC2", BuildMhc2Tag(minNits, maxNits, matrix, finalR, finalG, finalB)));

            return SerializeIccProfile(baseHeader, tags);
        }

        private static double[] ComposeWithExistingLut(double[] ourLut, double[]? existingLut)
        {
            if (existingLut == null || existingLut.Length < 2 || IsIdentityNormalizedLut(existingLut))
            {
                return ourLut;
            }

            var result = new double[ourLut.Length];
            int last = existingLut.Length - 1;
            for (int i = 0; i < ourLut.Length; i++)
            {
                double x = Math.Clamp(ourLut[i], 0.0, 1.0);
                double pos = x * last;
                int lo = (int)Math.Floor(pos);
                int hi = Math.Min(lo + 1, last);
                double frac = pos - lo;
                result[i] = Math.Clamp(existingLut[lo] + (existingLut[hi] - existingLut[lo]) * frac, 0.0, 1.0);
            }
            return result;
        }

        private static bool IsIdentityNormalizedLut(double[] lut)
        {
            for (int i = 0; i < lut.Length; i++)
            {
                double expected = i / (double)(lut.Length - 1);
                if (Math.Abs(lut[i] - expected) > 1e-4)
                {
                    return false;
                }
            }
            return true;
        }

        private static bool TryParseIccProfile(
            byte[] bytes,
            out byte[] header,
            out List<(string Sig, byte[] Data)> tags)
        {
            header = Array.Empty<byte>();
            tags = new List<(string, byte[])>();

            if (bytes.Length < 132)
            {
                return false;
            }
            if (Encoding.ASCII.GetString(bytes, 36, 4) != "acsp")
            {
                return false;
            }

            int tagCount = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(128, 4));
            if (tagCount <= 0 || tagCount > 256 || 132 + tagCount * 12 > bytes.Length)
            {
                return false;
            }

            header = bytes.AsSpan(0, 128).ToArray();
            for (int i = 0; i < tagCount; i++)
            {
                int entryOffset = 132 + i * 12;
                string sig = Encoding.ASCII.GetString(bytes, entryOffset, 4);
                uint offset = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(entryOffset + 4, 4));
                uint size = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(entryOffset + 8, 4));
                if (offset > (uint)bytes.Length || size > (uint)bytes.Length - offset)
                {
                    return false;
                }
                tags.Add((sig, bytes.AsSpan((int)offset, (int)size).ToArray()));
            }
            return true;
        }

        private static void TryParseMhc2Tag(
            byte[] data,
            ref double minNits,
            ref double maxNits,
            double[] matrix,
            out double[]? existingR,
            out double[]? existingG,
            out double[]? existingB)
        {
            existingR = existingG = existingB = null;
            if (data.Length < 36 || Encoding.ASCII.GetString(data, 0, 4) != "MHC2")
            {
                return;
            }

            int lutEntries = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(8, 4));
            double parsedMin = ReadS15Fixed16BE(data, 12);
            double parsedMax = ReadS15Fixed16BE(data, 16);
            if (parsedMin >= 0 && parsedMax > parsedMin)
            {
                minNits = parsedMin;
                maxNits = parsedMax;
            }

            int matOff = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(20, 4));
            if (matOff >= 36 && matOff + 48 <= data.Length)
            {
                for (int i = 0; i < 12; i++)
                {
                    matrix[i] = ReadS15Fixed16BE(data, matOff + i * 4);
                }
            }

            if (lutEntries >= 2 && lutEntries <= 4096)
            {
                int rOff = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(24, 4));
                int gOff = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(28, 4));
                int bOff = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(32, 4));
                existingR = TryReadMhc2ChannelLut(data, rOff, lutEntries);
                existingG = TryReadMhc2ChannelLut(data, gOff, lutEntries);
                existingB = TryReadMhc2ChannelLut(data, bOff, lutEntries);
            }
        }

        private static double[]? TryReadMhc2ChannelLut(byte[] data, int offset, int entries)
        {
            if (offset < 36 || offset + 8 + entries * 4 > data.Length)
            {
                return null;
            }
            if (Encoding.ASCII.GetString(data, offset, 4) != "sf32")
            {
                return null;
            }

            var lut = new double[entries];
            for (int i = 0; i < entries; i++)
            {
                lut[i] = ReadS15Fixed16BE(data, offset + 8 + i * 4);
            }
            return lut;
        }

        private static byte[] BuildMhc2Tag(
            double minNits,
            double maxNits,
            double[] matrix,
            double[] lutR,
            double[] lutG,
            double[] lutB)
        {
            int n = lutR.Length;
            int channelBytes = 8 + n * 4;
            int matOff = 36;
            int rOff = matOff + 48; // 84
            int gOff = rOff + channelBytes;
            int bOff = gOff + channelBytes;
            int totalSize = bOff + channelBytes;

            var buf = new byte[totalSize];
            Encoding.ASCII.GetBytes("MHC2", buf.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(4, 4), 0);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8, 4), (uint)n);
            WriteS15Fixed16BE(buf, 12, minNits);
            WriteS15Fixed16BE(buf, 16, maxNits);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(20, 4), (uint)matOff);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(24, 4), (uint)rOff);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(28, 4), (uint)gOff);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(32, 4), (uint)bOff);

            for (int i = 0; i < 12; i++)
            {
                WriteS15Fixed16BE(buf, matOff + i * 4, matrix[i]);
            }

            WriteSf32Channel(buf, rOff, lutR);
            WriteSf32Channel(buf, gOff, lutG);
            WriteSf32Channel(buf, bOff, lutB);
            return buf;
        }

        private static void WriteSf32Channel(byte[] buf, int offset, double[] values)
        {
            Encoding.ASCII.GetBytes("sf32", buf.AsSpan(offset, 4));
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(offset + 4, 4), 0);
            for (int i = 0; i < values.Length; i++)
            {
                WriteS15Fixed16BE(buf, offset + 8 + i * 4, Math.Clamp(values[i], 0.0, 1.0));
            }
        }

        private static byte[] BuildMlucTag(string text)
        {
            byte[] utf16 = Encoding.BigEndianUnicode.GetBytes(text);
            var buf = new byte[28 + utf16.Length];
            Encoding.ASCII.GetBytes("mluc", buf.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8, 4), 1);  // 1 record
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(12, 4), 12); // record size
            Encoding.ASCII.GetBytes("enUS", buf.AsSpan(16, 4));
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(20, 4), (uint)utf16.Length);
            BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(24, 4), 28);
            utf16.CopyTo(buf, 28);
            return buf;
        }

        private static byte[] BuildXyzTag(double x, double y, double z)
        {
            var buf = new byte[20];
            Encoding.ASCII.GetBytes("XYZ ", buf.AsSpan(0, 4));
            WriteS15Fixed16BE(buf, 8, x);
            WriteS15Fixed16BE(buf, 12, y);
            WriteS15Fixed16BE(buf, 16, z);
            return buf;
        }

        private static byte[] BuildSf32Tag(double[] values)
        {
            var buf = new byte[8 + values.Length * 4];
            Encoding.ASCII.GetBytes("sf32", buf.AsSpan(0, 4));
            for (int i = 0; i < values.Length; i++)
            {
                WriteS15Fixed16BE(buf, 8 + i * 4, values[i]);
            }
            return buf;
        }

        private static byte[] BuildSrgbParaTag()
        {
            // ICC parametricCurveType functionType 3 (sRGB transfer function).
            var buf = new byte[32];
            Encoding.ASCII.GetBytes("para", buf.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(8, 2), 3);
            WriteS15Fixed16BE(buf, 12, 2.4);
            WriteS15Fixed16BE(buf, 16, 1.0 / 1.055);
            WriteS15Fixed16BE(buf, 20, 0.055 / 1.055);
            WriteS15Fixed16BE(buf, 24, 1.0 / 12.92);
            WriteS15Fixed16BE(buf, 28, 0.04045);
            return buf;
        }

        private static byte[] SerializeIccProfile(byte[]? baseHeader, List<(string Sig, byte[] Data)> tags)
        {
            int headerAndTableSize = 132 + tags.Count * 12;
            int currentOffset = Align4(headerAndTableSize);

            var placements = new List<(string Sig, byte[] Data, int Offset)>(tags.Count);
            foreach (var (sig, data) in tags)
            {
                placements.Add((sig, data, currentOffset));
                currentOffset = Align4(currentOffset + data.Length);
            }

            var output = new byte[currentOffset];
            if (baseHeader != null && baseHeader.Length == 128)
            {
                baseHeader.CopyTo(output, 0);
            }
            else
            {
                BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(8, 4), 0x04300000); // ICC v4.3.0
                Encoding.ASCII.GetBytes("mntr", output.AsSpan(12, 4));
                Encoding.ASCII.GetBytes("RGB ", output.AsSpan(16, 4));
                Encoding.ASCII.GetBytes("XYZ ", output.AsSpan(20, 4));
                DateTime now = DateTime.UtcNow;
                BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(24, 2), (ushort)now.Year);
                BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(26, 2), (ushort)now.Month);
                BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(28, 2), (ushort)now.Day);
                BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(30, 2), (ushort)now.Hour);
                BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(32, 2), (ushort)now.Minute);
                BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(34, 2), (ushort)now.Second);
                Encoding.ASCII.GetBytes("acsp", output.AsSpan(36, 4));
                Encoding.ASCII.GetBytes("MSFT", output.AsSpan(40, 4));
                WriteS15Fixed16BE(output, 68, 0.9642);
                WriteS15Fixed16BE(output, 72, 1.0000);
                WriteS15Fixed16BE(output, 76, 0.8249);
                Encoding.ASCII.GetBytes("HDRG", output.AsSpan(80, 4));
            }

            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(0, 4), (uint)output.Length);
            BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(128, 4), (uint)placements.Count);

            for (int i = 0; i < placements.Count; i++)
            {
                int entryOffset = 132 + i * 12;
                var (sig, data, offset) = placements[i];
                Encoding.ASCII.GetBytes(sig, output.AsSpan(entryOffset, 4));
                BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(entryOffset + 4, 4), (uint)offset);
                BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(entryOffset + 8, 4), (uint)data.Length);
                data.CopyTo(output, offset);
            }

            // Compute ICC v4 profile ID (MD5 with flags, intent, and profile ID zeroed).
            byte[] savedFlags = output.AsSpan(44, 4).ToArray();
            byte[] savedIntent = output.AsSpan(64, 4).ToArray();
            output.AsSpan(44, 4).Clear();
            output.AsSpan(64, 4).Clear();
            output.AsSpan(84, 16).Clear();
            byte[] md5 = MD5.HashData(output);
            savedFlags.CopyTo(output, 44);
            savedIntent.CopyTo(output, 64);
            md5.CopyTo(output, 84);

            return output;
        }

        private static int Align4(int value) => (value + 3) & ~3;

        private static void WriteS15Fixed16BE(byte[] buf, int offset, double value)
        {
            double scaled = Math.Clamp(value * 65536.0, int.MinValue, int.MaxValue);
            BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(offset, 4), (int)Math.Round(scaled));
        }

        private static double ReadS15Fixed16BE(byte[] buf, int offset) =>
            BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(offset, 4)) / 65536.0;
    }
}
