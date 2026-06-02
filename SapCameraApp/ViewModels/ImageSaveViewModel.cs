using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using SapCameraApp.Helpers;
using SapCameraApp.Models;
using SapCameraApp.Services;

namespace SapCameraApp.ViewModels;

public sealed class ImageSaveViewModel : ViewModelBase, IDisposable
{
    private const string Cat = "ImageSaveVM";

    private readonly ILoggingService _log;
    private readonly IImageSaveService _service;
    private readonly ICameraService _camera;
    private readonly IViewerService _viewer;
    private readonly DispatcherTimer _statsTimer;

    private string _status = "";
    private bool _busy;

    public ImageSaveViewModel(ILoggingService log, IImageSaveService service,
                              ICameraService camera, IViewerService viewer)
    {
        _log = log;
        _service = service;
        _camera = camera;
        _viewer = viewer;

        _service.StateChanged += OnServiceChanged;
        _service.StatsChanged += OnStatsChanged;
        _camera.StateChanged += (_, _) => RefreshAll();
        _viewer.StateChanged += (_, _) => RefreshAll();

        SaveFrameCommand = new RelayCommand(async _ => await SaveFrameAsync(), _ => CanInteract);
        BrowseFolderCommand = new RelayCommand(_ => BrowseFolder(), _ => CanInteract);

        // Refresh QueueDepth + counters periodically while saving.
        _statsTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(500) };
        _statsTimer.Tick += (_, _) => RefreshStats();
        _statsTimer.Start();
    }

    public RelayCommand SaveFrameCommand { get; }
    public RelayCommand BrowseFolderCommand { get; }

    /// <summary>
    /// Bound to the Format ComboBox. Each entry is the enum value + its friendly label
    /// (see <see cref="ImageFileFormat"/> doc for the size/quality tradeoffs).
    /// XAML uses DisplayMemberPath="Display" and SelectedValuePath="Format".
    /// </summary>
    public FormatChoice[] FormatOptions { get; } =
    {
        new(ImageFileFormat.Bmp,      ImageFileFormat.Bmp.ToDisplayName()),
        new(ImageFileFormat.TiffLzw,  ImageFileFormat.TiffLzw.ToDisplayName()),
        new(ImageFileFormat.JpegHigh, ImageFileFormat.JpegHigh.ToDisplayName()),
    };

    public string Folder
    {
        get => _service.Settings.Folder;
        set
        {
            if (value != _service.Settings.Folder)
            {
                _service.UpdateSettings(_service.Settings with { Folder = value });
                OnPropertyChanged();
            }
        }
    }

    public ImageFileFormat SelectedFormat
    {
        get => _service.Settings.Format;
        set
        {
            if (value != _service.Settings.Format)
            {
                _service.UpdateSettings(_service.Settings with { Format = value });
                OnPropertyChanged();
            }
        }
    }

    public bool ContinuousSave
    {
        get => _service.IsContinuousActive;
        set
        {
            if (value == _service.IsContinuousActive) return;
            if (value) _service.StartContinuous();
            else _service.StopContinuous();
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusMessage));
        }
    }

    /// <summary>
    /// Per spec: save controls are only enabled while the camera is connected AND
    /// acquisition is currently running (Grab in flight).
    /// </summary>
    public bool CanInteract =>
        !_busy
        && _camera.State == CameraConnectionState.Connected
        && _viewer.IsGrabbing;

    public string StatusMessage
    {
        get => _status;
        private set => SetProperty(ref _status, value);
    }

    public long SavedCount  => _service.Stats.SavedCount;
    public long FailedCount => _service.Stats.FailedCount;
    public long DroppedCount => _service.Stats.DroppedCount;
    public int  QueueDepth   => _service.Stats.QueueDepth;
    public string LastFile   => Path.GetFileName(_service.Stats.LastFile);
    public string LastError  => _service.Stats.LastError;

    public bool Busy
    {
        get => _busy;
        private set { if (SetProperty(ref _busy, value)) RefreshAll(); }
    }

    private async Task SaveFrameAsync()
    {
        if (Busy) return;
        Busy = true;
        try
        {
            bool ok = await _service.SaveCurrentFrameAsync().ConfigureAwait(true);
            StatusMessage = ok
                ? "Frame saved successfully"
                : ($"Save failed: {_service.Stats.LastError}");
        }
        catch (Exception ex)
        {
            _log.Error(Cat, "SaveFrame failed", ex);
            StatusMessage = $"Save failed: {ex.Message}";
        }
        finally { Busy = false; }
    }

    private void BrowseFolder()
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Select folder to save images",
            ShowNewFolderButton = true,
            SelectedPath = Directory.Exists(Folder) ? Folder : AppContext.BaseDirectory
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK)
        {
            Folder = dlg.SelectedPath;
        }
    }

    private void OnServiceChanged(object? sender, EventArgs e)
    {
        Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
        {
            // Reflect any service-driven state change (e.g. StopContinuous on disconnect).
            OnPropertyChanged(nameof(ContinuousSave));
            if (!_service.IsContinuousActive && _camera.State != CameraConnectionState.Connected)
                StatusMessage = "Continuous saving stopped";
            else if (_service.IsContinuousActive)
                StatusMessage = "Continuous saving started";
            RefreshAll();
        }));
    }

    private void OnStatsChanged(object? sender, ImageSaveStats stats)
    {
        Application.Current?.Dispatcher.BeginInvoke(new Action(RefreshStats));
    }

    private void RefreshStats()
    {
        OnPropertyChanged(nameof(SavedCount));
        OnPropertyChanged(nameof(FailedCount));
        OnPropertyChanged(nameof(DroppedCount));
        OnPropertyChanged(nameof(QueueDepth));
        OnPropertyChanged(nameof(LastFile));
        OnPropertyChanged(nameof(LastError));
    }

    private void RefreshAll()
    {
        OnPropertyChanged(nameof(CanInteract));
        OnPropertyChanged(nameof(Folder));
        OnPropertyChanged(nameof(SelectedFormat));
        OnPropertyChanged(nameof(ContinuousSave));
        RefreshStats();
        SaveFrameCommand.RaiseCanExecuteChanged();
        BrowseFolderCommand.RaiseCanExecuteChanged();
    }

    public void Dispose()
    {
        _statsTimer.Stop();
        try { _service.StateChanged -= OnServiceChanged; } catch { }
        try { _service.StatsChanged -= OnStatsChanged; } catch { }
    }
}
