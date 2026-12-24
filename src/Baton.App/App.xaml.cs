using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Baton.App.Services;
using Baton.App.ViewModels;
using Baton.App.Views;
using Baton.Core;
using Baton.Core.Integration;
using Baton.Core.Net;
using Baton.Core.Resources;

namespace Baton.App;

/// <summary>Composition root: creates the services, the main view model, the window and the notification area icon.</summary>
public partial class App : Application
{
    private readonly CancellationTokenSource _channelCts = new();
    private readonly DispatcherTimer _systemTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly WakeTimer _wakeTimer = new();
    private DownloadStore? _store;
    private DownloadService? _service;
    private Core.Grabber.GrabberService? _grabber;
    private MainViewModel? _viewModel;
    private ControlHandler? _control;
    private LocalApiServer? _api;
    private LinkActions? _linkActions;
    private ClipboardWatcher? _clipboard;
    private ToastService? _toasts;
    private TrayIcon? _tray;
    private bool _runningEndAction;
    private DispatcherTimer? _trimTimer;

    /// <summary>
    /// In the notification area the app mostly waits: a few seconds after the window hides (or after a start in the tray),
    /// memory used by the window and the startup is given back to Windows. Nothing happens if the window came back.
    /// </summary>
    private void ScheduleTrim(Window window)
    {
        _trimTimer?.Stop();
        _trimTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        _trimTimer.Tick += (_, _) =>
        {
            _trimTimer.Stop();
            if (window.IsVisible)
                return;
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            SetProcessWorkingSetSize(self.Handle, -1, -1);
        };
        _trimTimer.Start();
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, nint minimum, nint maximum);

    /// <summary>Database and settings; BATON_DATA points the app at another folder (and sandboxes it), for tests.</summary>
    public static string DataDirectory => AppEnvironment.DataDirectory;

