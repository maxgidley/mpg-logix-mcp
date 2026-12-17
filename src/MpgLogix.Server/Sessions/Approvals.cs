using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using MpgLogix.Core;
using static ModelContextProtocol.Protocol.ElicitRequestParams;

namespace MpgLogix.Server.Sessions;

/// <summary>How an approval request ended.</summary>
public enum ApprovalKind
{
    /// <summary>The engineer filled in their name and ticked Approve.</summary>
    Approved,

    /// <summary>No form was shown: the skip setting is on, or the MCP client cannot show forms. The tool goes on the
    /// way it did before the form existed (a confirmation token for downloads, mode changes and online edits).</summary>
    NotAsked,
}

/// <summary>The outcome of <see cref="Approvals.RequestAsync"/>; <see cref="By"/> is the name typed in the form.</summary>
public sealed record Approval(ApprovalKind Kind, string? By = null, string? Reason = null)
{
    public bool Approved => Kind == ApprovalKind.Approved;
}

/// <summary>
/// The approval form: before anything changes a controller, the engineer sees what will happen and approves it in
/// the MCP client (an elicitation form with their name and an Approve tick). Declining, cancelling, leaving the box
/// unticked or the name empty stops the action. Turned off with <see cref="ServerSettings.SkipApprovalPromptVariable"/>.
/// </summary>
public sealed class Approvals(ServerSettings settings)
{
    /// <summary>How long the engineer has to answer before the action is called off.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromMinutes(10);

    public const string NameField = "name";
    public const string ApproveField = "approve";

    /// <summary>Asks the engineer through <paramref name="server"/>'s client.</summary>
    /// <exception cref="ToolException">Not approved: declined, cancelled, unticked, no name, or no answer in time.</exception>
    public Task<Approval> RequestAsync(McpServer server, string title, string summary, CancellationToken ct)
    {
        if (settings.SkipApprovalPrompt)
            return Task.FromResult(new Approval(ApprovalKind.NotAsked, Reason: $"{ServerSettings.SkipApprovalPromptVariable} is on"));
        if (server.ClientCapabilities?.Elicitation is null)
            return Task.FromResult(new Approval(ApprovalKind.NotAsked, Reason: "this MCP client cannot show approval forms"));
        return RequestAsync((request, token) => server.ElicitAsync(request, token), title, summary, ct);
    }

    /// <summary>Asks through <paramref name="ask"/> (testable).</summary>
    public async Task<Approval> RequestAsync(Func<ElicitRequestParams, CancellationToken, ValueTask<ElicitResult>> ask,
                                             string title, string summary, CancellationToken ct)
    {
        if (settings.SkipApprovalPrompt)
            return new Approval(ApprovalKind.NotAsked, Reason: $"{ServerSettings.SkipApprovalPromptVariable} is on");

        ElicitResult result;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            result = await ask(Form(title, summary), timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ToolException($"No answer to the approval form within {Timeout.TotalMinutes:0} minutes, so nothing was changed. " +
                                    "Call again to ask once more.");
        }

        if (!result.IsAccepted)
            throw new ToolException($"The engineer {(result.Action == "decline" ? "declined" : "cancelled")} the approval form, so nothing was changed. " +
                                    "Do not try again unless they ask.");
        var name = Text(result, NameField)?.Trim();
        if (!Flag(result, ApproveField))
            throw new ToolException("The approval form came back without Approve ticked, so nothing was changed. Do not try again unless the engineer asks.");
        if (string.IsNullOrEmpty(name))
            throw new ToolException("The approval form came back without a name, so nothing was changed. The person approving must type their name.");
        return new Approval(ApprovalKind.Approved, By: name);
    }

    /// <summary>The form: what will happen, the usual cautions, a name and an Approve tick.</summary>
    public static ElicitRequestParams Form(string title, string summary) => new()
    {
        Message =
            $"APPROVAL NEEDED: {title}\n\n{summary.Trim()}\n\n" +
            "Risk: this acts on a controller. Make sure the area is safe and you are the qualified person. " +
            "Lockout or MOC: confirm the lockout or management-of-change step is done first. " +
            "Rollback: keep the original project file and an upload of what the controller holds now.\n\n" +
            "Type your name and tick Approve only if you asked for this.",
        RequestedSchema = new RequestSchema
        {
            Properties = new Dictionary<string, PrimitiveSchemaDefinition>
            {
                [NameField] = new StringSchema { Title = "Your name", Description = "The person approving.", MinLength = 1, MaxLength = 100 },
                [ApproveField] = new BooleanSchema { Title = "Approve", Description = "Tick to allow this action.", Default = false },
            },
            Required = [NameField, ApproveField],
        },
    };

    private static string? Text(ElicitResult result, string field) =>
        result.Content is { } c && c.TryGetValue(field, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Flag(ElicitResult result, string field) =>
        result.Content is { } c && c.TryGetValue(field, out var v) && v.ValueKind == JsonValueKind.True;
}
