using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using SystemOptimizer.Components;
using SystemOptimizer.ViewModels;

namespace SystemOptimizer.Views
{
    public class CommandItem
    {
        public required string Name { get; set; } = "";
        public required string Description { get; set; } = "";
        public string IconKey { get; set; } = "Icon.Terminal";
        public Geometry? IconGeometry => IconHelper.ResolveGeometry(IconKey);
        public Action Action { get; set; } = () => { };
    }

    public partial class CommandPaletteView : UserControl
    {
        private readonly List<CommandItem> _allCommands = new();
        private MainWindow? _mainWindow;

        public event EventHandler? CloseRequested;

        public CommandPaletteView()
        {
            InitializeComponent();
            Loaded += CommandPaletteView_Loaded;
            PreviewKeyDown += CommandPaletteView_PreviewKeyDown;
        }

        private void CommandPaletteView_Loaded(object sender, RoutedEventArgs e)
        {
            _mainWindow = Window.GetWindow(this) as MainWindow;
            PopulateCommands();
            FilterCommands("");
            if (IsVisible) SearchBox.Focus();
        }

        public void FocusSearchBox()
        {
            _mainWindow = Window.GetWindow(this) as MainWindow;
            PopulateCommands();
            if (!string.IsNullOrEmpty(SearchBox.Text))
                SearchBox.Text = "";
            else
                FilterCommands("");
            SearchPlaceholder.Visibility = Visibility.Visible;
            SearchBox.Focus();
        }

        internal void RefreshCommands()
        {
            PopulateCommands();
            FilterCommands(SearchBox.Text);
        }

        private void CommandPaletteView_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && CommandList.IsKeyboardFocusWithin)
            {
                ExecuteSelected();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                CloseRequested?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
            }
        }

        private void PopulateCommands()
        {
            _allCommands.Clear();

            if (_mainWindow != null)
            {
                var views = new[] { "Dashboard", "Debloat", "Packages", "Network", "Agents", "DeepPurge", "Overlay", "Settings" };
                foreach (var view in views)
                {
                    string targetView = view;
                    string itemName = $"Navigate: {targetView}";
                    _allCommands.Add(new CommandItem
                    {
                        Name = itemName,
                        Description = $"Switch to the {targetView} view",
                        IconKey = IconHelper.ResolveCommandIconKey(itemName),
                        Action = () => _mainWindow.NavigateTo(targetView)
                    });
                }
            }

            if (!TweakLoader.IsLoading) AddTweakCommands();

            foreach (var panel in SystemOptimizer.Services.LegacyPanelService.Panels)
            {
                string panelId = panel.Id;
                _allCommands.Add(new CommandItem
                {
                    Name = $"Panel: {panel.Name}",
                    Description = $"{panel.Description} ({panel.Target})",
                    IconKey = IconHelper.ResolveLegacyPanelIconKey(panelId),
                    Action = () =>
                    {
                        var (_, msg) = SystemOptimizer.Services.LegacyPanelService.Launch(panelId);
                        _mainWindow?.ShowToast(msg);
                    }
                });
            }
        }

        private void AddTweakCommands()
        {
            foreach (var tweak in SystemOptimizer.Core.TweakRegistry.RegisteredTweaks)
            {
                string tweakName = tweak.Name;
                string tweakDesc = tweak.Description;
                string? tweakCategory = (tweak as Core.Tweaks.WinUtilRegistryTweakAction)?.Category;
                string iconKey = IconHelper.ResolveTweakIconKey(tweakName, tweakCategory);
                _allCommands.Add(new CommandItem
                {
                    Name = tweak.IsOneShot ? $"Tweak: Run {tweakName}" : $"Tweak: Apply {tweakName}",
                    Description = tweak.IsOneShot ? $"Runs once: {tweakDesc}" : $"Applies tweak: {tweakDesc}",
                    IconKey = iconKey,
                    Action = () => _mainWindow?.ApplyTweak(tweakName)
                });

                if (tweak.IsOneShot) continue;
                _allCommands.Add(new CommandItem
                {
                    Name = $"Tweak: Revert {tweakName}",
                    Description = $"Reverts tweak: {tweakDesc}",
                    IconKey = iconKey,
                    Action = () => _mainWindow?.RevertTweak(tweakName)
                });
            }
        }

        private void FilterCommands(string query)
        {
            List<CommandItem> results;
            if (string.IsNullOrWhiteSpace(query))
            {
                results = _allCommands;
            }
            else
            {
                results = _allCommands.Where(c =>
                    SearchText.Matches(c.Name, query) || SearchText.Matches(c.Description, query)).ToList();
            }

            CommandList.ItemsSource = results;
            EmptyCommandsCard.Visibility = results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            if (CommandList.Items.Count > 0)
                CommandList.SelectedIndex = 0;
        }

        private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            string text = SearchBox.Text ?? "";
            SearchPlaceholder.Visibility = string.IsNullOrEmpty(text) ? Visibility.Visible : Visibility.Collapsed;
            FilterCommands(text);
        }

        private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Down)
            {
                if (CommandList.SelectedIndex < CommandList.Items.Count - 1)
                    CommandList.SelectedIndex++;
                e.Handled = true;
            }
            else if (e.Key == Key.Up)
            {
                if (CommandList.SelectedIndex > 0)
                    CommandList.SelectedIndex--;
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                ExecuteSelected();
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                CloseRequested?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
            }
        }

        private void ExecuteSelected()
        {
            if (CommandList.SelectedItem is CommandItem cmd)
            {
                CloseRequested?.Invoke(this, EventArgs.Empty);
                cmd.Action?.Invoke();
            }
        }

        private void CommandList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CommandList.SelectedItem != null)
                CommandList.ScrollIntoView(CommandList.SelectedItem);
        }

        private void CommandList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (e.OriginalSource is DependencyObject source &&
                ItemsControl.ContainerFromElement(CommandList, source) is ListBoxItem)
                ExecuteSelected();
        }
    }
}
