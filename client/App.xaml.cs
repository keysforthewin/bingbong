using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace bingbong
{
    public partial class App : Application
    {
        /// <summary>Command-line flag used by the "launch at startup" Run key: start hidden in the tray.</summary>
        public const string MinimizedArg = "--minimized";
        /// <summary>Passed by the auto-updater to the freshly installed exe.</summary>
        public const string AfterUpdateArg = "--after-update";

        private const string MutexName = @"Local\bingbong-single-instance";
        private const string ShowEventName = @"Local\bingbong-show-window";
        private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(20);

        private static readonly string ErrorLogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "bingbong", "error.log");

        private Mutex? _instanceMutex;
        private EventWaitHandle? _showEvent;
        private int _reportingFatal;

        /// <summary>What startup is doing right now; reported if startup hangs or fails.</summary>
        public static volatile string StartupStep = "starting";

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += (s, ev) =>
                ReportFatal("bingbong crashed", ev.ExceptionObject as Exception);
            TaskScheduler.UnobservedTaskException += (s, ev) =>
            {
                WriteErrorLog("Unobserved task exception", ev.Exception);
                ev.SetObserved();
            };

            // Only one copy runs. A second launch asks the first to show its window and exits,
            // instead of silently adding another hidden tray icon.
            _instanceMutex = new Mutex(true, MutexName, out bool isFirst);
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            if (!isFirst)
            {
                // Started by the auto-updater, the old version is still shutting down, so just wait
                // for it. Otherwise ask the running copy to show itself, then wait briefly in case it
                // is actually exiting (e.g. an older updater that doesn't pass AfterUpdateArg).
                bool afterUpdate = HasArg(e, AfterUpdateArg);
                if (!afterUpdate) _showEvent.Set();
                try { isFirst = _instanceMutex.WaitOne(TimeSpan.FromSeconds(afterUpdate ? 30 : 5)); }
                catch (AbandonedMutexException) { isFirst = true; }
            }
            if (!isFirst)
            {
                Shutdown();
                return;
            }

            bool startHidden = HasArg(e, MinimizedArg) || HasArg(e, AfterUpdateArg);

            using var startupDone = new ManualResetEventSlim(false);
            StartWatchdog(startupDone);

            MainWindow window;
            try
            {
                StartupStep = "creating the main window";
                window = new MainWindow();
                MainWindow = window;
                StartupStep = "showing the main window";
                window.Show();  // fully initializes HWND, fires Loaded, etc.
                if (startHidden)
                    window.Hide();  // launched at login — live in the tray
            }
            catch (Exception ex)
            {
                startupDone.Set();
                ReportFatal($"bingbong could not start (while {StartupStep})", ex);
                return;
            }
            startupDone.Set();

            var showThread = new Thread(() =>
            {
                try
                {
                    while (_showEvent.WaitOne())
                        Dispatcher.BeginInvoke(window.ShowWindow);
                }
                catch (ObjectDisposedException) { }
            }) { IsBackground = true, Name = "bingbong show-window listener" };
            showThread.Start();
        }

        private static bool HasArg(StartupEventArgs e, string arg) =>
            e.Args.Any(a => string.Equals(a, arg, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// If startup hasn't finished in time, tell the user where it is stuck instead of
        /// leaving an invisible, frozen process behind.
        /// </summary>
        private void StartWatchdog(ManualResetEventSlim startupDone)
        {
            var thread = new Thread(() =>
            {
                if (startupDone.Wait(StartupTimeout)) return;

                var step = StartupStep;
                WriteErrorLog($"Startup has been stuck for {StartupTimeout.TotalSeconds:0}s while {step}", null);
                var answer = MessageBox.Show(
                    $"bingbong has been starting for {StartupTimeout.TotalSeconds:0} seconds and seems to be stuck while {step}.\n\n" +
                    "This is often caused by the Windows audio service not responding. " +
                    "Restarting the \"Windows Audio\" service or rebooting usually fixes it.\n\n" +
                    $"Details were written to:\n{ErrorLogPath}\n\n" +
                    "Quit bingbong now? (Choose No to keep waiting.)",
                    "bingbong is not responding",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning,
                    MessageBoxResult.Yes, MessageBoxOptions.DefaultDesktopOnly);
                if (answer == MessageBoxResult.Yes && !startupDone.IsSet)
                    Environment.Exit(2);
            }) { IsBackground = true, Name = "bingbong startup watchdog" };
            thread.Start();
        }

        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            WriteErrorLog("Unhandled UI exception", e.Exception);
            e.Handled = true;
            MessageBox.Show(
                $"Something went wrong:\n\n{e.Exception.Message}\n\nbingbong will keep running. Details were written to:\n{ErrorLogPath}",
                "bingbong error", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private void ReportFatal(string title, Exception? ex)
        {
            if (Interlocked.Exchange(ref _reportingFatal, 1) == 1) return;

            WriteErrorLog(title, ex);
            MessageBox.Show(
                $"{title}:\n\n{ex?.Message ?? "unknown error"}\n\nDetails were written to:\n{ErrorLogPath}",
                "bingbong error", MessageBoxButton.OK, MessageBoxImage.Error,
                MessageBoxResult.OK, MessageBoxOptions.DefaultDesktopOnly);
            Environment.Exit(1);
        }

        private static void WriteErrorLog(string title, Exception? ex)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(ErrorLogPath)!);
                File.AppendAllText(ErrorLogPath,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] v{UpdateService.CurrentVersionText} {title}{Environment.NewLine}" +
                    (ex != null ? ex + Environment.NewLine : string.Empty) + Environment.NewLine);
            }
            catch
            {
                // Logging must never take the app down.
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _showEvent?.Dispose();
            try { _instanceMutex?.ReleaseMutex(); } catch (ApplicationException) { }
            _instanceMutex?.Dispose();
            base.OnExit(e);
        }
    }
}
