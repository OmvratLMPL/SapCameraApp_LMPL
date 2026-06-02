using System;
using System.IO;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using DALSA.SaperaLT.SapClassBasic;
using SapCameraApp.Services;
using SapCameraApp.ViewModels;
using SapCameraApp.Views;

namespace SapCameraApp;

public partial class App : Application
{
    private ILoggingService? _log;
    private ICameraService? _camera;
    private IViewerService? _viewer;
    private ITelemetryService? _telemetry;
    private IFeatureService? _features;
    private ICalibrationService? _calibration;
    private IImageSaveService? _imageSave;
    private IProfileService? _profile;

    // Runs before any instance method or Sapera reference is touched.
    // The Sapera installer puts SapClassBasic.dll under %SAPERADIR%\Components\NET\Bin and
    // adds that directory to PATH (for native dependency resolution). The managed loader
    // doesn't follow PATH, so we hook AssemblyResolve to probe SAPERADIR.
    static App()
    {
        AppDomain.CurrentDomain.AssemblyResolve += ResolveSaperaAssemblies;
    }

    private static Assembly? ResolveSaperaAssemblies(object? sender, ResolveEventArgs args)
    {
        try
        {
            var requested = new AssemblyName(args.Name).Name;
            if (string.IsNullOrEmpty(requested) || !requested.StartsWith("DALSA.SaperaLT", StringComparison.OrdinalIgnoreCase))
                return null;

            var sapDir = Environment.GetEnvironmentVariable("SAPERADIR");
            if (string.IsNullOrEmpty(sapDir)) return null;

            var candidate = Path.Combine(sapDir, "Components", "NET", "Bin", requested + ".dll");
            return File.Exists(candidate) ? Assembly.LoadFrom(candidate) : null;
        }
        catch
        {
            return null;
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Logging directory lives next to the executable.
        var baseDir = AppContext.BaseDirectory;
        var logDir = Path.Combine(baseDir, "Logs");
        _log = new LoggingService(logDir);

        AppDomain.CurrentDomain.UnhandledException += (s, ev) =>
            _log?.Fatal("AppDomain", $"Unhandled: {ev.ExceptionObject}");
        DispatcherUnhandledException += App_DispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += (s, ev) =>
        {
            _log?.Error("Task", "Unobserved task exception", ev.Exception);
            ev.SetObserved();
        };

        _log.Info("Startup", $"SapCameraApp starting. Log file: {_log.CurrentLogPath}");
        _log.Info("Startup", $"BaseDir: {baseDir}");

        try
        {
            // Sapera global init. DisplayStatusMode.Log writes Sapera's own status messages
            // to a Sapera-internal log file (separate from ours) — useful for low-level diagnostics.
            SapManager.DisplayStatusMode = SapManager.StatusMode.Log;
            _log.Info("Sapera", $"DisplayStatusMode = {SapManager.DisplayStatusMode}");
            _log.Info("Sapera", $"Library version = {SapManager.VersionInfo.Major}.{SapManager.VersionInfo.Minor}.{SapManager.VersionInfo.Revision}.{SapManager.VersionInfo.Build}");
        }
        catch (Exception ex)
        {
            _log.Error("Sapera", "Failed to initialize SapManager state", ex);
        }

        _camera = new CameraService(_log);
        _viewer = new ViewerService(_log, _camera);
        _features = new FeatureService(_log, _camera);
        _calibration = new CalibrationService(_log, _camera, _viewer, _features);
        _imageSave = new ImageSaveService(_log, _camera, _viewer);
        _telemetry = new TelemetryService(_log, _camera, _viewer);
        _telemetry.Start();
        _profile = new ProfileService(_log, _viewer);

        var vm = new MainViewModel(_log, _camera, _viewer, _telemetry, _features, _calibration, _imageSave, _profile);
        var window = new MainWindow { DataContext = vm };
        window.Show();
    }

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Log ALL UI exceptions but only pop a modal for ones the user actually needs to act on.
        // Transient WPF render-pass exceptions (e.g. the old Run-virtualization bug) would otherwise
        // throw a popup mid-grab and disrupt acquisition. The log line is still there for diagnostics.
        var ex = e.Exception;
        _log?.Error("Dispatcher", "Unhandled UI exception", ex);

        bool isTransientRenderBug =
            ex is System.InvalidOperationException &&
            (ex.Message?.Contains("Visual or Visual3D", StringComparison.OrdinalIgnoreCase) == true
             || ex.Message?.Contains("Documents.Run",   StringComparison.OrdinalIgnoreCase) == true);

        if (!isTransientRenderBug)
        {
            MessageBox.Show(
                $"An unexpected error occurred:\n\n{ex.Message}\n\nSee log file:\n{_log?.CurrentLogPath}",
                "SapCameraApp",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        e.Handled = true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            _log?.Info("Shutdown", "OnExit");
            _profile?.Dispose();
            _telemetry?.Dispose();
            _imageSave?.Dispose();
            _calibration?.Dispose();
            _features?.Dispose();
            _viewer?.Dispose();
            _camera?.Dispose();
        }
        catch (Exception ex)
        {
            _log?.Error("Shutdown", "Error during dispose", ex);
        }
        try { _log?.Flush(); } catch { }
        try { _log?.Dispose(); } catch { }
        base.OnExit(e);
    }
}
