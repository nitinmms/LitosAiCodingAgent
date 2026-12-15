using Litos.Tools.Shell;

namespace Litos.Api.Channels.Voice;

/// <summary>
/// Tool gate for voice-originated turns (docs/ReadMe_VoiceDrive.md §8), using the same Deny/Ask/Full
/// model as TelegramGatingApprovalGate. It wraps the whole existing gate chain (Telegram + MCP)
/// rather than sitting inside it, so on a voice turn voice.json alone decides, MCP tools included:
/// a tool not listed there is denied. Every other turn passes straight through to the inner gate.
///
/// Ask has no spoken yes/no flow yet, so it is treated as Deny; a driver can't tap a button.
/// </summary>
public sealed class VoiceGatingApprovalGate(IToolApprovalGate inner, VoiceConfigStore configStore) : IToolApprovalGate
{
    public Task<ApprovalDecision> RequestAsync(ToolInvocationPreview preview, CancellationToken ct)
    {
        if (ChannelContext.Current != VoiceSessionDriver.ChannelName)
            return inner.RequestAsync(preview, ct);

        var decision = configStore.Current.PermissionFor(preview.ToolName) == ToolPermission.Full
            ? ApprovalDecision.Approve
            : ApprovalDecision.Deny;
        return Task.FromResult(decision);
    }
}
