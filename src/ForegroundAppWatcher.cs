using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace SystemTrayApp
{
    /// <summary>
    /// Identifies the currently focused application and the display adapter hosting its window.
    /// </summary>
    internal readonly record struct ForegroundAppInfo(string? ExeName, string? AdapterName);

    /// <summary>
    /// Reports which program's window is in the foreground (by exe file name, e.g.
    /// "Cyberpunk2077.exe") and which monitor hosts it (by GDI adapter name, e.g. "DISPLAY1").
    /// Uses WinEvent hooks so Windows notifies us on focus changes and window moves instead of
    /// polling. Changes are debounced so an Alt+Tab flurry or a game's launcher handing over
    /// to the game results in a single report. Must be created on the UI thread, whose message
    /// loop delivers the hook's callbacks.
    /// </summary>
    internal sealed class ForegroundAppWatcher : IDisposable
    {
        private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
        private const uint EVENT_SYSTEM_MOVESIZEEND = 0x000B;
        private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
        private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private const int DebounceMilliseconds = 750;

        private delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
            int idObject, int idChild, uint idEventThread, uint dwmsEventTime);

        [DllImport("user32.dll")]
        private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc,
            WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

        [DllImport("user32.dll")]
        private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint flags, StringBuilder exeName, ref uint size);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        private readonly WinEventDelegate _callback; // Kept referenced so the GC can't collect it while hooked
        private readonly IntPtr _foregroundHook;
        private readonly IntPtr _moveSizeHook;
        private readonly System.Windows.Forms.Timer _debounceTimer;
        private ForegroundAppInfo _lastReported;
        private bool _hasReported;

        /// <summary>Raised on the UI thread with the foreground exe name and monitor adapter name.</summary>
        public event Action<ForegroundAppInfo>? ForegroundAppChanged;

        public ForegroundAppWatcher()
        {
            _debounceTimer = new System.Windows.Forms.Timer { Interval = DebounceMilliseconds };
            _debounceTimer.Tick += (s, e) =>
            {
                _debounceTimer.Stop();
                ForegroundAppInfo current = GetForegroundAppInfo();
                if (!_hasReported || !EqualsIgnoreCase(current, _lastReported))
                {
                    _hasReported = true;
                    _lastReported = current;
                    ForegroundAppChanged?.Invoke(current);
                }
            };

            _callback = (hook, eventType, hwnd, idObject, idChild, thread, time) =>
            {
                _debounceTimer.Stop();
                _debounceTimer.Start();
            };
            // Skip our own windows (tray menu, dialogs): opening the menu shouldn't count as
            // leaving the game.
            _foregroundHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _callback,
                0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            _moveSizeHook = SetWinEventHook(EVENT_SYSTEM_MOVESIZEEND, EVENT_SYSTEM_MOVESIZEEND, IntPtr.Zero, _callback,
                0, 0, WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            if (_foregroundHook == IntPtr.Zero)
            {
                Debug.WriteLine("SetWinEventHook failed; foreground app detection is unavailable.");
            }
        }

        /// <summary>The last reported foreground app &amp; monitor, re-read now if nothing was reported yet.</summary>
        public ForegroundAppInfo Current => _hasReported ? _lastReported : GetForegroundAppInfo();

        /// <summary>Re-evaluates now (e.g. after the app list changed), without waiting for a switch.</summary>
        public void ReportNow()
        {
            _debounceTimer.Stop();
            _hasReported = true;
            _lastReported = GetForegroundAppInfo();
            ForegroundAppChanged?.Invoke(_lastReported);
        }

        /// <summary>File name of the exe that owns a window's process, e.g. "game.exe"; null if unknown.</summary>
        public static string? GetExeNameForProcess(uint processId)
        {
            if (processId == 0)
            {
                return null;
            }

            // Limited query rights work even for most elevated processes (many games run elevated
            // because of their launcher or anti-cheat).
            IntPtr process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
            if (process != IntPtr.Zero)
            {
                try
                {
                    var buffer = new StringBuilder(1024);
                    uint size = (uint)buffer.Capacity;
                    if (QueryFullProcessImageName(process, 0, buffer, ref size))
                    {
                        return Path.GetFileName(buffer.ToString());
                    }
                }
                finally
                {
                    CloseHandle(process);
                }
            }

            try
            {
                using var fallback = Process.GetProcessById((int)processId);
                return fallback.ProcessName + ".exe";
            }
            catch
            {
                return null;
            }
        }

        private static bool EqualsIgnoreCase(ForegroundAppInfo a, ForegroundAppInfo b) =>
            string.Equals(a.ExeName, b.ExeName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.AdapterName, b.AdapterName, StringComparison.OrdinalIgnoreCase);

        private static ForegroundAppInfo GetForegroundAppInfo()
        {
            IntPtr window = GetForegroundWindow();
            if (window == IntPtr.Zero)
            {
                return default;
            }
            GetWindowThreadProcessId(window, out uint processId);
            return new ForegroundAppInfo(
                GetExeNameForProcess(processId),
                DisplayState.GetAdapterNameForWindow(window));
        }

        public void Dispose()
        {
            _debounceTimer.Stop();
            _debounceTimer.Dispose();
            if (_foregroundHook != IntPtr.Zero)
            {
                UnhookWinEvent(_foregroundHook);
            }
            if (_moveSizeHook != IntPtr.Zero)
            {
                UnhookWinEvent(_moveSizeHook);
            }
        }
    }
}
