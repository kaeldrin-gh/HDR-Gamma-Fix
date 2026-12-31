using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using System.Runtime.InteropServices;
using Microsoft.Win32; // Added for Registry access clarity
using System.Drawing; // Added for Icon/SystemIcons clarity
using System.Globalization;

namespace SystemTrayApp
{
    public class TrayApplicationContext : ApplicationContext
    {
        private NotifyIcon _notifyIcon = null!;
        private ContextMenuStrip _contextMenu = null!;
        private bool _isDefaultProfile = true;  // Track current state
        private Icon _defaultIcon = null!;
        private Icon _gammaIcon = null!;
        private Icon _pausedIcon = null!;
        private int _iconSize;               // Tray icon size the icons were drawn for
        private bool _iconsForLightTaskbar;  // Taskbar theme the "off" icon was drawn for

        // The fix is on, but nothing is loaded right now (HDR off, or the selected monitor is
        // disconnected). It resumes by itself, so the state stays "on" - but the icon mustn't
        // claim the curve is applied.
        private bool _isPaused;
        private string? _pausedReason;

        // --- Pause for apps (e.g. HDR games, which the SDR-only curve would darken) ---
        private List<string> _pauseApps = new List<string>(); // Exe file names, e.g. "Cyberpunk2077.exe"
        private ForegroundAppWatcher? _foregroundWatcher;
        private string? _pausedForApp;             // Listed app in front; null = not paused for an app
        private string? _pausedForAppMonitorKey;   // HardwareId of the paused monitor (null = all targeted monitors)
        private string? _pausedForAppMonitorLabel; // Display label for tooltip, e.g. "Monitor 1"
        private string? _appPauseOverride;         // User turned the fix on while this app was in front: leave it on until the app loses focus

        // P/Invoke declarations for global hotkeys
        [DllImport("user32.dll")]
        private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

        [DllImport("user32.dll")]
        private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

        // Hotkey IDs
        private const int HOTKEY_ID_GAMMA = 1;
        private const int HOTKEY_ID_DEFAULT = 2;
        private const int HOTKEY_ID_TOGGLE = 3;

        // Configurable hotkey settings (defaults to Alt+F1 / Alt+F2, Toggle unbound, enabled; loaded from registry)
        private bool _hotkeysEnabled = true;
        private uint _gammaModifiers = HotkeySettings.MOD_ALT;
        private uint _gammaVk = 0x70; // F1
        private uint _defaultModifiers = HotkeySettings.MOD_ALT;
        private uint _defaultVk = 0x71; // F2
        private uint _toggleModifiers;
        private uint _toggleVk;

        // Menu items whose text reflects the current hotkeys
        private ToolStripMenuItem _applyMenuItem = null!;
        private ToolStripMenuItem _revertMenuItem = null!;

        // Message handler form for hotkeys
        private HotkeyMessageHandler? _messageHandler;

        // --- Notification Debouncing ---
        private System.Windows.Forms.Timer _notificationTimer = null!;
        private const int NotificationDelayMilliseconds = 500; // Delay before showing notification (adjust as needed)
        private (string Title, string Message, ToolTipIcon Icon)? _pendingNotificationDetails = null; // Tuple to hold pending details

        // --- Profile Recovery ---
        private System.Windows.Forms.Timer _profileRecoveryTimer = null!;
        private System.Windows.Forms.Timer _settingsWatchdogTimer = null!;
        private System.Windows.Forms.Timer _followUpRecoveryTimer = null!;
        private const int ProfileRecoveryDelayMilliseconds = 1500;
        private const int SettingsWatchdogIntervalMilliseconds = 1000;
        // Windows' "Calibration Loader" task reloads the default gamma ramp at sign-in and on
        // console connect, and the driver may reset it after resume - often a few seconds after
        // the event we react to. A second check this long after such events catches that.
        private const int FollowUpRecoveryDelayMilliseconds = 15000;
        private static readonly TimeSpan ProfileRecoverySuppressionWindow = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan SettingsWatchdogReapplyInterval = TimeSpan.FromSeconds(4);
        // SystemSettings.exe often stays alive (suspended) long after its window is closed, so the
        // repeated reapply while it's running is capped instead of lasting as long as the process.
        private static readonly TimeSpan SettingsWatchdogMaxReapplyDuration = TimeSpan.FromSeconds(60);
        private DateTime _ignoreProfileRecoveryEventsUntilUtc = DateTime.MinValue;
        private DateTime _lastSettingsWatchdogRecoveryUtc = DateTime.MinValue;
        private DateTime _systemSettingsFirstSeenUtc = DateTime.MinValue;
        private string? _pendingProfileRecoveryReason;
        private bool _pendingProfileRecoveryNotification;
        private string? _pendingFollowUpRecoveryReason;
        private bool _wasSystemSettingsRunning;

        // What the last apply did on each targeted monitor, so the watchdog can tell whether the
        // LUT is still loaded (by reading the ramp back) and whether HDR was switched on or off.
        private sealed class AppliedMonitorState
        {
            public required string HardwareId { get; init; }
            public required string AdapterName { get; init; }
            public bool GammaApplied { get; init; }   // False: skipped because HDR was off or paused for an app
            public bool UsedMhc2 { get; init; }       // True: applied via MHC2 ICC profile rather than GDI gamma ramp
            public bool Mhc2Fallback { get; init; }   // True: MHC2 was requested on an HDR monitor, fell back to GDI
            public bool PausedForApp { get; init; }   // True: intentionally reverted while a listed app is on this monitor
            public ushort[]? Ramp { get; init; }      // GDI ramp read back after applying; null = MHC2 or can't verify
            public double? SdrWhiteNits { get; init; } // White level the generated LUT was built for; null = lut.cal file used
            public string? CurveSignature { get; init; } // Tracks curve parameters so unchanged MHC2 monitors aren't rewritten
        }

        // --- Gamma curve (LUT) ---
        // Automatic: generate each monitor's LUT from its current SDR content brightness, like
        // dylanraga's web generator. Otherwise Resources\lut.cal is loaded as-is.
        private bool _autoLut = true;
        private bool _useMhc2; // Apply via Windows 11 MHC2 HDR color profile instead of GDI gamma ramp
        private double _lutGamma = LutGenerator.BundledGamma;
        private double _lutBlackFloor = LutGenerator.BundledBlackLevel; // nits
        private LutMethod? _lutMethodOverride; // null = pick from the GPU vendor
        private static readonly double[] LutGammaOptions = { 2.2, 2.4 };
        private static readonly double[] LutBlackFloorOptions = { 0, 0.1, 0.2, 0.3, 0.5, 1.0 };
        private const string MonitorOverridesSubKey = @"SOFTWARE\HDRGammaFix\MonitorOverrides";
        private Dictionary<string, MonitorCurveOverride> _monitorCurveOverrides =
            new Dictionary<string, MonitorCurveOverride>(StringComparer.OrdinalIgnoreCase);
        private ToolStripMenuItem? _lutMenuItem;
        private List<AppliedMonitorState> _appliedMonitorStates = new List<AppliedMonitorState>();

        // Suppresses profile updates once Windows shutdown/logoff begins. Expressed as an expiry
        // time rather than a permanent flag, because a shutdown can be cancelled by another app
        // (e.g. an "unsaved changes" prompt) - the app must not stay disabled forever.
        private DateTime _sessionEndingSuppressUntilUtc = DateTime.MinValue;
        private static readonly TimeSpan SessionEndingSuppressWindow = TimeSpan.FromSeconds(30);
        private bool IsSessionEnding => DateTime.UtcNow < _sessionEndingSuppressUntilUtc;
        private bool _isExiting; // Set once Exit is chosen, so no further gamma updates start
        private bool IsShuttingDown => _isExiting || IsSessionEnding;
        private bool _isOperationInProgress; // Prevents overlapping profile operations

        // --- Monitor Selection ---
        private List<MonitorInfo> _availableMonitors = new List<MonitorInfo>();
        private string? _selectedMonitorKey;     // Stable HardwareId of the selected monitor (null = All Monitors). Source of truth for "which monitor".
        private string? _selectedMonitorLastKnownName; // Remembered display name, shown even while the monitor is disconnected
        private ToolStripMenuItem? _monitorMenuItem; // "Apply to Monitor" submenu, rebuilt when the monitor list changes
        private DateTime _lastMonitorRefreshUtc = DateTime.MinValue;
        private static readonly TimeSpan MonitorRefreshMinInterval = TimeSpan.FromSeconds(2);
        
        // --- Notification & Behavior Settings ---
        private bool _notificationsEnabled = true; // Default to enabled, loaded from registry
        private bool _hdrOnly = true;              // Only load the LUT on displays with HDR on
        private bool _revertOnExit;                // Clear the LUT when the user exits the app
        private bool _rememberLastState;           // Restore previous On/Off state on startup instead of always turning on
        private bool _mhc2FallbackNotified;        // Avoid repeating the GDI fallback warning on every recovery tick

        // Monitor information structure
        public struct MonitorInfo
        {
            // 1-based position in the current list of attached displays. Volatile: shifts as
            // monitors are enabled/disabled.
            public int DisplayNumber;

            // Stable per-monitor identity from Windows, e.g.
            // "MONITOR\XMI27B2\{4d36e96e-...}\0013". Survives unplugging, display-mode changes and
            // reboots, so this is what a saved monitor selection is keyed on.
            public string HardwareId;

            public string DisplayName;

            // GDI adapter name, e.g. "DISPLAY6" ("" if unknown). Volatile like DisplayNumber; used
            // for in-process HDR and gamma ramp queries/updates.
            public string AdapterName;

            // Windows registry device key for the monitor (used if per-user WCS scope needs enabling).
            public string MonitorDeviceKey;

            public MonitorInfo(int displayNumber, string hardwareId, string displayName, string adapterName, string monitorDeviceKey = "")
            {
                DisplayNumber = displayNumber;
                HardwareId = hardwareId;
                DisplayName = displayName;
                AdapterName = adapterName;
                MonitorDeviceKey = monitorDeviceKey;
            }
        }

        public TrayApplicationContext()
        {
            InitializeNotificationTimer(); // Initialize the notification timer first
            InitializeProfileRecoveryTimer();
            InitializeSettingsWatchdogTimer();
            InitializeFollowUpRecoveryTimer();
            _availableMonitors = DetectMonitors(); // Detect monitors
            LoadMonitorSelection(); // Load user's monitor preference
            LoadNotificationSetting(); // Load user's notification preference
            _hdrOnly = ReadBoolSetting("HdrOnly", true);
            _revertOnExit = ReadBoolSetting("RevertOnExit", false);
            _rememberLastState = ReadBoolSetting("RememberLastState", false);
            LoadLutSettings();
            _pauseApps = ReadPauseApps();
            LoadHotkeySettings(); // Load user's hotkey preference
            RepairStartupPathIfMoved();
            InitializeComponent(); // Initialize UI elements
            RegisterHotkeys();     // Register hotkeys
            RegisterSystemEventHandlers();

            // Apply the profile on startup unless "Remember State on Startup" is on and the user
            // last left the fix turned off. When launched at sign-in, Windows' Calibration Loader
            // may overwrite it moments later, so check again shortly.
            bool applyOnStartup = !_rememberLastState || ReadBoolSetting("LastProfileActive", true);
            if (applyOnStartup)
            {
                _ = ApplySrgbToGammaAsync();
                ScheduleFollowUpRecovery("Windows reloaded its default calibration after sign-in.");
            }
            else
            {
                UpdateIconAndText();
            }

            _foregroundWatcher = new ForegroundAppWatcher();
            _foregroundWatcher.ForegroundAppChanged += EvaluateAppPause;
            EvaluateAppPause(_foregroundWatcher.Current); // A listed game may already be in front
        }

        private void InitializeComponent()
        {
            // Create the context menu with our options
            _contextMenu = new ContextMenuStrip();

            // Safety net: re-check the connected monitors when the tray menu is opened, in case
            // a display topology change was missed by the system event handlers.
            _contextMenu.Opening += (s, e) => {
                if (DateTime.UtcNow - _lastMonitorRefreshUtc < MonitorRefreshMinInterval)
                {
                    return;
                }
                RefreshAvailableMonitors(showNotificationOnChange: false);
            };

            // Actions
            _applyMenuItem = new ToolStripMenuItem("", null, OnApplySrgbToGamma);
            _revertMenuItem = new ToolStripMenuItem("", null, OnRevertToDefault);
            UpdateHotkeyMenuText();
            _contextMenu.Items.Add(_applyMenuItem);
            _contextMenu.Items.Add(_revertMenuItem);
            _contextMenu.Items.Add(new ToolStripSeparator());

            // Display & color controls
            AddMonitorSelectionMenu();

            // Rebuilt on every open so the brightness readout and check marks are current.
            _lutMenuItem = new ToolStripMenuItem("Gamma Curve");
            _lutMenuItem.DropDownItems.Add(new ToolStripMenuItem("...")); // Placeholder so the arrow shows
            _lutMenuItem.DropDownOpening += (s, e) => BuildLutMenuItems(_lutMenuItem);
            _contextMenu.Items.Add(_lutMenuItem);

            // The LUT is tuned for HDR; loading it while a display is in SDR mode makes that
            // display look wrong, so by default HDR-off displays are skipped (and restored).
            var hdrOnlyItem = new ToolStripMenuItem("Only Apply When HDR Is On");
            hdrOnlyItem.Checked = _hdrOnly;
            hdrOnlyItem.Click += async (s, e) => {
                hdrOnlyItem.Checked = !hdrOnlyItem.Checked;
                _hdrOnly = hdrOnlyItem.Checked;
                WriteBoolSetting("HdrOnly", _hdrOnly);
                if (!_isDefaultProfile)
                {
                    await ApplySrgbToGammaAsync(); // Re-evaluate which displays get the LUT
                }
            };
            _contextMenu.Items.Add(hdrOnlyItem);

            var pauseAppsItem = new ToolStripMenuItem("Pause for Apps...");
            pauseAppsItem.Click += OnConfigurePauseApps;
            _contextMenu.Items.Add(pauseAppsItem);

            _contextMenu.Items.Add(new ToolStripSeparator());

            // App lifecycle & preferences
            var startupItem = new ToolStripMenuItem("Run at Startup");
            startupItem.Checked = IsConfiguredToRunAtStartup();
            startupItem.Click += (s, e) => {
                startupItem.Checked = !startupItem.Checked;
                SetStartup(startupItem.Checked);
            };
            _contextMenu.Items.Add(startupItem);

            var rememberStateItem = new ToolStripMenuItem("Remember State on Startup");
            rememberStateItem.Checked = _rememberLastState;
            rememberStateItem.Click += (s, e) => {
                rememberStateItem.Checked = !rememberStateItem.Checked;
                _rememberLastState = rememberStateItem.Checked;
                WriteBoolSetting("RememberLastState", _rememberLastState);
                WriteBoolSetting("LastProfileActive", !_isDefaultProfile);
            };
            _contextMenu.Items.Add(rememberStateItem);

            var revertOnExitItem = new ToolStripMenuItem("Revert on Exit");
            revertOnExitItem.Checked = _revertOnExit;
            revertOnExitItem.Click += (s, e) => {
                revertOnExitItem.Checked = !revertOnExitItem.Checked;
                _revertOnExit = revertOnExitItem.Checked;
                WriteBoolSetting("RevertOnExit", _revertOnExit);
            };
            _contextMenu.Items.Add(revertOnExitItem);

            var notificationItem = new ToolStripMenuItem("Show Notifications");
            notificationItem.Checked = _notificationsEnabled;
            notificationItem.Click += (s, e) => {
                notificationItem.Checked = !notificationItem.Checked;
                SaveNotificationSetting(notificationItem.Checked);
            };
            _contextMenu.Items.Add(notificationItem);

            var hotkeyItem = new ToolStripMenuItem("Configure Hotkeys...");
            hotkeyItem.Click += OnConfigureHotkeys;
            _contextMenu.Items.Add(hotkeyItem);

            _contextMenu.Items.Add(new ToolStripSeparator());
            _contextMenu.Items.Add("Exit", null, OnExit);

            // Load icons
            LoadIcons();

            // Create the tray icon with the default icon
            _notifyIcon = new NotifyIcon
            {
                Icon = _defaultIcon, // Start with default, will be updated
                ContextMenuStrip = _contextMenu,
                Text = "Color Profile: Default", // Start with default, will be updated
                Visible = true
            };

            // Add left-click handler for toggling profiles
            _notifyIcon.MouseClick += (sender, e) =>
            {
                if (e.Button == MouseButtons.Left)
                {
                    ToggleProfile();
                }
            };
        }

