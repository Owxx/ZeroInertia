using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace SystemOptimizer.Components
{
    public partial class ReportDialog : Window
    {
        private int _copyGeneration;

        public ReportDialog(string title, string content)
        {
            InitializeComponent();
            ReportTitle.Text = title.ToUpperInvariant();
            ReportContent.Text = content.Trim();
        }

        public static void ShowDialog(string title, string content)
        {
            if (Application.Current == null) return;
            Application.Current.Dispatcher.Invoke(() =>
            {
                var dlg = new ReportDialog(title, content);
                if (Application.Current.MainWindow != null && Application.Current.MainWindow.IsVisible)
                {
                    dlg.Owner = Application.Current.MainWindow;
                }
                else
                {
                    dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                }
                dlg.ShowDialog();
            });
        }

        private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed) DragMove();
        }

        private async void Copy_Click(object sender, RoutedEventArgs e)
        {
            int gen = ++_copyGeneration;
            try
            {
                Clipboard.SetText(ReportContent.Text);
                CopyButton.Content = "COPIED";
                await Task.Delay(1200);
                if (_copyGeneration == gen && IsLoaded) CopyButton.Content = "COPY TEXT";
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Clipboard copy warning: {ex.Message}");
                CopyButton.Content = "COPY FAILED";
                await Task.Delay(1500);
                if (_copyGeneration == gen && IsLoaded) CopyButton.Content = "COPY TEXT";
            }
        }

        private void Close_Click(object sender, RoutedEventArgs e)
        {
            this.DialogResult = true;
            this.Close();
        }
    }
}
