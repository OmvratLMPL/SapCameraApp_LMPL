// Disambiguate WPF-vs-WinForms types now that both surfaces are enabled
// (UseWPF=true + UseWindowsForms=true is required for SapView in Phase 2).
global using Application = System.Windows.Application;
global using MessageBox = System.Windows.MessageBox;
global using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
global using SaveFileDialog = Microsoft.Win32.SaveFileDialog;
global using UserControl = System.Windows.Controls.UserControl;