        // --- Initialize Notification Timer ---
        private void InitializeNotificationTimer()
        {
            _notificationTimer = new System.Windows.Forms.Timer
            {
                Interval = NotificationDelayMilliseconds
            };
            _notificationTimer.Tick += NotificationTimer_Tick;
        }

        private void InitializeProfileRecoveryTimer()
        {
            _profileRecoveryTimer = new System.Windows.Forms.Timer
            {
                Interval = ProfileRecoveryDelayMilliseconds
            };
            _profileRecoveryTimer.Tick += ProfileRecoveryTimer_Tick;
        }

        private void InitializeSettingsWatchdogTimer()
        {
            _settingsWatchdogTimer = new System.Windows.Forms.Timer
            {
                Interval = SettingsWatchdogIntervalMilliseconds,
                Enabled = false // Only runs while the gamma profile is active
            };
            _settingsWatchdogTimer.Tick += SettingsWatchdogTimer_Tick;
        }

        private void InitializeFollowUpRecoveryTimer()
        {
            _followUpRecoveryTimer = new System.Windows.Forms.Timer
            {
                Interval = FollowUpRecoveryDelayMilliseconds
            };
            _followUpRecoveryTimer.Tick += FollowUpRecoveryTimer_Tick;
        }

        // --- Timer Tick Event Handler ---
        private void NotificationTimer_Tick(object? sender, EventArgs e)
        {
            _notificationTimer.Stop(); // Stop the timer

            // If there are pending details, show the notification now
            if (_pendingNotificationDetails.HasValue)
            {
                var details = _pendingNotificationDetails.Value;
                ShowBalloonTipInternal(details.Title, details.Message, details.Icon); // Call the internal method
                _pendingNotificationDetails = null; // Clear pending details
            }
        }

        private async void ProfileRecoveryTimer_Tick(object? sender, EventArgs e)
        {
            _profileRecoveryTimer.Stop();

            if (_isDefaultProfile)
            {
                _pendingProfileRecoveryReason = null;
                return;
            }

            string recoveryReason = _pendingProfileRecoveryReason
                ?? "Windows reapplied the active ICC profile.";
            bool showRecoveryNotification = _pendingProfileRecoveryNotification;
            _pendingProfileRecoveryReason = null;
            _pendingProfileRecoveryNotification = false;

            await ApplySrgbToGammaAsync(
                showNotification: showRecoveryNotification,
                isAutomaticRecovery: true,
                recoveryReason: recoveryReason);
        }

        private void SettingsWatchdogTimer_Tick(object? sender, EventArgs e)
        {
            // Don't pile up requests while a reapply is pending or running: rescheduling would keep
            // restarting the recovery delay every tick, so it would never fire.
            if (_isDefaultProfile || IsFullyPausedForApp() || _isOperationInProgress || _profileRecoveryTimer.Enabled
                || DateTime.UtcNow < _ignoreProfileRecoveryEventsUntilUtc)
            {
                return;
            }

            string? driftReason = DetectAppliedStateDrift();
            if (driftReason != null)
            {
                ScheduleProfileRecovery(driftReason, showNotification: false);
                return;
            }

            if (CanVerifyAppliedGamma())
            {
                // The ramp check above sees resets from any source, so the Settings heuristic
                // (and its repeated reapplies) isn't needed.
                _wasSystemSettingsRunning = false;
                return;
            }

            // Fallback when the loaded ramp can't be read back: assume Windows Settings may reset
            // the gamma ramp while it's open, and reapply periodically for a limited time.
            bool isSystemSettingsRunning = IsSystemSettingsRunning();
            if (isSystemSettingsRunning)
            {
                if (!_wasSystemSettingsRunning)
                {
                    _systemSettingsFirstSeenUtc = DateTime.UtcNow;
                }

                bool shouldScheduleRecovery = !_wasSystemSettingsRunning
                    || (DateTime.UtcNow - _lastSettingsWatchdogRecoveryUtc >= SettingsWatchdogReapplyInterval
                        && DateTime.UtcNow - _systemSettingsFirstSeenUtc < SettingsWatchdogMaxReapplyDuration);

                if (shouldScheduleRecovery)
                {
                    _lastSettingsWatchdogRecoveryUtc = DateTime.UtcNow;
                    ScheduleProfileRecovery(
                        !_wasSystemSettingsRunning
                            ? "Windows Settings opened and may have reset the gamma ramp."
                            : "Windows Settings is still open and may have refreshed the gamma ramp again.",
                        showNotification: false);
                }
            }

            _wasSystemSettingsRunning = isSystemSettingsRunning;
        }

        /// <summary>
        /// True if every monitor the LUT was applied to can be verified (either via GDI ramp
        /// readback or because it uses a persistent MHC2 ICC profile).
        /// </summary>
        private bool CanVerifyAppliedGamma()
        {
            return _appliedMonitorStates.Count > 0
                && _appliedMonitorStates.All(s => !s.GammaApplied || s.UsedMhc2 || s.Ramp != null);
        }

        private bool AreAllAppliedMonitorsUsingMhc2()
        {
            return _appliedMonitorStates.Count > 0
                && _appliedMonitorStates.All(s => !s.GammaApplied || s.UsedMhc2);
        }

        /// <summary>
        /// Compares the live display state with what the last apply did. Returns a reason if the
        /// profile needs to be reapplied (HDR switched on/off, SDR brightness changed while the
        /// LUT is generated from it, or the loaded GDI ramp was replaced), otherwise null. Only uses
        /// cheap in-process queries, so it's safe to call every tick.
        /// </summary>
        private string? DetectAppliedStateDrift()
        {
            if (_appliedMonitorStates.Count == 0)
            {
                return null;
            }

            Dictionary<string, DisplayState.DisplayColorInfo>? colorInfo = _hdrOnly || _autoLut
                ? DisplayState.GetColorInfoByAdapter()
                : null;

            foreach (var state in _appliedMonitorStates)
            {
                if (string.IsNullOrEmpty(state.AdapterName) || state.PausedForApp)
                {
                    continue;
                }

                DisplayState.DisplayColorInfo info = default;
                bool hasInfo = colorInfo != null && colorInfo.TryGetValue(state.AdapterName, out info);

                if (_hdrOnly && hasInfo && info.IsHdr is bool isHdr && isHdr != state.GammaApplied)
                {
                    return isHdr ? "HDR was turned on." : "HDR was turned off.";
                }

                if (_autoLut && hasInfo && state.GammaApplied
                    && state.SdrWhiteNits is double builtFor && info.SdrWhiteNits is double currentNits
                    && Math.Abs(currentNits - builtFor) > 0.5)
                {
                    return "SDR content brightness changed.";
                }

                if (state.GammaApplied && !state.UsedMhc2 && state.Ramp != null)
                {
                    ushort[]? current = DisplayState.ReadGammaRamp(state.AdapterName);
                    if (current != null && !DisplayState.RampsEqual(current, state.Ramp))
                    {
                        return "Windows reset the gamma ramp.";
                    }
                }
            }

            return null;
        }

        private void FollowUpRecoveryTimer_Tick(object? sender, EventArgs e)
        {
            _followUpRecoveryTimer.Stop();
            string reason = _pendingFollowUpRecoveryReason ?? "Windows may have reset the gamma ramp.";
            _pendingFollowUpRecoveryReason = null;

            // When the ramp can be verified, the watchdog already reapplies only if it was reset.
            if (!_isDefaultProfile && !CanVerifyAppliedGamma())
            {
                ScheduleProfileRecovery(reason, showNotification: false);
            }
        }

        /// <summary>
        /// Schedules one more reapply check a few seconds from now, for events after which Windows
        /// resets the gamma ramp with a delay (sign-in, unlock, resume).
        /// </summary>
        private void ScheduleFollowUpRecovery(string reason)
        {
            RunOnUiThread(() =>
            {
                _pendingFollowUpRecoveryReason = reason;
                _followUpRecoveryTimer.Stop();
                _followUpRecoveryTimer.Start();
            });
        }

        // --- Queue Notification Method ---
        /// <summary>
        /// Queues a notification to be shown after a short delay.
        /// If another notification is queued before the delay expires, only the latest one will be shown.
        /// </summary>
        private void QueueBalloonTip(string title, string message, ToolTipIcon icon)
        {
            // Safety check - if timer is not initialized yet, skip notification
            if (_notificationTimer == null)
                return;
                
            // Store the details of the notification to be shown
            _pendingNotificationDetails = (title, message, icon);

            // Stop the timer if it's already running (resets the delay)
            _notificationTimer.Stop();
            // Start the timer (again)
            _notificationTimer.Start();
        }

        // --- Internal Method to Show Balloon Tip Immediately ---
        /// <summary>
        /// Shows the balloon tip immediately. Use QueueBalloonTip for debounced notifications.
        /// </summary>
        private void ShowBalloonTipInternal(string title, string message, ToolTipIcon icon)
        {
            // Check if notifications are enabled
            if (!_notificationsEnabled) return;
            
            // Ensure notify icon exists and is visible before showing tip
            if (_notifyIcon == null || !_notifyIcon.Visible) return;

            // Cancel any existing notification by briefly hiding and showing
            // This is a common workaround for notification update issues
            _notifyIcon.Visible = false;
            _notifyIcon.Visible = true;

            // Set notification properties
            _notifyIcon.BalloonTipTitle = title;
            _notifyIcon.BalloonTipText = message;
            _notifyIcon.BalloonTipIcon = icon;

            // Show for a standard duration
            _notifyIcon.ShowBalloonTip(1500); // Adjusted duration
        }

        private void RegisterSystemEventHandlers()
        {
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            SystemEvents.SessionEnding += OnSessionEnding;
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            SystemEvents.SessionSwitch += OnSessionSwitch;
        }

        private void UnregisterSystemEventHandlers()
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            SystemEvents.SessionEnding -= OnSessionEnding;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            SystemEvents.SessionSwitch -= OnSessionSwitch;
        }

        private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
        {
            // Graphics drivers often reset the gamma ramp when waking from sleep or hibernation.
            if (e.Mode == PowerModes.Resume)
            {
                ScheduleProfileRecovery("Windows resumed from sleep.", showNotification: false);
                ScheduleFollowUpRecovery("Windows resumed from sleep.");
            }
        }

        private void OnSessionSwitch(object? sender, SessionSwitchEventArgs e)
        {
            // Windows' Calibration Loader task reloads the default gamma ramp on console connect
            // (e.g. returning from Remote Desktop or fast user switching), and unlocking can too.
            if (e.Reason == SessionSwitchReason.SessionUnlock
                || e.Reason == SessionSwitchReason.ConsoleConnect
                || e.Reason == SessionSwitchReason.SessionLogon)
            {
                ScheduleProfileRecovery("Windows reloaded its default calibration.", showNotification: false);
                ScheduleFollowUpRecovery("Windows reloaded its default calibration.");
            }
        }

        private void OnSessionEnding(object? sender, SessionEndingEventArgs e)
        {
            // Windows is shutting down or logging off: stop recovery timers and suppress further
            // gamma updates while the session ends.
            _sessionEndingSuppressUntilUtc = DateTime.UtcNow.Add(SessionEndingSuppressWindow);

            RunOnUiThread(() =>
            {
                _profileRecoveryTimer.Stop();
                _settingsWatchdogTimer.Stop();
                _followUpRecoveryTimer.Stop();
                _pendingProfileRecoveryReason = null;
                _pendingProfileRecoveryNotification = false;
            });
        }

        private void OnDisplaySettingsChanged(object? sender, EventArgs e)
        {
            RunOnUiThread(() => RefreshAvailableMonitors(showNotificationOnChange: true));
            ScheduleProfileRecovery("Windows display settings changed.");
        }

