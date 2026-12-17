using System.Text.Json;
using ModelContextProtocol.Protocol;
using MpgLogix.Core;
using MpgLogix.Server;
using MpgLogix.Server.Sessions;

namespace MpgLogix.Tests;

public class ApprovalTests
{
    private static ServerSettings Settings(bool skip = false) => new(true, true, true, Path.GetTempPath(), skip);

    private static Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>> Answer(string action, string? name, bool? approve, List<ElicitRequestParams>? seen = null) =>
        (request, _) =>
        {
            seen?.Add(request);
            var content = new Dictionary<string, JsonElement>();
            if (name is not null) content[Approvals.NameField] = JsonSerializer.SerializeToElement(name);
            if (approve is not null) content[Approvals.ApproveField] = JsonSerializer.SerializeToElement(approve.Value);
            return ValueTask.FromResult(new ElicitResult { Action = action, Content = action == "accept" ? content : null });
        };

    [Fact]
    public async Task Approved_with_a_name_and_the_tick()
    {
        var seen = new List<ElicitRequestParams>();
        var a = await new Approvals(Settings()).RequestAsync(Answer("accept", "  Max G  ", true, seen), "Download the project to a controller", "Download X to Y.", default);
        Assert.True(a.Approved);
        Assert.Equal("Max G", a.By);
        var form = Assert.Single(seen);
        Assert.StartsWith("APPROVAL NEEDED: Download the project to a controller", form.Message);
        Assert.Contains("Download X to Y.", form.Message);
        Assert.Equal([Approvals.NameField, Approvals.ApproveField], form.RequestedSchema!.Required);
    }

    [Theory]
    [InlineData("decline", "Max", true, "declined")]
    [InlineData("cancel", "Max", true, "cancelled")]
    [InlineData("accept", "Max", false, "without Approve")]
    [InlineData("accept", "", true, "without a name")]
    [InlineData("accept", null, true, "without a name")]
    public async Task Anything_else_stops_the_action(string action, string? name, bool approve, string why)
    {
        var ex = await Assert.ThrowsAsync<ToolException>(() => new Approvals(Settings()).RequestAsync(Answer(action, name, approve), "t", "s", default));
        Assert.Contains(why, ex.Message);
        Assert.Contains("nothing was changed", ex.Message);
    }

    [Fact]
    public async Task The_skip_setting_asks_nothing()
    {
        var asked = false;
        var a = await new Approvals(Settings(skip: true)).RequestAsync((_, _) => { asked = true; return ValueTask.FromResult(new ElicitResult()); }, "t", "s", default);
        Assert.False(asked);
        Assert.Equal(ApprovalKind.NotAsked, a.Kind);
        Assert.False(a.Approved);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("0", false)]
    [InlineData("1", true)]
    [InlineData("on", true)]
    public void The_skip_setting_is_off_unless_set(string? value, bool skip)
    {
        var s = ServerSettings.FromLookup(n => n == ServerSettings.SkipApprovalPromptVariable ? value : null);
        Assert.Equal(skip, s.SkipApprovalPrompt);
    }
}
