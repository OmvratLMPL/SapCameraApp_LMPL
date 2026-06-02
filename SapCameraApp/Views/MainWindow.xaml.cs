using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using SapCameraApp.Services;

namespace SapCameraApp.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Loaded += MainWindow_Loaded;
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        // Autoscroll the log list to the latest entry.
        var src = LogList.ItemsSource as INotifyCollectionChanged;
        if (src != null)
        {
            src.CollectionChanged += (_, ev) =>
            {
                if (ev.Action == NotifyCollectionChangedAction.Add && LogList.Items.Count > 0)
                {
                    Dispatcher.BeginInvoke(new System.Action(() =>
                    {
                        var last = LogList.Items[LogList.Items.Count - 1];
                        LogList.ScrollIntoView(last);
                    }));
                }
            };
        }
    }

    /// <summary>
    /// Generic handler for TextBoxes bound with <c>UpdateSourceTrigger=LostFocus</c> so that
    /// pressing Enter commits the value to the bound source immediately. Standard industrial
    /// UI pattern — type number, hit Enter, value applies.
    /// Wire to any TextBox via <c>KeyDown="TextBox_CommitOnEnter"</c>.
    /// </summary>
    private void TextBox_CommitOnEnter(object sender, System.Windows.Input.KeyEventArgs e)
    {
        // System.Windows.Forms.* are also imported transitively (we host a WinForms panel
        // for SapView), so the WPF types must be fully qualified here to disambiguate.
        if (e.Key != Key.Enter && e.Key != Key.Return) return;
        if (sender is not System.Windows.Controls.TextBox tb) return;
        var binding = tb.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty);
        binding?.UpdateSource();
        // Move focus off the box so the user sees the visual "committed" cue.
        var scope = FocusManager.GetFocusScope(tb);
        FocusManager.SetFocusedElement(scope, tb.Parent as IInputElement);
        e.Handled = true;
    }

    /// <summary>
    /// Window-level pre-mouse-down filter: when the user clicks any Button, force the
    /// currently focused TextBox to commit its binding source FIRST. Without this, a
    /// TextBox bound with <c>UpdateSourceTrigger=LostFocus</c> doesn't push its value to
    /// the ViewModel before the Button's Command reads it — so the user has to Tab off
    /// the TextBox before clicking Apply, or click Apply twice. With this, one click on
    /// Apply is enough no matter where focus is.
    /// </summary>
    private void Window_PreviewMouseLeftButtonDown_CommitFocusedTextBox(object sender,
        System.Windows.Input.MouseButtonEventArgs e)
    {
        // Only act if the click is on (or inside) a Button.
        var hit = e.OriginalSource as DependencyObject;
        while (hit != null && hit is not System.Windows.Controls.Button)
            hit = System.Windows.Media.VisualTreeHelper.GetParent(hit);
        if (hit == null) return;   // not a button click

        if (Keyboard.FocusedElement is System.Windows.Controls.TextBox tb)
        {
            var be = tb.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty);
            be?.UpdateSource();
        }
    }
}