        private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
        {
            // Switching between light and dark mode arrives here; redraw the icons if the taskbar
            // theme (or tray icon size) changed. A no-op otherwise.
            RunOnUiThread(LoadIcons);

            if (AreAllAppliedMonitorsUsingMhc2() || !ShouldRecoverProfileForPreferenceCategory(e.Category))
            {
                return;
            }

            ScheduleProfileRecovery($"Windows refreshed {e.Category.ToString().ToLowerInvariant()} settings.");
        }

        private static bool ShouldRecoverProfileForPreferenceCategory(UserPreferenceCategory category)
        {
            return category == UserPreferenceCategory.Color
                || category == UserPreferenceCategory.Desktop
                || category == UserPreferenceCategory.General
                || category == UserPreferenceCategory.VisualStyle
                || category == UserPreferenceCategory.Window;
        }

        private void ScheduleProfileRecovery(string reason, bool showNotification = true)
        {
            // Fully paused for a foreground app: the LUT is off on purpose, so nothing to recover
            if (IsShuttingDown || _isDefaultProfile || IsFullyPausedForApp() || DateTime.UtcNow < _ignoreProfileRecoveryEventsUntilUtc)
            {
                return;
            }

            RunOnUiThread(() =>
            {
                if (_isDefaultProfile || IsFullyPausedForApp() || DateTime.UtcNow < _ignoreProfileRecoveryEventsUntilUtc)
                {
                    return;
                }

                _pendingProfileRecoveryReason = reason;
                _pendingProfileRecoveryNotification = _pendingProfileRecoveryNotification || showNotification;
                _profileRecoveryTimer.Stop();
                _profileRecoveryTimer.Start();
            });
        }

        private static bool IsSystemSettingsRunning()
        {
            try
            {
                Process[] processes = Process.GetProcessesByName("SystemSettings");
                foreach (var process in processes)
                {
                    process.Dispose();
                }
                return processes.Length > 0;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error checking SystemSettings process: {ex}");
                return false;
            }
        }

        private void SuppressProfileRecoveryEvents()
        {
            _ignoreProfileRecoveryEventsUntilUtc = DateTime.UtcNow.Add(ProfileRecoverySuppressionWindow);
        }

        private void RunOnUiThread(Action action)
        {
            if (_messageHandler != null && !_messageHandler.IsDisposed && _messageHandler.IsHandleCreated && _messageHandler.InvokeRequired)
            {
                _messageHandler.BeginInvoke(action);
                return;
            }

            action();
        }

        // --- Monitor Detection and Management ---

        /// <summary>
        /// Detects the currently attached monitors via Win32 GDI (EnumDisplayDevices +
        /// EnumDisplaySettings). Returns a new list and touches no shared state.
        /// </summary>
        private static List<MonitorInfo> DetectMonitors()
        {
            var monitors = new List<MonitorInfo>();
            var attached = DisplayState.EnumerateAttachedDisplays();

            for (int i = 0; i < attached.Count; i++)
            {
                var display = attached[i];
                int monitorNum = i + 1;

                // Build a name that helps tell monitors apart even as their index shifts, e.g.
                // "Monitor 1 - 2560x1440 [XMI27B2] (Primary)". The bracketed token is the
                // monitor's EDID id, which stays with the physical panel.
                string displayName = $"Monitor {monitorNum}";
                if (display.Width > 0 && display.Height > 0)
                {
                    displayName += $" - {display.Width}x{display.Height}";
                }

                string edidCode = GetEdidCode(display.HardwareId);
                if (!string.IsNullOrEmpty(edidCode))
                {
                    displayName += $" [{edidCode}]";
                }

                if (display.IsPrimary)
                {
                    displayName += " (Primary)";
                }

                monitors.Add(new MonitorInfo(monitorNum, display.HardwareId, displayName, display.AdapterName, display.MonitorDeviceKey));
            }

            // If no monitors were reported, add a placeholder so the UI remains usable.
            if (monitors.Count == 0)
            {
                monitors.Add(new MonitorInfo(1, "PRIMARY", "Primary Monitor", ""));
            }

            return monitors;
        }

