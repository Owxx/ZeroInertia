using System.Windows;
using System.Windows.Input;

namespace SystemOptimizer.Components
{
    public partial class ConfirmationDialog : Window
    {
        public ConfirmationDialog(string title, string content)
        {
            InitializeComponent();
            DialogTitle.Text = title.ToUpperInvariant();
            DialogMessage.Text = content.Trim();
        }

        public static bool Show(string title, string content)
        {
            if (Application.Current == null) return false;
            return Application.Current.Dispatcher.Invoke(() =>
            {
                var dlg = new ConfirmationDialog(title, content);
                if (Application.Current.MainWindow != null && Application.Current.MainWindow.IsVisible)
                {
                    dlg.Owner = Application.Current.MainWindow;
                }
                else
                {
                    dlg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                }
                return dlg.ShowDialog() == true;
            });
        }

        private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed) DragMove();
        }

        private void Confirm_Click(object sender, RoutedEventArgs e)
        {
            this.DialogResult = true;
            this.Close();
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            this.DialogResult = false;
            this.Close();
        }
    }
}
