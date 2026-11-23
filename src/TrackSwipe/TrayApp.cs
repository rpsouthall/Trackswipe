using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Win32;
using TrackSwipe.Core;
using TrackSwipe.Interop;
using TrackSwipe.Overlay;
using TrackSwipe.Touchpad;

namespace TrackSwipe;

/// <summary>
/// Wires touchpad input, the gesture engine, the overlay and the tray menu together. The touchpad is read
/// on its own thread and display frames are paced by another; gesture and overlay logic runs on a
/// dedicated composition thread, independently of the tray and input monitor (the main thread).
/// </summary>
internal sealed partial class TrayApp : IDisposable
{
    private readonly GestureEngine _engine;
    private readonly TapDetector _tap = new(); // composition thread
    private readonly GestureJournal? _journal; // a line per gesture in the log, with verbose logging on
    private volatile int _tapFingers; // the fingers whose tap opens Start, or 0 for off
    private readonly TouchpadThread _touchpad;
    private readonly UiPump _pump;
    private readonly UiPump _shellPump;
    private readonly CompositionThread _compositionThread;
    private readonly Action<TouchFrame> _processFrame;
    private OverlayController _overlay; // rebuilt if Windows resets the graphics device (RebuildGraphics)
    private readonly FrameClock _clock;
    private readonly TrayIcon _tray;
    private readonly IntPtr _iconHandle;
    private readonly TrayMenuItem _enabledItem, _snappyItem, _smoothItem, _startupItem, _adminItem;
    private readonly TrayMenuItem _hideStartItem, _hideEdgeItem, _hideIndicatorsItem, _largeTrayIconsItem, _centreClockItem, _blackTaskbarItem, _hideTopTaskbarItem;
    private readonly TrayMenuItem _dockItem, _dockSettingsItem, _smoothWindowsItem;
    private WindowAnimationBoost? _windowAnimations; // while "Smooth window animations" is on
    private readonly TrayMenuItem[] _topLeftItems;
    private readonly TrayMenuItem _macStyleItem, _gnomeStyleItem;
    private OverviewStyle _overviewStyle;
    private TopLeft _topLeft;
    // How see-through the taskbar is, in percent. Not offered in the menu yet: on Windows 11 26H2 the taskbar's
    // content stays opaque (black) behind its fill whatever the window's composition is set to, so a see-through
    // taskbar needs more than hiding the fill. The helper already takes the setting.
    private readonly int _taskbarTransparency;
    private readonly Setup.DockHost _dockHost;
    private UiTimer? _taskbarTimer;
    private int _taskbarAttempts;
    private readonly TrayMenuItem _gestureTitle, _threeFingerItem, _fourFingerItem, _tapOffItem, _tapThreeItem, _tapFourItem;
    private volatile string _device = "No precision touchpad input seen yet";
    private InputMonitorForm? _monitor;
    private UiTimer? _preview;
    private volatile bool _enabled = true;
    private volatile bool _shuttingDown;
    private volatile bool _monitorOpen;
    private bool _previewing;
    private bool _flicking; // a click on the taskbar's desktops is opening Mission Control (a real commit, unlike a preview)
    private bool _disposed;
    private readonly FramePerf _framePerf = new();
    private double _candidateSince = double.NegativeInfinity;
    private double _batchMargin = 0.001;
    private bool _firstTrackingFrame, _inDisplayFrame;
    private volatile bool _samplingInput;
    private const double CandidateWarmUp = 0.5; // how long resting fingers keep the clock (and boost) running
    private static readonly string AppVersion = typeof(TrayApp).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
    private readonly bool _elevated = Setup.Startup.IsElevated;
    private Action? _balloonAction;
    private ForegroundWatch? _adminAppWatch;
    private TaskbarClickWatch? _taskbarClicks;

    /// <summary>Set when TrackSwipe should start again once this instance has exited (switching administrator mode).</summary>
    public RestartMode Restart { get; private set; }