        /// <summary>
        /// Pulls the EDID identifier out of a Windows monitor hardware ID, e.g.
        /// "MONITOR\XMI27B2\{4d36e96e-...}\0013" -> "XMI27B2". Returns "" if it isn't in that form.
        /// </summary>
        private static string GetEdidCode(string hardwareId)
        {
            if (string.IsNullOrEmpty(hardwareId) || !hardwareId.StartsWith(@"MONITOR\", StringComparison.OrdinalIgnoreCase))
            {
                return "";
            }

            string[] parts = hardwareId.Split('\\');
            return parts.Length > 1 ? parts[1] : "";
        }
        
        private void LoadMonitorSelection()
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                    RegistryKeyPath, false);

                string? savedId = key?.GetValue("SelectedMonitorId") as string;

                if (!string.IsNullOrEmpty(savedId))
                {
                    _selectedMonitorKey = savedId;
                    _selectedMonitorLastKnownName = key?.GetValue("SelectedMonitorName") as string;

                    // Refresh the name if this monitor is currently connected, so a monitor that was
                    // renamed/renumbered still shows sensibly. If it isn't connected we keep the
                    // remembered name and simply wait for it to come back.
                    var match = _availableMonitors.FirstOrDefault(m => m.HardwareId == savedId);
                    if (match.HardwareId != null)
                    {
                        _selectedMonitorLastKnownName = match.DisplayName;
                    }
                    return;
                }

                // Migration: older versions stored only a volatile display index. Best-effort map it
                // onto whichever monitor currently sits at that index, then persist the stable ID.
                if (key?.GetValue("SelectedMonitor") is int savedIndex && savedIndex > 0)
                {
                    var match = _availableMonitors.FirstOrDefault(m => m.DisplayNumber == savedIndex);
                    if (match.HardwareId != null)
                    {
                        SaveMonitorSelection(match.HardwareId, match.DisplayName);
                        return;
                    }
                }

                _selectedMonitorKey = null;
                _selectedMonitorLastKnownName = null;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error loading monitor selection: {ex}");
                _selectedMonitorKey = null;
                _selectedMonitorLastKnownName = null; // Default to all monitors on error
            }
        }
        
        private void LoadNotificationSetting()
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                    RegistryKeyPath, false);
                
                if (key?.GetValue("NotificationsEnabled") is int notificationValue)
                {
                    _notificationsEnabled = notificationValue != 0;
                }
                else
                {
                    _notificationsEnabled = true; // Default to enabled
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error loading notification setting: {ex}");
                _notificationsEnabled = true; // Default to enabled on error
            }
        }
        
        /// <summary>
        /// Persists which monitor should receive the profile. Pass null to select "All Monitors";
        /// otherwise pass the monitor's stable HardwareId, so the selection keeps pointing at the same
        /// physical monitor even when Windows renumbers displays or the monitor is unplugged and
        /// reconnected.
        /// </summary>
        private void SaveMonitorSelection(string? monitorId, string? monitorName)
        {
            _selectedMonitorKey = monitorId;
            _selectedMonitorLastKnownName = monitorName;

            try
            {
                using RegistryKey key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);

                if (monitorId != null)
                {
                    key?.SetValue("SelectedMonitorId", monitorId);
                    key?.SetValue("SelectedMonitorName", monitorName ?? string.Empty);
                }
                else
                {
                    key?.DeleteValue("SelectedMonitorId", false);
                    key?.DeleteValue("SelectedMonitorName", false);
                }

                // No longer used for identity, but cleared so an older build can't resurrect a
                // stale index-based selection.
                key?.DeleteValue("SelectedMonitor", false);
                key?.DeleteValue("SelectedMonitorKey", false);
            }
            catch (Exception ex)
            {
                // Ignore save errors
                Debug.WriteLine($"Error saving monitor selection: {ex}");
            }
        }
        
        private void SaveNotificationSetting(bool enabled)
        {
            try
            {
                using RegistryKey key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
                key?.SetValue("NotificationsEnabled", enabled ? 1 : 0);
                _notificationsEnabled = enabled;
            }
            catch (Exception ex)
            {
                // Ignore save errors
                Debug.WriteLine($"Error saving notification setting: {ex}");
            }
        }
        
        private static bool ReadBoolSetting(string name, bool defaultValue)
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, false);
                return key?.GetValue(name) is int value ? value != 0 : defaultValue;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error loading setting {name}: {ex}");
                return defaultValue;
            }
        }

        private static void WriteBoolSetting(string name, bool value)
        {
            try
            {
                using RegistryKey key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
                key?.SetValue(name, value ? 1 : 0);
            }
            catch (Exception ex)
            {
                // Ignore save errors
                Debug.WriteLine($"Error saving setting {name}: {ex}");
            }
        }

        // --- Gamma Curve (LUT) ---

        private void LoadLutSettings()
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, false);

                // No saved choice: generate automatically, unless lut.cal was hand-edited -
                // then keep using it, so upgrading doesn't silently discard someone's tuning.
                _autoLut = (key?.GetValue("LutMode") as string) switch
                {
                    "Auto" => true,
                    "Custom" => false,
                    _ => IsCustomLutUnmodified()
                };

                if (double.TryParse(key?.GetValue("LutGamma") as string, NumberStyles.Float, CultureInfo.InvariantCulture, out double gamma)
                    && LutGammaOptions.Contains(gamma))
                {
                    _lutGamma = gamma;
                }

                if (double.TryParse(key?.GetValue("LutBlackFloor") as string, NumberStyles.Float, CultureInfo.InvariantCulture, out double blackFloor)
                    && LutBlackFloorOptions.Contains(blackFloor))
                {
                    _lutBlackFloor = blackFloor;
                }

                _lutMethodOverride = Enum.TryParse(key?.GetValue("LutMethod") as string, out LutMethod method)
                    ? method
                    : null;

                _useMhc2 = ReadBoolSetting("UseMhc2", false) && Mhc2ProfileManager.IsSupportedOnOs();
                LoadMonitorCurveOverrides();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error loading gamma curve settings: {ex}");
            }
        }

        private void LoadMonitorCurveOverrides()
        {
            _monitorCurveOverrides.Clear();
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(MonitorOverridesSubKey, false);
                if (key == null)
                {
                    return;
                }

                foreach (string hardwareId in key.GetValueNames())
                {
                    var ov = MonitorCurveSettings.Parse(
                        key.GetValue(hardwareId) as string,
                        LutGammaOptions,
                        LutBlackFloorOptions);
                    if (!ov.IsEmpty)
                    {
                        _monitorCurveOverrides[hardwareId] = ov;
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error loading per-monitor curve overrides: {ex}");
            }
        }

        private void SaveMonitorCurveOverride(string hardwareId, MonitorCurveOverride ov)
        {
            if (ov.IsEmpty)
            {
                _monitorCurveOverrides.Remove(hardwareId);
            }
            else
            {
                _monitorCurveOverrides[hardwareId] = ov;
            }

            try
            {
                string? serialized = MonitorCurveSettings.Format(ov);
                if (serialized == null)
                {
                    using RegistryKey? key = Registry.CurrentUser.OpenSubKey(MonitorOverridesSubKey, true);
                    key?.DeleteValue(hardwareId, false);
                }
                else
                {
                    using RegistryKey key = Registry.CurrentUser.CreateSubKey(MonitorOverridesSubKey);
                    key?.SetValue(hardwareId, serialized);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error saving per-monitor curve override for {hardwareId}: {ex}");
            }
        }

        private static void WriteStringSetting(string name, string? value)
        {
            try
            {
                using RegistryKey key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
                if (value == null)
                {
                    key?.DeleteValue(name, false);
                }
                else
                {
                    key?.SetValue(name, value);
                }
            }
            catch (Exception ex)
            {
                // Ignore save errors
                Debug.WriteLine($"Error saving setting {name}: {ex}");
            }
        }

        private static string GetCustomLutPath()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string resourcesPath = Path.Combine(baseDir, "Resources", "lut.cal");
            string legacyScriptsPath = Path.Combine(baseDir, "scripts", "lut.cal");
            string rootPath = Path.Combine(baseDir, "lut.cal");

            // Preserve a hand-edited legacy scripts\lut.cal when upgrading over an older folder.
            if (File.Exists(legacyScriptsPath) && !IsLutFileBundledDefault(legacyScriptsPath))
            {
                return legacyScriptsPath;
            }
            if (File.Exists(resourcesPath))
            {
                return resourcesPath;
            }
            if (File.Exists(legacyScriptsPath))
            {
                return legacyScriptsPath;
            }
            return File.Exists(rootPath) ? rootPath : resourcesPath;
        }

        private static bool IsLutFileBundledDefault(string path)
        {
            try
            {
                return !File.Exists(path) || LutGenerator.CalDataEquivalent(File.ReadAllText(path),
                    LutGenerator.GenerateCal(LutGenerator.BundledWhiteLevel, LutGenerator.BundledBlackLevel,
                                             LutGenerator.BundledGamma, LutGenerator.BundledMethod));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error checking {path}: {ex}");
                return true;
            }
        }

        /// <summary>True if lut.cal is missing or still the file shipped with the app.</summary>
        private static bool IsCustomLutUnmodified() => IsLutFileBundledDefault(GetCustomLutPath());

        /// <summary>
        /// Reads lut.cal as raw text, notifying the user on failure when requested.
        /// </summary>
        private string? ReadCustomLutText(bool notifyOnError)
        {
            string path = GetCustomLutPath();
            if (!File.Exists(path))
            {
                if (notifyOnError)
                {
                    QueueBalloonTip("Error",
                        "Could not find lut.cal. Switch to Match SDR Brightness (Automatic) under Gamma Curve or restore Resources\\lut.cal.",
                        ToolTipIcon.Error);
                }
                return null;
            }

            try
            {
                return File.ReadAllText(path);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error reading lut.cal: {ex}");
                if (notifyOnError)
                {
                    QueueBalloonTip("Error", $"Error reading lut.cal: {ex.Message}", ToolTipIcon.Error);
                }
                return null;
            }
        }

        private void BuildLutMenuItems(ToolStripMenuItem menu)
        {
            menu.DropDownItems.Clear();

            // Current SDR brightness of each HDR display (and base HDR profile in MHC2 mode)
            var displayTargets = _useMhc2 ? DisplayState.GetDisplayTargetsByAdapter() : null;
            foreach (var entry in DisplayState.GetColorInfoByAdapter())
            {
                if (entry.Value.IsHdr != true || entry.Value.SdrWhiteNits is not double nits)
                {
                    continue;
                }

                var monitor = _availableMonitors.FirstOrDefault(m =>
                    string.Equals(m.AdapterName, entry.Key, StringComparison.OrdinalIgnoreCase));
                string name;
                if (monitor.HardwareId != null)
                {
                    string edid = GetEdidCode(monitor.HardwareId);
                    name = string.IsNullOrEmpty(edid)
                        ? $"Monitor {monitor.DisplayNumber}"
                        : $"Monitor {monitor.DisplayNumber} [{edid}]";
                }
                else
                {
                    name = entry.Key;
                }

                string overrideTag = "";
                if (monitor.HardwareId != null
                    && _monitorCurveOverrides.TryGetValue(monitor.HardwareId, out var activeOv))
                {
                    string? ovSummary = MonitorCurveSettings.FormatDisplaySummary(activeOv);
                    if (!string.IsNullOrEmpty(ovSummary))
                    {
                        overrideTag = $" • {ovSummary}";
                    }
                }

                menu.DropDownItems.Add(new ToolStripMenuItem(
                    $"{name}: SDR brightness {LutGenerator.NitsToSlider(nits):0.#} ({nits:0} nits){overrideTag}")
                {
                    Enabled = false
                });

                if (_useMhc2 && monitor.HardwareId != null
                    && displayTargets != null && displayTargets.TryGetValue(entry.Key, out var target))
                {
                    var appliedState = _appliedMonitorStates.FirstOrDefault(s => s.HardwareId == monitor.HardwareId);
                    if (appliedState != null && appliedState.Mhc2Fallback)
                    {
                        menu.DropDownItems.Add(new ToolStripMenuItem("    Using GDI fallback (MHC2 unavailable)")
                        {
                            Enabled = false
                        });
                    }
                    else
                    {
                        string? baseSummary = Mhc2ProfileManager.GetBaseHdrProfileSummary(monitor.HardwareId, target);
                        if (!string.IsNullOrEmpty(baseSummary))
                        {
                            menu.DropDownItems.Add(new ToolStripMenuItem($"    Base HDR profile: {baseSummary}")
                            {
                                Enabled = false
                            });
                        }
                    }
                }
            }
            if (menu.DropDownItems.Count > 0)
            {
                menu.DropDownItems.Add(new ToolStripSeparator());
            }

            menu.DropDownItems.Add(new ToolStripMenuItem("Match SDR Brightness (Automatic)", null, (s, e) =>
            {
                _autoLut = true;
                WriteStringSetting("LutMode", "Auto");
                ReapplyAfterLutSettingChange();
            })
            { Checked = _autoLut });

            menu.DropDownItems.Add(new ToolStripMenuItem("Use lut.cal File", null, (s, e) =>
            {
                _autoLut = false;
                WriteStringSetting("LutMode", "Custom");
                ReapplyAfterLutSettingChange();
            })
            {
                Checked = !_autoLut,
                ToolTipText = GetCustomLutPath()
            });

            menu.DropDownItems.Add(new ToolStripSeparator());

            foreach (double gamma in LutGammaOptions)
            {
                double capturedGamma = gamma;
                menu.DropDownItems.Add(new ToolStripMenuItem(
                    $"Gamma {gamma.ToString("0.0", CultureInfo.InvariantCulture)}", null, (s, e) =>
                    {
                        _lutGamma = capturedGamma;
                        WriteStringSetting("LutGamma", capturedGamma.ToString(CultureInfo.InvariantCulture));
                        ReapplyAfterLutSettingChange();
                    })
                {
                    Checked = _lutGamma == gamma,
                    Enabled = _autoLut
                });
            }

            var blackFloorMenu = new ToolStripMenuItem("Black Floor") { Enabled = _autoLut };
            foreach (double blackFloor in LutBlackFloorOptions)
            {
                double capturedFloor = blackFloor;
                string label = blackFloor == 0
                    ? "0 nits (default)"
                    : $"{blackFloor.ToString("0.0", CultureInfo.InvariantCulture)} nits";
                blackFloorMenu.DropDownItems.Add(new ToolStripMenuItem(label, null, (s, e) =>
                {
                    _lutBlackFloor = capturedFloor;
                    WriteStringSetting("LutBlackFloor", capturedFloor.ToString(CultureInfo.InvariantCulture));
                    ReapplyAfterLutSettingChange();
                })
                { Checked = _lutBlackFloor == blackFloor });
            }
            blackFloorMenu.ToolTipText = "Increase if dark detail is crushed to black";
            menu.DropDownItems.Add(blackFloorMenu);

            var perMonitorMenu = new ToolStripMenuItem("Per-Monitor Overrides") { Enabled = _autoLut };
            foreach (var monitor in _availableMonitors)
            {
                string capturedHardwareId = monitor.HardwareId;
                _monitorCurveOverrides.TryGetValue(capturedHardwareId, out var ov);
                string edid = GetEdidCode(capturedHardwareId);
                string monLabel = string.IsNullOrEmpty(edid)
                    ? $"Monitor {monitor.DisplayNumber}"
                    : $"Monitor {monitor.DisplayNumber} [{edid}]";
                if (!ov.IsEmpty)
                {
                    monLabel += " • Custom";
                }

                var monSub = new ToolStripMenuItem(monLabel);

                var monGammaMenu = new ToolStripMenuItem("Gamma");
                monGammaMenu.DropDownItems.Add(new ToolStripMenuItem(
                    $"Use Default ({_lutGamma.ToString("0.0", CultureInfo.InvariantCulture)})", null, (s, e) =>
                    {
                        _monitorCurveOverrides.TryGetValue(capturedHardwareId, out var cur);
                        SaveMonitorCurveOverride(capturedHardwareId, cur with { Gamma = null });
                        ReapplyAfterLutSettingChange();
                    })
                { Checked = ov.Gamma == null });
                foreach (double gamma in LutGammaOptions)
                {
                    double capturedGamma = gamma;
                    monGammaMenu.DropDownItems.Add(new ToolStripMenuItem(
                        $"Gamma {gamma.ToString("0.0", CultureInfo.InvariantCulture)}", null, (s, e) =>
                        {
                            _monitorCurveOverrides.TryGetValue(capturedHardwareId, out var cur);
                            SaveMonitorCurveOverride(capturedHardwareId, cur with { Gamma = capturedGamma });
                            ReapplyAfterLutSettingChange();
                        })
                    { Checked = ov.Gamma == gamma });
                }
                monSub.DropDownItems.Add(monGammaMenu);

                var monFloorMenu = new ToolStripMenuItem("Black Floor");
                string defaultFloorLabel = _lutBlackFloor == 0
                    ? "0 nits"
                    : $"{_lutBlackFloor.ToString("0.0", CultureInfo.InvariantCulture)} nits";
                monFloorMenu.DropDownItems.Add(new ToolStripMenuItem(
                    $"Use Default ({defaultFloorLabel})", null, (s, e) =>
                    {
                        _monitorCurveOverrides.TryGetValue(capturedHardwareId, out var cur);
                        SaveMonitorCurveOverride(capturedHardwareId, cur with { BlackFloor = null });
                        ReapplyAfterLutSettingChange();
                    })
                { Checked = ov.BlackFloor == null });
                foreach (double blackFloor in LutBlackFloorOptions)
                {
                    double capturedFloor = blackFloor;
                    string label = blackFloor == 0
                        ? "0 nits"
                        : $"{blackFloor.ToString("0.0", CultureInfo.InvariantCulture)} nits";
                    monFloorMenu.DropDownItems.Add(new ToolStripMenuItem(label, null, (s, e) =>
                    {
                        _monitorCurveOverrides.TryGetValue(capturedHardwareId, out var cur);
                        SaveMonitorCurveOverride(capturedHardwareId, cur with { BlackFloor = capturedFloor });
                        ReapplyAfterLutSettingChange();
                    })
                    { Checked = ov.BlackFloor == blackFloor });
                }
                monSub.DropDownItems.Add(monFloorMenu);

                monSub.DropDownItems.Add(new ToolStripSeparator());
                monSub.DropDownItems.Add(new ToolStripMenuItem("Reset to Defaults", null, (s, e) =>
                {
                    SaveMonitorCurveOverride(capturedHardwareId, default);
                    ReapplyAfterLutSettingChange();
                })
                { Enabled = !ov.IsEmpty });

                perMonitorMenu.DropDownItems.Add(monSub);
            }
            perMonitorMenu.ToolTipText = "Override Gamma or Black Floor individually for each monitor";
            menu.DropDownItems.Add(perMonitorMenu);

            var methodMenu = new ToolStripMenuItem("GPU Method")
            {
                Enabled = _autoLut && !_useMhc2,
                ToolTipText = _useMhc2
                    ? "Not needed for MHC2 Color Profile (Windows applies the curve in PQ space on all GPUs)"
                    : ""
            };
            methodMenu.DropDownItems.Add(new ToolStripMenuItem("Detect Automatically", null, (s, e) => SetLutMethod(null))
            { Checked = _lutMethodOverride == null });
            methodMenu.DropDownItems.Add(new ToolStripMenuItem("NVIDIA", null, (s, e) => SetLutMethod(LutMethod.Nvidia))
            { Checked = _lutMethodOverride == LutMethod.Nvidia });
            methodMenu.DropDownItems.Add(new ToolStripMenuItem("AMD", null, (s, e) => SetLutMethod(LutMethod.Amd))
            { Checked = _lutMethodOverride == LutMethod.Amd });
            menu.DropDownItems.Add(methodMenu);

            menu.DropDownItems.Add(new ToolStripSeparator());

            bool mhc2Supported = Mhc2ProfileManager.IsSupportedOnOs();
            var applyMethodMenu = new ToolStripMenuItem("Apply Method");
            applyMethodMenu.DropDownItems.Add(new ToolStripMenuItem("Gamma Ramp (GDI)", null, (s, e) => SetApplyMethod(useMhc2: false))
            {
                Checked = !_useMhc2,
                ToolTipText = "Loads the curve into the GPU gamma ramp via Windows GDI"
            });
            applyMethodMenu.DropDownItems.Add(new ToolStripMenuItem("MHC2 Color Profile (HDR, no MPO flicker)", null, (s, e) => SetApplyMethod(useMhc2: true))
            {
                Checked = _useMhc2,
                Enabled = mhc2Supported,
                ToolTipText = mhc2Supported
                    ? "Installs a Windows MHC2 HDR color profile (avoids Chromium/NVIDIA MPO flicker and preserves your Windows HDR Calibration limits)"
                    : "Requires Windows 10 1809+ or Windows 11"
            });
            menu.DropDownItems.Add(applyMethodMenu);
        }

        private void SetApplyMethod(bool useMhc2)
        {
            if (useMhc2 == _useMhc2)
            {
                return;
            }

            // Cleanly undo the previous method before switching so GDI and MHC2 curves never stack.
            if (!_isDefaultProfile && !_isOperationInProgress)
            {
                _isOperationInProgress = true;
                try
                {
                    SuppressProfileRecoveryEvents();
                    RevertAllCurrentlyAppliedMonitors();
                    _appliedMonitorStates = new List<AppliedMonitorState>();
                }
                finally
                {
                    SuppressProfileRecoveryEvents();
                    _isOperationInProgress = false;
                }
            }

            _useMhc2 = useMhc2;
            _mhc2FallbackNotified = false;
            WriteBoolSetting("UseMhc2", _useMhc2);
            ReapplyAfterLutSettingChange();
        }

        private void RevertAllCurrentlyAppliedMonitors()
        {
            var monitors = DetectMonitors();
            var displayTargets = DisplayState.GetDisplayTargetsByAdapter();
            foreach (var state in _appliedMonitorStates)
            {
                if (!state.GammaApplied)
                {
                    continue;
                }
                var monitor = monitors.FirstOrDefault(m => m.HardwareId == state.HardwareId);
                string adapterName = monitor.HardwareId != null ? monitor.AdapterName : state.AdapterName;
                if (state.UsedMhc2 && displayTargets.TryGetValue(adapterName, out var target))
                {
                    Mhc2ProfileManager.RevertProfile(state.HardwareId, target);
                }
                else if (!state.UsedMhc2 && !string.IsNullOrEmpty(adapterName))
                {
                    DisplayState.ResetGammaRamp(adapterName);
                }
            }
        }

        private void SetLutMethod(LutMethod? method)
        {
            _lutMethodOverride = method;
            WriteStringSetting("LutMethod", method?.ToString());
            ReapplyAfterLutSettingChange();
        }

        private async void ReapplyAfterLutSettingChange()
        {
            if (!_isDefaultProfile)
            {
                await ApplySrgbToGammaAsync(); // Rebuild and load the curve with the new settings
            }
        }

        // --- Pause for Apps ---

        private static List<string> ReadPauseApps()
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, false);
                return (key?.GetValue("PauseForApps") as string[] ?? Array.Empty<string>())
                    .Where(a => !string.IsNullOrWhiteSpace(a))
                    .Select(a => a.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error loading pause apps: {ex}");
                return new List<string>();
            }
        }

        private static void WritePauseApps(List<string> apps)
        {
            try
            {
                using RegistryKey key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
                key?.SetValue("PauseForApps", apps.ToArray(), RegistryValueKind.MultiString);
            }
            catch (Exception ex)
            {
                // Ignore save errors
                Debug.WriteLine($"Error saving pause apps: {ex}");
            }
        }

        private void OnConfigurePauseApps(object? sender, EventArgs e)
        {
            using var dialog = new PauseAppsDialog(_pauseApps);
            if (dialog.ShowDialog() != DialogResult.OK)
            {
                return;
            }

            _pauseApps = dialog.Apps;
            WritePauseApps(_pauseApps);
            EvaluateAppPause(_foregroundWatcher?.Current ?? default); // The app in front may have just been added or removed
        }

        private bool IsMonitorPausedForApp(string hardwareId) =>
            _pausedForApp != null
            && (_pausedForAppMonitorKey == null || string.Equals(_pausedForAppMonitorKey, hardwareId, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// True when every currently targeted monitor is paused for a foreground app (e.g. single-
        /// monitor setup, single selected monitor matches the app's monitor, or monitor unknown).
        /// </summary>
        private bool IsFullyPausedForApp()
        {
            if (_pausedForApp == null)
            {
                return false;
            }
            if (_pausedForAppMonitorKey == null)
            {
                return true;
            }
            if (_selectedMonitorKey != null)
            {
                return string.Equals(_selectedMonitorKey, _pausedForAppMonitorKey, StringComparison.OrdinalIgnoreCase);
            }
            return _availableMonitors.Count <= 1
                || _availableMonitors.All(m => string.Equals(m.HardwareId, _pausedForAppMonitorKey, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Pauses the fix on the monitor hosting a listed foreground app, leaving other monitors
        /// untouched, and resumes when the app loses focus or moves away.
        /// </summary>
        private async void EvaluateAppPause(ForegroundAppInfo foreground)
        {
            try
            {
                // Don't interleave with an apply/revert; decide once it's done, on the latest state.
                while (_isOperationInProgress)
                {
                    await Task.Delay(200);
                }
                if (IsShuttingDown)
                {
                    return;
                }
                if (_foregroundWatcher != null)
                {
                    foreground = _foregroundWatcher.Current;
                }

                string? foregroundExe = foreground.ExeName;
                if (_appPauseOverride != null
                    && !string.Equals(foregroundExe, _appPauseOverride, StringComparison.OrdinalIgnoreCase))
                {
                    _appPauseOverride = null; // The overridden app lost focus; pause for it again next time
                }

                string? listedApp = foregroundExe == null ? null
                    : _pauseApps.FirstOrDefault(a => string.Equals(a, foregroundExe, StringComparison.OrdinalIgnoreCase));
                bool appListed = listedApp != null && _appPauseOverride == null;

                string? desiredApp = null;
                string? desiredMonitorKey = null;
                string? desiredMonitorLabel = null;

                if (appListed)
                {
                    MonitorInfo hostingMonitor = default;
                    if (!string.IsNullOrEmpty(foreground.AdapterName))
                    {
                        hostingMonitor = _availableMonitors.FirstOrDefault(m =>
                            string.Equals(m.AdapterName, foreground.AdapterName, StringComparison.OrdinalIgnoreCase));
                    }

                    // If the user targets one specific monitor and the listed app is on a different
                    // monitor, leave the targeted monitor running unaffected.
                    bool appOnUntargetedMonitor = _selectedMonitorKey != null
                        && hostingMonitor.HardwareId != null
                        && !string.Equals(hostingMonitor.HardwareId, _selectedMonitorKey, StringComparison.OrdinalIgnoreCase);

                    if (!appOnUntargetedMonitor)
                    {
                        desiredApp = foregroundExe;
                        if (hostingMonitor.HardwareId != null)
                        {
                            desiredMonitorKey = hostingMonitor.HardwareId;
                            desiredMonitorLabel = $"Monitor {hostingMonitor.DisplayNumber}";
                        }
                    }
                }

                bool changed = !string.Equals(_pausedForApp, desiredApp, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(_pausedForAppMonitorKey, desiredMonitorKey, StringComparison.OrdinalIgnoreCase);
                if (!changed)
                {
                    return;
                }

                _pausedForApp = desiredApp;
                _pausedForAppMonitorKey = desiredMonitorKey;
                _pausedForAppMonitorLabel = desiredMonitorLabel;

                if (_isDefaultProfile)
                {
                    return;
                }

                if (IsFullyPausedForApp())
                {
                    await PauseAllTargetsForAppAsync();
                }
                else
                {
                    // Multi-monitor partial pause, window moved to another monitor, or resumed:
                    // ApplySrgbToGammaAsync reverts the paused monitor and keeps/restores the rest.
                    UpdateIconAndText();
                    await ApplySrgbToGammaAsync(showNotification: false);
                }
            }
            catch (Exception ex)
            {
                // An escaped exception in an async void method would crash the app.
                Debug.WriteLine($"Error evaluating app pause: {ex}");
            }
        }

        private Task PauseAllTargetsForAppAsync()
        {
            if (_isDefaultProfile || IsShuttingDown || _isOperationInProgress)
            {
                return Task.CompletedTask;
            }

            _isOperationInProgress = true;
            try
            {
                SuppressProfileRecoveryEvents();
                _profileRecoveryTimer.Stop();
                _followUpRecoveryTimer.Stop();
                _settingsWatchdogTimer.Stop();
                _pendingProfileRecoveryReason = null;
                _pendingProfileRecoveryNotification = false;

                // Remove the LUT, unless nothing is loaded anyway (already paused because HDR is off
                // or the monitor is disconnected) - then there's nothing to undo.
                if (!_isPaused)
                {
                    var result = ApplyOrRevertProfile(apply: false);
                    if (result == ApplyResult.Failed)
                    {
                        _pausedForApp = null;
                        _pausedForAppMonitorKey = null;
                        _pausedForAppMonitorLabel = null;
                        _settingsWatchdogTimer.Start(); // The LUT may still be loaded; keep watching it
                        return Task.CompletedTask;
                    }
                }

                // No notification: a toast popping up over a game that just got focus would be annoying.
                _appliedMonitorStates = new List<AppliedMonitorState>();
                UpdateIconAndText();
            }
            finally
            {
                SuppressProfileRecoveryEvents();
                _isOperationInProgress = false;
            }

            return Task.CompletedTask;
        }

        // --- Hotkey Configuration ---
        private void LoadHotkeySettings()
        {
            _hotkeysEnabled = true;
            _gammaModifiers = HotkeySettings.MOD_ALT;
            _gammaVk = 0x70; // F1
            _defaultModifiers = HotkeySettings.MOD_ALT;
            _defaultVk = 0x71; // F2
            _toggleModifiers = 0;
            _toggleVk = 0;

            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath, false);

                if (key?.GetValue("HotkeysEnabled") is int enabledValue)
                {
                    _hotkeysEnabled = enabledValue != 0;
                }

                LoadSingleHotkey(key?.GetValue("GammaHotkey") as string, ref _gammaModifiers, ref _gammaVk);
                LoadSingleHotkey(key?.GetValue("DefaultHotkey") as string, ref _defaultModifiers, ref _defaultVk);
                LoadSingleHotkey(key?.GetValue("ToggleHotkey") as string, ref _toggleModifiers, ref _toggleVk);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error loading hotkey settings: {ex}");
            }
        }

        private static void LoadSingleHotkey(string? raw, ref uint modifiers, ref uint vk)
        {
            if (raw == null)
            {
                return; // Key absent: keep default
            }
            if (string.Equals(raw.Trim(), "None", StringComparison.OrdinalIgnoreCase))
            {
                modifiers = 0;
                vk = 0;
                return;
            }
            if (HotkeySettings.TryParse(raw, out uint parsedMod, out uint parsedVk))
            {
                modifiers = parsedMod;
                vk = parsedVk;
            }
        }
        
        private void SaveHotkeySettings()
        {
            try
            {
                using RegistryKey key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
                key?.SetValue("HotkeysEnabled", _hotkeysEnabled ? 1 : 0);
                key?.SetValue("GammaHotkey", HotkeySettings.Format(_gammaModifiers, _gammaVk));
                key?.SetValue("DefaultHotkey", HotkeySettings.Format(_defaultModifiers, _defaultVk));
                key?.SetValue("ToggleHotkey", HotkeySettings.Format(_toggleModifiers, _toggleVk));
            }
            catch (Exception ex)
            {
                // Ignore save errors
                Debug.WriteLine($"Error saving hotkey settings: {ex}");
            }
        }
        
        private void UpdateHotkeyMenuText()
        {
            if (_applyMenuItem != null)
            {
                _applyMenuItem.Text = _hotkeysEnabled && HotkeySettings.IsBound(_gammaModifiers, _gammaVk)
                    ? $"Apply sRGB to Gamma ({HotkeySettings.Format(_gammaModifiers, _gammaVk)})"
                    : "Apply sRGB to Gamma";
            }
            if (_revertMenuItem != null)
            {
                _revertMenuItem.Text = _hotkeysEnabled && HotkeySettings.IsBound(_defaultModifiers, _defaultVk)
                    ? $"Revert to Default ({HotkeySettings.Format(_defaultModifiers, _defaultVk)})"
                    : "Revert to Default";
            }
        }
        
        private void OnConfigureHotkeys(object? sender, EventArgs e)
        {
            var current = new HotkeyConfigValues(
                _hotkeysEnabled,
                _gammaModifiers, _gammaVk,
                _defaultModifiers, _defaultVk,
                _toggleModifiers, _toggleVk);

            bool wasEnabled = _hotkeysEnabled;

            using var dialog = new HotkeyConfigDialog(current, TryApplyHotkeyConfig);
            if (dialog.ShowDialog() != DialogResult.OK)
            {
                return;
            }

            if (!_hotkeysEnabled)
            {
                if (wasEnabled)
                {
                    QueueBalloonTip("Hotkeys Disabled",
                                  "Global hotkeys have been disabled.",
                                  ToolTipIcon.Info);
                }
                return;
            }

            var summaryParts = new List<string>();
            if (HotkeySettings.IsBound(_gammaModifiers, _gammaVk))
                summaryParts.Add($"Apply: {HotkeySettings.Format(_gammaModifiers, _gammaVk)}");
            if (HotkeySettings.IsBound(_defaultModifiers, _defaultVk))
                summaryParts.Add($"Revert: {HotkeySettings.Format(_defaultModifiers, _defaultVk)}");
            if (HotkeySettings.IsBound(_toggleModifiers, _toggleVk))
                summaryParts.Add($"Toggle: {HotkeySettings.Format(_toggleModifiers, _toggleVk)}");

            QueueBalloonTip("Hotkeys Updated",
                          summaryParts.Count > 0 ? string.Join(" | ", summaryParts) : "No hotkeys assigned.",
                          ToolTipIcon.Info);
        }

        /// <summary>
        /// Attempts to register the requested hotkey bindings, rolling back cleanly if any fail
        /// and returning a user-facing inline error message (or null on success).
        /// </summary>
        private string? TryApplyHotkeyConfig(HotkeyConfigValues next)
        {
            bool wasEnabled = _hotkeysEnabled;

            UnregisterHotkey(HOTKEY_ID_GAMMA);
            UnregisterHotkey(HOTKEY_ID_DEFAULT);
            UnregisterHotkey(HOTKEY_ID_TOGGLE);

            if (next.HotkeysEnabled)
            {
                string? failedBinding = null;
                if (_messageHandler == null || _messageHandler.IsDisposed)
                {
                    failedBinding = "Hotkey handler is unavailable.";
                }
                else
                {
                    if (HotkeySettings.IsBound(next.GammaModifiers, next.GammaVk)
                        && !RegisterHotKey(_messageHandler.Handle, HOTKEY_ID_GAMMA, next.GammaModifiers | HotkeySettings.MOD_NOREPEAT, next.GammaVk))
                    {
                        failedBinding = $"{HotkeySettings.Format(next.GammaModifiers, next.GammaVk)} (Apply) could not be registered; it may be in use by another app.";
                    }
                    else if (HotkeySettings.IsBound(next.DefaultModifiers, next.DefaultVk)
                        && !RegisterHotKey(_messageHandler.Handle, HOTKEY_ID_DEFAULT, next.DefaultModifiers | HotkeySettings.MOD_NOREPEAT, next.DefaultVk))
                    {
                        failedBinding = $"{HotkeySettings.Format(next.DefaultModifiers, next.DefaultVk)} (Revert) could not be registered; it may be in use by another app.";
                    }
                    else if (HotkeySettings.IsBound(next.ToggleModifiers, next.ToggleVk)
                        && !RegisterHotKey(_messageHandler.Handle, HOTKEY_ID_TOGGLE, next.ToggleModifiers | HotkeySettings.MOD_NOREPEAT, next.ToggleVk))
                    {
                        failedBinding = $"{HotkeySettings.Format(next.ToggleModifiers, next.ToggleVk)} (Toggle) could not be registered; it may be in use by another app.";
                    }
                }

                if (failedBinding != null)
                {
                    // Roll back to previous bindings
                    UnregisterHotkey(HOTKEY_ID_GAMMA);
                    UnregisterHotkey(HOTKEY_ID_DEFAULT);
                    UnregisterHotkey(HOTKEY_ID_TOGGLE);
                    if (wasEnabled && _messageHandler != null && !_messageHandler.IsDisposed)
                    {
                        RegisterBoundHotkeysSilent();
                    }
                    return failedBinding;
                }
            }

            _hotkeysEnabled = next.HotkeysEnabled;
            _gammaModifiers = next.GammaModifiers;
            _gammaVk = next.GammaVk;
            _defaultModifiers = next.DefaultModifiers;
            _defaultVk = next.DefaultVk;
            _toggleModifiers = next.ToggleModifiers;
            _toggleVk = next.ToggleVk;
            SaveHotkeySettings();
            UpdateHotkeyMenuText();
            return null;
        }

        private void RegisterBoundHotkeysSilent()
        {
            if (_messageHandler == null || _messageHandler.IsDisposed)
            {
                return;
            }
            if (HotkeySettings.IsBound(_gammaModifiers, _gammaVk))
                RegisterHotKey(_messageHandler.Handle, HOTKEY_ID_GAMMA, _gammaModifiers | HotkeySettings.MOD_NOREPEAT, _gammaVk);
            if (HotkeySettings.IsBound(_defaultModifiers, _defaultVk))
                RegisterHotKey(_messageHandler.Handle, HOTKEY_ID_DEFAULT, _defaultModifiers | HotkeySettings.MOD_NOREPEAT, _defaultVk);
            if (HotkeySettings.IsBound(_toggleModifiers, _toggleVk))
                RegisterHotKey(_messageHandler.Handle, HOTKEY_ID_TOGGLE, _toggleModifiers | HotkeySettings.MOD_NOREPEAT, _toggleVk);
        }
        
        private void AddMonitorSelectionMenu()
        {
            _monitorMenuItem = new ToolStripMenuItem("Apply to Monitor");
            BuildMonitorMenuItems(_monitorMenuItem);
            _contextMenu.Items.Add(_monitorMenuItem);
        }

        /// <summary>
        /// (Re)builds the "Apply to Monitor" submenu contents from the current
        /// _availableMonitors list. Safe to call repeatedly after the monitor list changes.
        /// </summary>
        private void BuildMonitorMenuItems(ToolStripMenuItem monitorMenuItem)
        {
            monitorMenuItem.DropDownItems.Clear();

            // Add "All Monitors" option
            var allMonitorsItem = new ToolStripMenuItem("All Monitors");
            allMonitorsItem.Checked = (_selectedMonitorKey == null);
            allMonitorsItem.Click += (s, e) => OnMonitorSelectionChanged(null, null);
            monitorMenuItem.DropDownItems.Add(allMonitorsItem);

            // Add separator
            monitorMenuItem.DropDownItems.Add(new ToolStripSeparator());

            // Add individual monitor options
            bool selectedMonitorCurrentlyConnected = false;
            foreach (var monitor in _availableMonitors)
            {
                var capturedMonitor = monitor; // per-iteration copy for the closure below
                bool isSelected = _selectedMonitorKey != null && _selectedMonitorKey == monitor.HardwareId;
                if (isSelected)
                {
                    selectedMonitorCurrentlyConnected = true;
                }

                var monitorItem = new ToolStripMenuItem(monitor.DisplayName);
                monitorItem.Checked = isSelected;
                monitorItem.Tag = monitor.HardwareId;
                monitorItem.Click += (s, e) => OnMonitorSelectionChanged(capturedMonitor.HardwareId, capturedMonitor.DisplayName);
                monitorMenuItem.DropDownItems.Add(monitorItem);
            }

            // A specific monitor is selected but not currently connected: keep it visible (and
            // remembered) instead of silently reverting to "All Monitors", so the user can see the
            // app is still targeting it and will resume automatically once it reconnects.
            if (_selectedMonitorKey != null && !selectedMonitorCurrentlyConnected)
            {
                string rememberedName = _selectedMonitorLastKnownName ?? "Selected Monitor";
                monitorMenuItem.DropDownItems.Add(new ToolStripMenuItem($"{rememberedName} (not connected)")
                {
                    Checked = true,
                    Enabled = false
                });
            }
        }

        private async void OnMonitorSelectionChanged(string? monitorId, string? monitorName)
        {
            if (string.Equals(_selectedMonitorKey, monitorId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // If the fix is currently active, revert any previously applied monitor that is no
            // longer targeted so it isn't stranded with a stale gamma ramp or MHC2 profile.
            if (!_isDefaultProfile && !_isOperationInProgress)
            {
                _isOperationInProgress = true;
                try
                {
                    SuppressProfileRecoveryEvents();
                    var monitors = DetectMonitors();
                    var displayTargets = DisplayState.GetDisplayTargetsByAdapter();
                    foreach (var state in _appliedMonitorStates)
                    {
                        if (!state.GammaApplied)
                        {
                            continue;
                        }
                        bool stillTargeted = monitorId == null
                            || string.Equals(state.HardwareId, monitorId, StringComparison.OrdinalIgnoreCase);
                        if (!stillTargeted)
                        {
                            var match = monitors.FirstOrDefault(m => m.HardwareId == state.HardwareId);
                            var targetMonitor = match.HardwareId != null
                                ? match
                                : new MonitorInfo(0, state.HardwareId, "", state.AdapterName);
                            RevertSingleMonitor(targetMonitor, state, displayTargets);
                        }
                    }
                }
                finally
                {
                    SuppressProfileRecoveryEvents();
                    _isOperationInProgress = false;
                }
            }

            SaveMonitorSelection(monitorId, monitorName);
            RefreshMonitorMenu();
            UpdateIconAndText();

            if (!_isDefaultProfile)
            {
                await ApplySrgbToGammaAsync(showNotification: false);
            }
        }

        private void RefreshMonitorMenu()
        {
            if (_monitorMenuItem == null)
            {
                return;
            }

            // A full rebuild is needed rather than just re-checking items, because the
            // "(not connected)" placeholder may have to appear or disappear. This is often called
            // from a menu item's own Click handler though, so defer it - mutating the dropdown's
            // items while the ToolStrip is still dispatching that click is asking for trouble.
            if (_messageHandler != null && !_messageHandler.IsDisposed && _messageHandler.IsHandleCreated)
            {
                _messageHandler.BeginInvoke(new Action(() =>
                {
                    if (_monitorMenuItem != null)
                    {
                        BuildMonitorMenuItems(_monitorMenuItem);
                    }
                }));
                return;
            }

            BuildMonitorMenuItems(_monitorMenuItem);
        }

        /// <summary>
        /// Re-detects the connected monitors (e.g. after a display topology change such as
        /// unplugging a monitor or switching from extended to single-display mode) and rebuilds
        /// the "Apply to Monitor" submenu to match.
        ///
        /// The selection is sticky: it's remembered by the monitor's stable HardwareId rather than
        /// its volatile display index or adapter name, both of which shift when the display topology
        /// changes. If the selected monitor is temporarily disconnected, the selection is kept as-is
        /// (not reset to "All Monitors") so the profile automatically resumes targeting it once it
        /// reconnects. Must be called on the UI thread.
        /// </summary>
        private void RefreshAvailableMonitors(bool showNotificationOnChange)
        {
            if (IsShuttingDown)
            {
                return;
            }

            try
            {
                _lastMonitorRefreshUtc = DateTime.UtcNow;
                var monitors = DetectMonitors();
                ApplyDetectedMonitors(monitors, showNotificationOnChange);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error refreshing monitors: {ex}");
            }
        }

        /// <summary>
        /// Adopts a freshly detected monitor list, keeping the sticky selection pointed at the same
        /// physical monitor and refreshing the tray menu/tooltip if anything changed.
        /// Must be called on the UI thread.
        /// </summary>
        private void ApplyDetectedMonitors(List<MonitorInfo> detectedMonitors, bool showNotificationOnChange)
        {
            // Include the index and label in the signature, so the menu is also refreshed when the
            // same set of monitors is merely renumbered or relabelled (e.g. primary display moved).
            static IEnumerable<string> Signature(IEnumerable<MonitorInfo> monitors) =>
                monitors.Select(m => $"{m.HardwareId}|{m.DisplayNumber}|{m.DisplayName}");

            var previousSignature = Signature(_availableMonitors).ToList();
            bool wasSelectedMonitorConnected = _selectedMonitorKey != null
                && _availableMonitors.Any(m => m.HardwareId == _selectedMonitorKey);

            _availableMonitors = detectedMonitors;

            bool monitorsChanged = !previousSignature.SequenceEqual(Signature(_availableMonitors));

            if (_selectedMonitorKey != null)
            {
                var match = _availableMonitors.FirstOrDefault(m => m.HardwareId == _selectedMonitorKey);
                bool isSelectedMonitorConnected = match.HardwareId != null;

                if (isSelectedMonitorConnected)
                {
                    // Same physical monitor, but its label may have changed (e.g. it became primary).
                    if (match.DisplayName != _selectedMonitorLastKnownName)
                    {
                        SaveMonitorSelection(match.HardwareId, match.DisplayName);
                    }

                    if (showNotificationOnChange && !wasSelectedMonitorConnected)
                    {
                        QueueBalloonTip("Monitor Reconnected",
                                      $"{match.DisplayName} is connected again. HDR Gamma Fix will keep targeting it.",
                                      ToolTipIcon.Info);
                    }
                }
                else if (showNotificationOnChange && wasSelectedMonitorConnected)
                {
                    QueueBalloonTip("Monitor Disconnected",
                                  $"{_selectedMonitorLastKnownName ?? "The selected monitor"} is no longer connected. HDR Gamma Fix will resume automatically once it reconnects.",
                                  ToolTipIcon.Warning);
                }
            }

            if (!monitorsChanged)
            {
                return;
            }

            if (_monitorMenuItem != null)
            {
                BuildMonitorMenuItems(_monitorMenuItem);
            }

            UpdateIconAndText();
        }


        private void RegisterHotkeys()
        {
            _messageHandler = new HotkeyMessageHandler();
            _messageHandler.HotkeyPressed += OnHotkeyPressed;
            _messageHandler.DisplayConfigurationChanged += OnDisplayConfigurationChanged;
            _messageHandler.SystemSettingChanged += OnSystemSettingChanged;

            if (!_hotkeysEnabled)
            {
                return;
            }

            if (HotkeySettings.IsBound(_gammaModifiers, _gammaVk)
                && !RegisterHotKey(_messageHandler.Handle, HOTKEY_ID_GAMMA, _gammaModifiers | HotkeySettings.MOD_NOREPEAT, _gammaVk))
            {
                QueueBalloonTip("Hotkey Registration Failed",
                              $"Could not register {HotkeySettings.Format(_gammaModifiers, _gammaVk)} hotkey. It may be in use by another application.",
                              ToolTipIcon.Warning);
            }

            if (HotkeySettings.IsBound(_defaultModifiers, _defaultVk)
                && !RegisterHotKey(_messageHandler.Handle, HOTKEY_ID_DEFAULT, _defaultModifiers | HotkeySettings.MOD_NOREPEAT, _defaultVk))
            {
                QueueBalloonTip("Hotkey Registration Failed",
                              $"Could not register {HotkeySettings.Format(_defaultModifiers, _defaultVk)} hotkey. It may be in use by another application.",
                              ToolTipIcon.Warning);
            }

            if (HotkeySettings.IsBound(_toggleModifiers, _toggleVk)
                && !RegisterHotKey(_messageHandler.Handle, HOTKEY_ID_TOGGLE, _toggleModifiers | HotkeySettings.MOD_NOREPEAT, _toggleVk))
            {
                QueueBalloonTip("Hotkey Registration Failed",
                              $"Could not register {HotkeySettings.Format(_toggleModifiers, _toggleVk)} hotkey. It may be in use by another application.",
                              ToolTipIcon.Warning);
            }
        }

        private void UnregisterHotkey(int hotkeyId)
        {
            if (_messageHandler != null && !_messageHandler.IsDisposed)
            {
                UnregisterHotKey(_messageHandler.Handle, hotkeyId);
            }
        }

        private void UnregisterHotkeys()
        {
            if (_messageHandler != null && !_messageHandler.IsDisposed)
            {
                UnregisterHotKey(_messageHandler.Handle, HOTKEY_ID_GAMMA);
                UnregisterHotKey(_messageHandler.Handle, HOTKEY_ID_DEFAULT);
                UnregisterHotKey(_messageHandler.Handle, HOTKEY_ID_TOGGLE);
                _messageHandler.HotkeyPressed -= OnHotkeyPressed;
                _messageHandler.DisplayConfigurationChanged -= OnDisplayConfigurationChanged;
                _messageHandler.SystemSettingChanged -= OnSystemSettingChanged;
                _messageHandler.Dispose();
                _messageHandler = null;
            }
        }

        private async void OnHotkeyPressed(int hotkeyId)
        {
            if (!_hotkeysEnabled)
            {
                return;
            }

            switch (hotkeyId)
            {
                case HOTKEY_ID_GAMMA:
                    await ApplySrgbToGammaAsync(userInitiated: true);
                    break;

                case HOTKEY_ID_DEFAULT:
                    await RevertToDefaultAsync();
                    break;

                case HOTKEY_ID_TOGGLE:
                    ToggleProfile();
                    break;
            }
        }

        private void OnDisplayConfigurationChanged()
        {
            RunOnUiThread(() => RefreshAvailableMonitors(showNotificationOnChange: true));
            ScheduleProfileRecovery("Windows refreshed the display configuration.");
        }

        private void OnSystemSettingChanged(string? settingName)
        {
            if (DateTime.UtcNow < _ignoreProfileRecoveryEventsUntilUtc || AreAllAppliedMonitorsUsingMhc2())
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(settingName))
            {
                string normalizedName = settingName.Trim();
                bool looksDisplayRelated = normalizedName.Contains("color", StringComparison.OrdinalIgnoreCase)
                    || normalizedName.Contains("display", StringComparison.OrdinalIgnoreCase)
                    || normalizedName.Contains("immersive", StringComparison.OrdinalIgnoreCase)
                    || normalizedName.Contains("userpreferences", StringComparison.OrdinalIgnoreCase);

                if (!looksDisplayRelated)
                {
                    return;
                }

                ScheduleProfileRecovery($"Windows updated the '{normalizedName}' display setting.");
                return;
            }

            ScheduleProfileRecovery("Windows refreshed system display settings.");
        }

        /// <summary>
        /// (Re)creates the three tray icons for the current tray size and taskbar theme, and shows
        /// the right one. Cheap, and skipped when neither has changed since the last call.
        /// </summary>
        private void LoadIcons()
        {
            int size = SystemInformation.SmallIconSize.Width;
            bool lightTaskbar = TrayIconRenderer.IsTaskbarLight();
            if (_defaultIcon != null && size == _iconSize && lightTaskbar == _iconsForLightTaskbar)
            {
                return;
            }

            var previous = new[] { _defaultIcon, _gammaIcon, _pausedIcon };
            try
            {
                _defaultIcon = TrayIconRenderer.Create(TrayIconState.Off, size, lightTaskbar);
                _gammaIcon = TrayIconRenderer.Create(TrayIconState.Applied, size, lightTaskbar);
                _pausedIcon = TrayIconRenderer.Create(TrayIconState.Paused, size, lightTaskbar);
            }
            catch (Exception ex)
            {
                // Fall back to the shipped icon files (without a distinct paused look)
                Debug.WriteLine($"Error drawing tray icons: {ex.Message}");
                _defaultIcon = LoadIconFile("DefaultIcon.ico", SystemIcons.Application);
                _gammaIcon = LoadIconFile("GammaIcon.ico", SystemIcons.Information);
                _pausedIcon = (Icon)_gammaIcon.Clone();
            }
            _iconSize = size;
            _iconsForLightTaskbar = lightTaskbar;

            // Swap the shown icon before releasing the old ones
            UpdateIconAndText();
            foreach (var icon in previous)
            {
                icon?.Dispose();
            }
        }

        private static Icon LoadIconFile(string fileName, Icon fallback)
        {
            string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Resources", fileName);
            try
            {
                return File.Exists(path) ? new Icon(path) : (Icon)fallback.Clone();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error loading {fileName}: {ex.Message}");
                return (Icon)fallback.Clone();
            }
        }

        private async void ToggleProfile()
        {
            if (_isDefaultProfile)
            {
                await ApplySrgbToGammaAsync(userInitiated: true);
            }
            else
            {
                await RevertToDefaultAsync();
            }
        }

        private void UpdateIconAndText()
        {
            if (_notifyIcon == null) return;

            bool fullyPausedForApp = IsFullyPausedForApp();
            _notifyIcon.Icon = _isDefaultProfile ? _defaultIcon
                : _isPaused || fullyPausedForApp ? _pausedIcon
                : _gammaIcon;

            // Build tooltip text with monitor information
            bool anyMhc2Fallback = _useMhc2 && _appliedMonitorStates.Any(s => s.GammaApplied && s.Mhc2Fallback);
            string profileText = _isDefaultProfile ? "Default"
                : fullyPausedForApp ? $"Paused while {_pausedForApp} is in front"
                : _pausedForApp != null ? $"sRGB to Gamma (paused on {_pausedForAppMonitorLabel ?? "one monitor"} for {_pausedForApp})"
                : _isPaused ? $"Paused{_pausedReason}"
                : _useMhc2 ? (anyMhc2Fallback ? "sRGB to Gamma (GDI fallback)" : "sRGB to Gamma (MHC2)")
                : "sRGB to Gamma";
            string monitorText = GetMonitorDisplayText();

            // NotifyIcon.Text throws above 127 characters
            string text = $"HDR Gamma Fix: {profileText}{monitorText}";
            _notifyIcon.Text = text.Length <= 127 ? text : text.Substring(0, 124) + "...";
        }
        
        private string GetMonitorDisplayText()
        {
            if (_selectedMonitorKey == null)
            {
                return " (All Monitors)";
            }

            var selectedMonitor = _availableMonitors.FirstOrDefault(m => m.HardwareId == _selectedMonitorKey);
            if (selectedMonitor.HardwareId != null)
            {
                return $" ({selectedMonitor.DisplayName})";
            }

            // Selected monitor is remembered but not currently connected
            return $" ({_selectedMonitorLastKnownName ?? "Selected Monitor"} - not connected)";
        }

        /// <param name="userInitiated">True for the hotkey, menu item and tray click. Only those
        /// override a pause for a foreground app; automatic reapplies wait until it loses focus.</param>
        private Task ApplySrgbToGammaAsync(bool showNotification = true, bool isAutomaticRecovery = false,
            string? recoveryReason = null, bool userInitiated = false)
        {
            if (IsShuttingDown || _isOperationInProgress)
            {
                return Task.CompletedTask;
            }

            if (_pausedForApp != null)
            {
                if (userInitiated)
                {
                    // The user wants the fix in this app after all: keep it on until the app loses focus.
                    _appPauseOverride = _pausedForApp;
                    _pausedForApp = null;
                    _pausedForAppMonitorKey = null;
                    _pausedForAppMonitorLabel = null;
                }
                else if (IsFullyPausedForApp())
                {
                    return Task.CompletedTask;
                }
            }

            _isOperationInProgress = true;
            try
            {
                SuppressProfileRecoveryEvents();

                var result = ApplyOrRevertProfile(apply: true);
                if (result != ApplyResult.Failed)
                {
                    _settingsWatchdogTimer.Start();
                    _isDefaultProfile = false;
                    if (userInitiated)
                    {
                        WriteBoolSetting("LastProfileActive", true);
                    }
                    _isPaused = result == ApplyResult.HdrOff || result == ApplyResult.MonitorNotConnected;
                    _pausedReason = result == ApplyResult.HdrOff ? " while HDR is off" : null;
                    UpdateIconAndText();

                    bool anyMhc2Fallback = _useMhc2 && _appliedMonitorStates.Any(s => s.GammaApplied && s.Mhc2Fallback);
                    if (anyMhc2Fallback && !_mhc2FallbackNotified)
                    {
                        _mhc2FallbackNotified = true;
                        QueueBalloonTip("MHC2 Fallback",
                                      "MHC2 Color Profile could not be applied on this display; using GDI gamma ramp instead.",
                                      ToolTipIcon.Warning);
                    }
                    else if (result == ApplyResult.MonitorNotConnected)
                    {
                        if (showNotification)
                        {
                            QueueBalloonTip("Monitor Not Connected",
                                          $"{_selectedMonitorLastKnownName ?? "The selected monitor"} isn't connected right now. HDR Gamma Fix will apply the profile automatically once it reconnects.",
                                          ToolTipIcon.Info);
                        }
                    }
                    else if (result == ApplyResult.HdrOff)
                    {
                        if (showNotification)
                        {
                            QueueBalloonTip("HDR Is Off",
                                          $"HDR is off{GetMonitorDisplayText()}, so the gamma fix isn't needed. It will apply automatically when HDR is turned on.",
                                          ToolTipIcon.Info);
                        }
                    }
                    else if (result == ApplyResult.PartialSuccess)
                    {
                        if (showNotification)
                        {
                            QueueBalloonTip("Applied to Some Monitors",
                                          "The profile was applied, but at least one monitor could not be updated.",
                                          ToolTipIcon.Warning);
                        }
                    }
                    else if (isAutomaticRecovery)
                    {
                        if (showNotification)
                        {
                            QueueBalloonTip("Profile Reapplied",
                                          $"{recoveryReason ?? "Windows reset the gamma ramp."} HDR Gamma Fix restored the active profile{GetMonitorDisplayText()}",
                                          ToolTipIcon.Info);
                        }
                    }
                    else if (showNotification)
                    {
                        // Queue the notification instead of showing immediately
                        string monitorInfo = GetMonitorDisplayText();
                        QueueBalloonTip("Profile Changed",
                                      $"Applied sRGB to Gamma profile{monitorInfo}",
                                      ToolTipIcon.Info);
                    }
                }
            }
            finally
            {
                // Reopen suppression window so events caused by our own apply do not re-trigger recovery.
                SuppressProfileRecoveryEvents();
                _isOperationInProgress = false;
            }

            return Task.CompletedTask;
        }

        private Task RevertToDefaultAsync(bool showNotification = true)
        {
            if (IsShuttingDown || _isOperationInProgress)
            {
                return Task.CompletedTask;
            }

            _isOperationInProgress = true;
            try
            {
                SuppressProfileRecoveryEvents();
                _profileRecoveryTimer.Stop();
                _pendingProfileRecoveryReason = null;
                _pendingProfileRecoveryNotification = false;
                _wasSystemSettingsRunning = false;

                var result = ApplyOrRevertProfile(apply: false);
                if (result != ApplyResult.Failed)
                {
                    _settingsWatchdogTimer.Stop(); // No need to watch settings while in default state
                    _followUpRecoveryTimer.Stop();
                    _appliedMonitorStates = new List<AppliedMonitorState>();
                    _isDefaultProfile = true;
                    WriteBoolSetting("LastProfileActive", false);
                    _isPaused = false;
                    _pausedForApp = null;
                    _pausedForAppMonitorKey = null;
                    _pausedForAppMonitorLabel = null;
                    UpdateIconAndText();

                    if (showNotification)
                    {
                        if (result == ApplyResult.MonitorNotConnected)
                        {
                            QueueBalloonTip("Monitor Not Connected",
                                          $"{_selectedMonitorLastKnownName ?? "The selected monitor"} isn't connected right now; nothing to revert.",
                                          ToolTipIcon.Info);
                        }
                        else if (result == ApplyResult.PartialSuccess)
                        {
                            QueueBalloonTip("Reverted on Some Monitors",
                                          "The default profile was restored on at least one monitor, but not all of them.",
                                          ToolTipIcon.Warning);
                        }
                        else
                        {
                            // Queue the notification instead of showing immediately
                            string monitorInfo = GetMonitorDisplayText();
                            QueueBalloonTip("Profile Changed",
                                          $"Reverted to Default profile{monitorInfo}",
                                          ToolTipIcon.Info);
                        }
                    }
                }
            }
            finally
            {
                SuppressProfileRecoveryEvents();
                _isOperationInProgress = false;
            }

            return Task.CompletedTask;
        }

        private async void OnApplySrgbToGamma(object? sender, EventArgs e) => await ApplySrgbToGammaAsync(userInitiated: true);
        private async void OnRevertToDefault(object? sender, EventArgs e) => await RevertToDefaultAsync();


        // Outcome of trying to apply/revert the profile for the current monitor selection.
        private enum ApplyResult
        {
            Success,
            PartialSuccess,      // "All Monitors": at least one monitor was updated, but not all
            MonitorNotConnected, // Selected monitor is currently disconnected; nothing to do, not an error
            HdrOff,              // Every targeted monitor is in SDR mode, so the LUT was not loaded; not an error
            Failed
        }

        private ApplyResult ApplyOrRevertProfile(bool apply)
        {
            // Re-detect right before acting rather than trusting the cached list, since display
            // adapter names can change when Windows settles a new display topology.
            var monitors = DetectMonitors();
            RunOnUiThread(() => ApplyDetectedMonitors(monitors, showNotificationOnChange: false));

            // "All Monitors" targets every connected monitor. A specific monitor is only acted on
            // if it's currently connected. If it isn't, this is not a failure - the selection is
            // remembered and will be honored again once the monitor reconnects (see
            // RefreshAvailableMonitors).
            List<MonitorInfo> targets;
            if (_selectedMonitorKey == null)
            {
                targets = monitors;
            }
            else
            {
                var monitorToUse = monitors.FirstOrDefault(m => m.HardwareId == _selectedMonitorKey);
                if (monitorToUse.HardwareId == null)
                {
                    return ApplyResult.MonitorNotConnected;
                }
                targets = new List<MonitorInfo> { monitorToUse };
            }

            var displayTargets = DisplayState.GetDisplayTargetsByAdapter();
            var previousStates = _appliedMonitorStates;

            if (!apply)
            {
                int reverted = 0;
                foreach (var monitor in targets)
                {
                    if (IsShuttingDown)
                    {
                        break;
                    }
                    var previous = previousStates.FirstOrDefault(s => s.HardwareId == monitor.HardwareId);
                    if (RevertSingleMonitor(monitor, previous, displayTargets))
                    {
                        reverted++;
                    }
                }
                return SummarizeResult(reverted, targets.Count);
            }

            // HDR state and SDR white level per display. A display whose HDR state is unknown is
            // treated as HDR, so a failed query falls back to applying the LUT as before.
            var colorInfo = DisplayState.GetColorInfoByAdapter();

            // Load custom lut.cal once if needed (either explicitly chosen, or lazily as a fallback).
            string? customLutText = null;
            ushort[]? customLutRamp = null;
            bool customLutLoaded = false;
            if (!_autoLut)
            {
                customLutText = ReadCustomLutText(notifyOnError: true);
                customLutLoaded = true;
                if (customLutText == null)
                {
                    return ApplyResult.Failed;
                }
                customLutRamp = LutGenerator.ParseCalToGammaRamp(customLutText);
                if (customLutRamp == null)
                {
                    QueueBalloonTip("Error",
                        "Could not parse lut.cal. Check that it is a valid Argyll .cal file.",
                        ToolTipIcon.Error);
                    return ApplyResult.Failed;
                }
            }

            var newStates = new List<AppliedMonitorState>();
            int attempted = 0, succeeded = 0;

            foreach (var monitor in targets)
            {
                if (IsShuttingDown)
                {
                    break;
                }

                var previous = previousStates.FirstOrDefault(s => s.HardwareId == monitor.HardwareId);

                // Per-monitor Pause for Apps: revert only the monitor hosting the listed app,
                // leaving other targeted monitors running.
                if (IsMonitorPausedForApp(monitor.HardwareId))
                {
                    bool hasLingeringMhc2 = previous == null
                        && displayTargets.TryGetValue(monitor.AdapterName, out var pausedTarget)
                        && Mhc2ProfileManager.IsManagedProfile(Mhc2ProfileManager.GetDefaultHdrProfile(pausedTarget));
                    if ((previous != null && previous.GammaApplied) || hasLingeringMhc2)
                    {
                        RevertSingleMonitor(monitor, previous, displayTargets);
                    }

                    newStates.Add(new AppliedMonitorState
                    {
                        HardwareId = monitor.HardwareId,
                        AdapterName = monitor.AdapterName,
                        GammaApplied = false,
                        PausedForApp = true
                    });
                    continue;
                }

                colorInfo.TryGetValue(monitor.AdapterName, out var info);
                if (_hdrOnly && info.IsHdr == false)
                {
                    // HDR is off: the HDR-tuned LUT would make this display look wrong. Only undo it
                    // if we loaded it here earlier (e.g. HDR was just switched off) and it's still
                    // loaded; otherwise leave the display's own calibration alone.
                    if (previous != null && previous.GammaApplied)
                    {
                        if (previous.UsedMhc2)
                        {
                            RevertSingleMonitor(monitor, previous, displayTargets);
                        }
                        else if (IsOurRampStillLoaded(previous, monitor.AdapterName))
                        {
                            DisplayState.ResetGammaRamp(monitor.AdapterName);
                        }
                    }

                    newStates.Add(new AppliedMonitorState
                    {
                        HardwareId = monitor.HardwareId,
                        AdapterName = monitor.AdapterName,
                        GammaApplied = false
                    });
                    continue;
                }

                // Resolve effective Gamma / Black Floor (per-monitor override if set, else global).
                var effectiveCurve = MonitorCurveSettings.Resolve(
                    monitor.HardwareId, _lutGamma, _lutBlackFloor, _monitorCurveOverrides);

                // Try MHC2 HDR color profile when enabled, display is in HDR mode, and MHC2 is supported.
                bool appliedViaMhc2 = false;
                bool mhc2Fallback = _useMhc2 && info.IsHdr == true;
                double? builtForNits = null;
                if (_useMhc2 && info.IsHdr == true
                    && displayTargets.TryGetValue(monitor.AdapterName, out var mhc2Target)
                    && Mhc2ProfileManager.SupportsMhc2(mhc2Target, out int maxLutEntries))
                {
                    double[]? lutR = null, lutG = null, lutB = null;
                    string description;
                    string curveSignature;

                    if (_autoLut && info.SdrWhiteNits is double whiteNits)
                    {
                        // Windows MHC2 1D LUT always operates in PQ space on all GPUs.
                        double[] lut = LutGenerator.GenerateNormalizedLut(
                            whiteNits, effectiveCurve.BlackFloor, effectiveCurve.Gamma, LutMethod.Nvidia, maxLutEntries);
                        lutR = lutG = lutB = lut;
                        builtForNits = whiteNits;
                        description = $"HDR Gamma Fix ({whiteNits:0} nits, gamma {effectiveCurve.Gamma.ToString("0.0", CultureInfo.InvariantCulture)})";
                        curveSignature = $"mhc2:auto:{whiteNits:0.#}:{effectiveCurve.Gamma:0.0}:{effectiveCurve.BlackFloor:0.0}:{maxLutEntries}";
                    }
                    else
                    {
                        if (!customLutLoaded)
                        {
                            customLutText = ReadCustomLutText(notifyOnError: false);
                            customLutRamp = customLutText != null ? LutGenerator.ParseCalToGammaRamp(customLutText) : null;
                            customLutLoaded = true;
                        }

                        var parsed = customLutText != null
                            ? LutGenerator.ParseCalToNormalizedLut(customLutText, maxLutEntries)
                            : null;
                        if (parsed != null)
                        {
                            (lutR, lutG, lutB) = parsed.Value;
                            description = "HDR Gamma Fix (custom lut.cal)";
                            curveSignature = $"mhc2:cal:{customLutText!.GetHashCode()}:{maxLutEntries}";
                        }
                        else
                        {
                            double[] lut = LutGenerator.GenerateNormalizedLut(
                                LutGenerator.BundledWhiteLevel, effectiveCurve.BlackFloor, effectiveCurve.Gamma, LutMethod.Nvidia, maxLutEntries);
                            lutR = lutG = lutB = lut;
                            description = $"HDR Gamma Fix ({LutGenerator.BundledWhiteLevel:0} nits, gamma {effectiveCurve.Gamma.ToString("0.0", CultureInfo.InvariantCulture)})";
                            curveSignature = $"mhc2:default:{effectiveCurve.Gamma:0.0}:{effectiveCurve.BlackFloor:0.0}:{maxLutEntries}";
                        }
                    }

                    // If this monitor already has our exact MHC2 profile active (e.g. another
                    // monitor paused/resumed for an app), skip rewriting it.
                    if (previous != null && previous.GammaApplied && previous.UsedMhc2
                        && previous.CurveSignature == curveSignature
                        && Mhc2ProfileManager.IsManagedProfile(Mhc2ProfileManager.GetDefaultHdrProfile(mhc2Target)))
                    {
                        attempted++;
                        succeeded++;
                        appliedViaMhc2 = true;
                        newStates.Add(new AppliedMonitorState
                        {
                            HardwareId = monitor.HardwareId,
                            AdapterName = monitor.AdapterName,
                            GammaApplied = true,
                            UsedMhc2 = true,
                            SdrWhiteNits = builtForNits,
                            CurveSignature = curveSignature
                        });
                        continue;
                    }

                    if (Mhc2ProfileManager.ApplyProfile(
                        monitor.HardwareId, monitor.MonitorDeviceKey, mhc2Target,
                        lutR, lutG, lutB, description, out _))
                    {
                        attempted++;
                        succeeded++;
                        appliedViaMhc2 = true;
                        newStates.Add(new AppliedMonitorState
                        {
                            HardwareId = monitor.HardwareId,
                            AdapterName = monitor.AdapterName,
                            GammaApplied = true,
                            UsedMhc2 = true,
                            SdrWhiteNits = builtForNits,
                            CurveSignature = curveSignature
                        });
                    }
                }

                if (appliedViaMhc2)
                {
                    continue;
                }

                // GDI Gamma Ramp mode (or fallback if display is SDR / MHC2 unavailable).
                // First clear any orphaned HDRGammaFix MHC2 profile left over from an earlier run
                // (e.g. Revert on Exit = false or crash) so GDI and MHC2 curves can never stack.
                if (displayTargets.TryGetValue(monitor.AdapterName, out var gdiCheckTarget)
                    && Mhc2ProfileManager.IsManagedProfile(Mhc2ProfileManager.GetDefaultHdrProfile(gdiCheckTarget)))
                {
                    Mhc2ProfileManager.RevertProfile(monitor.HardwareId, gdiCheckTarget);
                }

                ushort[] rampToApply;
                builtForNits = null;
                if (_autoLut && info.IsHdr == true && info.SdrWhiteNits is double gdiWhiteNits)
                {
                    LutMethod method = _lutMethodOverride ?? DisplayState.DetectLutMethod(monitor.AdapterName);
                    rampToApply = LutGenerator.GenerateGammaRamp(gdiWhiteNits, effectiveCurve.BlackFloor, effectiveCurve.Gamma, method);
                    builtForNits = gdiWhiteNits;
                }
                else
                {
                    if (!customLutLoaded)
                    {
                        customLutText = ReadCustomLutText(notifyOnError: false);
                        customLutRamp = customLutText != null ? LutGenerator.ParseCalToGammaRamp(customLutText) : null;
                        customLutLoaded = true;
                    }

                    if (customLutRamp != null)
                    {
                        rampToApply = customLutRamp;
                    }
                    else
                    {
                        LutMethod method = _lutMethodOverride ?? DisplayState.DetectLutMethod(monitor.AdapterName);
                        rampToApply = LutGenerator.GenerateGammaRamp(
                            LutGenerator.BundledWhiteLevel, effectiveCurve.BlackFloor, effectiveCurve.Gamma, method);
                    }
                }

                attempted++;
                bool ok = DisplayState.WriteGammaRamp(monitor.AdapterName, rampToApply);
                if (ok)
                {
                    succeeded++;
                }

                // Remember the ramp that's loaded now, so the watchdog can tell when Windows
                // replaces it. A read that looks like the default ramp means reads don't reflect
                // what was loaded on this system, so don't rely on them.
                ushort[]? readBack = ok ? DisplayState.ReadGammaRamp(monitor.AdapterName) : null;
                if (readBack != null && DisplayState.IsIdentityRamp(readBack))
                {
                    readBack = null;
                }

                newStates.Add(new AppliedMonitorState
                {
                    HardwareId = monitor.HardwareId,
                    AdapterName = monitor.AdapterName,
                    GammaApplied = true,
                    UsedMhc2 = false,
                    Mhc2Fallback = mhc2Fallback,
                    Ramp = readBack,
                    SdrWhiteNits = builtForNits
                });
            }

            _appliedMonitorStates = newStates;

            if (attempted == 0 && newStates.Count > 0)
            {
                return newStates.All(s => s.PausedForApp) ? ApplyResult.Success : ApplyResult.HdrOff;
            }
            return SummarizeResult(succeeded, attempted);
        }

        private bool RevertSingleMonitor(
            MonitorInfo monitor,
            AppliedMonitorState? previous,
            Dictionary<string, DisplayState.DisplayTargetIdentity> displayTargets)
        {
            bool hasTarget = displayTargets.TryGetValue(monitor.AdapterName, out var target);
            bool usedMhc2 = previous?.UsedMhc2 == true
                || (previous == null && _useMhc2)
                || (hasTarget && Mhc2ProfileManager.IsManagedProfile(Mhc2ProfileManager.GetDefaultHdrProfile(target)));

            if (usedMhc2 && hasTarget)
            {
                bool mhc2Ok = Mhc2ProfileManager.RevertProfile(monitor.HardwareId, target);
                // Only reset the GDI ramp if we previously applied a GDI ramp on this monitor.
                if (previous != null && !previous.UsedMhc2 && previous.GammaApplied)
                {
                    DisplayState.ResetGammaRamp(monitor.AdapterName);
                }
                return mhc2Ok;
            }

            return DisplayState.ResetGammaRamp(monitor.AdapterName);
        }

        private static ApplyResult SummarizeResult(int succeeded, int attempted)
        {
            if (succeeded == 0)
            {
                return ApplyResult.Failed;
            }

            // Don't silently report failure when most monitors did work - that would leave the app
            // thinking it's still in the default state and the next click would re-apply instead
            // of reverting.
            return succeeded == attempted ? ApplyResult.Success : ApplyResult.PartialSuccess;
        }

        private static bool IsOurRampStillLoaded(AppliedMonitorState state, string adapterName)
        {
            if (state.Ramp == null)
            {
                return true; // Can't tell, so assume it is
            }

            ushort[]? current = DisplayState.ReadGammaRamp(adapterName);
            return current == null || DisplayState.RampsEqual(current, state.Ramp);
        }

        private void OnExit(object? sender, EventArgs e)
        {
            _isExiting = true;
            _foregroundWatcher?.Dispose();
            _foregroundWatcher = null;

            _profileRecoveryTimer?.Stop();
            _settingsWatchdogTimer?.Stop();
            _followUpRecoveryTimer?.Stop();

            if (_revertOnExit && !_isDefaultProfile)
            {
                RevertTargetMonitorsForExit();
            }

            UnregisterSystemEventHandlers();

            if (_notifyIcon != null)
            {
                 _notifyIcon.Visible = false;
            }
            UnregisterHotkeys();
            Application.Exit();
        }

        /// <summary>
        /// Clears the LUT (or restores the original HDR profile in MHC2 mode) from the monitors
        /// the profile targets, synchronously, as the app exits.
        /// </summary>
        private void RevertTargetMonitorsForExit()
        {
            var monitors = DetectMonitors();
            var displayTargets = DisplayState.GetDisplayTargetsByAdapter();
            var targets = _selectedMonitorKey == null
                ? monitors
                : monitors.Where(m => m.HardwareId == _selectedMonitorKey).ToList();

            foreach (var monitor in targets)
            {
                var previous = _appliedMonitorStates.FirstOrDefault(s => s.HardwareId == monitor.HardwareId);
                RevertSingleMonitor(monitor, previous, displayTargets);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                // Dispose managed resources
                _notificationTimer?.Stop(); // Stop the timer before disposing
                _profileRecoveryTimer?.Stop();
                _settingsWatchdogTimer?.Stop();
                _followUpRecoveryTimer?.Stop();
                _notificationTimer?.Dispose();
                _profileRecoveryTimer?.Dispose();
                _settingsWatchdogTimer?.Dispose();
                _followUpRecoveryTimer?.Dispose();
                _foregroundWatcher?.Dispose();
                _defaultIcon?.Dispose();
                _gammaIcon?.Dispose();
                _pausedIcon?.Dispose();
                _notifyIcon?.Dispose();
                _contextMenu?.Dispose();
                 UnregisterSystemEventHandlers();
                UnregisterHotkeys(); // Ensure hotkeys are unregistered
                 _messageHandler?.Dispose();
            }
            base.Dispose(disposing);
        }

        // --- Startup Configuration ---
        private const string AppRegistryName = "HDRGammaFix";
        private const string RegistryKeyPath = @"SOFTWARE\HDRGammaFix";

        private void SetStartup(bool enable)
        {
            try
            {
                string appPath = Application.ExecutablePath;
                using (RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (key == null)
                    {
                         QueueBalloonTip("Registry Error", "Could not open startup registry key.", ToolTipIcon.Error);
                         return;
                    }

                    if (enable)
                    {
                        key.SetValue(AppRegistryName, $"\"{appPath}\"");
                        QueueBalloonTip("Startup Setting Changed",
                                      "Application will now run at Windows startup.",
                                      ToolTipIcon.Info);
                    }
                    else
                    {
                        if (key.GetValue(AppRegistryName) != null)
                        {
                            key.DeleteValue(AppRegistryName, false);
                            QueueBalloonTip("Startup Setting Changed",
                                          "Application will no longer run at Windows startup.",
                                          ToolTipIcon.Info);
                        }
                        // Optional: Show a notification even if it wasn't set? Probably not needed.
                    }
                }
            }
            catch (Exception ex)
            {
                 QueueBalloonTip("Registry Error", $"Failed to update startup setting: {ex.Message}", ToolTipIcon.Error);
                 Debug.WriteLine($"Registry Error: {ex.Message}\n{ex.StackTrace}");
            }
        }

        /// <summary>
        /// If "Run at Startup" points at an exe that no longer exists (the app was moved, or a new
        /// release was extracted elsewhere and the old folder deleted), repoint it at this exe.
        /// A startup entry whose exe still exists is left alone, so running another copy (e.g. a
        /// development build) doesn't hijack it.
        /// </summary>
        private static void RepairStartupPathIfMoved()
        {
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true);
                if (key?.GetValue(AppRegistryName) is not string registered)
                {
                    return;
                }

                string registeredPath = registered.Trim().Trim('"');
                if (!File.Exists(registeredPath))
                {
                    key.SetValue(AppRegistryName, $"\"{Application.ExecutablePath}\"");
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Error repairing startup registry entry: {ex.Message}");
            }
        }

        private bool IsConfiguredToRunAtStartup()
        {
            try
            {
                using (RegistryKey? key = Registry.CurrentUser.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", false))
                {
                    return key?.GetValue(AppRegistryName) != null;
                }
            }
             catch (Exception ex)
            {
                 Debug.WriteLine($"Error checking startup registry: {ex.Message}");
                 return false;
            }
        }
    }

    // HotkeyMessageHandler class remains the same as before
    public class HotkeyMessageHandler : Form
    {
        private const int WM_HOTKEY = 0x0312;
        private const int WM_DISPLAYCHANGE = 0x007E;
        private const int WM_SETTINGCHANGE = 0x001A;

        public event Action<int>? HotkeyPressed;
        public event Action? DisplayConfigurationChanged;
        public event Action<string?>? SystemSettingChanged;

        public HotkeyMessageHandler()
        {
            this.CreateHandle();
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= 0x80; // WS_EX_TOOLWINDOW
                cp.Style = 0;
                cp.Width = 0;
                cp.Height = 0;
                cp.X = -2000;
                cp.Y = -2000;
                return cp;
            }
        }

        protected override void SetVisibleCore(bool value)
        {
            base.SetVisibleCore(false);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_HOTKEY)
            {
                int hotkeyId = m.WParam.ToInt32();
                HotkeyPressed?.Invoke(hotkeyId);
            }
            else if (m.Msg == WM_DISPLAYCHANGE)
            {
                DisplayConfigurationChanged?.Invoke();
            }
            else if (m.Msg == WM_SETTINGCHANGE)
            {
                SystemSettingChanged?.Invoke(Marshal.PtrToStringAuto(m.LParam));
            }

            base.WndProc(ref m);
        }

        protected override void Dispose(bool disposing)
        {
            // No specific managed resources added here in this example
            base.Dispose(disposing);
        }
    }
}
