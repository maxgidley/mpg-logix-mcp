using MpgLogix.Core;
using MpgLogix.Server;
using MpgLogix.Server.Sessions;
using MpgLogix.Server.Tools;
using ModelContextProtocol;

namespace MpgLogix.Tests;

public class TestOnEchoTests
{
    [Theory]
    [InlineData(1, "1", true)]
    [InlineData(true, "1", true)]
    [InlineData(true, "true", true)]
    [InlineData(false, "TRUE", false)]
    [InlineData(0, "false", true)]
    [InlineData(42, "42", true)]
    [InlineData(42, "43", false)]
    [InlineData(-7L, "-7", true)]
    [InlineData(12.5f, "12.5", true)]
    [InlineData(12.50001f, "12.5", true)]
    [InlineData(12.6f, "12.5", false)]
    [InlineData(1000.05, "1000", true)]
    [InlineData("Ready", "Ready", true)]
    [InlineData("Ready", "\"Ready\"", true)]
    [InlineData("Ready", "ready", false)]
    public void Values_match_as_expected(object actual, string expected, bool match) =>
        Assert.Equal(match, OnlineTools.Matches(actual, expected, null));

    [Fact]
    public void A_tolerance_widens_the_match()
    {
        Assert.False(OnlineTools.Matches(100, "103", null));
        Assert.True(OnlineTools.Matches(100, "103", 5));
        Assert.False(OnlineTools.Matches(12.5f, "13", 0.1));
    }

    private static ServerSettings Settings(bool live = false, bool download = false) =>
        new(live, download, true, Path.GetTempPath());

    [Fact]
    public async Task Download_is_refused_while_the_setting_is_off()
    {
        var ex = await Assert.ThrowsAsync<ToolException>(() => OnlineTools.Download(null!, new ProjectSessions(Settings()), Settings(), new Confirmations(), new Approvals(Settings()), new Progress<ProgressNotificationValue>()));
        Assert.Contains(ServerSettings.DownloadVariable, ex.Message);
    }

    [Fact]
    public async Task Download_then_run_needs_live_writes_too()
    {
        var ex = await Assert.ThrowsAsync<ToolException>(() => OnlineTools.Download(null!, new ProjectSessions(Settings(download: true)), Settings(download: true), new Confirmations(), new Approvals(Settings()), new Progress<ProgressNotificationValue>(), thenRun: true));
        Assert.Contains(ServerSettings.LiveWritesVariable, ex.Message);
    }

    [Fact]
    public async Task Mode_changes_and_tests_are_refused_while_live_writes_are_off()
    {
        var sessions = new ProjectSessions(Settings());
        var mode = await Assert.ThrowsAsync<ToolException>(() => OnlineTools.SetMode(null!, sessions, Settings(), new Confirmations(), new Approvals(Settings()), "run"));
        Assert.Contains(ServerSettings.LiveWritesVariable, mode.Message);
        var test = await Assert.ThrowsAsync<ToolException>(() => OnlineTools.TestOnEcho(null!, sessions, Settings(), new Approvals(Settings()), new Progress<ProgressNotificationValue>(), [new TestStep()]));
        Assert.Contains(ServerSettings.LiveWritesVariable, test.Message);
    }
}
