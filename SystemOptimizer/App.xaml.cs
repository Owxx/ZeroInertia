using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SystemOptimizer.Core;

namespace SystemOptimizer
{
    public partial class App : Application
    {
        [DllImport("kernel32.dll")]
        private static extern bool AttachConsole(int dwProcessId);

        [DllImport("kernel32.dll")]
        private static extern bool FreeConsole();

        private const int ATTACH_PARENT_PROCESS = -1;
        private static readonly TimeSpan RestartWait = TimeSpan.FromSeconds(15);
        private static readonly object LogGate = new();

        private SingleInstance? _singleInstance;

        /// <summary>Raised on the UI thread when the user starts the app again while this copy is running.</summary>
        public static event Action? ShowRequested;

        private static string GetLogFilePath(string fileName)
        {
            string dir = Path.Combine(SystemOptimizer.Core.AppPaths.RoamingData, "logs");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, fileName);
        }

        internal static void AppendBoundedLog(string fileName, string line, long maxBytes = 512 * 1024)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                throw new ArgumentException("Log file name or path is required.", nameof(fileName));
            if (maxBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxBytes), "maxBytes must be positive.");

            string path = Path.IsPathRooted(fileName) ? fileName : GetLogFilePath(fileName);
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string payload = line ?? string.Empty;
            int incomingBytes = Encoding.UTF8.GetByteCount(payload);

            lock (LogGate)
            {
                if (File.Exists(path))
                {
                    long currentBytes = new FileInfo(path).Length;
                    if (currentBytes > 0 && (currentBytes >= maxBytes || currentBytes + incomingBytes > maxBytes))
                    {
                        File.Move(path, path + ".previous", overwrite: true);
                    }
                }
                File.AppendAllText(path, payload, Encoding.UTF8);
            }
        }

        /// <summary>
        /// Writes UTF-8 to pipes and consoles. Returns the console encoding to put back afterwards, because the console
        /// belongs to the terminal that started this process.
        /// </summary>
        private static Encoding? UseUtf8Output()
        {
            try
            {
                var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                Encoding? original = null;
                if (!Console.IsOutputRedirected)
                {
                    original = Console.OutputEncoding;
                    Console.OutputEncoding = utf8;
                }
                if (Console.IsOutputRedirected)
                    Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true });
                if (Console.IsErrorRedirected)
                    Console.SetError(new StreamWriter(Console.OpenStandardError(), utf8) { AutoFlush = true });
                return original;
            }
            catch (IOException ex)
            {
                Debug.WriteLine($"Console encoding was left unchanged: {ex.Message}");
                return null;
            }
        }

        private static string GetSettingsFilePath()
            => Path.Combine(SystemOptimizer.Core.AppPaths.RoamingData, "settings.json");

        internal static bool ResolveInitialHighContrast(bool savedHighContrast, bool hasSavedSettings, bool osHighContrast)
            => savedHighContrast || (!hasSavedSettings && osHighContrast);

        internal static bool SuppressStartupForTests { get; set; }

        protected override async void OnStartup(StartupEventArgs e)
        {
            if (SuppressStartupForTests)
                return;

            var args = e.Args ?? [];
            bool restarted = args.Length == 1 && args[0] == ElevationManager.RestartedArgument;
            if (restarted) args = [];

            this.DispatcherUnhandledException += (s, ev) =>
            {
                try { AppendBoundedLog("error.log", $"[{DateTime.Now:O}] UI: {ev.Exception}\n"); }
                catch (Exception logEx) { Debug.WriteLine(logEx); }
                try
                {
                    if (MainWindow != null && MainWindow.IsLoaded)
                        Components.ReportDialog.ShowDialog("Unexpected Error", ev.Exception.Message);
                    else
                        MessageBox.Show(ev.Exception.Message, $"{AppVersion.ProductName} Error", MessageBoxButton.OK, MessageBoxImage.Error);
                }
                catch (Exception dlgEx) { Debug.WriteLine(dlgEx); }
                ev.Handled = true;
            };

            AppDomain.CurrentDomain.UnhandledException += (s, ev) =>
            {
                try { AppendBoundedLog("error.log", $"[{DateTime.Now:O}] Domain: {ev.ExceptionObject}\n"); }
                catch (Exception logEx) { Debug.WriteLine(logEx); }
            };

            TaskScheduler.UnobservedTaskException += (s, ev) =>
            {
                try { AppendBoundedLog("error.log", $"[{DateTime.Now:O}] Task: {ev.Exception}\n"); }
                catch (Exception logEx) { Debug.WriteLine(logEx); }
                ev.SetObserved();
            };

            if (args.Length > 0)
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                bool attached = AttachConsole(ATTACH_PARENT_PROCESS);
                int exitCode = 5;
                var originalEncoding = UseUtf8Output();
                if (attached && !Console.IsOutputRedirected) Console.WriteLine();

                using var cancellation = new CancellationTokenSource();
                ConsoleCancelEventHandler onCancel = (_, ev) =>
                {
                    // Let the running change finish or roll back instead of ending the process half way.
                    ev.Cancel = true;
                    cancellation.Cancel();
                };
                Console.CancelKeyPress += onCancel;
                try
                {
                    UserSettings.Load();
                    TweakRegistry.Initialize();
                    exitCode = await Core.RegistryOperations.PilotCommandLine.RunAsync(args, TweakRegistry.RegisteredTweaks, Console.WriteLine, cancellation.Token);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Error: {ex.Message}");
                }
                finally
                {
                    Console.CancelKeyPress -= onCancel;
                    Console.Out.Flush();
                    Console.Error.Flush();
                    if (originalEncoding != null) Console.OutputEncoding = originalEncoding;
                    if (attached) FreeConsole();
                }

                Shutdown(exitCode);
                return;
            }

            try
            {
                _singleInstance = SingleInstance.TryAcquire(SingleInstance.DefaultName, restarted ? RestartWait : TimeSpan.Zero);
                if (_singleInstance == null)
                {
                    if (!SingleInstance.SignalExisting(SingleInstance.DefaultName))
                    {
                        MessageBox.Show(
                            $"{AppVersion.ProductName} is already running. Check the taskbar or system notification tray to open it.",
                            AppVersion.ProductName,
                            MessageBoxButton.OK,
                            MessageBoxImage.Information);
                    }
                    Shutdown(0);
                    return;
                }

                // Declining the Windows prompt still opens the app, without administrator rights.
                if (ElevationManager.ShouldElevateAtStart(restarted, ElevationManager.IsElevated(), ElevationManager.IsUnelevatedAdministrator()) &&
                    ElevationManager.RestartElevated())
                {
                    return;
                }

                UserSettings.Load();
                bool hasSavedSettings = File.Exists(GetSettingsFilePath());
                if (ResolveInitialHighContrast(UserSettings.Current.HighContrastEnabled, hasSavedSettings, SystemParameters.HighContrast))
                {
                    UserSettings.Current.HighContrastEnabled = true;
                }
                ApplyTheme(UserSettings.Current.HighContrastEnabled);
                AppendBoundedLog("startup.log", $"[{DateTime.Now:O}] Starting {AppVersion.ProductName} {AppVersion.Tag}... Elevated: {ElevationManager.IsElevated()}\n");
                base.OnStartup(e);
                MainWindow = new MainWindow();
                MainWindow.Show();
                _singleInstance.ListenForShowRequests(() => Dispatcher.BeginInvoke(() => ShowRequested?.Invoke()));
            }
            catch (Exception ex)
            {
                try { AppendBoundedLog("error.log", $"[{DateTime.Now:O}] Fatal startup error: {ex}\n"); }
                catch (Exception logEx) { Debug.WriteLine(logEx); }
                try { MessageBox.Show($"{AppVersion.ProductName} failed to start:\n{ex.Message}", "Startup Error", MessageBoxButton.OK, MessageBoxImage.Error); }
                catch (Exception msgEx) { Debug.WriteLine(msgEx); }
                Shutdown(1);
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _singleInstance?.Dispose();
            _singleInstance = null;
            base.OnExit(e);
        }

        public void ApplyTheme(bool highContrast)
        {
            for (int i = this.Resources.MergedDictionaries.Count - 1; i >= 0; i--)
            {
                var src = this.Resources.MergedDictionaries[i].Source?.OriginalString ?? "";
                if (src.Contains("HighContrast.xaml", StringComparison.OrdinalIgnoreCase))
                {
                    this.Resources.MergedDictionaries.RemoveAt(i);
                }
            }

            if (highContrast)
            {
                this.Resources.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/ZeroInertia;component/Theme/HighContrast.xaml", UriKind.Absolute)
                });
            }

            if (Dispatcher.CheckAccess())
            {
                if (MainWindow is MainWindow mw)
                {
                    mw.RefreshTheme();
                }
            }
            else if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            {
                Dispatcher.Invoke(() =>
                {
                    if (MainWindow is MainWindow mw)
                    {
                        mw.RefreshTheme();
                    }
                });
            }
        }
    }
}
