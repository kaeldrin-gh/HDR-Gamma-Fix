using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace SystemTrayApp
{
    /// <summary>
    /// In-process queries and updates of the live display state: connected monitors, HDR state,
    /// SDR content brightness, and reading/writing the display's 256-entry gamma ramp.
    /// Displays are keyed by their GDI adapter name without the "\\.\" prefix (e.g. "DISPLAY1").
    /// </summary>
    internal static class DisplayState
    {
        public const int GammaRampEntries = 256;
        public const int GammaRampLength = GammaRampEntries * 3;

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateDC(string lpszDriver, string? lpszDevice, string? lpszOutput, IntPtr lpInitData);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        private static extern bool GetDeviceGammaRamp(IntPtr hdc, ushort[] lpRamp);

        [DllImport("gdi32.dll")]
        private static extern bool SetDeviceGammaRamp(IntPtr hdc, ushort[] lpRamp);

        private static IntPtr CreateDisplayDC(string adapterName)
        {
            string deviceName = adapterName.StartsWith(@"\\.\", StringComparison.Ordinal)
                ? adapterName
                : @"\\.\" + adapterName;

            IntPtr hdc = CreateDC("DISPLAY", deviceName, null, IntPtr.Zero);
            if (hdc == IntPtr.Zero)
            {
                hdc = CreateDC(deviceName, null, null, IntPtr.Zero);
            }
            return hdc;
        }

        /// <summary>
        /// Reads the gamma ramp currently loaded for a display (256 red, then green, then blue
        /// entries). Returns null if it can't be read.
        /// </summary>
        public static ushort[]? ReadGammaRamp(string adapterName)
        {
            if (string.IsNullOrEmpty(adapterName))
            {
                return null;
            }

            IntPtr hdc = CreateDisplayDC(adapterName);
            if (hdc == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var ramp = new ushort[GammaRampLength];
                return GetDeviceGammaRamp(hdc, ramp) ? ramp : null;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error reading gamma ramp for {adapterName}: {ex}");
                return null;
            }
            finally
            {
                DeleteDC(hdc);
            }
        }

        /// <summary>
        /// Writes a 256-entry RGB gamma ramp (768 ushorts: 256 R, 256 G, 256 B) directly to the
        /// specified display adapter via GDI SetDeviceGammaRamp.
        /// </summary>
        public static bool WriteGammaRamp(string adapterName, ushort[] ramp)
        {
            if (string.IsNullOrEmpty(adapterName) || ramp == null || ramp.Length != GammaRampLength)
            {
                return false;
            }

            IntPtr hdc = CreateDisplayDC(adapterName);
            if (hdc == IntPtr.Zero)
            {
                Debug.WriteLine($"CreateDC failed for {adapterName}.");
                return false;
            }

            try
            {
                return SetDeviceGammaRamp(hdc, ramp);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error writing gamma ramp for {adapterName}: {ex}");
                return false;
            }
            finally
            {
                DeleteDC(hdc);
            }
        }

        /// <summary>Builds the linear identity 256-entry gamma ramp (0..65535 per channel).</summary>
        public static ushort[] CreateIdentityRamp()
        {
            var ramp = new ushort[GammaRampLength];
            for (int i = 0; i < GammaRampEntries; i++)
            {
                ushort value = (ushort)(i * 257);
                ramp[i] = value;
                ramp[GammaRampEntries + i] = value;
                ramp[GammaRampEntries * 2 + i] = value;
            }
            return ramp;
        }

        /// <summary>Resets a display's gamma ramp back to the linear default.</summary>
        public static bool ResetGammaRamp(string adapterName) =>
            WriteGammaRamp(adapterName, CreateIdentityRamp());

        public static bool RampsEqual(ushort[] a, ushort[] b) => a.AsSpan().SequenceEqual(b);

        /// <summary>
        /// True if the ramp is the default straight line. The gamma LUT is never that, so reading
        /// it back after applying the LUT means reads don't reflect what was loaded and can't
        /// be used to verify it.
        /// </summary>
        public static bool IsIdentityRamp(ushort[] ramp)
        {
            for (int channel = 0; channel < 3; channel++)
            {
                for (int i = 0; i < GammaRampEntries; i++)
                {
                    if (Math.Abs(ramp[channel * GammaRampEntries + i] - i * 257) > 512)
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        // --- HDR state via the DisplayConfig API ---

        private const uint QDC_ONLY_ACTIVE_PATHS = 0x2;
        private const int ERROR_SUCCESS = 0;
        private const int ERROR_INSUFFICIENT_BUFFER = 122;
        private const int DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME = 1;
        private const int DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO = 9;
        private const int DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL = 11;
        private const int DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO_2 = 15; // Windows 11 24H2+
        private const int DISPLAYCONFIG_ADVANCED_COLOR_MODE_HDR = 2;

        [StructLayout(LayoutKind.Sequential)]
        public struct LUID
        {
            public uint LowPart;
            public int HighPart;
        }

        public readonly record struct DisplayTargetIdentity(LUID TargetAdapterId, uint SourceId);

        /// <summary>
        /// Maps each active GDI adapter name (e.g. "DISPLAY1") to its DisplayConfig target
        /// adapter LUID and source ID, required by the Windows Color System display profile APIs.
        /// </summary>
        public static Dictionary<string, DisplayTargetIdentity> GetDisplayTargetsByAdapter()
        {
            var result = new Dictionary<string, DisplayTargetIdentity>(StringComparer.OrdinalIgnoreCase);

            try
            {
                DISPLAYCONFIG_PATH_INFO[] paths;
                uint pathCount;
                int status;
                do
                {
                    status = GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out pathCount, out uint modeCount);
                    if (status != ERROR_SUCCESS)
                    {
                        return result;
                    }

                    paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
                    var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
                    status = QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
                }
                while (status == ERROR_INSUFFICIENT_BUFFER);

                if (status != ERROR_SUCCESS)
                {
                    return result;
                }

                for (int i = 0; i < pathCount; i++)
                {
                    var path = paths[i];
                    var sourceName = new DISPLAYCONFIG_SOURCE_DEVICE_NAME();
                    sourceName.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
                    sourceName.header.size = Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DEVICE_NAME>();
                    sourceName.header.adapterId = path.sourceInfo.adapterId;
                    sourceName.header.id = path.sourceInfo.id;
                    if (DisplayConfigGetDeviceInfo(ref sourceName) != ERROR_SUCCESS)
                    {
                        continue;
                    }

                    string adapterName = sourceName.viewGdiDeviceName.StartsWith(@"\\.\", StringComparison.Ordinal)
                        ? sourceName.viewGdiDeviceName.Substring(4)
                        : sourceName.viewGdiDeviceName;

                    if (!result.ContainsKey(adapterName))
                    {
                        result[adapterName] = new DisplayTargetIdentity(path.targetInfo.adapterId, path.sourceInfo.id);
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error querying DisplayConfig targets: {ex}");
            }

            return result;
        }

        private const uint MONITOR_DEFAULTTONEAREST = 2;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct MONITORINFOEX
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string szDevice;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFOEX lpmi);

        /// <summary>
        /// Returns the GDI adapter name (e.g. "DISPLAY1") of the monitor hosting the given window,
        /// or null if it cannot be determined.
        /// </summary>
        public static string? GetAdapterNameForWindow(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                IntPtr hMonitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
                if (hMonitor == IntPtr.Zero)
                {
                    return null;
                }

                var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
                if (!GetMonitorInfo(hMonitor, ref info) || string.IsNullOrEmpty(info.szDevice))
                {
                    return null;
                }

                return info.szDevice.StartsWith(@"\\.\", StringComparison.Ordinal)
                    ? info.szDevice.Substring(4)
                    : info.szDevice;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error resolving monitor for window: {ex}");
                return null;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_PATH_SOURCE_INFO
        {
            public LUID adapterId;
            public uint id;
            public uint modeInfoIdx;
            public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_PATH_TARGET_INFO
        {
            public LUID adapterId;
            public uint id;
            public uint modeInfoIdx;
            public int outputTechnology;
            public int rotation;
            public int scaling;
            public uint refreshRateNumerator;
            public uint refreshRateDenominator;
            public int scanLineOrdering;
            public int targetAvailable;
            public uint statusFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_PATH_INFO
        {
            public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
            public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
            public uint flags;
        }

        // Only needed as a correctly sized buffer for QueryDisplayConfig (64 bytes); the mode
        // union's contents are never read.
        [StructLayout(LayoutKind.Sequential, Size = 64)]
        private struct DISPLAYCONFIG_MODE_INFO
        {
            public int infoType;
            public uint id;
            public LUID adapterId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_DEVICE_INFO_HEADER
        {
            public int type;
            public int size;
            public LUID adapterId;
            public uint id;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DISPLAYCONFIG_SOURCE_DEVICE_NAME
        {
            public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string viewGdiDeviceName;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO
        {
            public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
            public uint value; // bit 1: advancedColorEnabled, bit 2: wideColorEnforced
            public int colorEncoding;
            public uint bitsPerColorChannel;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO_2
        {
            public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
            public uint value;
            public int colorEncoding;
            public uint bitsPerColorChannel;
            public int activeColorMode;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DISPLAYCONFIG_SDR_WHITE_LEVEL
        {
            public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
            public uint SDRWhiteLevel; // In units of 80 nits / 1000, i.e. 1000 = 80 nits
        }

        [DllImport("user32.dll")]
        private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SDR_WHITE_LEVEL requestPacket);

        [DllImport("user32.dll")]
        private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

        [DllImport("user32.dll")]
        private static extern int QueryDisplayConfig(uint flags, ref uint numPathArrayElements, [Out] DISPLAYCONFIG_PATH_INFO[] pathArray,
            ref uint numModeInfoArrayElements, [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray, IntPtr currentTopologyId);

        [DllImport("user32.dll")]
        private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SOURCE_DEVICE_NAME requestPacket);

        [DllImport("user32.dll")]
        private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO requestPacket);

        [DllImport("user32.dll")]
        private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO_2 requestPacket);

        /// <summary>
        /// Live color state of one display. Either value is null if Windows couldn't report it.
        /// </summary>
        public readonly record struct DisplayColorInfo(bool? IsHdr, double? SdrWhiteNits);

        /// <summary>
        /// Returns the HDR state and SDR white level ("SDR content brightness") of each active
        /// display. Displays that couldn't be queried at all are left out, so callers can treat
        /// "missing" as "unknown".
        /// </summary>
        public static Dictionary<string, DisplayColorInfo> GetColorInfoByAdapter()
        {
            var result = new Dictionary<string, DisplayColorInfo>(StringComparer.OrdinalIgnoreCase);

            try
            {
                DISPLAYCONFIG_PATH_INFO[] paths;
                uint pathCount;
                int status;
                do
                {
                    status = GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out pathCount, out uint modeCount);
                    if (status != ERROR_SUCCESS)
                    {
                        return result;
                    }

                    paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
                    var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
                    status = QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
                }
                while (status == ERROR_INSUFFICIENT_BUFFER); // Topology changed between the two calls

                if (status != ERROR_SUCCESS)
                {
                    return result;
                }

                for (int i = 0; i < pathCount; i++)
                {
                    var path = paths[i];

                    var sourceName = new DISPLAYCONFIG_SOURCE_DEVICE_NAME();
                    sourceName.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME;
                    sourceName.header.size = Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DEVICE_NAME>();
                    sourceName.header.adapterId = path.sourceInfo.adapterId;
                    sourceName.header.id = path.sourceInfo.id;
                    if (DisplayConfigGetDeviceInfo(ref sourceName) != ERROR_SUCCESS)
                    {
                        continue;
                    }

                    bool? isHdr = QueryIsHdr(path.targetInfo.adapterId, path.targetInfo.id);
                    double? sdrWhiteNits = QuerySdrWhiteNits(path.targetInfo.adapterId, path.targetInfo.id);
                    if (isHdr == null && sdrWhiteNits == null)
                    {
                        continue;
                    }

                    string adapterName = sourceName.viewGdiDeviceName.StartsWith(@"\\.\", StringComparison.Ordinal)
                        ? sourceName.viewGdiDeviceName.Substring(4)
                        : sourceName.viewGdiDeviceName;

                    // A cloned desktop has several targets per source; it counts as HDR if any
                    // does. The first target's white level wins, since one ramp serves them all.
                    if (result.TryGetValue(adapterName, out var existing))
                    {
                        isHdr = existing.IsHdr == true || isHdr == true ? true : existing.IsHdr ?? isHdr;
                        sdrWhiteNits = existing.SdrWhiteNits ?? sdrWhiteNits;
                    }
                    result[adapterName] = new DisplayColorInfo(isHdr, sdrWhiteNits);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error querying HDR state: {ex}");
            }

            return result;
        }

        private static double? QuerySdrWhiteNits(LUID adapterId, uint targetId)
        {
            var info = new DISPLAYCONFIG_SDR_WHITE_LEVEL();
            info.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL;
            info.header.size = Marshal.SizeOf<DISPLAYCONFIG_SDR_WHITE_LEVEL>();
            info.header.adapterId = adapterId;
            info.header.id = targetId;
            if (DisplayConfigGetDeviceInfo(ref info) != ERROR_SUCCESS || info.SDRWhiteLevel == 0)
            {
                return null;
            }
            return info.SDRWhiteLevel / 1000.0 * 80;
        }

        /// <summary>
        /// Picks the LUT method for the GPU driving a display, from its adapter description
        /// (e.g. "NVIDIA GeForce RTX 5070 Ti"). AMD needs its own method; everything else uses
        /// the NVIDIA one, which is also the generator's default.
        /// </summary>
        public static LutMethod DetectLutMethod(string adapterName)
        {
            try
            {
                for (uint i = 0; ; i++)
                {
                    var adapter = new DISPLAY_DEVICE();
                    adapter.cb = Marshal.SizeOf<DISPLAY_DEVICE>();
                    if (!EnumDisplayDevices(null, i, ref adapter, 0))
                    {
                        break;
                    }

                    if (string.Equals(adapter.DeviceName, @"\\.\" + adapterName, StringComparison.OrdinalIgnoreCase))
                    {
                        string gpu = adapter.DeviceString ?? "";
                        return gpu.Contains("AMD", StringComparison.OrdinalIgnoreCase)
                            || gpu.Contains("Radeon", StringComparison.OrdinalIgnoreCase)
                            ? LutMethod.Amd
                            : LutMethod.Nvidia;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error detecting GPU vendor for {adapterName}: {ex}");
            }
            return LutMethod.Nvidia;
        }

        private const int DISPLAY_DEVICE_ATTACHED_TO_DESKTOP = 0x00000001;
        private const int DISPLAY_DEVICE_ACTIVE = 0x00000001;
        private const int DISPLAY_DEVICE_PRIMARY_DEVICE = 0x00000004;
        private const int DISPLAY_DEVICE_MIRRORING_DRIVER = 0x00000008;
        private const int ENUM_CURRENT_SETTINGS = -1;

        public readonly record struct AttachedDisplayInfo(
            string AdapterName,
            string HardwareId,
            string MonitorDeviceKey,
            int Width,
            int Height,
            int PositionX,
            int PositionY,
            bool IsPrimary);

        /// <summary>
        /// Enumerates all displays currently attached to the desktop via Win32 GDI, returning
        /// their adapter name, stable hardware ID, native resolution, desktop position, and
        /// primary status. Ordered with the primary display first, then left-to-right/top-to-bottom.
        /// </summary>
        public static List<AttachedDisplayInfo> EnumerateAttachedDisplays()
        {
            var displays = new List<AttachedDisplayInfo>();

            try
            {
                for (uint i = 0; ; i++)
                {
                    var adapter = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
                    if (!EnumDisplayDevices(null, i, ref adapter, 0))
                    {
                        break;
                    }

                    if ((adapter.StateFlags & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) == 0
                        || (adapter.StateFlags & DISPLAY_DEVICE_MIRRORING_DRIVER) != 0)
                    {
                        continue;
                    }

                    string adapterName = adapter.DeviceName.StartsWith(@"\\.\", StringComparison.Ordinal)
                        ? adapter.DeviceName.Substring(4)
                        : adapter.DeviceName;
                    bool isPrimary = (adapter.StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) != 0;

                    // Prefer an active monitor on this adapter; fall back to the first reported
                    // entry if none carry DISPLAY_DEVICE_ACTIVE, or to the adapter name itself.
                    string hardwareId = "";
                    string monitorDeviceKey = "";
                    for (uint m = 0; ; m++)
                    {
                        var monitor = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
                        if (!EnumDisplayDevices(adapter.DeviceName, m, ref monitor, 0))
                        {
                            break;
                        }

                        bool isActive = (monitor.StateFlags & DISPLAY_DEVICE_ACTIVE) != 0;
                        if (!string.IsNullOrEmpty(monitor.DeviceID) && (isActive || string.IsNullOrEmpty(hardwareId)))
                        {
                            hardwareId = monitor.DeviceID;
                            monitorDeviceKey = monitor.DeviceKey ?? "";
                            if (isActive)
                            {
                                break;
                            }
                        }
                    }

                    if (string.IsNullOrEmpty(hardwareId))
                    {
                        hardwareId = adapterName;
                    }

                    int width = 0, height = 0, posX = 0, posY = 0;
                    var devMode = new DEVMODE { dmSize = (short)Marshal.SizeOf<DEVMODE>() };
                    if (EnumDisplaySettings(adapter.DeviceName, ENUM_CURRENT_SETTINGS, ref devMode))
                    {
                        width = devMode.dmPelsWidth;
                        height = devMode.dmPelsHeight;
                        posX = devMode.dmPositionX;
                        posY = devMode.dmPositionY;
                    }

                    displays.Add(new AttachedDisplayInfo(
                        adapterName,
                        hardwareId,
                        monitorDeviceKey,
                        width,
                        height,
                        posX,
                        posY,
                        isPrimary));
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error enumerating attached displays: {ex}");
            }

            displays.Sort((a, b) =>
            {
                int primaryCmp = b.IsPrimary.CompareTo(a.IsPrimary);
                if (primaryCmp != 0) return primaryCmp;
                int xCmp = a.PositionX.CompareTo(b.PositionX);
                if (xCmp != 0) return xCmp;
                int yCmp = a.PositionY.CompareTo(b.PositionY);
                if (yCmp != 0) return yCmp;
                return StringComparer.OrdinalIgnoreCase.Compare(a.AdapterName, b.AdapterName);
            });

            return displays;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DEVMODE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string dmDeviceName;
            public short dmSpecVersion;
            public short dmDriverVersion;
            public short dmSize;
            public short dmDriverExtra;
            public int dmFields;
            public int dmPositionX;
            public int dmPositionY;
            public int dmDisplayOrientation;
            public int dmDisplayFixedOutput;
            public short dmColor;
            public short dmDuplex;
            public short dmYResolution;
            public short dmTTOption;
            public short dmCollate;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string dmFormName;
            public short dmLogPixels;
            public int dmBitsPerPel;
            public int dmPelsWidth;
            public int dmPelsHeight;
            public int dmDisplayFlags;
            public int dmDisplayFrequency;
            public int dmICMMethod;
            public int dmICMIntent;
            public int dmMediaType;
            public int dmDitherType;
            public int dmReserved1;
            public int dmReserved2;
            public int dmPanningWidth;
            public int dmPanningHeight;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool EnumDisplaySettings(string lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct DISPLAY_DEVICE
        {
            public int cb;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
            public string DeviceName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string DeviceString;
            public int StateFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string DeviceID;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string DeviceKey;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

        private static bool? QueryIsHdr(LUID adapterId, uint targetId)
        {
            // Windows 11 24H2+ reports the active color mode directly. Prefer it, because there
            // "advanced color enabled" is also true for SDR displays using Auto Color Management.
            var info2 = new DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO_2();
            info2.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO_2;
            info2.header.size = Marshal.SizeOf<DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO_2>();
            info2.header.adapterId = adapterId;
            info2.header.id = targetId;
            if (DisplayConfigGetDeviceInfo(ref info2) == ERROR_SUCCESS)
            {
                return info2.activeColorMode == DISPLAYCONFIG_ADVANCED_COLOR_MODE_HDR;
            }

            // Older Windows: advanced color on and not merely forced wide gamut means HDR.
            var info = new DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO();
            info.header.type = DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO;
            info.header.size = Marshal.SizeOf<DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO>();
            info.header.adapterId = adapterId;
            info.header.id = targetId;
            if (DisplayConfigGetDeviceInfo(ref info) == ERROR_SUCCESS)
            {
                bool advancedColorEnabled = (info.value & 0x2) != 0;
                bool wideColorEnforced = (info.value & 0x4) != 0;
                return advancedColorEnabled && !wideColorEnforced;
            }

            return null;
        }
    }
}