    /// <summary>Why DownloadManager's data could not be copied this time (the app then works on the old folder), if it failed.</summary>
    public string? MigrationError { get; init; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Log.Configure(Path.Combine(DataDirectory, "logs"));
        Log.Info("app", $"start {AppVersion} {string.Join(' ', e.Args)}");
        DispatcherUnhandledException += OnUnhandledException;
        // Errors on other threads cannot be shown as they happen: they are logged, and a crash leaves its details there.
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error("task", "unobserved", args.Exception.GetBaseException());
            args.SetObserved();
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log.Error("crash", "unhandled", args.ExceptionObject as Exception);

        var databasePath = Path.Combine(DataDirectory, "downloads.db");
        var firstRun = Core.Setup.FirstRun.IsNeeded(databasePath);
        _store = new DownloadStore(databasePath);
        _service = new DownloadService(_store) { RecycleBin = new Core.Platform.WindowsRecycleBin() };
        var service = _service;

        Localizer.Apply(service.Settings.Language);
        var themes = new ThemeService(this);
        themes.Apply(service.Settings.Theme);

        _toasts = new ToastService(DataDirectory);
        _toasts.Register();
        service.DownloadCompleted += snapshot =>
        {
            if (!service.Settings.NotifyOnCompletion)
                return;
            // The portable copy has no notification identity in the registry: the notification area icon tells instead.
            if (AppEnvironment.IsPortable)
                Dispatcher.InvokeAsync(() => _tray?.ShowHint(Strings.ToastCompletedTitle + ": " + snapshot.DisplayName));
            else
                _toasts.ShowCompleted(snapshot);
        };
        service.CompletedCleared += ids => _toasts.Remove(ids);

        var shell = new ShellService();
        // A rule asked to show a finished file or open it; Baton has already checked that opening is safe.
        service.RuleFileActionRequested += request => Dispatcher.InvokeAsync(() =>
        {
            try
            {
                if (request.Open)
                    shell.OpenFile(request.Path);
                if (request.ShowInFolder)
                    shell.Reveal(request.Path, Path.GetDirectoryName(request.Path) ?? "");
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
            {
                Log.Warning("rules", "could not open or show the file: " + ex.GetType().Name);
            }
        });
        var dialogs = new DialogService(() => service, shell);
        _grabber = new Core.Grabber.GrabberService(service, _store);
        service.ResumePendingChecks(); // now that the notifications and the grabber listen
        _viewModel = new MainViewModel(service, _store, dialogs, shell, new StartupService(), new GrabberUi(_grabber, service, dialogs, shell));
        // A duplicate found by the server's answer: a notification with buttons; the dialog stays as the fallback when notifications are off.
        _viewModel.NotifyDuplicate = notice => _toasts.ShowDuplicate(notice);
        _control = new ControlHandler(service, () => Elevation.Effective(service.Settings.McpLevel, Elevation.IsElevated), () => Elevation.Effective(service.Settings.ApiLevel, Elevation.IsElevated), path => shell.OpenFile(path), AppVersion);
        _api = new LocalApiServer(service, _control);
        _viewModel.ApiStatus = () => _api.IsRunning ? string.Format(CultureInfo.CurrentCulture, Strings.SettingsApiRunning, _api.Port)
            : _api.StartError == "port-in-use" ? string.Format(CultureInfo.CurrentCulture, Strings.SettingsApiPortBusy, service.Settings.ApiPort)
            : _api.StartError is not null ? Strings.SettingsApiFailed : null;
        _linkActions = new LinkActions(service, _toasts.Links, _toasts.Offers, path => Dispatcher.InvokeAsync(() => shell.OpenFile(path)),
            url => Dispatcher.InvokeAsync(() => _viewModel?.OfferFromClipboard(url)),
            host =>
            {
                var settings = service.Settings;
                settings.ClipboardIgnoredHosts = ClipboardLinks.WithIgnored(settings.ClipboardIgnoredHosts, host);
                service.UpdateSettings(settings);
            });
        // A download the server's answer showed to be a file already there waits for the user's choice (never more than one dialog at a time).
        service.DuplicateFound += notice => Dispatcher.InvokeAsync(() => _viewModel?.ReceiveDuplicate(notice));
        // "Skip" remembered: the download is dropped, and a quiet hint says which one and why.
        service.DuplicateSkipped += notice => Dispatcher.InvokeAsync(() => _tray?.ShowHint(string.Format(CultureInfo.CurrentCulture,
            Strings.DuplicateSkippedHint, Path.GetFileName(notice.Match.ExistingPath), notice.FileName)));
        var portableHost = service.Settings.PortableBrowserHost;
        _viewModel.SettingsSaved += settings =>
        {
            ApplyApi(settings);
            themes.Apply(settings.Theme);
            _clipboard?.Apply(settings.MonitorClipboard);
            if (Localizer.Apply(settings.Language))
                _viewModel.OnLanguageChanged();
            // Only a change of the check box counts as the user's answer.
            if (AppEnvironment.IsPortable && settings.PortableBrowserHost is { } allowed && allowed != portableHost)
            {
                portableHost = allowed;
                ApplyPortableHost(allowed, chosenNow: true);
            }
        };

        var window = new MainWindow(_viewModel, service.ShutdownAsync, () => service.Settings.CloseToTray && _tray is not null);
        MainWindow = window;
        _tray = new TrayIcon(service, () => window.BringToFront(), window.ExitApp, current => dialogs.AskSpeedLimit(current));
        _clipboard = new ClipboardWatcher(_tray, service, _toasts, url => Dispatcher.InvokeAsync(() => _viewModel?.OfferFromClipboard(url)));
        _clipboard.Apply(service.Settings.MonitorClipboard);
        ApplyApi(service.Settings);
        var hintShown = false;
        window.HiddenToTray += () =>
        {
            ScheduleTrim(window);
            if (hintShown)
                return;
            hintShown = true;
            _tray.ShowHint(Strings.TrayHiddenHint);
        };

        // End actions: a cancellable countdown, then the action (simulated when BATON_SIMULATE_POWER=1).
        IPowerController power = SimulatedPower.IsRequested
            ? new SimulatedPower(Path.Combine(DataDirectory, "simulated-power.log"))
            : new WindowsPower();
        service.QueueFinished += queue => Dispatcher.InvokeAsync(() => RunEndAction(queue, dialogs, power, window));

        // A server or proxy wants a login, or an FTPS server shows a certificate Windows does not trust: ask the user.
        service.LoginRequired += request => Dispatcher.InvokeAsync(() => AskLogin(request, dialogs));
        service.Certificates.Ask = question => Dispatcher.InvokeAsync(() => dialogs.AskCertificate(question)).Task;

        // A project run by its schedule says how it went, from the notification area.
        _grabber.RunFinished += run =>
        {
            if (run.Automatic && run.Result is { } result)
                Dispatcher.InvokeAsync(() => _tray?.ShowHint(string.Format(CultureInfo.CurrentCulture, Strings.GrabberAutoFinished, run.Project.Name,
                    Core.Grabber.GrabberService.Summary(result))));
        };

        _systemTimer.Tick += (_, _) => UpdateSystemState();
        _systemTimer.Start();
        UpdateSystemState();

        if (firstRun)
            RunFirstRun(service, dialogs, shell, themes);
        else
            _ = OfferAfterUpgradeAsync(service, dialogs, window);

        var startHidden = e.Args.Contains(Core.Platform.SystemRegistration.TrayArgument);
        var fromBrowser = e.Args.Contains(BrowserIntegration.BackgroundArgument);
        if (!startHidden)
        {
            if (fromBrowser)
            {
                window.ShowActivated = false;
                window.WindowState = WindowState.Minimized;
            }
            window.Show();
        }
        else
        {
            ScheduleTrim(window);
        }

        var updates = new UpdateService(service, dialogs, window.ExitApp);
        _viewModel.Updates = updates;
        if (e.Args.Contains(Core.Updates.UpdateInstaller.UpdatedArgument))
        {
            // Up and running: the previous version, waiting as a watcher, may stop.
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, UpdateService.MarkStarted);
            if (e.Args.Contains(UpdateService.RolledBackArgument))
                Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => dialogs.ShowError(AppFlavor.IsLite ? Strings.UpdateRolledBackLite : Strings.UpdateRolledBack, Strings.UpdateTitle));
            else // once committed: an update made by 1.3.2 or earlier left the extension next to the program at its old version
                Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => updates.RepairExtensionAsync(service.Settings.UpdateUrl, interactive: false));
        }
        else if (service.Settings.UpdateCheckEnabled)
        {
            // Not at the very start, which belongs to the downloads; silent unless a newer version exists.
            _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => Dispatcher.InvokeAsync(() => updates.CheckAsync(service.Settings.UpdateUrl, interactive: false)),
                TaskScheduler.Default);
        }

        if (AppEnvironment.IsPortable)
        {
            // Nothing in the registry but the browsers' host, and only once the user agreed.
            if (service.Settings.PortableBrowserHost is null)
                Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => AskPortableHost(service, dialogs));
            else
                ApplyPortableHost(service.Settings.PortableBrowserHost == true);
        }
        else
        {
            BrowserIntegration.Register(DataDirectory);
            RepairStartEntry();
            UpdateInstalledVersion();
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, LegacyCleanup.Start); // once up: after the start mark
        }
        if (MigrationError is { } migrationError)
        {
            Log.Error("migration", $"DownloadManager's data not copied, using {DataDirectory}: {migrationError}");
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => dialogs.ShowError(
                string.Format(CultureInfo.CurrentCulture, Strings.MigrationFailed, DataDirectory, migrationError), Strings.AppName));
        }
        _ = AppChannel.ServeAsync(AppEnvironment.PipeName, OnChannelMessage, _channelCts.Token);
    }

    /// <summary>When the extension last said hello (its popup or its connection page), for the first-run check.</summary>
    private static DateTime? LastExtensionContactUtc { get; set; }

    private static void RunFirstRun(DownloadService service, IDialogService dialogs, IShellService shell, ThemeService themes)
    {
        var wizard = new FirstRunViewModel(dialogs, shell, service.Categories, Core.Setup.BrowserDetector.Detect(),
            AppContext.BaseDirectory, () => LastExtensionContactUtc, AppEnvironment.IsPortable ? Environment.ProcessPath : null);
        var settings = service.Settings;
        settings.DesktopRelocationAsked = true; // a new installation never starts on the Desktop
        service.UpdateSettings(settings);
        if (dialogs.ShowFirstRun(wizard) is not { } choices)
        {
            // Skipped: a new installation still starts with everything in one folder.
            settings.CategorySubfolders = false;
            settings.CategoryModeAsked = true;
            service.UpdateSettings(settings);
            return;
        }
        Core.Setup.FirstRun.Apply(service, choices);
        themes.Apply(choices.Theme);
        if (wizard.StartWithWindows)
            new StartupService().Set(true);
        Log.Info("app", "first run completed");
    }

    private static async Task OfferAfterUpgradeAsync(DownloadService service, IDialogService dialogs, MainWindow window)
    {
        await OfferDesktopRelocationAsync(service, dialogs);
        if (service.Settings.CategoryModeAsked)
            return;
        // Never at logon behind a hidden window: the notice waits until the window is first shown.
        if (window.IsVisible)
            OfferCategoryMode(service, dialogs);
        else
            window.IsVisibleChanged += OnFirstVisible;

        void OnFirstVisible(object? sender, DependencyPropertyChangedEventArgs e)
        {
            if (e.NewValue is not true)
                return;
            window.IsVisibleChanged -= OnFirstVisible;
            window.Dispatcher.BeginInvoke(() => OfferCategoryMode(service, dialogs), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }
    }

    /// <summary>1.4: one folder or a subfolder per type was never asked of existing users; asked once, the current choice preselected.</summary>
    private static void OfferCategoryMode(DownloadService service, IDialogService dialogs)
    {
        var settings = service.Settings;
        if (settings.CategoryModeAsked)
            return;
        var one = System.IO.Path.Combine(settings.DownloadFolder, "file.ext");
        var sub = System.IO.Path.Combine(settings.DownloadFolder, service.Categories.FirstOrDefault(c => !c.IsGeneral)?.Folder ?? "", "file.ext");
        var current = settings.CategorySubfolders ? Strings.CategoryModeNoticeCurrentSub : Strings.CategoryModeNoticeCurrentOne;
        var answer = dialogs.Choose(string.Format(CultureInfo.CurrentCulture, Strings.CategoryModeNoticeText, one, sub, current), Strings.CategoryModeNoticeTitle,
            Strings.CategoryModeButtonOne, Strings.CategoryModeButtonSub, settings.CategorySubfolders ? Answer.No : Answer.Yes);
        if (answer != Answer.Cancel) // closing the window keeps what is there
            settings.CategorySubfolders = answer == Answer.No;
        settings.CategoryModeAsked = true;
        service.UpdateSettings(settings);
    }

    /// <summary>
    /// Earlier versions could keep downloads on the Desktop: proposed once, the folders move only on "Yes", and the files
    /// already downloaded only after a second, separate "Yes".
    /// </summary>
    private static async Task OfferDesktopRelocationAsync(DownloadService service, IDialogService dialogs)
    {
        var settings = service.Settings;
        if (settings.DesktopRelocationAsked)
            return;
        var plan = Core.Setup.DesktopRelocation.Plan(settings, service.Categories, service.ExportRecords(), Core.Setup.DesktopRelocation.DesktopFolders(),
            Core.Setup.DesktopRelocation.DefaultTarget);
        if (plan.IsEmpty)
            return;
        var folders = string.Join(Environment.NewLine, plan.Folders.Select(f =>
            $"• {(f.Name.Length > 0 ? f.Name : Strings.RelocationDownloadFolder)}: {f.From} → {f.To}"));
        var answer = dialogs.Ask(string.Format(CultureInfo.CurrentCulture, Strings.RelocationQuestion, folders), Strings.RelocationTitle);
        settings.DesktopRelocationAsked = true;
        service.UpdateSettings(settings);
        if (answer != Answer.Yes)
            return;
        var moveFiles = plan.Files.Count > 0
            && dialogs.Ask(string.Format(CultureInfo.CurrentCulture, Strings.RelocationMoveFiles, plan.Files.Count), Strings.RelocationTitle) == Answer.Yes;
        // In the background: moving many files to another drive takes a while, and the window must stay responsive.
        var result = await Task.Run(() => service.ApplyRelocation(plan, moveFiles));
        var message = string.Format(CultureInfo.CurrentCulture, Strings.RelocationDone, result.FilesMoved);
        if (result.Problems.Count > 0)
            message += Environment.NewLine + Environment.NewLine + string.Join(Environment.NewLine, result.Problems.Take(10));
        dialogs.Inform(message, Strings.RelocationTitle);
    }

    private readonly Dictionary<string, List<LoginRequest>> _waitingForLogin = [];

    /// <summary>
    /// One dialog per server: downloads that ask while it is open wait for the same answer instead of opening
    /// a dialog each.
    /// </summary>
    private void AskLogin(LoginRequest request, IDialogService dialogs)
    {
        var key = $"{request.IsProxy}|{request.Target.Host}:{request.Target.Port}";
        if (_waitingForLogin.TryGetValue(key, out var waiting))
        {
            waiting.Add(request);
            return;
        }
        _waitingForLogin[key] = waiting = [request];
        try
        {
            if (dialogs.AskLogin(request) is not { } answer || _service is null)
                return;
            _service.ProvideLogin(request, answer.Username, answer.Password, answer.Remember);
            foreach (var other in waiting.Skip(1))
                _service.Start(other.DownloadId, discardChangedData: false);
        }
        finally
        {
            _waitingForLogin.Remove(key);
        }
    }

    /// <summary>The portable copy's one question: may it register itself as the browsers' native messaging host?</summary>
    private static void AskPortableHost(DownloadService service, IDialogService dialogs)
    {
        var answer = dialogs.Ask(string.Format(CultureInfo.CurrentCulture, Strings.PortableHostQuestion, DataDirectory), Strings.AppName);
        if (answer == Answer.Cancel)
            return; // asked again at the next start
        var settings = service.Settings;
        settings.PortableBrowserHost = answer == Answer.Yes;
        service.UpdateSettings(settings);
        ApplyPortableHost(answer == Answer.Yes, chosenNow: true);
    }

    /// <summary>Registers this portable copy as the browsers' host, or removes the registration that points to it.</summary>
    /// <param name="chosenNow">
    /// The user just chose it. At a start, a host that another copy still on the disk holds (an installed Baton) stays with
    /// it: only the user's choice takes it over, so two copies never keep taking it from each other.
    /// </param>
    private static void ApplyPortableHost(bool allowed, bool chosenNow = false)
    {
        // Writes to the host keys are let through for this change only; the rest of the time the copy writes nothing.
        using var _ = Core.Platform.PortableUserRegistry.Allow(AppEnvironment.Registry, browserHost: true);
        try
        {
            if (!allowed)
                AppEnvironment.Registration.Unregister(browserHostOnly: true);
            else if (chosenNow || !AppEnvironment.Registration.BrowserHostHeldByAnother)
                BrowserIntegration.Register(DataDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.Error("portable", "cannot change the browser host", ex);
        }
    }

    /// <summary>After the program replaced itself with an update, "Installed apps" shows the new version.</summary>
    private static void UpdateInstalledVersion()
    {
        try
        {
            AppEnvironment.Registration.UpdateInstalledVersion(AppVersion);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Log.Error("setup", "cannot update the installed version", ex);
        }
    }

    /// <summary>One start entry at most, pointing at this executable (only if the user turned it on).</summary>
    private static void RepairStartEntry()
    {
        try
        {
            AppEnvironment.Registration.RepairStartEntry();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
        }
    }

    /// <summary>Starts, restarts or stops the local API to match the settings; a port in use only costs a hint, never the app.</summary>
    private void ApplyApi(AppSettings settings)
    {
        if (_api is null)
            return;
        if (Elevation.Effective(settings.ApiLevel, Elevation.IsElevated) == AutomationLevel.Off || settings.ApiToken.Length == 0)
        {
            _api.Stop();
            return;
        }
        if (_api.IsRunning && _api.Port == settings.ApiPort)
            return;
        if (!_api.Start(settings.ApiPort))
            _tray?.ShowHint(_viewModel?.ApiStatus?.Invoke() ?? Strings.SettingsApiFailed);
    }

    /// <summary>
    /// Windows is logging off or shutting down: it gives the app only a moment, and the progress of the running downloads is saved
    /// less often than it used to be, so save it now (stop them, which checkpoints each one) within about 5 seconds.
    /// </summary>
    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        base.OnSessionEnding(e);
        try
        {
            _service?.ShutdownAsync().Wait(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) when (ex is AggregateException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            // The session ends anyway; what was saved at the last checkpoint is what resumes.
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _api?.Dispose();
        _control?.FlushLog();
        _channelCts.Cancel();
        _systemTimer.Stop();
        // Running grabber projects stop; what they found so far is saved.
        _grabber?.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
        _clipboard?.Dispose();
        _tray?.Dispose();
        _wakeTimer.Dispose();
        _store?.Dispose();
        base.OnExit(e);
    }

    private async void RunEndAction(DownloadQueue queue, IDialogService dialogs, IPowerController power, MainWindow window)
    {
        if (queue.EndAction == EndAction.None || _runningEndAction || _service is null)
            return;
        _runningEndAction = true;
        // A queue an agent (API or MCP) started must not switch the PC off on its own: that takes a click.
        var needsClick = _service.TakeAgentStart(queue.Id);
        try
        {
            var runner = new EndActionRunner(
                power,
                (action, length) => Task.FromResult(dialogs.ShowCountdown(action, queue.DisplayName, length, needsClick)),
                _service.ShutdownAsync,
                window.ExitApp);
            if (await runner.RunAsync(queue.EndAction) && queue.EndAction == EndAction.Shutdown)
            {
                // Still running a minute later: the shutdown was cancelled (or simulated), so the queues carry on.
                await Task.Delay(TimeSpan.FromMinutes(1));
                _service.ResumeAfterShutdown();
            }
        }
        finally
        {
            _runningEndAction = false;
        }
    }

    /// <summary>Tooltip of the notification area icon, and the wake timer for the next scheduled start.</summary>
    private void UpdateSystemState()
    {
        if (_service is null || _viewModel is null)
            return;
        var snapshots = _service.GetSnapshots();
        var statuses = _service.GetQueueStatuses();
        _tray?.SetStatus(string.Format(CultureInfo.CurrentCulture, Strings.TrayStatus,
            snapshots.Count(s => s.Status == DownloadStatus.Downloading),
            statuses.Count(s => s.State == QueueState.Running),
            TrayIcon.LimitText(_service.Settings.SpeedLimitKBps)));

        var wakeFor = _service.Queues
            .Where(q => q.Schedule.Enabled && q.Schedule.WakeToRun)
            .Select(q => statuses.FirstOrDefault(s => s.QueueId == q.Id)?.NextStartUtc)
            .Where(t => t is not null)
            .Min();
        _wakeTimer.Set(wakeFor);
    }

    /// <summary>Messages from the browser extension (via the native host) or from a second app launch.</summary>
    private async Task<ChannelReply> OnChannelMessage(ChannelMessage message)
    {
        // Messages were validated by the channel (known types, sizes, address schemes) before reaching here.
        // Without the handler nobody checks what an origin may do: refuse everything but the browser's own greeting.
        if (_control is null && message.Type is not (Messages.Ping or Messages.Hello))
            return new ChannelReply(false, Error: "Baton is still starting.", Code: ReplyCode.Failed);
        if (_control is not null)
        {
            // What the origin may do (the extension is always "browser"; MCP and the API stay off until their settings exist).
            if (_control.Authorize(message) is { } refused)
                return refused;
            if (message.Type == Messages.Link && _linkActions is not null)
                return await _linkActions.HandleAsync(message.Link!);
            if (ControlHandler.Handles(message))
                return await _control.HandleAsync(message);
        }
        switch (message.Type)
        {
            case Messages.Ping:
                return new ChannelReply(true);

            case Messages.Hello:
                LastExtensionContactUtc = DateTime.UtcNow;
                return new ChannelReply(true, Protocol: Messages.ProtocolVersion, AppVersion: AppVersion, ExtensionVersion: BundledExtensionVersion);

            case Messages.Activate:
                _ = Dispatcher.InvokeAsync(() => (MainWindow as MainWindow)?.BringToFront());
                return new ChannelReply(true);

            case Messages.Queues:
                // For the extension's popup: the main queue first, as in the app.
                var names = _service?.Queues.OrderByDescending(q => q.IsMain).Select(q => q.DisplayName).ToList() ?? [];
                return new ChannelReply(true, Queues: names);

            case Messages.Add when message.Download is { } download:
                // The browser gets its answer right away; the confirmation dialog does not keep it waiting.
                OnUi(closing => _viewModel?.ReceiveFromBrowser(download, closing));
                return new ChannelReply(true);

            case Messages.ProbeMedia when message.Media is { } media && _service is not null:
                try
                {
                    return new ChannelReply(true, Protocol: Messages.ProtocolVersion, Media: await _service.ProbeMediaAsync(media));
                }
                catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or IOException or TimeoutException or DownloadFailedException
                                               or AuthenticationRequiredException or FormatException or System.Xml.XmlException
                                               or OperationCanceledException or NotSupportedException or ArgumentException)
                {
                    return new ChannelReply(false, Error: string.Format(CultureInfo.CurrentCulture, Strings.MediaProbeFailed, ex.Message));
                }

            case Messages.AddMedia when message.Media is { } media:
                if (Core.Media.MediaPolicy.IsRestricted(media.Url) || Core.Media.MediaPolicy.IsRestricted(media.PageUrl))
                    return new ChannelReply(false, Error: Strings.MediaBlockedTerms);
                OnUi(closing => _viewModel?.ReceiveMedia(media, closing));
                return new ChannelReply(true);

            case Messages.Batch when message.Batch is { } batch:
                OnUi(closing => _viewModel?.ReceiveBatch(batch, closing));
                return new ChannelReply(true);

            case Messages.Grab when message.Grab is { } grab:
                OnUi(closing => _viewModel?.ReceiveGrab(grab, closing));
                return new ChannelReply(true, Protocol: Messages.ProtocolVersion);

            default:
                return new ChannelReply(false, Error: string.Format(Strings.ErrorUnknownMessage, message.Type));
        }
    }

    /// <summary>Runs on the UI thread, telling whether the app is closing (requests then wait instead of opening dialogs).</summary>
    private void OnUi(Action<bool> action) =>
        Dispatcher.InvokeAsync(() => action((MainWindow as MainWindow)?.IsClosing == true));

    /// <summary>The app's version, e.g. "1.0.0", reported to the extension's connection check.</summary>
    /// <summary>The version of the extension folder next to the program, read again at every hello (an update may have just replaced it).</summary>
    public static string? BundledExtensionVersion => Core.Updates.ExtensionPackage.VersionIn(AppContext.BaseDirectory)?.ToString(3);

    public static string AppVersion => typeof(App).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "?";

    /// <summary>
    /// Every unexpected error on the UI thread ends here: logged, and shown with its details folded and a "Copy details"
    /// button, so a problem can be reported. The app keeps running.
    /// </summary>
    private static void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Error("ui", "unexpected error", e.Exception);
        e.Handled = true;
        try
        {
            new MessageWindow(string.Format(CultureInfo.CurrentCulture, Strings.ErrorUnexpectedText, e.Exception.Message), Strings.ErrorUnexpected,
                MessageKind.Error, [(Strings.Ok, Answer.Yes)], Answer.Yes, ErrorDetails(e.Exception))
            {
                WindowStartupLocation = WindowStartupLocation.CenterScreen,
            }.ShowDialog();
        }
        catch (InvalidOperationException)
        {
            // The error happened while the app was closing: the log has it.
        }
    }

    /// <summary>What a report needs: versions and the error with its stack, with addresses and secrets masked.</summary>
    public static string ErrorDetails(Exception exception)
    {
        var lines = new List<string>
        {
            $"Baton {AppVersion}",
            $"Windows {Environment.OSVersion.Version}, .NET {Environment.Version}",
            DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            "",
        };
        lines.AddRange(exception.ToString().Split('\n').Select(l => l.TrimEnd('\r')));
        return string.Join(Environment.NewLine, lines.Select(Log.Redact));
    }
}
