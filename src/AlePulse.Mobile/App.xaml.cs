using AlePulse.Mobile.Services;
using AlePulse.Mobile.Views;
using Microsoft.Maui.Storage;

namespace AlePulse.Mobile;

public partial class App : Microsoft.Maui.Controls.Application
{
    private const string BackgroundFlagKey = "alepulse_bg_flag";
    private const string ClosedCleanlyKey = "alepulse_closed_cleanly";
    private const string SleepTicksKey = "alepulse_sleep_ticks";

    public App()
    {
        InitializeComponent();
        DetectProcessRestart();
        CrashReportService.AddBreadcrumb("App iniciado");
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        return new Window(new LoginPage());
    }

    protected override void OnStart()
    {
        CrashReportService.AddBreadcrumb("App OnStart");
    }

    protected override void OnSleep()
    {
        bool closedCleanly = false;
#if ANDROID
        var activity = Microsoft.Maui.ApplicationModel.Platform.CurrentActivity;
        closedCleanly = activity is { } a && (a.IsFinishing || a.IsDestroyed);
#endif
        Preferences.Set(BackgroundFlagKey, true);
        Preferences.Set(ClosedCleanlyKey, closedCleanly);
        Preferences.Set(SleepTicksKey, DateTime.UtcNow.Ticks);
        CrashReportService.AddBreadcrumb(closedCleanly ? "App encerrado pelo usuário" : "App em segundo plano (tela bloqueada ou outro app)");
    }

    protected override void OnResume()
    {
        Preferences.Set(BackgroundFlagKey, false);
        CrashReportService.AddBreadcrumb("App retomado (processo vivo)");
    }

    private void DetectProcessRestart()
    {
        if (!Preferences.Get(BackgroundFlagKey, false) || Preferences.Get(ClosedCleanlyKey, false))
        {
            return;
        }
        long ticks = Preferences.Get(SleepTicksKey, 0L);
        string paused = "em momento desconhecido";
        if (ticks > 0)
        {
            double seconds = (DateTime.UtcNow - new DateTime(ticks, DateTimeKind.Utc)).TotalSeconds;
            if (seconds < 0)
            {
                seconds = 0;
            }
            paused = seconds < 90 ? $"há {seconds:N0}s" : seconds < 3600 ? $"há {seconds / 60:N0}min" : $"há {seconds / 3600:N1}h";
        }
        CrashReportService.AddBreadcrumb($"REINICIO DE PROCESSO: o sistema matou o app em segundo plano ({paused}), sem crash registrado");
    }

    private void OnUnhandledException(object? sender, UnhandledExceptionEventArgs e)
    {
        CrashReportService.LogException("AppDomain.UnhandledException", e.ExceptionObject as Exception);
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        CrashReportService.LogException("TaskScheduler.UnobservedTaskException", e.Exception);
        e.SetObserved();
    }
}