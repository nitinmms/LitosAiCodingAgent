# Voice Drive — making it feel like a conversation

**Status:** plan, 2026-12-17. Agreed split: **the user builds the Litos.Api side** (on the PC, in Docker);
**Claude builds the phone side** (the iPhone app `src/Litos.VoiceDrive.iOS`, then the same in the Android app).
**Builds on:** [ReadMe_VoiceDrive.md](ReadMe_VoiceDrive.md) (protocol §5, bridge §7, progress lines §13.6a) and
commit 418f684 (Hinglish in Devanagari with the Hindi voice).

## 1. The problem

From the drive log of 2026-12-16/17:

- **Long silences before the first word.** 6–11 s on ordinary questions, 26–40 s after a file job had run,
  and up to 84 s for a full answer. All the phone does meanwhile is a tone, then another every 15 s.
  The driver can't tell whether Litos heard them, is working, or is stuck.
- **Long jobs block the conversation.** The phone gives up after 3 minutes, but the PC keeps going. Any new
  question is steered into the running job (`StartOrSteerTurn`) instead of being answered.
- **Hindi answers arrive as one block.** `SentenceChunker` ends a sentence only at `.`, `?`, `!` or a line break,
  so a Devanagari answer, which ends sentences with `।`, isn't spoken until the whole answer is written.
- **Answers are too long** to listen to while driving.
- **Every turn waits 1.4 s of silence** after the driver stops talking, even when the sentence was clearly finished.

## 2. What other voice AIs do