    public TrayApp(GestureOptions options, bool preview, bool diagnose, int? missionDiagnostics, bool welcome = false, bool adminDeclined = false)
    {
        _shellPump = new UiPump(_ => { });
        _compositionThread = new CompositionThread(OnDisplayFrame, HandleFault, CleanupComposition, ExitOnShell);
        try
        {
            (_engine, _overlay, _clock) = _compositionThread.Invoke(() =>
            {
                Composition.Initialize();
                var engine = new GestureEngine(options);
                var overlay = new OverlayController(engine);
                return (engine, overlay, new FrameClock(_compositionThread.Pump));
            });
        }
        catch
        {
            _compositionThread.Invoke(Composition.Dispose);
            _compositionThread.Dispose();
            _shellPump.Dispose();
            throw;
        }
        // Through the field, not bound to this overlay: RebuildGraphics replaces it.
        _engine.TrackingStarted += axis => _overlay.TrackingStarted(axis);
        _engine.TrackingStarted += _ => _tap.Cancel();
        _tap.Tapped += () => _shellPump.Post(KeySender.ToggleStart);
        _engine.SettlingStarted += motion => _overlay.SettlingStarted(motion);
        _engine.SettlingInterrupted += () => _overlay.ResumeTracking();
        _engine.Committed += OnCommitted;
        _engine.Ended += () =>
        {
            _overlay.Ended();
            _previewing = false;
            _flicking = false;
        };

        _pump = _compositionThread.Pump;
        _overlay.FramesNeeded += _clock.Start;
        if (Log.VerboseEnabled) _journal = new GestureJournal(_engine);

        _engine.CandidateStarted += () =>
        {
            // Fingers landed: start the frame clock (and with it the 120 Hz boost) now, so the display is
            // already at full rate when the swipe begins, and capture the scene while they cover the dead zone.
            _candidateSince = Clock.Now;
            // After sleep or a driver update the GPU may have been reset under the overlay: rebuild it now, while the
            // fingers cross the dead zone, so this swipe works rather than failing once. One call to ask.
            if (Composition.DeviceLost) RebuildGraphics("found reset as fingers landed");
            _clock.Start();
            _overlay.Prewarm();
        };

        _processFrame = ProcessFrame;
        Action drainInput = DrainInput;
        _tapFingers = GesturePreferences.LoadTapFingers();
        if (_tapFingers > 0) _tap.Fingers = _tapFingers;
        _touchpad = new TouchpadThread { GestureFingers = ReportedFingers(options.Fingers) };
        _touchpad.FramesWaiting += () => { if (!_clock.IsRunning || !_samplingInput) _pump.Post(drainInput); };
        _touchpad.DeviceFound += device =>
        {
            _device = $"Touchpad: {device}";
            Log.Write(_device);
        };

        _enabledItem = new TrayMenuItem("Gestures enabled", () => SetEnabled(!_enabled)) { Checked = true };
        _snappyItem = new TrayMenuItem("Snappy", () => SetSpring(SpringPreset.Snappy));
        _smoothItem = new TrayMenuItem("Smooth", () => SetSpring(SpringPreset.Smooth));
        SetSpring(options.Spring);
        _gestureTitle = new TrayMenuItem(Title(options.Fingers)) { Enabled = false };
        _threeFingerItem = new TrayMenuItem("Three fingers", () => SetFingers(3)) { Checked = options.Fingers == 3 };
        _fourFingerItem = new TrayMenuItem("Four fingers", () => SetFingers(4)) { Checked = options.Fingers == 4 };
        _tapOffItem = new TrayMenuItem("Off", () => SetTapFingers(0)) { Checked = _tapFingers == 0 };
        _tapThreeItem = new TrayMenuItem("Three fingers", () => SetTapFingers(3)) { Checked = _tapFingers == 3 };
        _tapFourItem = new TrayMenuItem("Four fingers", () => SetTapFingers(4)) { Checked = _tapFingers == 4 };
        _startupItem = new TrayMenuItem("Start at sign-in", ToggleStartup) { Checked = Setup.Startup.Enabled };
        _adminItem = new TrayMenuItem("Run as administrator", () => RequestRestart(_elevated ? RestartMode.Normal : RestartMode.Elevated))
            { Checked = _elevated };
        // Personal taskbar preferences, all off unless turned on.
        var tapAvailable = Interop.TaskbarTap.Available;
        _hideStartItem = new TrayMenuItem("Hide Start button", () => ToggleOption(GesturePreferences.HideStartButton, _hideStartItem!))
            { Checked = GesturePreferences.LoadOption(GesturePreferences.HideStartButton), Enabled = tapAvailable };
        _hideEdgeItem = new TrayMenuItem("Hide the taskbar's edge line", () => ToggleOption(GesturePreferences.HideTaskbarEdge, _hideEdgeItem!))
            { Checked = GesturePreferences.LoadOption(GesturePreferences.HideTaskbarEdge), Enabled = tapAvailable };
        _hideIndicatorsItem = new TrayMenuItem("Hide the open-app indicators", () => ToggleOption(GesturePreferences.HideRunningIndicators, _hideIndicatorsItem!))
            { Checked = GesturePreferences.LoadOption(GesturePreferences.HideRunningIndicators), Enabled = tapAvailable };
        _largeTrayIconsItem = new TrayMenuItem("Larger taskbar icons and text", () => ToggleOption(GesturePreferences.LargeTrayIcons, _largeTrayIconsItem!))
            { Checked = GesturePreferences.LoadOption(GesturePreferences.LargeTrayIcons), Enabled = tapAvailable };
        _centreClockItem = new TrayMenuItem("Clock in the middle", () => ToggleOption(GesturePreferences.CentreClock, _centreClockItem!))
            { Checked = GesturePreferences.LoadOption(GesturePreferences.CentreClock), Enabled = tapAvailable };
        _blackTaskbarItem = new TrayMenuItem("Black taskbar", () => ToggleOption(GesturePreferences.BlackTaskbar, _blackTaskbarItem!))
            { Checked = GesturePreferences.LoadOption(GesturePreferences.BlackTaskbar), Enabled = tapAvailable };
        _dockItem = new TrayMenuItem("Show the dock", ToggleDock) { Checked = GesturePreferences.LoadOption(GesturePreferences.ShowDock) };
        _smoothWindowsItem = new TrayMenuItem("Smooth window animations", () => SetSmoothWindowAnimations(!_smoothWindowsItem!.Checked))
            { Checked = GesturePreferences.LoadOption(GesturePreferences.SmoothWindowAnimations), Enabled = CompositorBoost.Available };
        _dockSettingsItem = new TrayMenuItem("Dock settings...", () => _dockHost!.OpenSettings()) { Enabled = _dockItem.Checked };
        _hideTopTaskbarItem = new TrayMenuItem("Hide a top taskbar in Mission Control", () => ToggleOption(GesturePreferences.HideTopTaskbarInMissionControl, _hideTopTaskbarItem!))
            { Checked = GesturePreferences.LoadOption(GesturePreferences.HideTopTaskbarInMissionControl) };
        // With the dock on, what stands where the taskbar's app buttons were: the app in front (the default), the
        // buttons themselves, or the virtual desktops as GNOME's top bar shows them.
        _topLeft = (TopLeft)GesturePreferences.LoadNumber(GesturePreferences.TaskbarTopLeft, (int)TopLeft.AppName, 0, 2);
        _topLeftItems = new[]
        {
            new TrayMenuItem("The app in front", () => SetTopLeft(TopLeft.AppName)),
            new TrayMenuItem("App icons", () => SetTopLeft(TopLeft.AppIcons)),
            new TrayMenuItem("Desktops", () => SetTopLeft(TopLeft.Desktops)),
        };
        _overviewStyle = (OverviewStyle)GesturePreferences.LoadNumber(GesturePreferences.OverviewLook, (int)OverviewStyle.Mac, 0, 1);
        _macStyleItem = new TrayMenuItem("macOS: Mission Control", () => SetOverviewStyle(OverviewStyle.Mac)) { Checked = _overviewStyle == OverviewStyle.Mac };
        _gnomeStyleItem = new TrayMenuItem("GNOME: desktops side by side", () => SetOverviewStyle(OverviewStyle.Gnome)) { Checked = _overviewStyle == OverviewStyle.Gnome };
        _taskbarTransparency = GesturePreferences.LoadNumber(GesturePreferences.TaskbarTransparency, 0, 0, 100);
        CheckTaskbarChoices();

        var menu = new[]
        {
            _gestureTitle,
            TrayMenuItem.Separator,
            _enabledItem,
            new TrayMenuItem("Gesture fingers", null, _threeFingerItem, _fourFingerItem),
            new TrayMenuItem("Tap to open Start", null, _tapOffItem, _tapThreeItem, _tapFourItem),
            new TrayMenuItem("Overview style", null, _macStyleItem, _gnomeStyleItem),
            new TrayMenuItem("Spring", null, _snappyItem, _smoothItem),
            _smoothWindowsItem,
            new TrayMenuItem("Preview animation", RunPreview),
            new TrayMenuItem("Input monitor...", ShowMonitor),
            new TrayMenuItem("Touchpad settings...", OpenTouchpadSettings),
            new TrayMenuItem("Taskbar", null, _hideStartItem, _hideEdgeItem, _hideIndicatorsItem, _largeTrayIconsItem, _centreClockItem, _blackTaskbarItem, _hideTopTaskbarItem),
            new TrayMenuItem("Dock", null, _dockItem, _dockSettingsItem, new TrayMenuItem("Taskbar shows", null, _topLeftItems)),
            TrayMenuItem.Separator,
            _startupItem,
            _adminItem,
            TrayMenuItem.Separator,
            new TrayMenuItem("Quit", MessageLoop.Quit),
        };

        using (var personalize = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
            _iconHandle = TrayIconImage.Create(lightTaskbar: personalize?.GetValue("SystemUsesLightTheme") is 1 && !_blackTaskbarItem.Checked); // a black taskbar takes the icon made for a dark one
        _tray = new TrayIcon(_iconHandle, _elevated ? "TrackSwipe (administrator)" : "TrackSwipe", menu);
        _tray.DoubleClick += ShowMonitor;
        _tray.BalloonClicked += () => _balloonAction?.Invoke();
        _tray.QuitRequested += MessageLoop.Quit;
        // A dock (Anchor) about to bring forward a window on another desktop: slide there, as a taskbar click does.
        _tray.JumpRequested += window => _enabled && _compositionThread.Invoke(() => _overlay.PrepareJumpTo(window));
        _tray.TaskbarRecreated += () => ScheduleTaskbarOptions(1500); // a new Explorer: the DLL went with the old one
        if (_smoothWindowsItem.Checked) _windowAnimations = new WindowAnimationBoost();
        // The taskbar's desktop indicator, clicked: Mission Control, as GNOME's opens Activities.
        _tray.OverviewRequested += () => _compositionThread.Post(ToggleMissionControl);
        // A dock icon clicked in Mission Control: close onto that app's window, as its thumbnail would.
        _tray.ChooseRequested += (window, anywhere) => _enabled && _compositionThread.Invoke(() => _overlay.ChooseInMissionControl(window, anywhere));
        var hideTopTaskbar = _hideTopTaskbarItem.Checked;
        _compositionThread.Invoke(() => _overlay.HideTopTaskbarInMissionControl = hideTopTaskbar);
        var overviewStyle = _overviewStyle;
        _compositionThread.Invoke(() => _overlay.OverviewStyle = overviewStyle);
        AnnounceDockMode();
        ScheduleTaskbarOptions(0);
        // The dock: its own process, started (as the signed-in user) and watched from here.
        _dockHost = new Setup.DockHost((title, text) => Notify(title, text), action => _shellPump.Post(action));
        _dockHost.Changed += SetDockChecked;
        // Not for a self-test run from a build folder: there's no dock beside it to start, and failing to get one
        // would turn the saved setting off.
        var selfTest = diagnose || missionDiagnostics is not null ||
            Environment.GetEnvironmentVariables().Keys.Cast<string>().Any(name => name.StartsWith("TRACKSWIPE_DIAGNOSE_", StringComparison.Ordinal));
        if (_dockItem.Checked && !(selfTest && !Setup.DockHost.Installed)) _dockHost.TurnOn(askFirst: false);

        Log.Write($"Started {AppVersion}{(_elevated ? " as administrator" : "")} on Windows {WindowsBuild.Describe()}: {options.Fingers} fingers, full swipe {options.FullSwipeMm} mm, spring {options.Spring}. Instant desktop switching {_overlay.SwitcherStatus}.");
        if (Setup.NativeGestures.Active(options.Fingers)) Setup.NativeGestures.Claim(options.Fingers);
        if (_tapFingers > 0 && Setup.NativeGestures.TapActive(_tapFingers)) Setup.NativeGestures.ClaimTap(_tapFingers);
        if (welcome)
            Notify("TrackSwipe is running", $"Swipe {options.Fingers} fingers left or right to change desktops, and up for Mission Control. " +
                (adminDeclined ? "Administrator mode wasn't approved; you can turn it on from this icon's menu." : "Settings are in this icon's menu."));
        // Windows keeps a normal app's input away from apps running as administrator: say so the first time one is in front.
        if (!_elevated) _adminAppWatch = new ForegroundWatch(OnAdminAppInFront);
        // A taskbar click that jumps to another desktop slides there instead of cutting.
        _taskbarClicks = new TaskbarClickWatch(
            (point, interested) => _compositionThread.Post(() => interested(_overlay.TaskbarPressed(point))),
            (point, shown) => _compositionThread.Post(() => { try { _overlay.TaskbarReleased(point); } finally { shown(); } }),
            () => _compositionThread.Post(_overlay.TaskbarAbandoned));
        _compositionThread.Post(_overlay.WarmTaskbarButtons);
#if DIAGNOSTICS
        StartDiagnostics(preview, diagnose, missionDiagnostics);
#else
        if (preview) _compositionThread.Post(RunPreview);
#endif
    }

    /// <summary>Ends the main thread's message loop, from any thread.</summary>
    private void ExitOnShell() => _shellPump.Post(MessageLoop.Quit);

    /// <summary>Last line of defence: hide the overlay and reset so the user is never left stuck.</summary>
    public void HandleFault(Exception exception)
    {
        if (Thread.CurrentThread != _pump.UiThread)
        {
            _pump.Post(() => HandleFault(exception)); // recovery touches UI-thread state
            return;
        }
        Log.Write($"Error: {exception}");
        if (Composition.IsDeviceLoss(exception))
        {
            RebuildGraphics("a drawing call failed");
            return;
        }
        try
        {
            CancelGesture();
        }
        catch (Exception cleanup)
        {
            Log.Write($"Error during recovery: {cleanup}");
        }
    }

    /// <summary>
    /// Windows reset the graphics device (sleep, a driver update, a GPU that hung): every surface and visual made on it
    /// is dead, and every gesture would fail until TrackSwipe restarted. Builds the device and the overlay again, as
    /// the shell does. On the composition thread.
    /// </summary>
    private void RebuildGraphics(string why)
    {
        Log.Write($"Graphics device reset ({why}): rebuilding the overlay.");
        try { CancelGesture(); } catch (Exception ex) { Log.Write($"Rebuild: ending the gesture failed: {ex.Message}"); }
        try { _overlay.Dispose(); } catch (Exception ex) { Log.Write($"Rebuild: letting go of the old overlay failed: {ex.Message}"); }
        try { Composition.Dispose(); } catch (Exception ex) { Log.Write($"Rebuild: letting go of the old device failed: {ex.Message}"); }
        try
        {
            Composition.Initialize();
            _overlay = new OverlayController(_engine);
            _overlay.FramesNeeded += _clock.Start;
            _overlay.HideTopTaskbarInMissionControl = _hideTopTaskbarItem.Checked;
            _overlay.OverviewStyle = _overviewStyle;
            _overlay.WarmTaskbarButtons();
            Log.Write("Graphics rebuilt.");
        }
        catch (Exception ex)
        {
            Log.Write($"Rebuilding the graphics failed: {ex}");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _shuttingDown = true;
        _dockHost?.Dispose(); // quitting TrackSwipe quits its dock
        _taskbarClicks?.Dispose();
        _compositionThread.Dispose();
        _shellPump.Dispose();
        _monitor?.Dispose();
        _adminAppWatch?.Dispose();
        _windowAnimations?.Dispose();
        _taskbarTimer?.Dispose();
        if (_hideStartItem.Checked || _hideEdgeItem.Checked || _hideIndicatorsItem.Checked || _largeTrayIconsItem.Checked || _centreClockItem.Checked || _blackTaskbarItem.Checked || _dockItem.Checked || _taskbarTransparency > 0)
            Interop.TaskbarTap.Restore(); // the taskbar as Windows draws it
        _tray.Dispose();
        NativeMethods.DestroyIcon(_iconHandle);
    }

    private void ToggleDock()
    {
        SetDockChecked(!_dockItem.Checked);
        if (_dockItem.Checked) _dockHost.TurnOn(askFirst: true);
        else _dockHost.TurnOff();
    }

    private void SetDockChecked(bool on)
    {
        _dockItem.Checked = on;
        _dockSettingsItem.Enabled = on;
        CheckTaskbarChoices();
        GesturePreferences.SaveOption(GesturePreferences.ShowDock, on);
        ScheduleTaskbarOptions(0); // the app name on the taskbar comes and goes with the dock
        Log.Write($"Dock {(on ? "on" : "off")}.");
    }

    /// <summary>Windows' own minimize, maximize, snap, open and close animations at the display's full refresh rate.</summary>
    private void SetSmoothWindowAnimations(bool on)
    {
        _smoothWindowsItem.Checked = on;
        GesturePreferences.SaveOption(GesturePreferences.SmoothWindowAnimations, on);
        _windowAnimations?.Dispose();
        _windowAnimations = on ? new WindowAnimationBoost() : null;
        Log.Write($"Smooth window animations {(on ? "on" : "off")}.");
    }

    /// <summary>
    /// The overview's look. GNOME's also keeps the dock away until the overview opens, as GNOME's dash is.
    /// </summary>
    private void SetOverviewStyle(OverviewStyle style)
    {
        if (style == _overviewStyle) return;
        _overviewStyle = style;
        _macStyleItem.Checked = style == OverviewStyle.Mac;
        _gnomeStyleItem.Checked = style == OverviewStyle.Gnome;
        GesturePreferences.SaveNumber(GesturePreferences.OverviewLook, (int)style);
        _compositionThread.Invoke(() => { if (!_overlay.MissionControlOpen) _overlay.OverviewStyle = style; else { _overlay.DismissMissionControl(); _overlay.OverviewStyle = style; } });
        AnnounceDockMode();
        Log.Write($"Overview style: {style}.");
    }

    /// <summary>
    /// Tells the dock whether it shows only in the overview (GNOME's look) or as its own settings say (the Mac's). A
    /// dock that starts later reads the same from a property on the tray window.
    /// </summary>
    private void AnnounceDockMode()
    {
        var only = _overviewStyle == OverviewStyle.Gnome;
        _tray.SetProperty("TrackSwipe.DockOverviewOnly", only ? 1 : 0);
        MissionControl.AnnounceDockMode(only);
    }

    private void SetTopLeft(TopLeft choice)
    {
        _topLeft = choice;
        GesturePreferences.SaveNumber(GesturePreferences.TaskbarTopLeft, (int)choice);
        CheckTaskbarChoices();
        Log.Write($"Taskbar shows: {choice}.");
        ScheduleTaskbarOptions(0);
    }

    private void CheckTaskbarChoices()
    {
        for (var i = 0; i < _topLeftItems.Length; i++)
        {
            _topLeftItems[i].Checked = i switch { 0 => _topLeft == TopLeft.AppName, 1 => _topLeft == TopLeft.AppIcons, _ => _topLeft == TopLeft.Desktops };
            _topLeftItems[i].Enabled = _dockItem.Checked && Interop.TaskbarTap.Available; // without the dock, the buttons are the only list of open apps
        }
    }

    /// <summary>
    /// Opens Mission Control as the gesture does — a quick upward swipe of the gesture's fingers, fed to the engine as
    /// if from the touchpad, so it opens with the same motion and settles the same way — or closes it if it's open.
    /// On the composition thread.
    /// </summary>
    private void ToggleMissionControl()
    {
        if (!_enabled || _shuttingDown) return;
        if (_overlay.MissionControlOpen) { _overlay.DismissMissionControl(); return; }
        if (_previewing || _flicking || _engine.Phase != GesturePhase.Idle) return; // something is already moving
        _flicking = true;
        const double duration = 0.14; // a flick: well past the speed that commits, however short the travel
        var start = Clock.Now;
        var fingers = _engine.Options.Fingers;
        var reach = Math.Min(_engine.Options.FullSwipeMm * 0.5, 56);
        _preview = new UiTimer { Interval = 8 };
        _preview.Tick += (_, _) =>
        {
            var t = Math.Min((Clock.Now - start) / duration, 1);
            var lifted = t >= 1;
            var travel = -(1 - Math.Pow(1 - t, 2)) * reach; // up: the touchpad's Y falls toward its top edge
            var contacts = Enumerable.Range(0, fingers)
                .Select(i => new Contact(200 + i, 35 + i * 12, 64 + travel, Tip: !lifted, Confidence: true))
                .ToArray();
            _touchpad.Inject(new TouchFrame(Clock.Now, contacts, 110, 70));
            if (!lifted) return;
            _preview?.Dispose();
            _preview = null;
            if (_engine.Phase == GesturePhase.Idle) _flicking = false; // not taken up: nothing will end it
        };
        _preview.Start();
    }

    private void ToggleOption(string name, TrayMenuItem item)
    {
        item.Checked = !item.Checked;
        GesturePreferences.SaveOption(name, item.Checked);
        Log.Write($"{item.Text} {(item.Checked ? "on" : "off")}.");
        if (name == GesturePreferences.HideTopTaskbarInMissionControl)
            _compositionThread.Invoke(() => _overlay.HideTopTaskbarInMissionControl = item.Checked);
        else ScheduleTaskbarOptions(0);
    }

    /// <summary>
    /// Brings the taskbar in line with the options: tells Explorer's copy of the DLL, loading it first if an option
    /// needs it. It starts listening a moment after loading, so this retries briefly. Nothing is loaded while all are off.
    /// </summary>
    private void ScheduleTaskbarOptions(int delayMs)
    {
        _taskbarAttempts = 0;
        _taskbarTimer ??= new UiTimer();
        _taskbarTimer.Stop();
        _taskbarTimer.Interval = Math.Max(1, delayMs);
        _taskbarTimer.Tick -= ApplyTaskbarOptions;
        _taskbarTimer.Tick += ApplyTaskbarOptions;
        _taskbarTimer.Start();
    }

    private void ApplyTaskbarOptions(object? sender, EventArgs e)
    {
        bool start = _hideStartItem.Checked, edge = _hideEdgeItem.Checked, indicators = _hideIndicatorsItem.Checked, icons = _largeTrayIconsItem.Checked, clock = _centreClockItem.Checked, black = _blackTaskbarItem.Checked;
        bool dock = _dockItem.Checked; // with the dock on, something else stands in for the app buttons, and windows minimize into it
        int transparency = _taskbarTransparency;
        _taskbarTimer!.Interval = 250;
        if (Interop.TaskbarTap.Send(start, edge, icons, indicators, dock, _topLeft, transparency, clock, black) || (!start && !edge && !indicators && !icons && !clock && !black && !dock && transparency == 0)) { _taskbarTimer.Stop(); return; }
        if (_taskbarAttempts++ == 0 && !Interop.TaskbarTap.Load()) { _taskbarTimer.Stop(); return; }
        if (_taskbarAttempts > 40) { Log.Write("Taskbar options: Explorer didn't pick them up."); _taskbarTimer.Stop(); }
    }

    private void CleanupComposition()
    {
        _shuttingDown = true;
        _preview?.Dispose();
        _clock?.Dispose();
        _touchpad?.Dispose();
        _overlay?.Dispose();
        Composition.Dispose();
    }

    private void DrainInput()
    {
        if (_shuttingDown) return;
        _touchpad.Drain(_processFrame);
        if (_firstTrackingFrame && !_inDisplayFrame)
        {
            _firstTrackingFrame = false;
            OnDisplayFrame(Clock.Now); // first movement needn't wait for another compositor-clock tick
        }
    }

    private void ProcessFrame(TouchFrame frame)
    {
        if (_enabled)
        {
            var phase = _engine.Phase;
            _engine.Process(frame);
            _journal?.Frame(frame);
            if (_tapFingers > 0) _tap.Process(frame);
            if (phase != GesturePhase.Tracking && _engine.Phase == GesturePhase.Tracking) _firstTrackingFrame = true;
            if (_engine.NeedsFrames) _clock.Start();
            _samplingInput = _engine.NeedsFrames;
        }
        UpdateInputFilter();
        if (_monitorOpen) PublishMonitorFrame(frame);
    }

    /// <summary>On the composition thread: whether the touchpad thread must deliver even one-finger reports.</summary>
    private void UpdateInputFilter() => _touchpad.ForwardAll = _monitorOpen || _engine.Phase != GesturePhase.Idle;

    // Keep the captured frame out of ProcessFrame: the compiler otherwise allocates its closure
    // on every input report, even when the diagnostic monitor is closed.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void PublishMonitorFrame(TouchFrame frame)
    {
        var status = new MonitorStatus(_engine.ActiveContacts, _engine.Phase, _engine.Axis, _engine.Progress, _engine.DisplayProgress, _engine.Velocity, _enabled);
        _shellPump.Post(() => _monitor?.Push(frame, status));
    }


    /// <param name="presentTime">When this frame will reach the screen; animations are evaluated for that moment.</param>
    private void OnDisplayFrame(double presentTime)
    {
        if (_shuttingDown) return;
        if (_inDisplayFrame) return;
        _inDisplayFrame = true;
        try
        {
            var now = Clock.Now;
            var estimated = false;
            if (Composition.Device.GetFrameStatistics(out var timing).Success && timing.TimeFrequency > 0 &&
                timing.CurrentCompositionRate.Numerator > 0 && timing.CurrentCompositionRate.Denominator > 0)
            {
                var period = timing.CurrentCompositionRate.Denominator / (double)timing.CurrentCompositionRate.Numerator;
                var estimate = timing.NextEstimatedFrameTime / (double)timing.TimeFrequency;
                if (estimate > now - period * 4 && estimate < now + period * 4)
                {
                    presentTime = PresentationTiming.Choose(now, estimate, period, _batchMargin);
                    estimated = true;
                }
            }
            if (!estimated && double.IsNaN(presentTime)) presentTime = FrameClock.PredictPresentTime();
            DrainInput(); // the freshest touches, right before they're drawn
            _firstTrackingFrame = false;
            _engine.Tick(presentTime);
            _journal?.Display();
            UpdateInputFilter(); // a settle finishing returns the engine to idle
            _overlay.RenderFrame(presentTime);
            Composition.Flush(); // the whole frame reaches DWM as one batch
            var finished = Clock.Now;
            _batchMargin = Math.Clamp(_batchMargin * 0.9 + (finished - now + 0.0003) * 0.1, 0.0005, 0.003);
            _framePerf.Frame(now, finished);
            _samplingInput = _engine.NeedsFrames;
            var warmingUp = _engine.Phase == GesturePhase.Candidate && now - _candidateSince < CandidateWarmUp;
            if (_engine.NeedsFrames || _overlay.NeedsFrames || warmingUp) return;
            _clock.Stop();
            _touchpad.WakeIfPending();
            _framePerf.Flush();
        }
        finally { _inDisplayFrame = false; }
    }

    private void OnCommitted(SwipeAction action)
    {
        if (_previewing) return;
        if (!_overlay.Committed(action)) KeySender.Send(action);
    }

    private void SetEnabled(bool enabled)
    {
        _enabled = _enabledItem.Checked = enabled;
        if (!enabled) _compositionThread.Post(CancelGesture);
    }

    private void CancelGesture()
    {
        _preview?.Dispose();
        _preview = null;
        _previewing = false;
        _clock.Stop();
        _engine.Reset();
        UpdateInputFilter();
        _samplingInput = false;
        _firstTrackingFrame = false;
        _touchpad.WakeIfPending();
        _overlay.Cancel();
    }
    private void SetSpring(SpringPreset preset)
    {
        _compositionThread.Invoke(() => _engine.Options.Spring = preset);
        _snappyItem.Checked = preset == SpringPreset.Snappy;
        _smoothItem.Checked = preset == SpringPreset.Smooth;
    }

    private void ShowMonitor()
    {
        if (_monitor is null)
        {
            _monitor = new InputMonitorForm(_device);
            _monitor.FormClosed += () => { _monitor = null; _monitorOpen = false; };
        }
        _monitor.Show();
        _monitorOpen = true;
        _touchpad.ForwardAll = true; // the monitor shows every contact; closing it lets the next report re-filter
        _monitor.Activate();
    }

    private void SetFingers(int fingers)
    {
        if (_compositionThread.Invoke(() => _engine.Options.Fingers) == fingers) return;
        _compositionThread.Invoke(() => { CancelGesture(); _engine.Options.Fingers = fingers; _touchpad.GestureFingers = ReportedFingers(fingers); });
        _threeFingerItem.Checked = fingers == 3;
        _fourFingerItem.Checked = fingers == 4;
        _gestureTitle.Text = Title(fingers);
        GesturePreferences.SaveFingers(fingers);
        Log.Write($"Gesture fingers changed to {fingers}.");
        Setup.NativeGestures.Claim(fingers); // and gives the other count back to Windows
    }

    /// <summary>
    /// The fewest fingers the touchpad reader passes on: the swipe's count, or three for a three-finger tap when swipes
    /// use four. Fewer (pointing, scrolling) never wake this thread.
    /// </summary>
    private int ReportedFingers(int swipeFingers) => _tapFingers > 0 ? Math.Min(swipeFingers, _tapFingers) : swipeFingers;

    /// <summary>Which tap opens Start: three fingers, four, or none (0).</summary>
    private void SetTapFingers(int fingers)
    {
        if (fingers == _tapFingers) return;
        _compositionThread.Invoke(() =>
        {
            _tap.Cancel(); // a touch in progress was being judged against the old count
            if (fingers > 0) _tap.Fingers = fingers;
            _tapFingers = fingers;
            _touchpad.GestureFingers = ReportedFingers(_engine.Options.Fingers);
        });
        _tapOffItem.Checked = fingers == 0;
        _tapThreeItem.Checked = fingers == 3;
        _tapFourItem.Checked = fingers == 4;
        GesturePreferences.SaveTapFingers(fingers);
        Log.Write(fingers > 0 ? $"A {fingers}-finger tap now opens Start." : "Tap to open Start turned off.");
        // Windows' own tap with that many fingers (Search or notifications, by default) would fire alongside it.
        if (fingers > 0) Setup.NativeGestures.ClaimTap(fingers); // and gives the other count's tap back
        else Setup.NativeGestures.RestoreTap();
    }

    /// <summary>Plays a synthetic swipe out to 60% and back through the real engine and overlay. Never switches desktops.</summary>
    private void RunPreview()
    {
        if (Thread.CurrentThread != _pump.UiThread) { _compositionThread.Post(RunPreview); return; }
        if (_previewing || !_enabled || _engine.Phase != GesturePhase.Idle) return;
        _previewing = true;

        const double duration = 1.6;
        var start = Clock.Now;
        var fingers = _engine.Options.Fingers;
        var reach = _engine.Options.FullSwipeMm * 0.6;
        _preview = new UiTimer { Interval = 8 };
        _preview.Tick += (_, _) =>
        {
            var t = Clock.Now - start;
            var lifted = t >= duration;
            var travel = -Math.Sin(Math.Min(t / duration, 1) * Math.PI) * reach;
            var contacts = Enumerable.Range(0, fingers)
                .Select(i => new Contact(100 + i, 30 + i * 12 + travel, 40, Tip: !lifted, Confidence: true))
                .ToArray();
            _touchpad.Inject(new TouchFrame(Clock.Now, contacts, 110, 70));
            if (!lifted) return;

            _preview?.Dispose();
            _preview = null;
        };
        _preview.Start();
    }


    private string Title(int fingers) => $"TrackSwipe {AppVersion}: {fingers}-finger swipes{(_elevated ? " (administrator)" : "")}";

    private void Notify(string title, string text, Action? onClick = null)
    {
        _balloonAction = onClick;
        _tray.ShowBalloon(title, text);
    }

    private void ToggleStartup()
    {
        if (Setup.Startup.Enabled) Setup.Startup.Disable();
        else Setup.Startup.Enable(Environment.ProcessPath!);
        _startupItem.Checked = Setup.Startup.Enabled;
    }

    /// <summary>Quits so <c>Program</c> can start TrackSwipe again with or without administrator rights.</summary>
    private void RequestRestart(RestartMode mode)
    {
        Restart = mode;
        MessageLoop.Quit();
    }

    private void OnAdminAppInFront(string app)
    {
        _adminAppWatch?.Dispose(); // once per session is enough
        _adminAppWatch = null;
        Log.Write($"{app} is in front and runs as administrator; offered administrator mode.");
        Notify($"Gestures can't reach {app}", $"{app} runs as administrator, and Windows keeps touchpad input from reaching normal apps while it's in front. " +
            "Click to run TrackSwipe as administrator too.", () => RequestRestart(RestartMode.Elevated));
    }
    private static void OpenTouchpadSettings() =>
        Process.Start(new ProcessStartInfo("ms-settings:devices-touchpad") { UseShellExecute = true });
}

internal enum RestartMode { None, Elevated, Normal }

/// <summary>
/// Calls back (on the thread that created it) when a window of a process running as administrator comes to the
/// front: an out-of-context foreground event hook, which costs nothing between foreground changes.
/// </summary>
internal sealed class ForegroundWatch : IDisposable
{
    [ThreadStatic] private static ForegroundWatch? _current;
    private readonly Action<string> _onElevatedApp;
    private IntPtr _hook;

    public unsafe ForegroundWatch(Action<string> onElevatedApp)
    {
        _onElevatedApp = onElevatedApp;
        _current = this;
        _hook = SetWinEventHook(3 /* EVENT_SYSTEM_FOREGROUND */, 3, IntPtr.Zero, &OnEvent, 0, 0, 0x0000 /* OUTOFCONTEXT */ | 0x0002 /* SKIPOWNPROCESS */);
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) UnhookWinEvent(_hook);
        _hook = IntPtr.Zero;
        if (_current == this) _current = null;
    }

    [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvStdcall) })]
    private static void OnEvent(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint thread, uint time)
    {
        try
        {
            if (_current is not { } watch || window == IntPtr.Zero) return;
            GetWindowThreadProcessId(window, out var pid);
            if (pid == 0 || !IsElevated(pid)) return;
            using var process = Process.GetProcessById((int)pid);
            watch._onElevatedApp(process.ProcessName);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { } // it exited meanwhile
    }

    private static bool IsElevated(uint pid)
    {
        var process = OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, pid);
        if (process == IntPtr.Zero) return false;
        try
        {
            if (!OpenProcessToken(process, 0x0008 /* TOKEN_QUERY */, out var token)) return false;
            try { return GetTokenInformation(token, 20 /* TokenElevation */, out var elevated, 4, out _) && elevated != 0; }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern unsafe IntPtr SetWinEventHook(uint min, uint max, IntPtr module, delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, int, int, uint, uint, void> callback, uint process, uint thread, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
    [System.Runtime.InteropServices.DllImport("advapi32.dll")] private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [System.Runtime.InteropServices.DllImport("advapi32.dll")] private static extern bool GetTokenInformation(IntPtr token, int infoClass, out int value, int length, out int returned);
}
