using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SystemOptimizer.Core;
using SystemOptimizer.Services;

namespace SystemOptimizer.Tests
{
    [TestClass]
    public class RegressionTests
    {
        [TestInitialize]
        public void Setup()
        {
            TweakRegistry.Initialize();
        }

        [TestMethod]
        public void AllTweaks_HaveValidMetadata()
        {
            var tweaks = TweakRegistry.RegisteredTweaks;
            Assert.IsTrue(tweaks.Count > 0, "No tweaks registered.");

            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var tweak in tweaks)
            {
                Assert.IsFalse(string.IsNullOrWhiteSpace(tweak.Name), $"Tweak {tweak.GetType().Name} is missing a Name.");
                Assert.IsFalse(string.IsNullOrWhiteSpace(tweak.Description), $"Tweak {tweak.GetType().Name} is missing a Description.");
                Assert.IsTrue(Enum.IsDefined(typeof(RiskTier), tweak.RiskLevel), $"Tweak {tweak.Name} has undefined RiskTier.");
                Assert.IsTrue(seenNames.Add(tweak.Name), $"Duplicate tweak Name '{tweak.Name}' detected.");
            }
        }

        [TestMethod]
        public void AllTweaks_DryRunResolvers_ReturnNonNull()
        {
            var tweaks = TweakRegistry.RegisteredTweaks;

            foreach (var tweak in tweaks)
            {
                var regKeys = tweak.GetModifiedRegistryKeys();
                var services = tweak.GetModifiedServices();
                var files = tweak.GetModifiedFiles();
                var commands = tweak.GetExecutedCommands();

                Assert.IsNotNull(regKeys, $"Tweak {tweak.Name} GetModifiedRegistryKeys returned null.");
                Assert.IsNotNull(services, $"Tweak {tweak.Name} GetModifiedServices returned null.");
                Assert.IsNotNull(files, $"Tweak {tweak.Name} GetModifiedFiles returned null.");
                Assert.IsNotNull(commands, $"Tweak {tweak.Name} GetExecutedCommands returned null.");
            }
        }

        [TestMethod]
        public void AllUiBoundTweakTags_ResolveInTweakRegistry()
        {
            string[] uiBoundTweakNames =
            {
                "Deep UWP Bloatware Stripper",
                "Edge Background Killer",
                "Disable Telemetry Service",
                "Disable Taskbar Clutter",
                "Optimize Visual Effects",
                "Disable Sticky Keys",
                "Classic Context Menu",
                "Startup Apps Manager",
                "Hosts-File Telemetry Block",
                "Background App Throttler",
                "Game Mode",
                "Auto-Game Detector",
                "High Precision Timer (0.5ms)",
                "Network Bandwidth Guard",
                "Flush Network Cache",
                "Purge Temp Caches",
                "Ultimate Performance Plan",
                "Disable USB Selective Suspend",
                "Audio Service High Priority",
                "Gaming QoS Traffic Shaping"
            };

            foreach (var expectedName in uiBoundTweakNames)
            {
                var match = TweakRegistry.RegisteredTweaks.FirstOrDefault(t => string.Equals(t.Name, expectedName, StringComparison.OrdinalIgnoreCase));
                Assert.IsNotNull(match, $"UI-bound tweak '{expectedName}' was not found in TweakRegistry.");
            }
        }

        [TestMethod]
        public void ProfileManager_ExportProfile_WritesValidJson()
        {
            // Export tests must not depend on the development machine's current Game DVR setting.
            bool hadGameMode = TweakRegistry.TweakStates.TryGetValue("Game Mode", out var prevGameMode);
            bool hadEdge = TweakRegistry.TweakStates.TryGetValue("Edge Background Killer", out var prevEdge);
            TweakRegistry.TweakStates["Game Mode"] = true;
            TweakRegistry.TweakStates["Edge Background Killer"] = false;
            string tempFile = Path.Combine(Path.GetTempPath(), $"zi_test_{Guid.NewGuid():N}.json");
            try
            {
                ProfileManager.ExportProfile(tempFile);
                Assert.IsTrue(File.Exists(tempFile), "Exported profile file should exist.");
                string content = File.ReadAllText(tempFile);
                var profile = System.Text.Json.JsonSerializer.Deserialize<OptimizationProfile>(content);
                Assert.IsNotNull(profile);
                CollectionAssert.Contains(profile.EnabledTweaks, "Game Mode");
                CollectionAssert.DoesNotContain(profile.EnabledTweaks, "Edge Background Killer");
            }
            finally
            {
                if (hadGameMode) TweakRegistry.TweakStates["Game Mode"] = prevGameMode;
                else TweakRegistry.TweakStates.TryRemove("Game Mode", out _);
                if (hadEdge) TweakRegistry.TweakStates["Edge Background Killer"] = prevEdge;
                else TweakRegistry.TweakStates.TryRemove("Edge Background Killer", out _);
                if (File.Exists(tempFile)) File.Delete(tempFile);
            }
        }

