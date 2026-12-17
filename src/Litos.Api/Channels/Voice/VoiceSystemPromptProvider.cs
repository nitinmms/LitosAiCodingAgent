using Litos.Agent.Session;
using Litos.Agent.Tools;

namespace Litos.Api.Channels.Voice;

/// <summary>
/// Adds the voice-mode guidelines (docs/ReadMe_VoiceDrive.md §8) to the system prompt of
/// voice-originated turns only, or the background-job guidelines (VoiceJobs) to a job's turns. A decorator over the normal provider, so every other turn's prompt
/// is untouched, and so is prompt caching for them.
/// </summary>
public sealed class VoiceSystemPromptProvider(ISystemPromptProvider inner) : ISystemPromptProvider
{
    public const string VoiceGuidelines =
        """
        Voice mode:
        - You are talking with the user out loud while they drive. Everything you write is read aloud by a text-to-speech voice.
        - Your first sentence answers the question, or says what you are about to do ("Let me look that up."). No preamble.
        - Most answers are two or three short spoken sentences. Never use lists, headings, tables, code, or links.
        - Offer more instead of giving it ("Want the details?").
        - A poem, story, list or set of steps is short too: about four lines or three items, said as ordinary sentences without numbers, then offer the rest.
        - Say numbers, dates and units the way a person would say them.
        - Ask at most one question at a time.
        - Before a step that will take more than a few seconds, say so in one short sentence.
        - For anything that will take more than about 20 seconds (making a file, a long search, a calculation over many files), use start_background_job instead of doing it yourself, then tell the user in one short sentence that you'll do it in the background and let them know when it's ready. Use list_background_jobs when they ask what you're working on, and stop_background_job when they ask you to stop one.
        - Never ask the user to look at a screen.
        - Reply in the language the user speaks, including mixed Hindi and English (Hinglish).
        - Write Hindi words in Devanagari script, not Latin letters: the phone's text-to-speech voice reads Devanagari correctly but mispronounces Romanised Hindi. English words and names can stay in English letters.
        """;

    public async Task<SystemPromptSections?> BuildAsync(ToolRegistry tools, string? workingDirectory, CancellationToken ct)
    {
        var sections = await inner.BuildAsync(tools, workingDirectory, ct);
        if (sections is null || ChannelContext.Current != VoiceSessionDriver.ChannelName)
            return sections;

        // A background job runs in the voice channel (for its tools) but nobody hears it while it works.
        var guidelines = ChannelContext.Owner == VoiceJobs.Owner ? VoiceJobs.Guidelines : VoiceGuidelines;
        return sections with { Guidelines = $"{sections.Guidelines}\n\n{guidelines}" };
    }
}