| Practice | Who does it | What we take from it |
|---|---|---|
| First sound within about 1–1.5 s; past 2.75 s counts as late. People leave about 200 ms between turns. | [Twilio](https://www.twilio.com/en-us/blog/developers/best-practices/guide-core-latency-ai-voice-agents), [EVA-Bench](https://arxiv.org/pdf/2605.13841), [Stivers et al. via arXiv](https://arxiv.org/html/2404.16053v1) | Something audible within about 1.5 s of every question. |
| Silence sounds like hesitation, not like thinking. | [Deepgram](https://deepgram.com/blog/voice-ai-latency-why-pauses-read-as-hesitation) | Never leave a gap with no sound. |
| A short filler if the answer hasn't started after about 1.5 s, **once per turn**, without cancelling the real request. Too many fillers annoy. | [Agora](https://docs.agora.io/en/ai/build/shape-the-conversation/filler-words), [protoVoice on Vapi's pattern](https://protolabsai.github.io/protoVoice/explanation/natural-fillers.html), [Retell forum](https://community.retellai.com/t/too-much-backchanneling/1909) | The phone says "One moment" itself; no network needed. |
| Slow tools run in the background; the agent says "I'm on it", keeps talking, gives updates, and reports when done. The user can ask what's running or cancel it. | [LiveKit async tools](https://docs.livekit.io/agents/logic/tools/async/), [LiveKit blog](https://livekit.com/blog/async-tools-voice-agents), [Pipecat](https://docs.pipecat.ai/guides/learn/function-calling) | Background jobs on the PC, announced on the phone when finished. |
| Stream the first sentence to speech as soon as it's complete. | All of the above | Fix the `।` split and send stale text during streaming. |
| Decide the user has finished from what they said, not only from silence. | [OpenAI semantic VAD](https://developers.openai.com/api/docs/guides/realtime-vad), [LiveKit turn detection](https://docs.livekit.io/agents/build/turn-detection), [Picovoice](https://picovoice.ai/guide/voice-agents/voice-ux-latency-turn-taking/) | Shorter silence when the sentence sounds complete. |
| A fast model to talk, a slower one to work. | [RelayS2S](https://arxiv.org/html/2603.23346v1), [LiveKit](https://docs.livekit.io/agents/build/speech/) | Fast voice model; heavy work handed to the full agent. |
| The user can interrupt by speaking (barge-in). | OpenAI Realtime, Gemini Live | Later: hard over car Bluetooth because of echo. |

More reading: [HF latency playbook](https://huggingface.co/blog/dvalle08/voice-agent-latency-playbook),
[AAIF on where voice agents fail](https://aaif.io/blog/where-voice-agents-fail-in-production-part-1-latency-turns-and-interruptions).

## 3. Targets

| Moment | Today | Target |
|---|---|---|
| Driver stops talking → phone sends | 1.4 s fixed | 0.8 s when the sentence is complete, 1.4 s otherwise |
| Question sent → first sound | a tone, then silence | under 1.5 s (phone filler) |
| Question sent → first word of the answer | 6–11 s (26–40 s after a job) | 2–4 s for ordinary questions |
| Gap with no sound while working | up to 15 s | no more than about 8 s |
| A long job (e.g. make a PDF) | blocks the conversation for minutes | handed off within about 5 s; announced when done |

## 4. Litos.Api side (user, on the PC)

### 4.1 Sentence splitting — `SentenceChunker.cs`

1. **End sentences at `।` and `॥` as well**, and at `.`, `?`, `!` at the end of the buffer when the message has ended
   (already done by `Flush`). `।` is usually followed by a space but not always; accept it either way.
2. **Shorter first sentence.** Let the first sentence of a message go at about 8 characters (`minLength` for the
   first piece only), so "Sure, checking." plays at once; keep 20 after that.
3. **Flush stale text during streaming too.** `FlushStale` is only called on non-`TextDelta` events today, so a
   long run-on sentence waits until a tool runs or the message ends. Call it on every delta as well (and ideally
   on a timer, so text that stops arriving mid-sentence still goes out after 1.5 s).
4. Tests: a Devanagari answer of three sentences gives three `say` replies; "Sure, checking. The weather is…"
   gives "Sure, checking." first.

### 4.2 Voice prompt — `VoiceSystemPromptProvider.cs`

Keep the Hinglish/Devanagari lines from 418f684. Add:

- The first sentence answers the question, or says what you're about to do ("Let me look that up."). No preamble.
- Two or three short sentences for most answers. Offer more instead of giving it ("Want the details?").
- Before a step that will take more than a few seconds, say so in one short sentence.
- For anything that will take more than about 20 s (making a file, a long search, a calculation over many
  files), use the background job tool (§4.3) instead of doing it in the turn.

### 4.3 Background jobs (new)

The turn should end quickly; the work carries on.

1. **A `StartBackgroundJob` tool** for voice sessions (name it as you like). The agent calls it with a short title
   ("the trip expenses PDF") and the instructions. The tool returns immediately; the agent then says one line
   ("I'll make the PDF in the background and tell you when it's ready.") and the turn ends with `done`.
2. **The job runs in its own agent session**, not the voice session, so the next question isn't steered into it
   and the voice session stays fast. It can still use `SendToPhone`.
3. **When the job finishes or fails**, the PC sends a **`notice`** reply (§6) with one spoken line:
   "Your trip expenses PDF is ready. I've sent it to your phone." / "I couldn't finish the PDF: the folder was empty."
4. **Voice tools to manage jobs:** "what are you working on?" (list running jobs with their titles and how long
   they've run) and "stop the PDF" (cancel a job).
5. Optional: a progress `notice` for a job running more than about 2 minutes, no more than one every 2 minutes.
   Keep these rare: the driver didn't ask for them.

### 4.4 Faster turns

1. **Ack at once.** `ack` should go out the moment the bridge reads the request, before any model call
   (it does today; keep it that way).
2. **A fast model for the voice session** (ReadMe_VoiceDrive.md §15 question 3). Heavy work moves to background
   jobs (§4.3), which use the PC's normal model.
3. **Load memory once per drive**, not per turn, if it is being loaded per turn.
4. Keep the existing tool and progress lines (§13.6a). With the phone filler (§5.1) they no longer need to come
   early; 5 s and 12 s gaps are fine.

### 4.5 Checks

- An ordinary question ("what's the weather in Delhi") gives its first `say` within 4 s of the request in the log.
- A Hindi answer arrives as several `say` replies.
- "Make me a PDF of …" ends its turn within about 10 s; a `notice` arrives when the PDF is done; a question asked
  in between is answered normally.

### 4.6 Built in Litos.Api (2026-12-17)

§4.1–4.3 are built (by Claude, not the user as first planned); §4.4's fast voice model is left for later, and memory
needed no change (it is loaded by the workspace's `AGENTS.md` on the first message, not per turn in code).
Covered by `dotnet test tests/Litos.Api.Tests` (`VoiceJobsTests.cs` is new). Not yet tried in the car.

- **Sentences.** `SentenceChunker` ends a sentence at `।` and `॥` too, with or without a space after; the first
  sentence of a message (anything since the last `Flush`, i.e. the turn start or the last tool) may be 8 characters.
  `VoiceReplyComposer` calls `FlushStale` on every delta and has a `Tick()`, which `VoiceSessionDriver` calls every
  0.5 s while no event comes.
- **Prompt.** The §4.2 lines are in `VoiceSystemPromptProvider.VoiceGuidelines`, naming the job tools. A job's own
  turns get `VoiceJobs.Guidelines` instead: no questions, send files with `send_to_phone`, and end with a line
  `For the driver: …`.
- **Background jobs** (`Channels/Voice/VoiceJobs.cs`). `start_background_job(title, instructions)`,
  `list_background_jobs`, `stop_background_job(which)`, available only in the voice session itself. A job is its own
  AgentWorker turn (owner `voice-job`, session `job-{id}`) in ChannelContext `voice` with the phone's device id, so
  voice.json gates its tools as on a voice turn; it has its own cancellation, so cancelling or ending the voice turn
  doesn't stop it. At most 3 run at once. The job cannot see the voice conversation, so the tool tells the model to
  put everything into the instructions. When a job ends, a `notice` goes to the voice session: the job's
  `For the driver:` line, else "{Title} is ready." / "I couldn't finish {title}."; a job the driver stopped sends none.
  The job tools have no spoken tool line (they return at once). No progress notices (§4.3.5 left out).
- **After §5.7's PC findings** (that 16:00 session ran on the container from before these changes): a list number
  at the start of a line ("1.") is no longer a sentence end, so it isn't tacked onto the sentence before; the prompt
  limits poems, stories and lists to about four lines or three items. Long jobs and slow answers after a job should be
  gone with background jobs; to be checked in the next drive. The late pings at the start of a drive are not explained
  yet: the logs of that container are gone (it was recreated), so the next drive's log is needed.

## 5. Phone side (Claude, iPhone app first, then Android)

### 5.1 Instant filler and spoken progress — `DriveSession`

- **Filler.** If no `tool` or `say` has arrived **1.2 s** after the question was sent, the phone speaks a short line
  itself, once per turn, taking turns between a few: "One moment.", "Let me check.", "Sure, give me a second."
  If the last answer was in Devanagari, a Hindi line instead ("एक सेकंड।"), which the Hindi voice speaks
  (418f684's `Speaker.spokenLanguage`).
- **No silent gaps.** After that, if nothing has come for **8 s**, a soft tone; every second gap, a short spoken
  line ("Still on it.", "Still working on it.", "Bear with me.") instead; not "Nearly there", which the phone can't know. Any reply from the PC resets the clock, so the PC's own
  progress lines (§13.6a) take priority and the phone stays quiet while they're coming.
- **Don't talk over the answer.** A filler that has started is finished, then the answer plays; fillers never
  start once the first `say` has arrived.
- Replaces the current single tone plus a tone every 15 s.

### 5.2 Shorter wait after the driver stops talking — `SpeechListener`

- Silence needed to end the question: **0.8 s** if the live transcript looks complete, **1.4 s** if it ends in a
  word that means more is coming ("and", "but", "so", "the", "um", "aur", "ki", "toh", "matlab", …) or is under
  two words.
- On by default; the setting "Answer sooner when you've finished" turns it off (back to a fixed 1.4 s) if it cuts
  the driver off in the car.

### 5.3 `notice` replies

- `poll()` hands a `notice` to the existing announcement queue (the one received files use), so it's spoken
  when the phone is idle, or straight after the current answer, never in the middle of one.
- Shown in the conversation on the home screen.
- Older app builds ignore it (they log "no longer waiting for that turn"), so nothing breaks either way.

### 5.4 Barge-in (built 2026-12-17 in both apps)

- While a turn runs (Litos working or talking), the phone listens for the wake word on the car's microphone. "Hey
  Jarvis" stops Litos mid-word, sends `cancel` to the PC without waiting for it, and listens for the next question at
  once (no "Yes?": the driver is usually already talking).
- The threshold is the wake-word setting plus 0.15 (at most 0.9), so Litos's own voice coming back through the car's
  mic doesn't set it off. The hands-free link's voice-chat mode cancels most of that echo; Litos never says
  "Hey Jarvis" itself. **Needs a car test**: if it never fires over the car's speakers, lower the margin; if it fires
  on its own, raise it.
- "Stop", "never mind", "that's enough", "bas", "ruko", "rehne do" (and the Devanagari forms) on their own are never
  sent to Litos: the phone says "Okay." and goes back to waiting. This works for any follow-up, not only after a barge-in.
- Setting: "Interrupt by saying "Hey Jarvis"" (on by default). Tests: `Tests/BargeInTests.swift` (iPhone) and
  `tests/Litos.VoiceDrive.Core.Tests/BargeInTests.cs` (Android's shared core).
- **Android:** the logic is in `DriveSession` (Core); `IVoiceIo.WaitForBargeInAsync` has a default that never fires, so
  the CLI is unchanged. `AndroidVoiceIo` runs a second `WakeListener` on the `VoiceCommunication` input, which during
  the hands-free call is the car's mic with Android's echo cancellation applied.
- The 3-minute give-up stays, but with background jobs it should no longer be hit.

### 5.5 Built in the iPhone app (2026-12-17)

§5.1–5.3 are built and covered by `swift test` (65 tests; `Tests/ConversationFeelTests.swift` is new):
`DriveSettings.fillerAfter` (1.2 s) and `stillWorkingEvery` (now 8 s, every second gap spoken), `SpokenLines.fillers`,
`hindiFillers`, `stillOnIt`, `hindiStillOnIt`, `EndOfSpeech`, and `VoiceReplyTypes.notice`. Not yet tried in the car.
The phone's own lines show on the home screen as notices, not as Litos's answers.

### 5.6 Built in the Android app (2026-12-17)

The same behaviour, in `Litos.VoiceDrive.Core` (`DriveSession`, `DriveSettings.FillerAfter`/`StillWorkingEvery`,
`SpokenLines.Fillers`/`StillOnIt` and the Hindi ones, `SpokenLines.HasDevanagari`, `EndOfSpeech`), with the tests in
`tests/Litos.VoiceDrive.Core.Tests/ConversationFeelTests.cs` (85 tests pass). Two Android-only parts:

- **Shorter pause.** Android's recogniser decides on its own when speech has ended, so `AndroidVoiceIo` now asks it
  for partial results and calls `StopListening()` 0.8 s after the last new words when `EndOfSpeech` says the sentence
  looks finished; the recogniser then returns what it heard. Otherwise its own end-of-speech applies, as before.
  Setting: "Answer sooner when you've finished".
- **Hindi voice.** Text in Devanagari (Hindi answers and the Hindi fillers) is spoken with a `hi-IN` voice, falling back
  to the configured voice if the phone has none. The iPhone app got this in 418f684.

`VoiceReplyTypes.Notice` and `VoiceReply.ForNotice(text)` are in `Litos.VoiceDrive.Contracts`, ready for Litos.Api
to use. Not yet built for Android on this Mac (no .NET 11 SDK here): build the APK on the PC.

### 5.7 Simulator test (2026-12-17 afternoon) and fixes

**What worked (new build, 17:10 drive):** the filler came 1.3–2 s after every question; Litos's first words took
2–6 s, against 5–33 s on the old build at 16:00; barge-in fired all 3 times it was said and never by itself over
about 6 minutes of Litos talking (highest score 0.38 against the 0.65 needed); "stop" after a barge-in ended the
conversation.

**"Hey Jarvis" went dead at the end.** The wake word was heard every time (0.56–0.97). Speech recognition then
failed within 0.3 s ("Failed to initialize recognizer"), the phone said "Yes?" and "Sorry, I didn't catch that" (neither
was logged) and went back to waiting. The Simulator's log shows why: iOS sends recognition to the on-device recogniser
whenever it thinks the language model is installed, even when the app doesn't require on-device, and the Simulator's
en-IN model is only a placeholder (its `AssetData` holds just `Restore`; `mini.json` is missing). The model was
reinstalled at 13:42–13:43 and 17:17–17:18, matching the two broken stretches; in between, Apple's servers were used and
worked. A real iPhone downloads the full model. Moving the placeholder aside puts the Simulator back on Apple's servers,
but its asset updates bring it back (18:16 the same evening), so `src/Litos.VoiceDrive.iOS/scripts/keep-simulator-speech-online.sh`
keeps moving it aside while testing on the Simulator.

**Fixed in both apps:**
1. **Recognition that can't start is reported**, not passed off as "didn't catch that". `listen` throws
   `SpeechUnavailable` / `SpeechUnavailableException` when it fails before any speech, even after its retry. The phone
   then says "Sorry, I can't understand speech right now. Speech recognition isn't working on this phone." once, and
   plays a short falling tone each time after that, until a listen works again. "Yes?" and "Sorry, I didn't catch that"
   are now shown and logged like the phone's other lines. On iOS, the server's "Empty recognition" counts as silence,
   not a failure.
2. **Fillers follow the language of the question**, not of the last answer (an English question after a Hindi answer got
   "अभी देखता हूँ।"). `Hinglish.looksHindi` also recognises Hinglish in Latin letters ("aur kal ka weather").
3. **A longer wait (2 s) after an opener** such as "okay", "accha", "ab", "so", "toh" or "um" ("Okay ab aaj" and
   "Accha aaj" were sent mid-thought, even with the old 1.4 s). On Android this applies only where the app ends the
   listen early; Android's own end-of-speech can't be lengthened.

**Name hints (both apps, added the same evening).** "NIFT Raebareli" was heard as "nifty dry Bareilly" and "NIFT Drive
Bareilly" in follow-ups. `SpeechHints` now collects names from Litos's answers (runs of capitalised words, acronyms,
capitalised words inside a sentence; titles and initials stay with the name, a comma ends it, a capitalised word that
only starts a sentence doesn't count) and keeps the 50 most recent. Before each listen they go to the recogniser:
`contextualStrings` on iOS, biasing strings on Android 13+ (recognisers that don't support them ignore them).

**Seen on the PC side (§4):** long jobs still hit the phone's 3-minute limit, with later questions pushed into the job;
answers slowed to 25–33 s after a job ran in the 16:00 session (3–6 s in a fresh one); long poems and numbered lists
were read out, and "1." was split off as a sentence; three start-of-drive pings were acked 30 s or more late.

## 6. Protocol addition (both sides)

One new reply type, PC → phone; everything else is unchanged and `V` stays 1.

| Field | Value |
|---|---|
| `type` | `"notice"` |
| `turnId` | `notice-{id}`, a new id per notice (like `file-{fileId}` for files) |
| `seq` | `0` |
| `text` | one or two short sentences, ready to speak |

Deduplication id is `{turnId}:{seq}` as for every reply. Add `public const string Notice = "notice";` to
`VoiceReplyTypes` and a `VoiceReply.ForNotice(string text)` helper in `Litos.VoiceDrive.Contracts`; the iPhone app
mirrors it in `VoiceProtocol.swift`.

## 7. Order of work

| Step | Litos.Api (user) | Phone (Claude) |
|---|---|---|
| 1 | §4.1 sentence splitting, §4.2 prompt | §5.1 filler and spoken progress, §5.2 shorter wait, §5.3 `notice` |
| 2 | §4.3 background jobs + `notice`, §4.4 fast model | Android app: same as step 1 |
| 3 | — | §5.4 barge-in: built in both apps; needs a car test |

The phone work in step 1 doesn't depend on the PC changes; each side can be tested alone, then together in the car.
