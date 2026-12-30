using System.Windows;
using Launcher.Database;
using Launcher.Database.Repositories;
using Launcher.Core.Search;
using Launcher.Core.Actions;
using Launcher.Indexer;
using Launcher.AI;
using Launcher.App.Services;

namespace Launcher.App;

public partial class App : Application
{
    private MainWindow? _mainWindow;
    private TrayIconService? _trayIconService;
    private FileIndexer? _fileIndexer;
    private Lazy<IntentClassifier>? _intentClassifier;
    private OllamaProvider? _ollamaProvider;
    private OllamaProcessService? _ollamaProcessService;
    private EventWaitHandle? _showWindowEvent;
    private CancellationTokenSource? _activationCts;
    private static Mutex? _singleInstanceMutex;
    private const string MutexName = "Local\\LAILauncher_SingleInstance_Mutex";
    private const string ShowWindowEventName = "Local\\LAILauncher_ShowWindow_Event";

    public App()
    {
        DispatcherUnhandledException += (s, e) =>
        {
            System.Diagnostics.Debug.WriteLine($"[DispatcherUnhandledException] {e.Exception}");
            e.Handled = true;
        };

        AppDomain.CurrentDomain.UnhandledException += (s, e) =>
        {
            System.Diagnostics.Debug.WriteLine($"[AppDomain UnhandledException] {e.ExceptionObject}");
        };

        TaskScheduler.UnobservedTaskException += (s, e) =>
        {
            System.Diagnostics.Debug.WriteLine($"[UnobservedTaskException] {e.Exception}");
            e.SetObserved();
        };
    }

    public void SetTrayIconVisible(bool visible)
    {
        if (_trayIconService == null) return;
        if (visible) _trayIconService.Show();
        else _trayIconService.Hide();
    }

    public void UpdateTrayHotkey(string hotkeyText)
    {
        _trayIconService?.UpdateHotkeyDisplay(hotkeyText);
    }

    public void PrepareForRestart()
    {
        try
        {
            _activationCts?.Cancel();
            _activationCts?.Dispose();
            _activationCts = null;
            _showWindowEvent?.Dispose();
            _showWindowEvent = null;
        }
        catch { }

        try
        {
            _trayIconService?.Dispose();
            _trayIconService = null;
        }
        catch { }

        try
        {
            if (_singleInstanceMutex != null)
            {
                _singleInstanceMutex.ReleaseMutex();
                _singleInstanceMutex.Dispose();
                _singleInstanceMutex = null;
            }
        }
        catch { }
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        bool isRestarting = e.Args.Any(a => string.Equals(a, "--restart", StringComparison.OrdinalIgnoreCase));
        bool createdNew = false;
        int maxAttempts = isRestarting ? 30 : 1;

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                var candidate = new Mutex(true, MutexName, out createdNew);
                if (createdNew)
                {
                    _singleInstanceMutex = candidate;
                    break;
                }
                candidate.Dispose();
            }
            catch
            {
                createdNew = true;
                break;
            }

