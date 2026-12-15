using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using ConfAudioHub.Services;

namespace ConfAudioHub;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\ConfAudioHub_SingleInstance_Mutex";
    private const string ActivateEventName = @"Local\ConfAudioHub_ActivateWindow_Event";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _activateEvent;
    private CancellationTokenSource? _activateCts;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;

        _instanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            try
            {
                using var existingEvent = EventWaitHandle.OpenExisting(ActivateEventName);
                existingEvent.Set();
            }
            catch { }

            _instanceMutex.Dispose();
            _instanceMutex = null;
            Shutdown();
            return;
        }

        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        _activateCts = new CancellationTokenSource();
        var ct = _activateCts.Token;
        var waitThread = new Thread(() =>
        {
            var handles = new WaitHandle[] { _activateEvent, ct.WaitHandle };
            while (!ct.IsCancellationRequested)
            {
                int idx = WaitHandle.WaitAny(handles);
                if (idx != 0 || ct.IsCancellationRequested) break;
                Dispatcher.BeginInvoke(() =>
                {
                    if (MainWindow is MainWindow mw)
                        mw.RestoreFromTray();
                });
            }
        })
        {
            Name = "ConfAudioHub-SingleInstanceListener",
            IsBackground = true
        };
        waitThread.Start();

        LocalizationService.Initialize();
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _activateCts?.Cancel(); } catch { }
        try { _activateEvent?.Dispose(); } catch { }
        try { _activateCts?.Dispose(); } catch { }
        if (_instanceMutex is not null)
        {
            try { _instanceMutex.ReleaseMutex(); } catch { }
            _instanceMutex.Dispose();
            _instanceMutex = null;
        }
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogCrash("UI", e.Exception);
        MessageBox.Show(
            LocalizationService.Format(
                "Str_App_CrashMsgFmt",
                "程序遇到未处理异常：\n{0}\n\n详细日志已写入程序目录 crash.log",
                e.Exception.Message),
            LocalizationService.Get("Str_App_CrashTitle", "ConfAudioHub 异常提示"),
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
            LogCrash("Domain", ex);
    }

    private static void LogCrash(string source, Exception ex)
    {
        try
        {
            string logPath = Path.Combine(AppContext.BaseDirectory, "crash.log");
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}]\n{ex}\n\n");
        }
        catch { }
    }
}
