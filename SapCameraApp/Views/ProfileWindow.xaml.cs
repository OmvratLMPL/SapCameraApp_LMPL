using System.Windows;
using SapCameraApp.ViewModels;

namespace SapCameraApp.Views;

/// <summary>
/// Pop-out window hosting the live column-average line profile (Phase 7).
/// The sampling service is only running while this window exists — Loaded/Closed
/// drive StartSampling/StopSampling so closing the window stops all CPU work.
/// </summary>
public partial class ProfileWindow : Window
{
    private readonly ProfileViewModel _vm;

    public ProfileWindow(ProfileViewModel vm)
    {
        _vm = vm;
        DataContext = vm;
        InitializeComponent();
        Loaded += (_, _) => _vm.StartSampling();
        Closed += (_, _) =>
        {
            _vm.StopSampling();
            _vm.Dispose();
        };
    }
}
