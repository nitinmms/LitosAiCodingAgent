# Voice Drive: the drive-start briefing

Design, 2026-12-29. Steps 1–4 built 2026-12-29 (§11); not yet tried in a car. This builds on the phone-first app (docs/ReadMe_VoiceDrive_PhoneFirst.md):
everything here runs on the phone, with no backend.

## 1. What it is

When a drive starts, the car's voice offers a short "here's your day": what's due today, what's still open, what
finished while you were away, and, if you want them, the weather and a headline or two on topics you follow. It lasts
under a minute. You can skip it, cut it short, or ask about any item.

> *(Drive starts. A soft chime.)*
> **Voice:** Morning. Want your rundown for today?
> **Driver:** Go on.
> **Voice:** Three things. Your reminder to call the bank is at eleven. Ravi's numbers for phase two are due Friday:
> you noted on Monday you need them first. And the contract summary you asked for last night is on your phone.
> Pune's dry today, 31 degrees. That's it.
> **Driver:** Remind me about Ravi tomorrow morning.
> **Voice:** Done, tomorrow at nine.

A later drive the same day gets only what's new since the last briefing, or nothing at all when there's nothing new.

Why this first: every piece it reads already exists on the phone (reminders and lists, the journal, memory,
background jobs, grillings), so it's cheap; and it turns the app from a tool the driver has to remember to use into
something that speaks first, once, at the moment it's useful.

## 2. Decisions (user, 2026-12-29: the proposals below, as recommended)

| # | Question | Proposed |
|---|----------|----------|
| 1 | How does it start? | **Offer first** ("Want your rundown?"), with a setting for **straight away** and one for **off**. |
| 2 | Which drives? | The **first drive of the day** gets the full briefing; later drives only **what's new** since the last one, silent when nothing is. |
| 3 | What does it include? | Reminders due today, missed ones, open work items from the **work log**, finished jobs and files waiting, a paused grilling. Weather and news topics **opt-in**. |
| 4 | Journal content? | **Work-log items only**, never diary content (passengers may hear it). |
| 5 | How long? | **Under a minute** (about 150 spoken words), most time-critical first. |
| 6 | Weather: where? | A **home city** in Settings (no GPS); left out when none is set. |

## 3. What goes in it, and in what order

Most time-critical first; each item one short sentence; nothing read when there's nothing to say.

1. **Due today**: reminders set for today, with their times, and any that rang while the driver wasn't driving
   ("missed"). Taken from `PhoneLists` (`WithReminders`, plus what `TakeForDrive` would hand the drive).
   The missed-reminder lines the drive already says at start (`PhoneReminders.ForDrive`) move into the briefing when
   it's on, so they aren't said twice.