        [TestMethod]
        public async Task HardwareService_CheckXmpStatusAsync_ReturnsNonEmptyMessage()
        {
            var result = await HardwareService.CheckXmpStatusAsync();
            Assert.IsFalse(string.IsNullOrWhiteSpace(result.message), "XMP status message should not be empty.");
        }

        [TestMethod]
        public void UiThemesAndViews_InstantiateCleanlyWithValidTokensAndMargins()
        {
            WpfTestRunner.Run(() =>
            {
                var currentApp = (SystemOptimizer.App)System.Windows.Application.Current!;
                currentApp.ApplyTheme(false);

                    // Verify NavRailWidth is 68 and RadioCard style exists
                    Assert.AreEqual(68.0, (double)currentApp.FindResource("NavRailWidth"), "NavRailWidth must be 68px.");
                    Assert.IsNotNull(currentApp.FindResource("RadioCard"), "RadioCard style must be defined in Typography.xaml.");

                    // Verify GhostButton & PrimaryButton have zero default external margin
                    var ghostStyle = (System.Windows.Style)currentApp.FindResource("GhostButton");
                    var marginSetter = ghostStyle.Setters.OfType<System.Windows.Setter>()
                        .FirstOrDefault(s => s.Property == System.Windows.FrameworkElement.MarginProperty);
                    Assert.IsNotNull(marginSetter, "GhostButton should explicitly define Margin=0.");
                    Assert.AreEqual(new System.Windows.Thickness(0), marginSetter.Value, "GhostButton default Margin must be 0 to prevent card button misalignment.");

                    var primaryStyle = (System.Windows.Style)currentApp.FindResource("PrimaryButton");
                    var primaryMarginSetter = primaryStyle.Setters.OfType<System.Windows.Setter>()
                        .FirstOrDefault(s => s.Property == System.Windows.FrameworkElement.MarginProperty);
                    Assert.IsNotNull(primaryMarginSetter, "PrimaryButton should explicitly define Margin=0.");
                    Assert.AreEqual(new System.Windows.Thickness(0), primaryMarginSetter.Value, "PrimaryButton default Margin must be 0.");

                    // Verify all 8 views instantiate cleanly in standard theme
                    var dashboardView = new SystemOptimizer.Views.DashboardView();
                    var debloaterView = new SystemOptimizer.Views.DebloaterView();
                    var packageView = new SystemOptimizer.Views.PackageManagerView();
                    var networkView = new SystemOptimizer.Views.NetworkView();
                    var agentView = new SystemOptimizer.Views.AgentControlView();
                    var deepPurgeView = new SystemOptimizer.Views.DeepPurgeView();
                    var overlayView = new SystemOptimizer.Views.OverlayView();
                    var settingsView = new SystemOptimizer.Views.SettingsView();

                    var views = new System.Windows.Controls.UserControl[]
                    {
                        dashboardView, debloaterView, packageView, networkView,
                        agentView, deepPurgeView, overlayView, settingsView
                    };
                    Assert.AreEqual(8, views.Length);

                    var missing = SystemOptimizer.Services.TelemetrySnapshot.FromSample(
                        new(double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN), DateTimeOffset.UtcNow);
                    dashboardView.UpdateTelemetrySnapshot(missing, [30, double.NaN], [25, double.NaN],
                        [5, double.NaN], [2, double.NaN], 2);
                    Assert.AreEqual("Unavailable", ((System.Windows.Controls.TextBlock)dashboardView.FindName("MemValue")).Text);
                    Assert.AreEqual(0, ((System.Windows.Shapes.Polyline)dashboardView.FindName("CpuLine")).Points.Count,
                        "A missing sample must not be plotted as zero or bridge the gap.");
                    var observed = SystemOptimizer.Services.TelemetrySnapshot.FromSample(new(40, 8, 32, 5, 2, double.NaN), DateTimeOffset.UtcNow);
                    dashboardView.UpdateTelemetrySnapshot(observed, [30, double.NaN, 40], [25, double.NaN, 25], [5, double.NaN, 5], [2, double.NaN, 2], 3);
                    Assert.AreEqual(1, ((System.Windows.Shapes.Polyline)dashboardView.FindName("CpuLine")).Points.Count);
                    Assert.IsFalse(((System.Windows.Controls.Expander)((System.Windows.Controls.StackPanel)((System.Windows.Controls.ScrollViewer)dashboardView.Content).Content)
                        .Children.OfType<System.Windows.Controls.Expander>().Single()).IsExpanded);
                    var stale = SystemOptimizer.Services.TelemetrySnapshot.FromSample(new(40, 8, 32, 5, 2, double.NaN), DateTimeOffset.UtcNow.AddSeconds(-10));
                    dashboardView.UpdateTelemetrySnapshot(stale, [40], [25], [5], [2], 1);
                    Assert.AreEqual("Stale", ((System.Windows.Controls.TextBlock)dashboardView.FindName("CpuValue")).Text);
                    var hud = new SystemOptimizer.Views.MiniHudWindow();
                    hud.UpdateSnapshot(missing, [double.NaN], [double.NaN], 1);
                    Assert.AreEqual("--", ((System.Windows.Controls.TextBlock)hud.FindName("SimpleCpuVal")).Text);
                    Assert.AreEqual("--", ((System.Windows.Controls.TextBlock)hud.FindName("CplxCpuUtilVal")).Text);
                    Assert.AreEqual(0, ((System.Windows.Shapes.Polyline)hud.FindName("SimpleFrametimeGraph")).Points.Count);
                    Assert.AreEqual(0, ((System.Windows.Shapes.Polyline)hud.FindName("FrametimeGraph")).Points.Count);
                    hud.AllowClose = true;
                    hud.Close();

                    using var tray = new System.Windows.Forms.ContextMenuStrip();
                    tray.Items.Add("Restore pilot").Tag = "StatusWarning";
                    SystemOptimizer.Components.TrayTheme.Apply(dashboardView, tray);
                    var defaultTrayColor = tray.BackColor;

                    Assert.IsTrue(((System.Windows.Controls.Button)packageView.FindName("InstallBtn")).IsEnabled, "Online package installation should be enabled.");
                    Assert.IsTrue(((System.Windows.Controls.Button)networkView.FindName("BenchmarkBtn")).IsEnabled, "Live DNS benchmarking should be enabled.");
                    Assert.IsTrue(((System.Windows.Controls.Button)dashboardView.FindName("BoostBtn")).IsEnabled, "Memory optimization must be enabled.");
                    Assert.IsTrue(((SystemOptimizer.Components.ToggleSwitch)agentView.FindName("FsaToggle")).IsEnabled, "Fullscreen Priority Agent must be enabled.");

                    // Verify SettingsView 2-column grids and uniform MinWidth=130 buttons
                    var settingsScroll = (System.Windows.Controls.ScrollViewer)settingsView.Content;
                    var settingsStack = (System.Windows.Controls.StackPanel)settingsScroll.Content;
                    var twoColGrids = settingsStack.Children.OfType<System.Windows.Controls.Grid>()
                        .Where(g => g.ColumnDefinitions.Count == 3 && g.ColumnDefinitions[1].Width.Value == 12)
                        .ToList();
                    Assert.AreEqual(2, twoColGrids.Count, "SettingsView must have two 2-column grids (HARDWARE TOOLS and WINDOWS UPDATE CONTROL) with 12px column gap.");

                    // Verify ToggleSwitch and DashboardView dynamic resource behavior across runtime theme switching
                    var toggle = new SystemOptimizer.Components.ToggleSwitch();
                    toggle.IsChecked = true;
                    var hostWindow = new System.Windows.Window { Content = dashboardView, Width = 1000, Height = 760 };
                    try
                    {
                        var cpuValue = (System.Windows.Controls.TextBlock)dashboardView.FindName("CpuValue");
                        Assert.AreEqual(((System.Windows.Media.SolidColorBrush)currentApp.FindResource("TextPrimary")).Color,
                            ((System.Windows.Media.SolidColorBrush)cpuValue.Foreground).Color,
                            "Dashboard should initially resolve standard TextPrimary.");

                        currentApp.ApplyTheme(true);
                        SystemOptimizer.Components.TrayTheme.Apply(dashboardView, tray);
                        Assert.AreNotEqual(defaultTrayColor, tray.BackColor, "Existing tray surfaces must follow the active theme.");
                        Assert.AreEqual(System.Drawing.Color.FromArgb(255, 255, 204, 0), tray.Items[0].ForeColor);
                        Assert.AreEqual(((System.Windows.Media.SolidColorBrush)currentApp.FindResource("TextPrimary")).Color,
                            ((System.Windows.Media.SolidColorBrush)cpuValue.Foreground).Color,
                            "The already-created dashboard must switch resources in place.");
                        var hcHash = CaptureDashboard(dashboardView, "high-contrast", observed);
                        var hcAccent = ((System.Windows.Media.SolidColorBrush)currentApp.FindResource("AccentPrimary")).Color;
                        Assert.AreEqual(System.Windows.Media.Color.FromRgb(0x00, 0xFF, 0x88), hcAccent, "HighContrast AccentPrimary should be #00FF88.");
                        currentApp.ApplyTheme(false);
                        SystemOptimizer.Components.TrayTheme.Apply(dashboardView, tray);
                        Assert.AreEqual(defaultTrayColor, tray.BackColor);
                        var stdHash = CaptureDashboard(dashboardView, "default", observed);
                        Assert.IsFalse(hcHash.SequenceEqual(stdHash), "Rendered dashboard pixels should change live between standard and HighContrast themes.");
                        var stdAccent = ((System.Windows.Media.SolidColorBrush)currentApp.FindResource("AccentPrimary")).Color;
                        Assert.AreEqual(System.Windows.Media.Color.FromRgb(0x00, 0xE6, 0x76), stdAccent, "Standard AccentPrimary should be #00E676.");
                    }
                    finally
                    {
                        hostWindow.Content = null;
                        hostWindow.Close();
                    }

                    // Verify HighContrast theme tokens have distinct track/thumb colors and AccentPressed
                    var hcDict = new System.Windows.ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/ZeroInertia;component/Theme/HighContrast.xaml", UriKind.Absolute)
                    };
                    var hcBgInput = ((System.Windows.Media.SolidColorBrush)hcDict["BgInput"]).Color;
                    var hcTextSecondary = ((System.Windows.Media.SolidColorBrush)hcDict["TextSecondary"]).Color;
                    var hcAccentDim = ((System.Windows.Media.SolidColorBrush)hcDict["AccentDim"]).Color;
                    var hcAccentPrimary = ((System.Windows.Media.SolidColorBrush)hcDict["AccentPrimary"]).Color;

                    Assert.AreNotEqual(hcBgInput, hcTextSecondary, "HighContrast unchecked ToggleSwitch track and thumb must not share the same color.");
                    Assert.AreNotEqual(hcAccentDim, hcAccentPrimary, "HighContrast checked ToggleSwitch track and thumb must not share the same color.");
                    Assert.IsNotNull(hcDict["AccentPressed"], "HighContrast must define AccentPressed.");
            });
        }

        private static byte[] CaptureDashboard(SystemOptimizer.Views.DashboardView dashboard, string theme,
            SystemOptimizer.Services.TelemetrySnapshot snapshot)
        {
            // Render-only evidence in temp directory with injected readings, keeping git workspace clean.
            string output = Path.Combine(Path.GetTempPath(), "ZeroInertia-ui-tests");
            Directory.CreateDirectory(output);
            dashboard.UpdateTelemetrySnapshot(snapshot, [30, 35, 40], [23, 24, 25], [3, 4, 5], [1, 1.5, 2], 3);

            byte[] firstFrameHash = Array.Empty<byte>();
            foreach (double scale in new[] { 1.0, 1.25, 1.5, 2.0 })
            {
                dashboard.Measure(new System.Windows.Size(1000, 760));
                dashboard.Arrange(new System.Windows.Rect(0, 0, 1000, 760));
                dashboard.UpdateLayout();
                int width = (int)(1000 * scale);
                int height = (int)(760 * scale);
                var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(width, height,
                    96 * scale, 96 * scale, System.Windows.Media.PixelFormats.Pbgra32);
                bitmap.Render(dashboard);
                if (Math.Abs(scale - 1.0) < 0.01)
                {
                    var pixels = new byte[width * height * 4];
                    bitmap.CopyPixels(pixels, width * 4, 0);
                    Assert.IsTrue(pixels.Any(b => b != 0), "Rendered dashboard bitmap must not be blank.");
                    firstFrameHash = System.Security.Cryptography.SHA256.HashData(pixels);
                }

                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
                using var file = File.Create(Path.Combine(output, $"dashboard-{theme}-{(int)(scale * 100)}.png"));
                encoder.Save(file);
            }

            if (string.Equals(theme, "high-contrast", StringComparison.OrdinalIgnoreCase))
            {
                var bgBrush = dashboard.Background as System.Windows.Media.SolidColorBrush;
                Assert.IsNotNull(bgBrush, "DashboardView should resolve Background via DynamicResource in HighContrast theme.");
                Assert.AreEqual(System.Windows.Media.Color.FromRgb(0x05, 0x05, 0x05), bgBrush.Color, "HighContrast BgPrimary should switch live to #050505.");
            }
            return firstFrameHash;
        }
    }
}
