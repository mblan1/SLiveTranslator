using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Threading;
using SLiveTranslator.Capture;
using SLiveTranslator.Diagnostics;
using SLiveTranslator.Hotkeys;
using SLiveTranslator.Models;
using SLiveTranslator.Ocr;
using SLiveTranslator.Services;
using SLiveTranslator.Translation;
using SLiveTranslator.Translation.Providers;
using SLiveTranslator.UI;
using SLiveTranslator.UI.Overlay;
using SLiveTranslator.UI.Pages;
using SLiveTranslator.Updates;
using Drawing = System.Drawing;
using DRect = System.Drawing.Rectangle;
using Forms = System.Windows.Forms;

namespace SLiveTranslator;

public partial class App : Application, ISettingsHost
{
    /// <summary>How long "Preview on screen" keeps its sample after the "game" hid it, when lines stay until the next one.</summary>
    static readonly TimeSpan PreviewTime = TimeSpan.FromSeconds(5);

    /// <summary>How long the minimized main window gets to hand the foreground to the window behind it.</summary>
    static readonly TimeSpan MainWindowAsideTime = TimeSpan.FromMilliseconds(300);

    const string InstanceMutexName = @"Local\SLiveTranslator.Instance";

    readonly SettingsStore _store = new(DataPaths.Current.SettingsFile);
    readonly DailyCharCounter _myMemoryUsage = new(DataPaths.Current.MyMemoryUsageFile);
    readonly ProviderRegistry _providers;
    readonly GameProfileStore _profiles = new(DataPaths.Current.ProfilesDir);
    readonly Notifier _notifier;
    readonly AlertRules _alerts;
    readonly StartupRegistration _startup = new(new RunKey(), Environment.ProcessPath);
    readonly DataFolderMover _dataFolders = new(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), Path.GetDirectoryName(Environment.ProcessPath));
    AppSettings _settings = new();
    OverlayHost? _overlay;
    SubtitlePresenter? _presenter;
    Forms.NotifyIcon? _tray;
    Forms.ContextMenuStrip? _trayMenu;
    TrayIcon? _trayIcons;
    HotkeyManager? _hotkeys;
    bool _hotkeyTrial;
    IOcrEngine? _ocr;
    CachedTranslator? _translator;
    SubtitleWatcher? _subtitles;
    ScreenTranslator? _screenTranslator;
    CancellationTokenSource? _screenCts;
    DispatcherTimer? _clearTimer;
    DispatcherTimer? _previewTimer;
    Mutex? _singleInstance;

    /// <summary>The main window while it is open. Typed as a plain Window: a run that never opens it never loads WPF-UI.</summary>
    Window? _mainWindow;

    /// <summary>Why the selected provider does not translate right now (no key, not answering); null while it does.</summary>
    string? _providerProblem;

    public App()
    {
        _providers = new ProviderRegistry(DataPaths.Current.CacheFile, _myMemoryUsage);
        _notifier = new Notifier(new AppNoticeSurface(Dispatcher, () => _overlay, () => _tray), () => _settings.Notifications,
            () => _settings.Subtitles.Region?.ToRectangle());
        _alerts = new AlertRules(_notifier);
    }

    void OnStartup(object sender, StartupEventArgs e)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log.Error("unhandled: " + args.ExceptionObject);
        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error("dispatcher: " + args.Exception);
            args.Handled = true;
            ShowError(Loc.F("Notice.Unexpected", args.Exception.Message));
        };
        _settings = _store.Load();
        Loc.Instance.SetLanguage(_settings.Ui.Language);
        Log.Level = _settings.Storage.LogLevel;
        Log.MaxBytes = Math.Max(64, _settings.Storage.LogMaxKB) * 1024L;
        var problems = SettingsProblems();

        // "--startup" (Start with Windows) is taken out before the "--" CLI branch, which would refuse it.
        var start = StartupArgs.Parse(e.Args);
        if (start.Cli is { } cli)
        {
            Native.AttachConsole(Native.ATTACH_PARENT_PROCESS);
            foreach (var problem in problems) Console.Error.WriteLine(problem);
            _ = RunCliAsync(cli);
            return;
        }

        // After an update the old copy is still ending: it let go of the mutex, and its exe can be deleted once it is gone.
        if (start.UpdatedFrom is int oldCopy and > 0) UpdateInstaller.WaitForExit(oldCopy);

        // A second copy cannot get the hotkeys and only causes confusion.
        _singleInstance = new Mutex(true, InstanceMutexName, out bool firstInstance);
        if (!firstInstance)
        {
            MessageBox.Show(Loc.Instance["App.AlreadyRunning"], "SLiveTranslator", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        // Stores a version-1 file as schema 2 right away, so a plain-text API key gets encrypted (the original stays as .bak-v1).
        // An older schema is stored raised at once too (schema 3: the old default subtitle size became 12), and so are
        // settings from before the Shared-mode rule whose translation covered the read region.
        bool offRead = KeepTranslationOffRead() != PlacementFix.None;
        if (_store.MigratedFromV1 || _store.Upgraded || offRead) TrySaveSettings();

        problems.AddRange(BuildServices());
        problems.AddRange(_profiles.Problems);
        // A profile that is no longer shipped (Witcher 3 until 2.0) and was deleted: the setting naming it goes back to automatic.
        if (_profiles.ReplacementFor(_settings.Translation.ProfileId) is { } replacement)
        {
            Log.Write($"profiles: \"{_settings.Translation.ProfileId}\" is no longer shipped; the profile setting is automatic again");
            _settings.Translation.ProfileId = replacement;
            TrySaveSettings();
        }
        _overlay = new OverlayHost { Shared = SharedWindows.For(_settings.Overlay) };
        _providers.ServiceSwitched += OnServiceSwitched;
        _myMemoryUsage.Counted += OnMyMemoryCounted;

        _presenter = new SubtitlePresenter(Dispatcher, _overlay, () => _subtitles?.Region ?? default, () => _settings.Overlay,
            () => Hotkey(HotkeyAction.History), ShowError,
            notice => _notifier.Notify(NoticeCategory.Warning, Loc.F("Notice.FixRegion", notice, Hotkey(HotkeyAction.SelectRegion)), _subtitles?.Region),
            ShowLiveBadge);
        _screenTranslator = new ScreenTranslator(() => _ocr!, () => _translator!, Langs, ForegroundProfile);
        _subtitles = new SubtitleWatcher(() => _ocr!, () => _translator!, SubtitleConfig, _presenter) { Profiles = ProfileFor };

        _clearTimer = new DispatcherTimer();
        _clearTimer.Tick += (_, _) =>
        {
            _clearTimer.Stop();
            _overlay.ClearLabels();
        };

        CreateTray();
        Loc.Instance.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == Binding.IndexerName) RebuildTray();
        };
        if (RegisterHotkeys() is { } hotkeyProblem) problems.Add(hotkeyProblem);

        // Shown before the first-run window, so a reset to defaults is explained before the user saves over it.
        ShowProblems(problems);
        StartUpdates(updated: start.UpdatedFrom is not null);
        if (start.UpdatedFrom is not null)
        {
            Log.Write("update: now running " + AppInfo.Version);
            _notifier.Feedback(NoticeCategory.Status, Loc.F("Notice.Updated", AppInfo.Version), Forms.Screen.PrimaryScreen?.Bounds);
            return;
        }
        if (start.Quiet) return; // started with Windows: in the tray, without the "running" notices
        if (!_settings.General.FirstRunDone)
        {
            ShowMainWindow(welcome: true);
            return;
        }
        string keys = Loc.F("Notice.Keys", Hotkey(HotkeyAction.ToggleSubtitles), Hotkey(HotkeyAction.TranslateScreen), Hotkey(HotkeyAction.History));
        _notifier.StartupBalloon(Loc.Instance["Notice.Running"], keys);
        if (problems.Count == 0) _notifier.Feedback(NoticeCategory.Status, Loc.F("Notice.Ready", keys), Forms.Screen.PrimaryScreen?.Bounds);
    }

    /// <summary>Problems with the data folder or settings.json found while loading; logged here, shown once the overlay is up.</summary>
    List<string> SettingsProblems()
    {
        var problems = new List<string>();
        if (DataPaths.Current.UnavailableLocation is { } missing)
            problems.Add(Loc.F("Startup.DataFolderUnavailable", missing, DataPaths.Current.Root));
        if (_settings.IsNewerSchema)
            problems.Add(Loc.F("Startup.NewerSchema", _settings.SchemaVersion));
        foreach (var problem in problems) Log.Warn("startup: " + problem);
        if (_store.LoadProblem is { } loadProblem) problems.Add(loadProblem); // the store logged it
        return problems;
    }

    /// <summary>Every problem in one warning: a later toast would replace an earlier one.</summary>
    void ShowProblems(List<string> problems)
    {
        if (problems.Count > 0) _notifier.Feedback(NoticeCategory.Warning, string.Join("\n", problems), Forms.Screen.PrimaryScreen?.Bounds);
    }

    string Hotkey(HotkeyAction action) => _settings.Hotkeys[action];

    (string Src, string Tgt) Langs() =>
        (LangCodes.FromOcrTag(_ocr?.LanguageTag), string.IsNullOrWhiteSpace(_settings.General.TargetLanguage) ? "en" : _settings.General.TargetLanguage);

    WatcherConfig SubtitleConfig()
    {
        var (src, tgt) = Langs();
        var subtitles = _settings.Subtitles;
        var translation = _settings.Translation;
        return new WatcherConfig(src, tgt, subtitles.IntervalMs, subtitles.ParagraphGapRatio)
        {
            OcrMode = subtitles.OcrMode,
            PauseWhenGameUnfocused = subtitles.PauseWhenGameUnfocused,
            LowImpact = subtitles.LowImpact,
            ContextLines = translation.UseContext ? Math.Clamp(translation.ContextLines, 0, ContextWindow.MaxLines) : 0,
        };
    }

    /// <summary>The game profile the settings ask for, for the game with this process name (null when not known).</summary>
    GameProfile? ProfileFor(string? processName)
    {
        var (src, tgt) = Langs();
        return _profiles.Resolve(_settings.Translation.ProfileId, processName, src, tgt);
    }

    /// <summary>The profile for the program in front: translate-screen reads the game the hotkey was pressed in.</summary>
    GameProfile? ForegroundProfile() => ProfileFor(SystemWindowProbe.Instance.ProcessName(SystemWindowProbe.Instance.Foreground().ProcessId));

    void TrySaveSettings()
    {
        try
        {
            _store.Save(_settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _notifier.Feedback(NoticeCategory.Error, Loc.F("Notice.SettingsNotSaved", ex.Message));
        }
    }

    /// <returns>Problems for the user, already logged. The caller shows them: at startup the overlay does not exist yet.</returns>
    List<string> BuildServices()
    {
        var problems = BuildOcr();
        problems.AddRange(ApplyProviders());
        return problems;
    }

    List<string> BuildOcr()
    {
        try
        {
            _ocr = WindowsOcrEngine.Create(_settings.General.OcrLanguage);
            return [];
        }
        catch (Exception ex)
        {
            _ocr = null;
            Log.Error("ocr init: " + ex);
            return [ex.Message];
        }
    }

    /// <summary>The selected provider, then the free services (alone while its key is missing), behind the one cache of the run.</summary>
    List<string> ApplyProviders()
    {
        var notice = _providers.Apply(_settings).Notice; // the registry logged it
        _translator = _providers.Cache;
        _providerProblem = notice;
        StateChanged?.Invoke(this, EventArgs.Empty);
        return notice is null ? [] : [notice];
    }

    /// <summary>The selected provider gave way to the free services, or came back (see <see cref="AlertRules.ServiceSwitched"/>).</summary>
    void OnServiceSwitched(object? sender, ServiceSwitch e) => Dispatcher.BeginInvoke(() =>
    {
        if (_translator is null) return;
        string id = _settings.Translation.Provider;
        string name = _providers.Providers.FirstOrDefault(p => p.Id.Equals(id, StringComparison.OrdinalIgnoreCase))?.DisplayName ?? e.From;
        _alerts.ServiceSwitched(e, _translator.Name, name, _subtitles?.Region);
        if (e.From == _translator.Name && e.Reason.Length > 0) _providerProblem = Loc.F("Alert.ProviderDown", name, AlertRules.Reason(e.Status));
        else if (e.To == _translator.Name && e.Reason.Length == 0) _providerProblem = null;
        StateChanged?.Invoke(this, EventArgs.Empty);
    });

    /// <summary>MyMemory counted characters on a translation thread; its quota is checked on the UI thread, where the settings live.</summary>
    void OnMyMemoryCounted(long today) => Dispatcher.BeginInvoke(() =>
    {
        string email = _settings.Translation.Free.MyMemoryEmail;
        _alerts.MyMemoryUsage(today, MyMemoryTranslator.DailyLimitFor(email), hasEmail: !string.IsNullOrWhiteSpace(email));
        StateChanged?.Invoke(this, EventArgs.Empty);
    });

    bool IsOwnWindow(IntPtr hwnd) =>
        Windows.OfType<Window>().Any(w => new WindowInteropHelper(w).Handle == hwnd);

    DRect GameArea() => ScreenCapture.ForegroundWindowRect(IsOwnWindow);

    void CreateTray()
    {
        _trayIcons = TrayIcon.Load();
        _trayMenu = new Forms.ContextMenuStrip();
        _trayMenu.Opening += (_, _) => RebuildTray(); // the state of the moment: subtitles, provider, mute, hotkeys
        RebuildTray();
        _tray = new Forms.NotifyIcon
        {
            Icon = _trayIcons.Idle,
            Text = Loc.Instance["Tray.Tooltip"],
            Visible = true,
            ContextMenuStrip = _trayMenu,
        };
        _tray.DoubleClick += (_, _) => ShowMainWindow();
    }

    /// <summary>
    /// The tray menu for the app's state and language now (see <see cref="TrayMenu"/>). Made again when it opens and
    /// when the language changes, never from one of its own items: an item must not be thrown away while it is clicked.
    /// </summary>
    void RebuildTray()
    {
        if (_trayMenu is null) return;
        var items = TrayMenu.Build(new TrayState(HomeViewModel.ProviderLineOf(_settings.Translation, UiProviders()), _subtitles?.IsRunning == true,
            _presenter?.HistoryVisible == true, _settings.Notifications.Muted, _settings.Hotkeys, TrayProviders(), _settings.Translation.Provider)
        {
            Shared = _settings.Overlay.DisplayMode == DisplayMode.Shared,
        });
        foreach (var old in _trayMenu.Items.Cast<Forms.ToolStripItem>().ToList()) old.Dispose();
        _trayMenu.Items.Clear();
        foreach (var item in items) _trayMenu.Items.Add(MenuItem(item));
        if (_tray is not null) _tray.Text = Loc.Instance[_subtitles?.IsRunning == true ? "Tray.TooltipLive" : "Tray.Tooltip"];
    }

    Forms.ToolStripItem MenuItem(TrayItem item)
    {
        if (item.Command == TrayCommand.Separator) return new Forms.ToolStripSeparator();
        var menu = new Forms.ToolStripMenuItem(item.Text) { Checked = item.Checked, Enabled = item.Enabled, ShortcutKeyDisplayString = item.Gesture };
        if (item.Items is { } children)
            foreach (var child in children) menu.DropDownItems.Add(MenuItem(child));
        else
            menu.Click += (_, _) => OnTrayCommand(item);
        return menu;
    }

    void OnTrayCommand(TrayItem item)
    {
        if (item.Command != TrayCommand.Exit && UpdateBlocks()) return;
        CloseMenu();
        switch (item.Command)
        {
            case TrayCommand.Subtitles: ToggleSubtitles(); break;
            case TrayCommand.TranslateScreen: TranslateScreen(); break;
            case TrayCommand.History: ToggleHistory(); break;
            case TrayCommand.SelectRegion: SelectRegion(); break;
            case TrayCommand.Clear: ClearOverlay(); break;
            case TrayCommand.DisplayMode: SwitchDisplayMode(); break;
            case TrayCommand.Provider: PickProvider(item.Value!); break;
            case TrayCommand.Mute: ToggleMute(); break;
            case TrayCommand.Open: ShowMainWindow(); break;
            case TrayCommand.OpenDataFolder: OpenFolder(DataPaths.Current.Root); break;
            case TrayCommand.Exit: ExitApp(); break;
        }
    }

    IReadOnlyList<ITranslationProvider> UiProviders() => _providers.Providers.Select(p => p.Provider).OfType<ITranslationProvider>().ToList();

    /// <summary>The tray's providers: the free services, each one the settings can run, and the selected one even when it cannot.</summary>
    IReadOnlyList<Choice<string>> TrayProviders() =>
        new[] { new Choice<string>(ProviderIds.Free, Loc.Instance["Translation.FreeProvider"]) }
            .Concat(_providers.Providers
                .Where(p => p.Unusable(_settings.Translation) is null || p.Id.Equals(_settings.Translation.Provider, StringComparison.OrdinalIgnoreCase))
                .Select(p => new Choice<string>(p.Id, p.DisplayName)))
            .ToList();

    /// <summary>A provider picked in the tray: saved, and the chain is built again.</summary>
    void PickProvider(string id)
    {
        if (id.Equals(_settings.Translation.Provider, StringComparison.OrdinalIgnoreCase)) return;
        _settings.Translation.Provider = id;
        TrySaveSettings();
        var problems = ApplyProviders();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
        if (problems.Count > 0) ShowProblems(problems);
        else _notifier.Feedback(NoticeCategory.Status, Loc.F("Notice.ProviderPicked", HomeViewModel.ProviderLineOf(_settings.Translation, UiProviders())),
            Forms.Screen.PrimaryScreen?.Bounds);
    }

    void ToggleMute()
    {
        _notifier.Muted = !_notifier.Muted;
        TrySaveSettings();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start("explorer.exe", $"\"{path}\"");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            Log.Warn($"open folder {path}: {ex.Message}");
            _notifier.Feedback(NoticeCategory.Error, Loc.F("Notice.FolderNotOpened", path, ex.Message));
        }
    }

    /// <returns>A problem to show the user, or null when every enabled hotkey is registered.</returns>
    string? RegisterHotkeys()
    {
        _hotkeys ??= new HotkeyManager();
        var results = _hotkeys.RegisterAll(_settings.Hotkeys, new Dictionary<HotkeyAction, Action>
        {
            [HotkeyAction.TranslateScreen] = OnHotkey(HotkeyAction.TranslateScreen, TranslateScreen),
            [HotkeyAction.ToggleSubtitles] = OnHotkey(HotkeyAction.ToggleSubtitles, ToggleSubtitles),
            [HotkeyAction.SelectRegion] = OnHotkey(HotkeyAction.SelectRegion, () => SelectRegion()),
            [HotkeyAction.Clear] = OnHotkey(HotkeyAction.Clear, ClearOverlay),
            [HotkeyAction.History] = OnHotkey(HotkeyAction.History, ToggleHistory),
            [HotkeyAction.SwitchDisplayMode] = OnHotkey(HotkeyAction.SwitchDisplayMode, SwitchDisplayMode),
            [HotkeyAction.Menu] = OnHotkey(HotkeyAction.Menu, ToggleMenu),
        });
        if (HotkeyText.Problems(results, _settings.Hotkeys) is not { } problem) return null;
        Log.Warn("hotkeys: " + string.Join(", ", results.Select(r => $"{r.Key}={_settings.Hotkeys[r.Key]}:{r.Value}")));
        return problem;
    }

    /// <summary>
    /// A hotkey press is told to the main window (the wizard's try-out), and done unless the try-out is on in the window
    /// the user is looking at: from the game (the window behind it or minimized) every hotkey works as always.
    /// </summary>
    Action OnHotkey(HotkeyAction action, Action run) => () =>
    {
        if (UpdateBlocks()) return;
        if (action != HotkeyAction.Menu) CloseMenu(); // any other hotkey: the menu goes, so what it showed is never stale
        HotkeyPressed?.Invoke(this, action);
        if (!(_hotkeyTrial && _mainWindow is { IsActive: true })) run();
    };

    async void TranslateScreen()
    {
        if (_ocr is null || _screenTranslator is null || _overlay is null)
        {
            _notifier.Feedback(NoticeCategory.Error, Loc.Instance["Notice.OcrUnavailable"]);
            return;
        }
        if (WarnIfSameLanguages()) return;
        _screenCts?.Cancel();
        var cts = _screenCts = new CancellationTokenSource();
        bool menuSeen = CloseMenu(); // a menu visible to capture would be read with the game
        try
        {
            var area = GameArea();
            var mouse = Forms.Cursor.Position;
            _overlay.ClearLabels();
            _clearTimer?.Stop();
            _notifier.Progress(Loc.Instance["Notice.TranslatingScreen"], area, seconds: 30); // until the result replaces it
            if (!_overlay.ExcludedFromCapture || menuSeen)
            {
                _overlay.Hide();
                await Task.Delay(80, cts.Token);
            }

            void Draw(IReadOnlyList<ScreenTranslator.Item> items) =>
                _overlay.ShowLabels(items.Select(i => (i.Source.Bounds, i.Translated, i.Source.LineCount)), area, _settings.Overlay.FontSize);

            // Text nearest the mouse (the hovered item) is translated first and shown as soon as it is ready.
            var result = await _screenTranslator.TranslateAsync(area, cts.Token, area.Contains(mouse) ? mouse : null,
                partial => Dispatcher.BeginInvoke(() =>
                {
                    if (!cts.IsCancellationRequested) Draw(partial);
                }));
            if (cts.IsCancellationRequested) return;

            Draw(result);
            if (result.Count == 0) _notifier.Feedback(NoticeCategory.Warning, Loc.Instance["Notice.NoTextFound"], area);
            else _notifier.Feedback(NoticeCategory.Status, Loc.F("Notice.TranslatedBlocks", result.Count), area);
            _notifier.EndProgress(); // with that category off, the progress notice must not stay for its 30 s
            StartClearTimer();
        }
        catch (OperationCanceledException)
        {
            // superseded by a newer request or cleared
        }
        catch (Exception ex)
        {
            Log.Error("translate screen: " + ex);
            _notifier.Feedback(NoticeCategory.Error, Loc.F("Notice.TranslateScreenFailed", ex.Message));
            _notifier.EndProgress();
        }
    }

    void StartClearTimer()
    {
        if (_clearTimer is null) return;
        _clearTimer.Stop();
        if (_settings.Overlay.LabelSeconds <= 0) return;
        _clearTimer.Interval = TimeSpan.FromSeconds(_settings.Overlay.LabelSeconds);
        _clearTimer.Start();
    }

    void ToggleSubtitles()
    {
        if (_subtitles is null || _overlay is null) return;
        if (_subtitles.IsRunning)
        {
            StopSubtitles();
            _notifier.Feedback(NoticeCategory.Status, Loc.Instance["Notice.SubtitlesOff"], _subtitles.Region, StatusKind.Off);
            return;
        }
        StartSubtitles(restart: false);
    }

    /// <param name="restart">Subtitles were on before a dialog: the game found then is kept (see <see cref="SubtitleWatcher.Start"/>).</param>
    void StartSubtitles(bool restart)
    {
        if (_subtitles is null || _overlay is null) return;
        if (_ocr is null)
        {
            _notifier.Feedback(NoticeCategory.Error, Loc.Instance["Notice.OcrUnavailable"]);
            return;
        }
        if (WarnIfSameLanguages()) return;
        if (_settings.Subtitles.Region is null && SelectRegion() is null) return;

        var region = _settings.Subtitles.Region!.ToRectangle();
        _presenter!.Languages = Langs();
        _presenter.Start();
        _subtitles.Start(region, keepGame: restart);
        ShowLiveBadge(paused: false);
        SetLive(true);
        if (!WarnIfLargeRegion(region))
            _notifier.Feedback(NoticeCategory.Status, Loc.F("Notice.SubtitlesOn", Hotkey(HotkeyAction.ToggleSubtitles), Hotkey(HotkeyAction.History)),
                region, StatusKind.On);
    }

    /// <summary>The game's language is the one to translate into: every line would fail, so nothing starts and the user is told where to change it.</summary>
    bool WarnIfSameLanguages()
    {
        var (src, tgt) = Langs();
        if (!LangCodes.Same(src, tgt)) return false;
        Log.Warn($"languages: the game and the translation are both \"{tgt}\", so there is nothing to translate");
        _notifier.Feedback(NoticeCategory.Error, Loc.F("Notice.SameLanguages", LangCodes.Label(tgt)));
        return true;
    }

    /// <summary>The marker at the region; while the game is not in front it says why nothing is translated.</summary>
    void ShowLiveBadge(bool paused)
    {
        if (_subtitles?.IsRunning != true) return; // a late message from a session that was stopped meanwhile
        _notifier.ShowLiveBadge(_subtitles.Region, Loc.Instance[paused ? "Badge.Paused" : "Badge.On"]);
    }

    void StopSubtitles()
    {
        if (_subtitles?.IsRunning != true) return;
        _subtitles.Stop();
        _presenter?.Stop();
        _notifier.HideLiveBadge();
        SetLive(false);
    }

    void SetLive(bool on)
    {
        if (_tray is null) return;
        _tray.Icon = on ? _trayIcons!.Live : _trayIcons!.Idle;
        _tray.Text = Loc.Instance[on ? "Tray.TooltipLive" : "Tray.Tooltip"];
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>A whole-screen "subtitle" re-translates every HUD change, is slow, and burns the free daily quota in minutes.</summary>
    /// <returns>Whether the warning was shown; when it was not (warnings off, muted), the caller shows its own notice.</returns>
    bool WarnIfLargeRegion(DRect region)
    {
        var screen = Forms.Screen.FromRectangle(region).Bounds;
        if ((double)region.Width * region.Height <= 0.35 * screen.Width * screen.Height) return false;
        return _notifier.Feedback(NoticeCategory.Warning, Loc.F("Notice.LargeRegion", Hotkey(HotkeyAction.SelectRegion)), region);
    }

    void ToggleHistory()
    {
        if (_presenter is null) return;
        _presenter.ToggleHistory();
    }

    /// <summary>The read region and where the translation goes, picked on the screen (see <see cref="RegionSelectWindow"/>).</summary>
    /// <param name="working">The main window's unsaved settings, when the pick starts there: the picker follows its display mode.</param>
    /// <returns>The read region, or null when the pick was cancelled.</returns>
    DRect? SelectRegion(RegionPickMode mode = RegionPickMode.Both, AppSettings? working = null)
    {
        bool wasRunning = _subtitles?.IsRunning == true;
        StopSubtitles();
        var from = working ?? _settings;
        var read = from.Subtitles.Region?.ToRectangle();
        // Only the display box: the picker opens on the read region's monitor; else on the one under the mouse.
        var screen = mode == RegionPickMode.DisplayOnly && read is { } r ? Forms.Screen.FromRectangle(r) : Forms.Screen.FromPoint(Forms.Cursor.Position);
        var dialog = new RegionSelectWindow(screen, mode, read, SettingsStore.Clone(from).Overlay, _ocr is null ? null : ReadPreviewAsync);
        // Started from the main window, which would cover the game where the subtitles are: it steps aside while the
        // user drags and comes back after. Started in the game (the hotkey) it is left as it is: bringing it back
        // would take the focus from the game, and the subtitles would start paused.
        var main = _mainWindow is { IsActive: true } active ? active : null;
        var mainState = main?.WindowState;
        if (main is not null) main.WindowState = WindowState.Minimized;
        CloseMenu();
        bool picked;
        _picking = true; // hotkeys still arrive in the dialog's loop: the menu stays shut meanwhile
        try
        {
            picked = dialog.ShowDialog() == true;
        }
        finally
        {
            _picking = false;
        }
        if (main is not null && mainState is { } state)
        {
            main.WindowState = state;
            main.Activate();
        }
        if (!picked || dialog.Pick is not { } pick)
        {
            if (wasRunning) StartSubtitles(restart: true);
            return null;
        }
        var rect = pick.Read;
        _settings.Subtitles.Region = RegionSettings.From(rect);
        if (pick.Display is { } display)
        {
            var look = _settings.Overlay;
            look.Position = display.Position;
            if (display.Custom is { } custom) look.DisplayRegion = RegionSettings.From(custom);
            look.BackgroundColor = display.BackgroundColor;
            look.BackgroundOpacity = Math.Round(display.BackgroundOpacity, 2);
            look.TextOutline = display.TextOutline;
        }
        // A new read region picked onto the translation's box, in Shared mode: the box moves off it.
        var fix = KeepTranslationOffRead();
        TrySaveSettings();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
        _presenter?.Restyle();
        string saved = Loc.Instance[pick.Display is null ? "Notice.RegionSaved" : "Notice.RegionsSaved"];
        if (fix != PlacementFix.None) saved += "\n" + RegionRules.NoticeFor(fix);
        if (!WarnIfLargeRegion(rect)) _notifier.Feedback(NoticeCategory.Status, saved, rect);
        if (wasRunning) StartSubtitles(restart: true);
        return rect;
    }

    /// <summary>The picker's live check and the Regions page's test: what the OCR reads in a box of the screen now.</summary>
    async Task<ReadPreview?> ReadPreviewAsync(DRect boxPx, CancellationToken ct)
    {
        if (_ocr is not { } ocr || boxPx.Width < 8 || boxPx.Height < 8) return null;
        using var frame = await Task.Run(() => ScreenCapture.Capture(boxPx), ct);
        var lines = await ocr.RecognizeAsync(frame, ct);
        var read = lines.Where(l => l.Text.Trim().Length > 0).ToList();
        return new ReadPreview(read.Sum(l => Math.Max(1, l.LineCount)), LanguageName(ocr.LanguageTag), string.Join(" ", read.Select(l => l.Text.Trim())));
    }

    /// <summary>"English" for "en-US", in the language's own name.</summary>
    static string LanguageName(string tag)
    {
        try
        {
            var culture = System.Globalization.CultureInfo.GetCultureInfo(LangCodes.FromOcrTag(tag));
            string name = culture.NativeName;
            return name.Length > 0 ? char.ToUpper(name[0], culture) + name[1..] : tag;
        }
        catch (System.Globalization.CultureNotFoundException)
        {
            return tag;
        }
    }

    /// <summary>
    /// Private overlay and Shared on screen, switched by its hotkey and the tray: saved at once, the overlay windows
    /// follow, and a notice says which mode is on.
    /// </summary>
    void SwitchDisplayMode()
    {
        var look = _settings.Overlay;
        look.DisplayMode = look.DisplayMode == DisplayMode.Shared ? DisplayMode.Private : DisplayMode.Shared;
        // Shared: a translation placed on the read region moves off it (the app's own OCR would read it).
        var fix = KeepTranslationOffRead();
        TrySaveSettings();
        ApplyDisplayMode();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
        StateChanged?.Invoke(this, EventArgs.Empty);
        bool shared = look.DisplayMode == DisplayMode.Shared;
        string text = Loc.Instance[shared ? "Notice.ModeShared" : "Notice.ModePrivate"];
        if (fix != PlacementFix.None) text += "\n" + RegionRules.NoticeFor(fix);
        _notifier.Feedback(NoticeCategory.Status, text, _subtitles?.Region ?? GameArea(), shared ? StatusKind.On : StatusKind.Info);
    }

    /// <summary>The settings in use follow the Shared-mode rule (see <see cref="RegionRules.Enforce"/>); saving is the caller's.</summary>
    PlacementFix KeepTranslationOffRead() => KeepTranslationOffRead(_settings);

    static PlacementFix KeepTranslationOffRead(AppSettings settings)
    {
        if (settings.Subtitles.Region is not { } read) return PlacementFix.None;
        var fix = RegionRules.Enforce(settings.Overlay, read, Forms.Screen.FromRectangle(read.ToRectangle()).Bounds);
        if (fix != PlacementFix.None) Log.Write($"regions: the translation covered the read region in Shared mode: {fix}");
        return fix;
    }

    /// <summary>The overlay windows screen sharing sees, and the lines placed again for it.</summary>
    void ApplyDisplayMode()
    {
        if (_overlay is not null) _overlay.Shared = SharedWindows.For(_settings.Overlay);
        _presenter?.Restyle();
    }

    /// <summary>
    /// Takes the labels, the lines and the history panel off the screen. Subtitles keep running, unless the Timing page
    /// says Clear turns them off too (how it worked before).
    /// </summary>
    void ClearOverlay()
    {
        _screenCts?.Cancel();
        _clearTimer?.Stop();
        _overlay?.ClearLabels();
        bool wasRunning = _subtitles?.IsRunning == true;
        var look = _settings.Overlay;
        bool stop = look.Clear == ClearMode.StopSubtitles;
        if (stop) StopSubtitles();
        _presenter?.ClearText(look.ClearHistory);
        _presenter?.HideHistory();
        string key = !wasRunning ? "Notice.Cleared" : stop ? "Notice.ClearedSubtitlesOff" : "Notice.ClearedSubtitlesOn";
        _notifier.Feedback(NoticeCategory.Status, Loc.Instance[key], GameArea(), wasRunning && !stop ? StatusKind.On : StatusKind.Off);
    }

    /// <param name="welcome">Opens the first-run wizard over it.</param>
    void ShowMainWindow(bool welcome = false)
    {
        if (UpdateBlocks()) return;
        CloseMenu();
        if (_mainWindow is { } open)
        {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }
        var window = _mainWindow = OpenMainWindow(welcome);
        window.Closed += (_, _) =>
        {
            _mainWindow = null;
            // The window gave them back already; whatever happened, the hotkeys must work in the game.
            if (_hotkeys?.Suspended == true) _hotkeys.Resume();
            _hotkeyTrial = false;
            if (_settings.General.FirstRunDone) return;
            _settings.General.FirstRunDone = true; // the first run showed the window; the next run starts in the tray
            TrySaveSettings();
        };
    }

    /// <summary>Kept out of <see cref="ShowMainWindow"/>: WPF-UI and the view models load only when this runs.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    Window OpenMainWindow(bool welcome)
    {
        var vm = new SettingsViewModel(this);
        if (welcome) vm.Welcome.Open();
        return UI.MainWindow.Open(vm, _settings.General.Theme, _settings.General.HideMainWindowFromCapture);
    }

    /// <summary>Exit from the tray: unsaved edits in the main window are dropped without asking (WPF closes it on shutdown).</summary>
    void ExitApp()
    {
        if (_exiting) return; // the windows closed by the shutdown would ask again (the update window quits when closed)
        _exiting = true;
        if (_mainWindow is not null) SkipUnsavedQuestion(_mainWindow);
        Shutdown();
    }

    bool _exiting;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void SkipUnsavedQuestion(Window window) => ((UI.MainWindow)window).SkipUnsavedQuestion = true;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ApplyTheme(Window window, AppTheme theme) => ((UI.MainWindow)window).ApplyTheme(theme);

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void ApplyMainWindowCapture(Window window, bool hide) => ((UI.MainWindow)window).HideFromCapture = hide;

    /// <summary>
    /// An error that arose by itself (a subtitle line, an unexpected failure), on the in-game overlay: Windows suppresses
    /// tray notifications while a game is in front. A failure of what the user just did is Feedback instead.
    /// </summary>
    void ShowError(string message) => _notifier.Notify(NoticeCategory.Error, message);

    // ---- the main window's view of the app (ISettingsHost) ----

    public event EventHandler? SettingsChanged;
    public event EventHandler? StateChanged;

    AppSettings ISettingsHost.Current => _settings;

    SaveResult ISettingsHost.Save(AppSettings settings, SettingsChange changes)
    {
        // The pages keep the Shared-mode rule as the user edits; this catches what a merge with the app's own changes
        // could bring together (a region picked by hotkey meanwhile).
        if (KeepTranslationOffRead(settings) != PlacementFix.None) changes |= SettingsChange.Overlay;
        try
        {
            _store.Save(settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error("settings: " + ex.Message);
            return new SaveResult(false, [Loc.F("Notice.SettingsNotSaved", ex.Message)]);
        }
        _settings = settings;
        return new SaveResult(true, ApplyChanges(changes));
    }

    /// <summary>Redoes what the saved settings changed, and only that (see <see cref="SaveActions"/>).</summary>
    /// <returns>Problems for the user, already logged.</returns>
    List<string> ApplyChanges(SettingsChange changes)
    {
        var problems = new List<string>();
        var redo = SaveActions.For(changes, _subtitles?.IsRunning == true);
        if (redo.Language) Loc.Instance.SetLanguage(_settings.Ui.Language);
        if (redo.Log)
        {
            Log.Level = _settings.Storage.LogLevel;
            Log.MaxBytes = Math.Max(64, _settings.Storage.LogMaxKB) * 1024L;
        }
        if (redo.RestartSubtitles) StopSubtitles();
        if (redo.RebuildOcr) problems.AddRange(BuildOcr());
        if (redo.RebuildProviders) problems.AddRange(ApplyProviders());
        if (redo.RegisterHotkeys) CloseMenu(); // its gestures may have changed
        if (redo.RegisterHotkeys && RegisterHotkeys() is { } hotkeyProblem) problems.Add(hotkeyProblem);
        if (redo.Restyle) ApplyDisplayMode();
        if (_mainWindow is not null) ApplyMainWindowCapture(_mainWindow, _settings.General.HideMainWindowFromCapture);
        if (changes.HasFlag(SettingsChange.Notifications) && !_settings.Notifications.LiveBadge) _notifier.HideLiveBadge();
        if (redo.Theme && _mainWindow is not null) ApplyTheme(_mainWindow, _settings.General.Theme);
        if (redo.RestartSubtitles) StartSubtitles(restart: true);
        Log.Write($"settings: saved ({changes})");
        StateChanged?.Invoke(this, EventArgs.Empty);
        return problems;
    }

    IReadOnlyList<ITranslationProvider> ISettingsHost.Providers =>
        _providers.Providers.Select(p => p.Provider).OfType<ITranslationProvider>().ToList();

    GameProfileStore ISettingsHost.Profiles => _profiles;

    async Task<TestTranslation> ISettingsHost.TestTranslationAsync(AppSettings settings, string line, CancellationToken ct)
    {
        // Built apart from the chain in use and without the cache: the answer comes from the service itself, and a
        // failure of the tested key raises no alert about the provider in use.
        var chain = _providers.BuildDetached(settings.Translation);
        string src = LangCodes.FromOcrTag(_ocr?.LanguageTag);
        string tgt = string.IsNullOrWhiteSpace(settings.General.TargetLanguage) ? "en" : settings.General.TargetLanguage;
        var profile = _profiles.Resolve(settings.Translation.ProfileId, null, src, tgt); // the sample is no game's line: only a profile picked by name applies
        var result = await Task.Run(() => chain.Translator.TranslateAsync(new TranslateRequest([line], src, tgt, [], profile), ct), ct);
        return new TestTranslation(result.Texts[0], result.ProviderAt(0) ?? chain.Translator.Name, chain.Notice);
    }

    bool ISettingsHost.SubtitlesOn => _subtitles?.IsRunning == true;

    void ISettingsHost.SetSubtitles(bool on)
    {
        if (on != (_subtitles?.IsRunning == true)) ToggleSubtitles();
    }

    ProviderStatus ISettingsHost.ProviderStatus =>
        _providerProblem is { } problem ? new ProviderStatus(problem, false) : new ProviderStatus(Loc.Instance["Home.StatusReady"], true);

    FreeServiceStatus ISettingsHost.FreeServices =>
        new(_providers.Google.BlockedUntilUtc?.ToLocalTime(), _myMemoryUsage.Today, MyMemoryTranslator.DailyLimitFor(_settings.Translation.Free.MyMemoryEmail));

    HotkeyResult? ISettingsHost.HotkeyState(HotkeyAction action) => _hotkeys?.State(action);

    void ISettingsHost.SelectRegion() => SelectRegion();

    void ISettingsHost.SelectRegions(RegionPickMode mode) => SelectRegion(mode);

    void ISettingsHost.SelectRegions(RegionPickMode mode, AppSettings working) => SelectRegion(mode, working);

    async Task<ReadPreview?> ISettingsHost.TestReadingAsync(RegionSettings region, CancellationToken ct)
    {
        try
        {
            return await ReadPreviewAsync(region.ToRectangle(), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn("test reading: " + ex.Message);
            return null;
        }
    }

    void ISettingsHost.ClearOverlay() => ClearOverlay();

    void ISettingsHost.SwitchDisplayMode() => SwitchDisplayMode();

    /// <summary>
    /// The Home page's "Translate screen": the main window steps aside first, so what is read is the window behind it
    /// (the game), as with the hotkey, and not the screen behind the settings with the labels drawn over them.
    /// </summary>
    async void ISettingsHost.TranslateScreen()
    {
        if (_mainWindow is { IsActive: true } main)
        {
            main.WindowState = WindowState.Minimized; // Windows activates the window behind it
            await Task.Delay(MainWindowAsideTime);
        }
        TranslateScreen();
    }

    void ISettingsHost.ToggleHistory() => ToggleHistory();

    OverlaySettings? _previewLook;
    bool _previewLingering;

    /// <summary>
    /// A sample subtitle in this look at the subtitle region (or where one would be), timed as the look says: the "game"
    /// shows it for 3 seconds, then it stays (with the time-left bar) and fades out like a real line.
    /// </summary>
    void ISettingsHost.PreviewOverlay(OverlaySettings look)
    {
        if (_overlay is null) return;
        var screen = Forms.Screen.PrimaryScreen!.Bounds;
        var region = _settings.Subtitles.Region?.ToRectangle()
                     ?? new DRect(screen.Left + screen.Width / 5, screen.Bottom - screen.Height / 4, screen.Width * 3 / 5, screen.Height / 12);
        var lines = PreviewLines().TakeLast(SubtitleTiming.VisibleLines(look)).ToList();
        _overlay.HideSubtitle();
        _overlay.ShowSubtitleLines(lines, region, look.FontSize, SubtitleStyle.From(look));
        _previewLook = look;
        _previewLingering = false;
        if (_previewTimer is null)
        {
            _previewTimer = new DispatcherTimer();
            _previewTimer.Tick += (_, _) => PreviewStep();
        }
        _previewTimer.Stop();
        _previewTimer.Interval = TimeSpan.FromSeconds(SubtitleTiming.SampleShowSeconds);
        _previewTimer.Start();
    }

    void PreviewStep()
    {
        if (_previewTimer is null || _previewLook is not { } look) return;
        _previewTimer.Stop();
        if (!_previewLingering)
        {
            // The "game" hid the line: it stays as long as a real one would (a few seconds when it stays until the next line).
            _previewLingering = true;
            var stay = SubtitleTiming.Stay(look, Loc.Instance["Overlay.Sample3"], TimeSpan.FromSeconds(SubtitleTiming.SampleShowSeconds)) ?? PreviewTime;
            if (stay > TimeSpan.Zero)
            {
                if (look.TimeLeftBar && look.Stay != StayMode.UntilNext) _overlay?.StartSubtitleCountdown(stay);
                _previewTimer.Interval = stay;
                _previewTimer.Start();
                return;
            }
        }
        _previewLook = null;
        // The sample goes; running subtitles get their own lines back.
        if (_subtitles?.IsRunning == true) _presenter?.Restyle();
        else _overlay?.HideSubtitle(SubtitleTiming.Fade(look.FadeOutMs));
    }

    /// <summary>Two earlier lines and the newest, each with the game's English under it when the look shows the original.</summary>
    static IReadOnlyList<SubtitleLineView> PreviewLines() =>
    [
        new(Loc.Instance["Overlay.Sample1"], false, Original: "Wind's howling."),
        new(Loc.Instance["Overlay.Sample2"], false, Original: "We should find shelter before nightfall."),
        new(Loc.Instance["Overlay.Sample3"], false, Original: "The road is long, and I am tired."),
    ];

    // ---- hotkeys (the Hotkeys page and the wizard) ----

    public event EventHandler<HotkeyAction>? HotkeyPressed;

    void ISettingsHost.SuspendHotkeys()
    {
        CloseMenu(); // a recorder takes the keys, the menu's too
        _hotkeys?.Suspend();
    }

    void ISettingsHost.ResumeHotkeys()
    {
        if (_hotkeys?.Suspended == true) _hotkeys.Resume();
    }

    HotkeyResult ISettingsHost.ProbeHotkey(string gesture, HotkeyAction action) =>
        _hotkeys?.Probe(gesture, action) ?? HotkeyManager.Validate(gesture).Result;

    bool ISettingsHost.HotkeyTrial
    {
        get => _hotkeyTrial;
        set => _hotkeyTrial = value;
    }

    Task ISettingsHost.SendTestNotices(NotificationSettings look) => _notifier.SendTestAsync(look);

    // ---- the data folder ----

    DataPaths ISettingsHost.DataPaths => DataPaths.Current;
    DataFolderMover ISettingsHost.DataFolders => _dataFolders;
    CachedTranslator? ISettingsHost.Cache => _providers.Cache;

    void ISettingsHost.FlushData()
    {
        TrySaveSettings();
        _providers.Flush();
    }

    /// <summary>Points every file of the app at the copied folder; the log follows <see cref="DataPaths.Current"/> by itself.</summary>
    void ISettingsHost.UseDataFolder(DataPaths paths)
    {
        _store.Relocate(paths.SettingsFile);
        _providers.Cache?.Relocate(paths.CacheFile);
        _myMemoryUsage.Relocate(paths.MyMemoryUsageFile);
        _profiles.Relocate(paths.ProfilesDir);
        DataPaths.Use(paths);
        Log.Write($"data folder: now {paths.Root}{(paths.IsPortable ? " (portable)" : "")}");
        TrySaveSettings();
        _providers.Flush();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    void ISettingsHost.Restart()
    {
        ReleaseInstance();
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            Log.Error("restart: " + ex.Message);
            ReacquireInstance();
            _notifier.Feedback(NoticeCategory.Error, Loc.F("Notice.RestartFailed", ex.Message));
            return;
        }
        ExitApp();
    }

    /// <summary>A new copy (a restart, an update) needs the hotkeys and the single-instance mutex: this one lets go of them before starting it.</summary>
    void ReleaseInstance()
    {
        CloseMenu();
        _hotkeys?.Dispose();
        _hotkeys = null;
        _singleInstance?.ReleaseMutex();
        _singleInstance?.Dispose();
        _singleInstance = null;
    }

    /// <summary>The new copy did not start: this one takes the mutex and the hotkeys back.</summary>
    void ReacquireInstance()
    {
        _singleInstance = new Mutex(true, InstanceMutexName, out _);
        RegisterHotkeys();
    }

    void ISettingsHost.OpenFolder(string path) => OpenFolder(path);

    // ---- General & About ----

    StartupRegistration ISettingsHost.Startup => _startup;

    void ISettingsHost.SetStartWithWindows(bool on)
    {
        _startup.SetEnabled(on);
        Log.Write("startup: " + (on ? "starts with Windows" : "no longer starts with Windows"));
        _settings.General.StartWithWindows = on;
        TrySaveSettings();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    IReadOnlyList<string> ISettingsHost.OcrLanguages
    {
        get
        {
            try
            {
                return WindowsOcrEngine.AvailableLanguages().Select(l => l.Tag).ToList();
            }
            catch (Exception ex)
            {
                Log.Warn("ocr languages: " + ex.Message);
                return [];
            }
        }
    }

    void ISettingsHost.ApplyLanguage(string setting) => Loc.Instance.SetLanguage(setting);

    // ---- history ----

    IReadOnlyList<SubtitleRecord> ISettingsHost.HistoryRecords(int lines) => _presenter?.Records(lines) ?? [];
    (string Src, string Tgt) ISettingsHost.Languages => Langs();
    void ISettingsHost.ShowFix(string source, string translation) => _presenter?.ApplyFix(source, translation);

    void ISettingsHost.RemoveHistory(int id)
    {
        _presenter?.RemoveRecord(id);
        StateChanged?.Invoke(this, EventArgs.Empty); // Home counts the lines
    }

    void ISettingsHost.ClearHistory()
    {
        _presenter?.ClearHistory();
        Log.Write("history: cleared");
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    void OnExit(object sender, ExitEventArgs e)
    {
        CloseMenu(); // saves a font size still waiting
        _subtitles?.Dispose();
        _providers.Flush();
        _hotkeys?.Dispose();
        if (_tray is not null)
        {
            _tray.Visible = false;
            _tray.Dispose();
        }
        _trayIcons?.Dispose();
    }

    // ---- command-line modes used for diagnostics and automated checks ----

    async Task RunCliAsync(string[] args)
    {
        int code = 1;
        try
        {
            string outDir = args.Length > 1 ? args[1] : DataPaths.Current.Root;
            switch (args[0])
            {
                case "--selftest":
                    code = await OverlaySelfTest.RunAsync(outDir);
                    break;
                case "--translate-screen":
                    code = await TranslateScreenCliAsync(outDir);
                    break;
                case "--bench-subtitles":
                    code = await SubtitleBench.RunAsync(outDir);
                    break;
                default:
                    Console.Error.WriteLine("Unknown option " + args[0] + ". Use --selftest [dir], --translate-screen [dir] or --bench-subtitles [dir].");
                    break;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            Log.Error("cli: " + ex);
        }
        Shutdown(code);
    }

    /// <summary>Runs the capture → OCR → translate pipeline on the primary monitor and writes the results plus an annotated screenshot.</summary>
    async Task<int> TranslateScreenCliAsync(string outDir)
    {
        Directory.CreateDirectory(outDir);
        foreach (var problem in BuildServices()) Console.Error.WriteLine(problem);
        if (_ocr is null || _translator is null) return 2;

        var translator = new ScreenTranslator(() => _ocr, () => _translator, Langs, ForegroundProfile);
        var area = Forms.Screen.PrimaryScreen!.Bounds;
        var watch = Stopwatch.StartNew();
        var items = await translator.TranslateAsync(area, CancellationToken.None);
        watch.Stop();

        var lines = new List<string>
        {
            $"ocr={_ocr.LanguageTag} provider={_translator.Name} langs={Langs()} items={items.Count} elapsed={watch.ElapsedMilliseconds}ms",
        };
        lines.AddRange(items.Select(i => $"[{i.Source.Bounds.X},{i.Source.Bounds.Y} {i.Source.Bounds.Width}x{i.Source.Bounds.Height} lines={i.Source.LineCount}] {i.Source.Text}  =>  {i.Translated}"));
        File.WriteAllLines(Path.Combine(outDir, "translate_screen.txt"), lines);
        foreach (var line in lines) Console.WriteLine(line);

        using var shot = ScreenCapture.Capture(area);
        using (var g = Drawing.Graphics.FromImage(shot))
        using (var font = new Drawing.Font("Segoe UI", 12))
        using (var fill = new Drawing.SolidBrush(Drawing.Color.FromArgb(0xD8, 0x10, 0x14, 0x18)))
        {
            foreach (var item in items)
            {
                var r = item.Source.Bounds;
                r.Offset(-area.Left, -area.Top);
                var size = g.MeasureString(item.Translated, font, Math.Max(r.Width + 24, 240));
                var box = new Drawing.RectangleF(r.Left - 6, r.Top - 2, size.Width + 12, size.Height + 4);
                g.FillRectangle(fill, box);
                g.DrawString(item.Translated, font, Drawing.Brushes.White, new Drawing.RectangleF(r.Left, r.Top, size.Width, size.Height));
            }
        }
        shot.Save(Path.Combine(outDir, "translate_screen.png"), Drawing.Imaging.ImageFormat.Png);
        _providers.Flush();
        return 0;
    }
}