            if (attempt + 1 < maxAttempts)
            {
                await Task.Delay(100);
            }
        }

        if (!createdNew)
        {
            try
            {
                using var existingEvent = EventWaitHandle.OpenExisting(ShowWindowEventName);
                existingEvent.Set();
            }
            catch { }

            Shutdown();
            return;
        }

        try
        {
            _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
            _activationCts = new CancellationTokenSource();
            var activationToken = _activationCts.Token;
            var waitEvent = _showWindowEvent;
            _ = Task.Run(() =>
            {
                var handles = new[] { waitEvent, activationToken.WaitHandle };
                while (!activationToken.IsCancellationRequested)
                {
                    int signaled = WaitHandle.WaitAny(handles);
                    if (signaled != 0) break;

                    Dispatcher.BeginInvoke(() => _mainWindow?.ShowLauncher());
                }
            }, activationToken);
        }
        catch { }

        Launcher.Core.Utilities.ClipboardHelper.CustomHandler = text =>
        {
            Dispatcher.Invoke(() =>
            {
                try
                {
                    Clipboard.SetText(text);
                }
                catch { }
            });
        };

        try
        {
            // Initialize default Theme Resources before UI tree instantiation
            ThemeManager.ApplyTheme(ThemeMode.Windows11);

            // 1. Initialize Database
            var connFactory = new SqliteConnectionFactory();
            var dbInit = new DatabaseInitializer(connFactory);
            dbInit.Initialize();

            // 2. Initialize Repositories
            var appRepo = new AppRepository(connFactory);
            var fileRepo = new FileRepository(connFactory);
            var historyRepo = new SearchHistoryRepository(connFactory);
            var settingsRepo = new SettingsRepository(connFactory);

            // Load all settings in one batch before instantiating UI windows
            var allSettings = await settingsRepo.GetAllAsync();
            allSettings.TryGetValue("AppLanguage", out var savedLang);
            LocalizationService.SetLanguage(savedLang ?? LocalizationService.Vietnamese);

            // 3. Initialize Indexers (and ONNX Classifier lazily when disabled)
            var appIndexer = new AppIndexer(appRepo);
            var fileIndexer = new FileIndexer(fileRepo);
            _fileIndexer = fileIndexer;

            allSettings.TryGetValue("AIEnableIntentClassifier", out var enableIntentStr);
            bool enableIntentClassifier = string.IsNullOrWhiteSpace(enableIntentStr) || !bool.TryParse(enableIntentStr, out var eic) || eic;
            var lazyClassifier = new Lazy<IntentClassifier>(() => new IntentClassifier(), LazyThreadSafetyMode.ExecutionAndPublication);
            _intentClassifier = lazyClassifier;

            var appInitTask = Task.Run(async () =>
            {
                try { await appIndexer.InitializeAsync(); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"AppIndexer init failed: {ex.Message}"); }
            });

            var fileInitTask = Task.Run(async () =>
            {
                try { await fileIndexer.InitializeAsync(); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"FileIndexer init failed: {ex.Message}"); }
            });

            if (enableIntentClassifier)
            {
                var classifierTask = Task.Run(() => _ = lazyClassifier.Value);
                await Task.WhenAll(appInitTask, fileInitTask, classifierTask);
            }
            else
            {
                await Task.WhenAll(appInitTask, fileInitTask);
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    var apps = await appRepo.GetAllAsync();
                    IconExtractor.PreCache(apps.Select(a => a.Path));
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Icon pre-cache failed: {ex.Message}");
                }
            });

            // 4. Initialize Core Pipeline & Ranking
            var rankingEngine = new RankingEngine(historyRepo);
            var pipeline = new QueryPipeline(rankingEngine);
            pipeline.RegisterProvider(appIndexer);
            pipeline.RegisterProvider(fileIndexer);

            var sysPlugin = new Launcher.Core.Plugins.SystemCommandsPlugin();
            var settingsPlugin = new Launcher.Core.Plugins.WindowsSettingsPlugin();
            var webSearchPlugin = new Launcher.Core.Plugins.WebSearchPlugin();
            var bookmarksPlugin = new Launcher.Core.Plugins.BookmarksPlugin();
            var processKillerPlugin = new Launcher.Core.Plugins.ProcessKillerPlugin();

            pipeline.RegisterProvider(sysPlugin);
            pipeline.RegisterProvider(settingsPlugin);
            pipeline.RegisterProvider(webSearchPlugin);
            pipeline.RegisterProvider(bookmarksPlugin);
            pipeline.RegisterProvider(processKillerPlugin);

            _ = Task.Run(async () =>
            {
                try
                {
                    await bookmarksPlugin.RefreshBookmarksAsync();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Bookmarks pre-scan failed: {ex.Message}");
                }
            });

            var actionRunner = new ActionRunner(historyRepo, appRepo);
            actionRunner.AppLaunched += appIndexer.NotifyAppLaunched;

            // 5. Initialize AI components
            allSettings.TryGetValue("AIOllamaEndpoint", out var savedAiEndpoint);
            allSettings.TryGetValue("AIOllamaModel", out var savedAiModel);

            var ollamaProvider = new OllamaProvider(
                endpoint: !string.IsNullOrWhiteSpace(savedAiEndpoint) ? savedAiEndpoint : "http://localhost:11434",
                defaultModel: !string.IsNullOrWhiteSpace(savedAiModel) ? savedAiModel : "llama3.2:1b"
            );
            _ollamaProvider = ollamaProvider;
            var ollamaProcessService = new OllamaProcessService(ollamaProvider);
            _ollamaProcessService = ollamaProcessService;

            var aiPlugin = new AIPlugin(ollamaProvider, lazyClassifier)
            {
                EnableIntentClassifier = enableIntentClassifier,
                GetClipboardText = () =>
                {
                    try { return Clipboard.GetText(); }
                    catch { return string.Empty; }
                },
                ShowNotice = msg =>
                {
                    MessageBox.Show(msg, "Local AI Assistant", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            };

            pipeline.RegisterProvider(aiPlugin);

            // 6. Launch Main Window
            _mainWindow = new MainWindow(
                pipeline,
                actionRunner,
                settingsRepo,
                ollamaProvider,
                aiPlugin,
                ollamaProcessService,
                appIndexer,
                fileIndexer,
                appRepo,
                fileRepo);
            MainWindow = _mainWindow;

            fileIndexer.OnRequestOpenAiWithFile = (prompt, model) =>
            {
                _mainWindow?.Dispatcher.Invoke(() =>
                {
                    _mainWindow.OpenAiStreamingWindow(prompt, model);
                });
            };

            // 7. System Tray Icon Setup
            _trayIconService = new TrayIconService(
                onToggleLauncher: () => _mainWindow?.ToggleVisibility(),
                onOpenSettings: () => _mainWindow?.OpenSettingsWindow(),
                onOpenProcesses: () => _mainWindow?.OpenWithQuery("trinh chay ngam"),
                onSwitchLanguage: async () =>
                {
                    var next = LocalizationService.CurrentLanguage == LocalizationService.English
                        ? LocalizationService.Vietnamese
                        : LocalizationService.English;
                    LocalizationService.SetLanguage(next);
                    await settingsRepo.SetAsync("AppLanguage", next);
                },
                onExit: () => Shutdown());

            allSettings.TryGetValue("AppShowTrayIcon", out var showTrayStr);
            bool showTray = string.IsNullOrWhiteSpace(showTrayStr) || (bool.TryParse(showTrayStr, out var st) && st);
            if (showTray)
            {
                _trayIconService.Show();
            }

            _mainWindow.Show();

            allSettings.TryGetValue("AIOllamaStartWithApp", out var startOllamaWithApp);
            if (bool.TryParse(startOllamaWithApp, out var shouldStartOllama) && shouldStartOllama)
            {
                _ = Task.Run(async () =>
                {
                    var result = await ollamaProcessService.StartAsync();
                    System.Diagnostics.Debug.WriteLine($"Ollama startup: {result.Message}");
                });
            }
        }
        catch (Exception fatalEx)
        {
            System.Diagnostics.Debug.WriteLine($"[Fatal Startup Error] {fatalEx}");
            MessageBox.Show($"Startup Error: {fatalEx.Message}", "LAILauncher Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _activationCts?.Cancel();
            _activationCts?.Dispose();
            _showWindowEvent?.Dispose();
        }
        catch { }

        try { _fileIndexer?.Dispose(); } catch { }
        try
        {
            if (_intentClassifier?.IsValueCreated == true)
            {
                _intentClassifier.Value.Dispose();
            }
        }
        catch { }
        try { _ollamaProcessService?.Dispose(); } catch { }
        try { _ollamaProvider?.Dispose(); } catch { }

        try
        {
            _trayIconService?.Dispose();
        }
        catch { }

        try
        {
            _singleInstanceMutex?.ReleaseMutex();
            _singleInstanceMutex?.Dispose();
        }
        catch { }

        base.OnExit(e);
    }
}
