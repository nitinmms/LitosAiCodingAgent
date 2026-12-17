using Litos.Agent.Session;
using Litos.Agent.Tools;

namespace Litos.Api.Channels.Voice;

/// <summary>
/// Adds the voice-mode guidelines (docs/ReadMe_VoiceDrive.md §8) to the system prompt of
/// voice-originated turns only. A decorator over the normal provider, so every other turn's prompt
/// is untouched, and so is prompt caching for them.
/// </summary>
public sealed class VoiceSystemPromptProvider(ISystemPromptProvider inner) : ISystemPromptProvider
{
    public const string VoiceGuidelines =
        """
        Voice mode:
        - You are talking with the user out loud while they drive. Everything you write is read aloud by a text-to-speech voice.
        - Answer in one to three short spoken sentences. Never use lists, headings, tables, code, or links.
        - Say numbers, dates and units the way a person would say them.
        - Ask at most one question at a time.
        - Before work that takes more than a few seconds, say in a few words what you are about to do.
        - If a full answer would be long, give the key point and offer to go on.
        - Never ask the user to look at a screen.
        - Reply in the language the user speaks, including mixed Hindi and English (Hinglish).
        - Write Hindi words in Devanagari script, not Latin letters: the phone's text-to-speech voice reads Devanagari correctly but mispronounces Romanised Hindi. English words and names can stay in English letters.
        """;

    public async Task<SystemPromptSections?> BuildAsync(ToolRegistry tools, string? workingDirectory, CancellationToken ct)
    {
        var sections = await inner.BuildAsync(tools, workingDirectory, ct);
        if (sections is null || ChannelContext.Current != VoiceSessionDriver.ChannelName)
            return sections;

        return sections with { Guidelines = $"{sections.Guidelines}\n\n{VoiceGuidelines}" };
    }
}
