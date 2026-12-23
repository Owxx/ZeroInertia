using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using SystemOptimizer.Core;
using SystemOptimizer.Services;
using SystemOptimizer.Views;

namespace SystemOptimizer.Tests;

[TestClass]
public class AppUpdateTests
{
    private sealed class FakeGitHub(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(answer());
    }

    private static async Task<UpdateCheckResult> Check(Func<HttpResponseMessage> answer, string current = "1.0.0")
    {
        using var http = AppUpdateService.CreateClient(new FakeGitHub(answer));
        return await AppUpdateService.CheckAsync(http, AppUpdateService.LatestRelease, current);
    }

    private static Func<HttpResponseMessage> Json(string body)
        => () => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    [TestMethod]
    [DataRow("v1.1.0", "1.0.0", UpdateCheckStatus.Available)]
    [DataRow("v1.0.10", "1.0.9", UpdateCheckStatus.Available)]
    [DataRow("v1.1.0", "1.1.0-beta", UpdateCheckStatus.Available)]
    [DataRow("v1.0.0", "1.0.0", UpdateCheckStatus.UpToDate)]
    [DataRow("v1.0.0", "1.2.0", UpdateCheckStatus.UpToDate)]
    [DataRow("v1.0.0", "1.1.0-beta", UpdateCheckStatus.UpToDate)]
    [DataRow("v1.1.0/../../../../evil", "1.0.0", UpdateCheckStatus.Failed)]
    [DataRow("newest", "1.0.0", UpdateCheckStatus.Failed)]
    public async Task Check_ComparesVersions_AndOnlyLinksToThisProject(string tag, string current, UpdateCheckStatus expected)
    {
        var result = await Check(Json($$"""{"tag_name":"{{tag}}","html_url":"https://evil.example/"}"""), current);
        Assert.AreEqual(expected, result.Status, result.Message);
        Assert.AreEqual(expected == UpdateCheckStatus.Available ? $"https://github.com/Owxx/ZeroInertia/releases/tag/{tag}" : null,
            result.Page?.AbsoluteUri);
    }

    [TestMethod]
    public async Task Check_ProblemsAreReported_NotThrown()
    {
        Assert.AreEqual(UpdateCheckStatus.NoRelease, (await Check(() => new(HttpStatusCode.NotFound))).Status);
        Assert.AreEqual(UpdateCheckStatus.Failed, (await Check(() => new(HttpStatusCode.Forbidden))).Status);
        Assert.AreEqual(UpdateCheckStatus.Failed, (await Check(() => new(HttpStatusCode.InternalServerError))).Status);
        Assert.AreEqual(UpdateCheckStatus.Failed, (await Check(() => throw new HttpRequestException("offline"))).Status);
        Assert.AreEqual(UpdateCheckStatus.Failed, (await Check(() => throw new TaskCanceledException("timeout"))).Status);
        foreach (string body in new[] { "<html>", "{}", "[]", """{"tag_name":5}""", """{"tag_name":null}""", new string(' ', 1024 * 1024 + 1) })
            Assert.AreEqual(UpdateCheckStatus.Failed, (await Check(Json(body))).Status, body.Length.ToString());
    }

    [TestMethod]
    public void AutomaticCheck_IsDueOncePerDay()
    {
        var now = new DateTime(2027, 1, 10, 12, 0, 0, DateTimeKind.Utc);
        Assert.IsTrue(AppUpdateService.IsCheckDue(null, now));
        Assert.IsFalse(AppUpdateService.IsCheckDue(now.AddHours(-23), now));
        Assert.IsTrue(AppUpdateService.IsCheckDue(now.AddHours(-24), now));
        Assert.IsTrue(AppUpdateService.IsCheckDue(now.AddDays(3), now), "A clock that was set back must not stop the checks.");
    }

    [TestMethod]
    public void LinkOpener_RefusesAnythingButHttps()
    {
        foreach (string address in new[] { "http://github.com/", "file:///C:/Windows/System32/calc.exe" })
            Assert.ThrowsException<ArgumentException>(() => LinkOpener.Open(new Uri(address)));
    }

    [TestMethod]
    public void Notice_AsksFirst_RemembersNo_AndShowsAnUpdateUntilLater()
    {
        WpfTestRunner.Run(() =>
        {
            var before = UserSettings.Current.CheckForUpdates;
            var window = new MainWindow();
            try
            {
                var notice = (Border)window.FindName("UpdateNotice");
                var text = (TextBlock)window.FindName("UpdateNoticeText");
                var yes = (Button)window.FindName("UpdateNoticeYesBtn");
                var no = (Button)window.FindName("UpdateNoticeNoBtn");
                void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                Assert.AreEqual(Visibility.Collapsed, notice.Visibility);

                UserSettings.Current.CheckForUpdates = null;
                Assert.IsTrue(window.StartUpdateChecksAsync().IsCompleted, "Nothing may go online before the user has answered.");
                Assert.AreEqual(Visibility.Visible, notice.Visibility);
                Click(no);
                Assert.AreEqual(false, UserSettings.Current.CheckForUpdates);
                Assert.AreEqual(Visibility.Collapsed, notice.Visibility);
                Assert.IsTrue(window.StartUpdateChecksAsync().IsCompleted);
                Assert.AreEqual(Visibility.Collapsed, notice.Visibility, "A no must not be asked again.");

                window.ShowUpdateResult(new(UpdateCheckStatus.UpToDate, "same"));
                Assert.AreEqual(Visibility.Collapsed, notice.Visibility);
                window.ShowUpdateResult(new(UpdateCheckStatus.Available, "Update available: v1.1.0", new Uri("https://github.com/")));
                Assert.AreEqual(Visibility.Visible, notice.Visibility);
                StringAssert.Contains(text.Text, "v1.1.0");
                Assert.AreEqual("DOWNLOAD", yes.Content);
                Click(no);
                Assert.AreEqual(Visibility.Collapsed, notice.Visibility);
                Assert.AreEqual(false, UserSettings.Current.CheckForUpdates, "Later must not change the setting.");
            }
            finally
            {
                UserSettings.Current.CheckForUpdates = before;
                UserSettings.Save();
                window.MiniHud.AllowClose = true;
                window.MiniHud.Close();
                window.Close();
            }
        });
    }

    [TestMethod]
    public void SettingsToggle_ShowsAndSavesTheChoice_AndResetAsksAgain()
    {
        WpfTestRunner.Run(() =>
        {
            var before = UserSettings.Current.CheckForUpdates;
            try
            {
                var settings = new SettingsView();
                var toggle = (Components.ToggleSwitch)settings.FindName("UpdateCheckToggle");
                UserSettings.Current.CheckForUpdates = null;
                settings.SyncSettingsState();
                Assert.IsFalse(toggle.IsChecked);
                UserSettings.Current.CheckForUpdates = true;
                settings.SyncSettingsState();
                Assert.IsTrue(toggle.IsChecked);
                Assert.IsNotNull(settings.FindName("CheckUpdatesBtn"));

                UserSettings.ResetAllToDefaults();
                Assert.IsNull(UserSettings.Current.CheckForUpdates);
            }
            finally
            {
                UserSettings.Current.CheckForUpdates = before;
                UserSettings.Save();
            }
        });
    }
}
