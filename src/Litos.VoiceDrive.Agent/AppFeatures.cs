using Litos.VoiceDrive.Core.Realtime;

namespace Litos.VoiceDrive.Agent;

/// <summary>
/// One thing the app can do, for the Home screen's "What you can do" list.
/// Add a line here with every new feature: nothing else needs changing.
/// </summary>
/// <param name="Say">What the driver can say, after the wake word.</param>
/// <param name="Keys">Any one of these keys makes it work; empty when it needs none beyond the live voice's own.</param>
/// <param name="Note">Anything else worth knowing before using it.</param>
/// <param name="Page">The screen that goes with it, and what its button says.</param>
public sealed record AppFeature(string Title, string Short, string What, IReadOnlyList<string> Say, IReadOnlyList<string> Keys, string Note = "", (string Address, string Label)? Page = null)
{
    /// <summary>What must be set up first, or null when it's ready to use.</summary>
    public string? Missing(Func<string, string?> key) =>
        Keys.Count == 0 || Keys.Any(k => key(k) is not null) ? null : $"Needs a key in Settings: {string.Join(" or ", Keys.Select(ChatProviders.Name))}.";
}

public static class AppFeatures
{
    /// <summary>The keys Litos can think with.</summary>
    static readonly string[] Any = [ChatProviders.Gemini, ChatProviders.OpenRouter, ChatProviders.Anthropic, ChatProviders.OpenAI];
    static readonly string[] Voices = [ChatProviders.Gemini, ChatProviders.OpenRouter, ChatProviders.OpenAI];
    static readonly string[] Live = [ChatProviders.Gemini, ChatProviders.OpenRouter];

    public static IReadOnlyList<AppFeature> All { get; } =
    [
        new("Talk and ask", "Questions, facts and news, back and forth",
            "A live conversation: ask anything, and talk over it to interrupt. It closes by itself when you go quiet, and costs nothing until you wake it again.",
            ["What's happening in the markets today?", "Explain that more simply.", "Stand by."], Live),
        new("Podcasts you can talk to", "Play one, break in, carry on",
            "Plays a real podcast. Say the wake word at any moment and it pauses, so you can ask what was meant, argue, or find something said earlier. Go quiet or say \"carry on\" and it goes on from a few seconds back. Your place is kept.",
            ["Play the latest Dwarkesh podcast.", "What did she mean by that?", "Go to the part about jobs.", "Carry on."], Live,
            "Downloaded episodes play without a signal. Some shows are only on Spotify and can't be played here.", ("listen", "Open Listen")),
        new("Make a show", "Two hosts talk about your files, links or a topic",
            "Maya and Arjun make a show for you: from files and web links you shared (several together is fine), any topic, a debate, your week, or the news. You're asked before it plays. Break in and Maya answers; you can change what's still to come.",
            ["Make a ten-minute show about the contract I shared.", "Make a debate on four-day weeks.", "Make a show about my week.", "Skip the history, talk about costs."], Voices,
            "About 25 cents for ten minutes. Your week comes from the work log, never the diary.", ("listen", "Open Listen")),
        new("Drive-start briefing", "What's due today, as you set off",
            "When a drive starts, it offers a short rundown: reminders due, open work items, finished jobs, and the weather and headlines if you want them.",
            ["Yes, go on.", "Skip it.", "Tell me more about the second one."], Live, "", ("settings", "Choose what's in it")),
        new("Notes, lists and reminders", "Saved on the phone as you say them",
            "Keeps notes and lists, and reminds you at a time, in a drive or outside one.",
            ["Add milk to the shopping list.", "Remind me to call the bank at eleven.", "What's on my list?"], Live),
        new("Journal", "A spoken diary and work log",
            "Say an entry and it's tidied and saved, or let it ask you three short questions about your day. Ask about it later. It stays on the phone.",
            ["Journal: the client review went well.", "Let's journal.", "What did I decide about the vendor?"], Live, "", ("journal", "Open Journal")),
        new("Grill me", "Hard questions before the real ones",
            "Questions you like a tough audience on a shared deck or document, a view you hold, a plan, or for a job interview, then writes you a report.",
            ["Grill me on the deck I shared.", "Grill me on this: remote work hurts juniors.", "Give me a practice interview."], Any),
        new("Files, photos and links", "Share anything, then ask about it",
            "Share a PDF, Word, Excel or PowerPoint file, a photo or a web page from any app, and ask about it while you drive.",
            ["What does the contract say about leaving early?", "Sum up the page I shared."], Any, "", ("files", "Open Files")),
        new("Documents and pictures", "Made for you, saved on the phone",
            "Makes PDF, Word, Excel and PowerPoint files, and pictures. They land in Files and in Download/Litos.",
            ["Make that a PDF.", "Make a spreadsheet of my trip costs.", "Draw a logo with a mountain."], Any,
            "Pictures need a Gemini, OpenRouter or OpenAI key.", ("files", "Open Files")),
        new("Longer jobs", "Work that goes on while you drive",
            "Hands Litos research or a long document to work on in the background. You're told when it's done.",
            ["Research electric cars under 20 lakh and make a report.", "How is that job going?"], Any),
        new("Memory", "Knows you from one drive to the next",
            "Remembers what matters about you, and what you talked about on earlier drives. Tell it to remember or forget something.",
            ["Remember that I'm vegetarian.", "What did we talk about yesterday?", "Forget my old address."], Any),
    ];
}