2. **Open threads from the work log**: things noted as still open, due or waiting ("Ravi's numbers are due
   Friday"), from the last 7 days of work-log entries. These need a model to pick out (§4.2), so they come from a
   briefing prepared ahead.
3. **Coming up soon**: dated things from memory in the next few days ("Asha's birthday is Saturday"), also prepared
   ahead.
4. **Waiting for you**: background jobs that finished since the last drive and files made for the driver, the
   notices the drive already holds for the next drive (`_noticesForNextDrive`), folded in rather than read one by one;
   and a paused grilling (`GrillStore.DriveStartLine`).
5. **Open tasks**: a count and the top one or two from the lists ("You've five things on your list, the first is
   the car service"), only on the first drive of the day.
6. **Weather and topics** (opt-in): today's weather for the home city, and one headline each for up to three topics
   the driver follows (from Settings, or from memory when "use memory for topics" is on). Fetched live, at briefing
   time (§4.3).

Ending: "That's it." Then the conversation simply carries on; the driver can ask about any item ("tell me more about
the contract summary"), act on it ("remind me about Ravi tomorrow morning", "mark the car service done"), or say
"skip" at any point to stop.

## 4. How it works

### 4.1 Two halves: prepared ahead, and assembled at drive start

Speed matters: the briefing must start within a second or two of the chime, so nothing slow happens at drive start.

- **Prepared ahead (needs Litos's model):** the work-log open threads and memory's coming-up items. Litos prepares
  them in the background, so they're waiting when the next drive starts (§4.2). Stored in `briefing.json`.
- **Assembled at drive start (on the phone, instant, no model call):** reminders, missed reminders, open tasks,
  waiting notices, a paused grilling, plus the prepared items if they're fresh. `BriefingBuilder` turns these into a
  short plain-text brief for the live voice.
- **Fetched live (opt-in):** weather and topic headlines, by the live voice itself while it talks (§4.3).

### 4.2 Preparing ahead

A housekeeping turn, `PhoneLitos.PrepareBriefingAsync`, with only read tools: `journal_search` (work log, last 7
days) and `memory_search`/`memory_list`. Its instructions: list at most 3 open work items (due, waiting on someone,
promised) and at most 2 dated things in the next 3 days, each as one short spoken sentence with its date; nothing
from the diary; nothing already done; "none" when there is nothing. Its answer goes into `briefing.json` with the
time it was made.

When it runs:

- after the memory pass at the end of each drive (the drive's journal entries are in by then);
- at app start, if the prepared items are older than 12 hours;
- after a journal entry is added or edited on the screen (debounced, at most once every 10 minutes).

Prepared items older than 36 hours are not used. With no Litos key, or no signal when it last ran, the briefing simply
goes without them.

Cost: one short model call per drive, reading at most a week of work-log entries and a few memories.

### 4.3 Weather and topics (opt-in)

These change by the hour, so they are fetched when the briefing is given, not ahead. The brief tells the live voice:
"Then look up today's weather in {city} and one headline each on {topics}, and add a sentence each." With Gemini Live,
its own Google Search answers (as for any search since ee8dc68); with OpenRouter realtime it goes through ask_litos's
web search. The briefing is already speaking its first items while this runs, so the lookup doesn't delay the start.
If the lookup fails, those lines are simply left out.

### 4.4 Saying it: the live voice

`RealtimeDrive` gets a `Brief(string text)` entry, alongside `Remind` and `Notify`:

- **Offer first** (default): at drive start the phone opens a conversation with a soft chime, as a due reminder does
  in standby (`HoldReminder`'s path), and the voice asks once, "Want your rundown for today?". "Yes" → it gives the
  brief; "no" or silence → it stands by after the usual quiet minute, and the brief is dropped for this drive.
- **Straight away**: the same chime, then the brief, with no question.
- **Off**: nothing; the drive starts as today (and missed reminders are said as they are now).

The brief goes into the session's instructions as a held item with how to say it: under a minute, one sentence per
item, most urgent first, no lists or numbers read out as digits, offer nothing extra, end with "That's it", then carry
on normally. The driver interrupting is handled as any interruption is: the voice stops and answers.

If the driver wakes the voice themselves before the chime (the app started and they spoke at once), their request
comes first and the voice offers the briefing once afterwards.

### 4.5 First drive of the day, and later drives

`briefing.json` keeps `lastBriefed` (time) and the ids of what was said. On a later drive the same day, the builder
includes only items not said yet: a new reminder, a job that finished since, a newly missed reminder. Nothing new →
no chime, no briefing. A new day (the phone's local date) starts afresh.

### 4.6 Settings

A "Drive-start briefing" group in Settings:

- **Briefing**: Offer first (default) / Straight away / Off.
- **Weather for**: a city name, empty by default (no weather).
- **Topics**: up to three words or phrases ("cricket", "AI news", "Pune traffic"), empty by default; and a switch
  "Also use topics from memory", off by default.

Settings are already in the backup file and Android's own backup, so these come back after a reinstall.

## 5. Privacy

- Diary entries are never read (decision 4): only work-log items, and only open ones.
- The brief is assembled on the phone; the preparing turn sends a week of work-log entries and a few memories to the
  driver's own chosen model provider, as any Litos request does. Weather and topic lookups send only the city and the
  topics.
- Nothing from the briefing is saved to memory: its lines are marked private like journal lines (journal §6), so the
  memory pass doesn't re-learn the briefing's own words.

## 6. Where the code goes

| Piece | Where |
|-------|-------|
| `BriefingBuilder` (assembles the brief from its parts, decides first-of-day vs what's new) | `src/Litos.VoiceDrive.Agent/Briefing/BriefingBuilder.cs` |
| `BriefingStore` (`briefing.json`: prepared items, made-at, lastBriefed, said ids) | `src/Litos.VoiceDrive.Agent/Briefing/BriefingStore.cs` |
| `PrepareBriefingAsync`, its read-only tool set and prompt | `Agent/PhoneLitos.cs`, `Briefing/BriefingPrompts.cs` |
| `Brief(text)` and the chime-then-offer path | `src/Litos.VoiceDrive.Core/Realtime/RealtimeDrive.cs` |
| Reminders due today as items (not only the drive-start ones) | `src/Litos.VoiceDrive.Core/Tasks/PhoneLists.cs` |
| Wiring at drive start, missed reminders folded in, preparing after the memory pass and at app start | `src/Litos.VoiceDrive/Platforms/Android/DriveHost.cs` |
| Settings group | `VoiceSettings`, `Components/Pages/Settings.razor` |
| Tests | `tests/Litos.VoiceDrive.Agent.Tests/BriefingTests.cs`, `tests/Litos.VoiceDrive.Core.Tests` (Brief path) |

## 7. Build steps

1. **Builder and store**: `BriefingBuilder` from reminders, lists, notices, grilling and prepared items; first of
   day vs what's new; length cap; `BriefingStore`. Tests: order, empty briefing is null, what's-new only on a later
   drive, stale prepared items ignored, new day resets.
2. **Preparing**: `PrepareBriefingAsync` with the read-only tools, run after the memory pass, at app start and after
   screen edits. Tests: only work-log items reach the prompt, diary never; "none" stores nothing; no key skips it.
3. **Saying it**: `RealtimeDrive.Brief` with offer / straight away / off; missed reminders folded in; the driver
   speaking first. Tests (Core): chime then offer; no double reminders; off changes nothing.
4. **Weather and topics**: Settings group; the live-lookup instruction for each provider.
5. **Privacy**: briefing lines marked private for the memory pass. Test.
6. APK, then a car check (§8).

## 8. Exit checks (in a car)

- The chime and the offer come within 2 seconds of starting the drive; "go on" starts the brief at once.
- The brief is under a minute, sounds natural, and leads with what's due soonest.
- A second drive the same day says only what's new, or nothing.
- Asking about or acting on an item mid-brief works ("remind me about that tomorrow").
- No diary content is ever read out; nothing from the brief turns up in memory.
- Missed reminders are said once, not twice.

## 9. Not in this version

- A weekly review or an evening "today in review" (needs scheduling, parked).
- Traffic or travel time to a destination (needs GPS and a routing source, parked).
- Calendar events (no calendar access on the phone yet; Android's calendar provider could come later).
- Starting by itself when the car connects (the Bluetooth auto-start spike); until then the briefing comes when the
  driver presses Start.

## 10. Open questions for the user

1. Offer first by default, or straight away? (Proposed: offer first.)
2. Full briefing only on the first drive of the day, and what's new on later ones? (Proposed: yes.)
3. Work-log items only, never the diary? (Proposed: yes.)
4. Weather and news topics opt-in, with a home city and up to three topics in Settings? (Proposed: yes, off by
   default.)
5. Should an evening drive end with "anything for tomorrow?" instead of a rundown? (Proposed: later, not in this
   version.)

## 11. Built, 2026-12-29 (steps 1–4)

Built with the proposed answers to §10's questions 1–4 (question 5, the evening version, is left for later). Step 5
(briefing lines kept out of memory) and the car check (step 6) are not done.

- **Builder and store** (`src/Litos.VoiceDrive.Agent/Briefing/Briefing.cs`): `BriefingBuilder.Build` puts the brief
  together on the phone with no model call, from reminders due later today (with their times), Litos's prepared items
  (used for 36 hours), and on the first drive of the day the open tasks (a count and the oldest two) plus the weather
  and topic lines. A later drive the same day gets only items not said yet, and none at all when nothing is new.
  `BriefingStore` keeps `briefing.json` (prepared items, when, today's said keys).
- **Preparing ahead** (`PhoneLitos.PrepareBriefingAsync`): a housekeeping turn with only `journal_search`,
  `memory_search` and `memory_list` (`MemoryTools.ReadOnly`), at most 3 open work items and 2 dated things, parsed
  from "- " lines. Runs at the end of each drive (after the memory pass; not at every standby, to save model calls),
  at app start when older than 12 hours, and a minute after a journal change, at most every 10 minutes.
- **Saying it** (`RealtimeDrive.Brief`): standing by, it wakes the drive with the reminder chime and the model
  speaks first; in a conversation, it's handed over at the next pause as its own instructions. Offer first by default;
  "straight away" and "off" from Settings.
- **Weather and topics**: a "Drive-start briefing" group in Settings (when, weather city, up to three topics, topics
  from memory). The live voice looks them up with its search tool, or ask_litos.
- **Changed from the design while building**:
  - Missed and "next drive" reminders, notices for the next drive, and a paused grilling are *not* folded into the
    brief: they are still said the way they are today. That way nothing is lost when the driver declines the offer.
    The brief tells the voice to say those first, then offer the rundown. Reminders due later today are the only
    reminders in the brief, so nothing is said twice.
  - Journal entries marked "both" (diary and work) reach the preparing turn whole; its instructions say to use only
    their work parts.
- **Tests**: `BriefingTests` (12): no briefing when off or empty, first-drive content and order, later drive only
  new, new day, prepared items only while fresh, straight away, weather/topics alone, store reload and broken file,
  modes and topics, parsing, preparing with read-only tools then used and marked said, no key. Core: the briefing
  opens a conversation from standby (OpenRouter and Gemini) and is handed over as itself mid-conversation. Agent
  tests 121/121, core tests 212/212.

