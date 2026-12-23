# Litos Voice Drive — talk to Litos from the car

**Status:** design 2026-12-14. Steps 1 (AWS) and 2 (contracts + bridge) built and live-checked 2026-12-15 (§13); phone app not started.
**Builds on:** Litos.Api's channel bridge pattern (`IChannelBridge`, `TelegramBridge`), `AgentWorker`.

## 1. Goal

While driving, the user talks to Litos through the car's speakers and microphone over Bluetooth. Litos
answers the way a person in the passenger seat would: short, spoken sentences, one question at a time,
no lists or code. Behind the voice it is the full Litos agent, including file work and calculations on
the user's own files.

The phone app is a **MAUI Blazor Hybrid app on Android**. It does voice only. The agent runs in the
**Litos.Api Docker container on the user's PC**, and the two talk through **AWS SQS**.

## 2. Decisions so far (user, 2026-12-14)

1. **The agent does not run on the phone.** Docker does not run on stock Android, and an in-app
   Litos.Agent loses the shell, Python, PTC and stdio MCP servers. Calculations on files need code
   execution, so the agent stays where those exist (§3).
2. **The agent runs in Docker on the user's PC**, not on AWS. The PC is the user's own machine with
   their files; nothing new to host or pay for.
3. **Phone and PC talk through AWS SQS.** The PC only makes outgoing calls, so it is never exposed
   to the internet, and messages wait in the queue across phone signal dropouts.
4. **MVP is for the user's own phone and car.** Sideloaded APK, one phone, one PC, one user.

## 3. Options considered

| Option | Verdict | Why |
|---|---|---|
| Litos.Api Docker image on the phone | Rejected | Stock Android kernels can't run Docker. Android 16's Linux Terminal VM (Pixel only) or a rooted phone might, but neither is something to build on. |
| Litos.Agent inside the MAUI app (file tools + Tavily, no PTC) | Rejected for now | Works technically (Litos.Agent has no package dependencies), but no code execution, so no real calculations. Kept as a possible offline mode later. |
| Litos.Api on AWS EC2, phone calls it over HTTPS | Rejected | Loses the user's own files, puts an auto-approving agent with a shell on the public internet, and needs the turn-cancelled-on-disconnect fix ([AgentWorker.cs:320](../src/Litos.Api/AgentWorker.cs#L320)). |
| PC + Tailscale, phone calls Litos.Api's SSE endpoint directly | Fallback | No bridge code and true token streaming, but needs a VPN on the phone, the disconnect fix, and buffers nothing during dropouts. Fine for a quick experiment. |
| **PC + AWS SQS** | **Chosen** | No inbound ports, survives dropouts, fits the existing bridge pattern. |

## 4. Architecture

```
Phone (MAUI: voice only)                       AWS SQS                         User's PC (Docker)
  speech-to-text ─► send {turn} ──────► litos-voice-requests.fifo ──long poll──► Litos.Api
                                                                                 └ SqsBridge ─► AgentWorker
  text-to-speech ◄─ long poll ◄──────── litos-voice-replies.fifo ◄── ack/tool/say/done ─┘
                                                                                 /workspace = mounted folder
                                                                                 (python3, shell, file tools)
```

- The **phone** turns speech into text, sends it, and speaks what comes back. It has no Litos.Agent,
  no model keys and no markdown handling.
- The **PC** does everything else: runs the turn, turns the event stream into speakable sentences,
  and decides what tools a voice session may use.
- Message types are shared through a small contracts project (§9), so phone and PC can't drift apart.

## 5. Message protocol (v1)

All messages are JSON with `"v": 1`.

### Phone → PC (`litos-voice-requests.fifo`)

```json
{ "v": 1, "type": "turn", "deviceId": "…", "sessionId": "…", "turnId": "…", "text": "…", "sentAt": "2026-12-14T08:01:02Z" }
```

| type | Meaning |
|---|---|
| `turn` | The user said something. Starts a turn, or steers the running one (`AgentWorker.StartOrSteerTurn` already does both). |
| `cancel` | The user pressed the steering-wheel button while Litos was talking or working. Cancels the turn identified by `turnId`. |
| `ping` | Sent when the app starts a drive; the PC answers `ack`, so the app can say "connected" or "your computer isn't answering" before the first question. |

`MessageGroupId` = `sessionId`; `MessageDeduplicationId` = `turnId` (or `turnId:cancel`).

### PC → phone (`litos-voice-replies.fifo`)

```json
{ "v": 1, "type": "say", "turnId": "…", "seq": 3, "text": "The total for March is four thousand two hundred dollars." }
```

| type | Sent when | Phone does |
|---|---|---|
| `ack` | Bridge picked up the request | Stops the "not answering" timer, plays a short thinking tone |
| `tool` | `ToolCallStarted`, only when the model didn't just say what it's doing itself | Speaks the short line in `text`, e.g. "Let me work that out." At most one per 5 s; the model's own narration counts toward that gap. |
| `say` | A sentence of the reply is complete | Queues it for text-to-speech |
| `done` | Turn finished | Goes back to listening after the last `say` is spoken |
| `error` | Turn failed or was refused | Speaks `text` (already user-friendly), goes back to listening |

`MessageGroupId` = `sessionId`; `MessageDeduplicationId` = `turnId:seq`. The phone sorts by `seq`
and drops messages whose `turnId` is not the current turn's (the answer is still in the session
transcript, viewable later).

### Timing rules

| Rule | Value | Why |
|---|---|---|
| `SendMessage` slow or failing | "I'm having trouble with the signal, I'll keep trying." Retry with the same `turnId` (deduplicated, so never run twice) | The phone's own network, not the PC; must not be reported as "PC not answering" |
| No `ack`, counted **from `SendMessage` success** | 10 s → "Still trying to reach your computer." (keep waiting); 30 s → "Your computer at home isn't answering." (back to listening) | PC off, asleep, or Docker down. A normal `ack` takes under a second; the thinking tone plays locally at end of speech, so the wait is never silent. Changed from a single 5 s cutoff (user, 2026-12-14): a false "not answering" mid-drive is worse than a longer wait, and the drive-start `ping` has already shown the PC is up. |
| No `say`/`tool` for a while | 15 s → soft "still working" tone, repeating | Car must not sit in silence |
| Phone stops waiting | 3 min → "This is taking a while. I'll keep going; ask me later." | Long jobs keep running on the PC |
| Stale request | Bridge drops any request with `sentAt` older than 60 s | A command must never run when the PC wakes up hours later |

## 6. Phone app (`Litos.VoiceDrive`, MAUI Blazor Hybrid, `net11.0-android`, Android 12+)

> **Built 2026-12-15 (step 3).** What changed from the plan below after the car test (§13.2): the app waits
> for a **wake word** ("Hey Jarvis" for now, openWakeWord on the phone mic) instead of a Start-and-listen
> loop, and uses the car's hands-free link only for the conversation itself. The non-Android parts
> (conversation flow and §5 timing rules, queue link, pairing, wake-word engine) are in
> `Litos.VoiceDrive.Core` and tested on a PC; `Litos.VoiceDrive.Cli --drive` runs that same flow against
> the real queues with the console as the audio. Targets `net11.0-android` because this PC has no .NET 10 SDK.
>
> Flow per exchange: wake word (phone mic, silent, music keeps playing) → `SpeechRecognizer` on the phone mic
> for a question said in the same breath (3 s) → car hands-free on → if nothing yet, "Yes?" and listen on the
> car mic (6 s) → send → ack/tool/say/done spoken on the car → follow-ups without the wake word for 8 s →
> hands-free off, back to waiting. Steering-wheel Next/Previous (the only keys the car test saw) = Talk while
> waiting, Interrupt while working or speaking. With "Only listen in the car" on (default), the wake word is
> only listened for while a Bluetooth hands-free device is connected.

The Blazor UI is for settings and for reading the conversation afterwards. **All audio is native C#
against Android APIs** in `Platforms/Android`; the WebView's speech APIs are not reliable.

### Screens

- **Drive:** one large Start/Stop button, connection state, and the live transcript.
- **Settings:** "Scan pairing code" (QR from `VoiceSetup.razor`, §7) fills in region, queue URLs,
  `deviceId` and the phone's AWS key (stored in `SecureStorage`, backed by the Android Keystore);
  manual entry as a fallback. Voice (TTS voice and speed), and a "Test connection" button that sends `ping`.

### Voice loop (foreground service, type `microphone`)

```
Idle ─Start─► Listening ─end of speech─► Sending ─ack─► Waiting ─say─► Speaking ─done─► Listening
                ▲                            │ 30 s, no ack               │ button: cancel
                └──── "not answering" ◄──────┘                            └──► Listening
```

1. **Audio routing:** Bluetooth hands-free (`MODE_IN_COMMUNICATION` + `setCommunicationDevice` on
   the car's SCO device). Uses the car's microphone and the car's echo cancellation; audio is
   call quality (narrowband).
2. **Listening:** Android `SpeechRecognizer` (on-device on Android 13+), restarted after each
   utterance. Short chime when it starts listening.
3. **Speaking:** Android `TextToSpeech`, one `say` message at a time.
4. **Steering-wheel button** via `MediaSession`: while speaking or waiting → `cancel` + listen;
   while idle → listen.
5. **Polling:** `ReceiveMessage` with `WaitTimeSeconds=20`, `MaxNumberOfMessages=10`, in a loop while
   a drive is active; delete each message after it is queued for speech.
6. **Session:** a new `sessionId` per drive (Start press). The transcript lives on the PC.

**Permissions:** `RECORD_AUDIO`, `BLUETOOTH_CONNECT`, `FOREGROUND_SERVICE`,
`FOREGROUND_SERVICE_MICROPHONE`, `POST_NOTIFICATIONS`, `INTERNET`.

**Packages:** `AWSSDK.SQS`. Release builds use `TrimMode=partial` until trimming is shown safe for
the AWS SDK and `System.Text.Json` reflection.

## 7. PC side: `SqsBridge` in Litos.Api

**Set up exactly like the Telegram integration** (user, 2026-12-14). Telegram in Litos.Api is: a secret
read at startup (`TELEGRAM_BOT_TOKEN`; bridge only registered when present), an admin page
(`TelegramSetup.razor`: Enabled toggle, pairing, per-tool permissions), state persisted in
`/data/telegram.json`, and a restart at boot when it was left Enabled. Voice mirrors each part:

| Telegram | Voice |
|---|---|
| `TELEGRAM_BOT_TOKEN` in `.env` | `LITOS_VOICE_AWS_ACCESS_KEY_ID` + `LITOS_VOICE_AWS_SECRET_ACCESS_KEY` (the `litos-voice-pc` user) in `.env`, or `LITOS_VOICE_AWS_PROFILE` outside Docker; bridge registered only when present. The usual `AWS_*` variables are **ignored** (`VoiceAwsCredentials`): the first live run found this PC's environment already held a broader Bedrock user's key, which the SDK's default chain prefers over `AWS_PROFILE`. The region is read from the queue URLs. |
| `TelegramConfig` / `TelegramConfigStore` → `/data/telegram.json` | `VoiceConfig` / `VoiceConfigStore` → `/data/voice.json`: `Enabled`, queue URLs, paired devices, `ToolPermissions` |
| `TelegramSetup.razor` | `VoiceSetup.razor`: Enabled toggle, queue URLs, "Test queues" button, tool permissions, paired phones, pairing QR |
| `TelegramPairing` (QR links a chat) | `SqsBridge.CreatePairing`: the page shows a QR (`VoicePairingPayload` JSON) with the queue URLs and a new `deviceId`; the admin may paste the phone user's key so it goes into the QR too (used to draw the QR, never saved). The app scans it, so nothing is typed on the phone. Requests from unknown `deviceId`s are dropped. |
| `TelegramGatingApprovalGate` (Deny/Ask/Full per tool) | `VoiceGatingApprovalGate` with the same Deny/Ask/Full model (§8) |
| Restarted at boot if Enabled | Same |

Built in `src/Litos.Api/Channels/Voice/` (namespace `Litos.Api.Channels.Voice`), modelled on `Channels/Telegram/`:

| Class | Job |
|---|---|
| `VoiceConfig`, `VoiceConfigStore`, `VoiceAwsCredentials` | As in the table above |
| `IVoiceQueue`, `SqsVoiceQueue` | The two queues behind a small interface, so the bridge and driver are tested against an in-memory fake |
| `VoiceRequestFilter` | Accept / Malformed / WrongVersion / UnknownDevice / Stale (older than 60 s, or more than 60 s in the future) |
| `SqsBridge : IChannelBridge` | Long-polls the request queue (20 s), drops stale messages and unknown devices, deletes each request **as soon as it is accepted** (a long turn would outlast the visibility timeout and run twice), hands it to the driver. Registered next to `TelegramBridge` in `Program.cs`. |
| `VoiceSessionDriver` | Sends `ack`, calls `AgentWorker.StartOrSteerTurn` (owner `voice`) inside `ChannelContext.RunAsAsync("voice", deviceId, …)` with a per-turn `CancellationTokenSource` (so `cancel` works and the phone's connection never matters), then streams replies in the background so the receive loop stays free for a `cancel`. A `turn` that steers into the running turn moves the answer to the new turn id. A turn that says nothing gets "Sorry, I couldn't get an answer just now." before `done`. |
| `VoiceReplyComposer` | Events → replies: `CodeFenceStripper` → `SentenceChunker` → `SpeakableText`, tool lines, a fixed error line (internals never spoken) |
| `SentenceChunker` | Collects `TextDelta`s; emits a sentence at `. ? !` + whitespace or a line break, at least ~20 characters, or after 1.5 s without a boundary. |
| `SpeakableText`, `CodeFenceStripper` | Strips markdown (headings, bullets, emphasis, rules, tables → comma lists); replaces the first code block of a turn with "I've put the details in the conversation log" (later ones vanish); shortens URLs to their site name; leaves numbers to the TTS engine. |
| `ToolLines` | Maps a tool name to a spoken line (e.g. `shell` → "Let me work that out.") |
| `VoiceSystemPromptProvider` | Decorator over the normal system prompt: adds the voice guidelines (§8) on voice turns only |
| `VoiceGatingApprovalGate` | See §8. |

Phone-shaped behaviour (sentence size, speakable text) lives on the PC so there is one place to tune
it and the phone stays simple.

## 8. Voice mode

### System prompt addition (voice sessions only)

> You are talking with the user out loud while they drive. Answer in one to three short spoken
> sentences. Never use lists, headings, tables, code, or links. Say numbers, dates and units the way
> a person would say them. Ask at most one question at a time. Before work that takes more than a few
> seconds, say in a few words what you are about to do. If a full answer would be long, give the
> key point and offer to go on. Don't ask the user to look at a screen.

### Model

Not built: voice turns use the PC's normal model, because `AgentWorker` has one global model and a
per-turn override needs its own change (model, context length and compaction all follow it). The
live check ran on the PC's default (`deepseek/deepseek-v4.1-flash-1017` via OpenRouter): first spoken
words after 3–8 s. A separate fast voice model stays an open question (§15).

### Tools and approvals (`VoiceGatingApprovalGate`)

Same Deny/Ask/Full per-tool model as `TelegramGatingApprovalGate`, set on `VoiceSetup.razor` and
saved in `voice.json`. Read-only tools (`read_file`, `list_directory`, `grep`, `web_search`) never
reach a gate, as with Telegram.

| Tool | MVP default | Notes |
|---|---|---|
| `shell`, `write_file`, `edit_file` | Full | **The container is the boundary:** only the mounted folder is visible. Needed for calculations. |
| MCP tools, `send_file`, anything not listed | Deny | The model is told the tool was refused and says so |
| Any tool set to Ask | Treated as Deny in the MVP | The Voice page offers only Deny/Full. Later: spoken "Shall I? Yes or no." resolved through `PendingApprovalStore`, the same store Telegram's Approve/Deny buttons use |

As built, `VoiceGatingApprovalGate` wraps the whole existing chain (`McpAwareApprovalGate` around the
Telegram or auto gate): on a voice turn `voice.json` alone decides; every other turn passes through unchanged.

## 9. Projects

| Project | Target | Contents |
|---|---|---|
| `src/Litos.VoiceDrive.Contracts` | `net10.0` | Message records (§5), JSON options, protocol version |
| `src/Litos.Api/Channels/Voice/` + `Components/Pages/VoiceSetup.razor` (`/voice`) | existing | §7 |
| `src/Litos.VoiceDrive.Core` | `net10.0` | `DriveSession` (conversation flow, §5 timing rules) behind `IVoiceIo`; `SqsPhoneQueue`, `PhonePairing`, `LinkCheck`; `WakeWordDetector` (openWakeWord ported to C#, ONNX Runtime) and its models |
| `src/Litos.VoiceDrive` | `net11.0-android` | MAUI Blazor Hybrid app (§6). Not in `LitosAiAgent.slnx`, so the solution builds without the Android workload |
| `tests/Litos.VoiceDrive.Core.Tests` | `net10.0` | `DriveSession` against a scripted queue and scripted audio (every §5 rule), pairing codes, link check, and the wake-word engine on two recorded clips (same scores as Python openwakeword 0.6.0) |
| `spikes/Litos.VoiceDrive.AudioSpike` | `net11.0-android` | Step 0 car audio test app (§13.2) |
| `src/Litos.VoiceDrive.Cli` | `net10.0` | Console stand-in for the phone: `--profile litos-phone --requests <url> --replies <url> --device <id>`, then type a line (or `--say "…"` for one scripted turn); prints `ack`/`tool`/`say`/`done` with timings. Reads only the named AWS profile, never ambient `AWS_*` variables. |
| `tests/Litos.Api.Tests/Channels/Voice/` (namespace `…Channels.VoiceDrive`: `…Channels.Voice` clashes with Telegram.Bot's `Voice` type in the Telegram tests) | existing | Chunker, speakable text, code fences, composer, contracts, filter, config store, gate, prompt decorator, credentials, and bridge + driver end to end over a real `AgentWorker` with a scripted provider and `FakeVoiceQueue` |

## 10. AWS setup

### Queues (same region, nearest the user)

| Queue | Type | Retention | Visibility timeout | Receive wait |
|---|---|---|---|---|
| `litos-voice-requests.fifo` | FIFO | 60 s (the minimum) | 30 s | 20 s |
| `litos-voice-replies.fifo` | FIFO | 15 min | 30 s | 20 s |

Server-side encryption (SSE-SQS) on. No dead-letter queue in the MVP.

### IAM users

`litos-voice-phone`:

```json
{
  "Version": "2012-10-17",
  "Statement": [
    { "Effect": "Allow", "Action": "sqs:SendMessage",
      "Resource": "arn:aws:sqs:<region>:<account>:litos-voice-requests.fifo" },
    { "Effect": "Allow", "Action": ["sqs:ReceiveMessage", "sqs:DeleteMessage"],
      "Resource": "arn:aws:sqs:<region>:<account>:litos-voice-replies.fifo" }
  ]
}
```

`litos-voice-pc`: the same with the two queues swapped, plus `sqs:GetQueueAttributes` on both (the Voice page's "Test queues" button).

**Cost:** an idle phone polling every 20 s makes about 180 requests an hour; a day of driving stays
far inside the SQS free tier of 1 million requests a month.

## 11. PC setup

- Litos.Api container with `--restart unless-stopped`, the `litos-voice-pc` key in its `.env` as
  `LITOS_VOICE_AWS_ACCESS_KEY_ID` / `LITOS_VOICE_AWS_SECRET_ACCESS_KEY` (everything else is set on the
  `/voice` page), and **only**
  the folder the agent should work on mounted at `/workspace` (e.g. a dedicated `LitosVoice` folder).
- Docker Desktop starts at sign-in; Windows power settings keep the PC awake.
- Office/Buzzies are not available by voice: they need Windows COM and the agent is in a Linux container.

## 12. Security

1. **Whoever has the phone's AWS key can make the PC run commands** in the container. The key is
   scoped to the two queues, stored in `SecureStorage`, and rotated from the IAM console if the phone
   is lost.
2. **The container is the boundary.** Mounting a user profile or a whole drive makes (1) much worse.
3. **No inbound ports** on the PC or router; the PC's AWS key can only read requests and send replies.
4. **Stale requests are never run** (60 s retention + `sentAt` check).
5. Requests carry no signature beyond IAM in the MVP. If more than one phone or user is ever added,
   switch the phone to Cognito and add `deviceId` checking on the bridge.

## 13. Build plan

| Step | What | Done when |
|---|---|---|
| **0. Car audio spike** | Throwaway MAUI app on the user's phone, in the user's car | (a) `SpeechRecognizer` hears the **car** microphone in hands-free mode; (b) steering-wheel button reaches `MediaSession` while hands-free audio is active; (c) listen/speak loop survives 20 min with the screen locked. **(a) and (b) done 2026-12-15, (c) replaced by the wake-word test**, see §13.2. |
| 1. AWS | Queues + IAM users (§10) | `aws sqs send-message` / `receive-message` work with each user's key. **Done 2026-12-15** (`us-east-1`, policies use `*` for region/account): ping and ack round trip passed; phone reading requests, phone sending replies, PC sending requests, PC reading replies, `list-queues` and S3 all refused; queue settings match §10. |
| 2. Contracts + bridge | §5, §7, §8 with unit tests; `VoiceSetup.razor`; `Litos.VoiceDrive.Cli` | From the CLI: "what's the total of column B in sales.xlsx" gets a correct spoken-style answer; `cancel` stops a long turn; a request older than 60 s is dropped. **Done 2026-12-15**, see §13.1. |
| 3. Phone app | §6 | Full loop on the phone at a desk, Bluetooth speaker standing in for the car. **Built 2026-12-15**; core flow checked live from the CLI (§13.3); not yet run on the phone. |
| 4. Drive test | Real commute | One calculation on a mounted file, one web question, one deliberate dead zone; log time from end of speech to first spoken word |

Step 0 is the only real feasibility risk; steps 1–2 can run in parallel with it.

### 13.1 Step 2 live check (2026-12-15)

Litos.Api from source on this PC (throwaway Postgres container, isolated `LITOS_STATE_DIR`, workspace =
a scratch folder with a 6-row `sales.csv`), talking through the real `us-east-1` queues to
`Litos.VoiceDrive.Cli` with the `litos-phone` profile. Model: the PC's default, deepseek-v4.1-flash.

| Ask | Heard | Correct | Timings (from send success) |
|---|---|---|---|
| March revenue across both regions | "March total is two thousand six hundred - fourteen seventy-five North plus eleven twenty-five South." "Want the full quarter too?" | yes (2,600) | ack 0.9 s, first words 4.4 s, done 6.1 s |
| Script: South average per month (shell + write_file under voice Full) | "South averages about one thousand and twenty-eight per month…" | yes (1,028.33) | ack 0.8 s, first words 3.2 s, done 20.7 s |
| Highest month (after the tool-line fix) | "March, at two thousand six hundred total across both regions." | yes | ack 3.3 s (first poll after a restart), done 9.9 s |
| "Delete sales.csv." from an unpaired device id | nothing (no ack); bridge logged `UnknownDevice` | file still there | — |

`cancel`, stale requests, steering and reply-send failures are covered by `SqsBridgeTests` (fake queue,
real `AgentWorker`), not by the live run. `/voice` was not clicked through; the live run seeded `voice.json` directly.

Found and fixed during step 2:

1. **Ambient AWS keys** (see §7 table): bridge and CLI now read only their own key.
2. **Redundant tool lines** ("Let me check the file." then "Let me look at that file."): a tool line is
   skipped when the model has just said what it's doing.
3. **`AgentWorker` (all channels): a session could stay "active" forever.** `StartOrSteerTurn` re-registered
   the turn after starting it; a turn that finished first had already removed itself, so every later
   message was steered into nothing. Now only re-registered while still the same turn.
4. **`AgentWorker` (all channels): a failed model lookup hung the turn.** `EnsureModelResolvedAsync` ran
   before the turn's `try/finally`; if `ListModelsAsync` threw (a network blip), the event stream never
   completed and the session was never released. Now inside the `try`. Both have regression tests that
   fail on the old code.

### 13.2 Step 0 car audio test (2026-12-15)

Samsung Galaxy M34 (Android 16) in a Maruti Suzuki, `spikes/Litos.VoiceDrive.AudioSpike`.

| Check | Result |
|---|---|
| Speech on the car speakers (`TextToSpeech`, voice-call attributes, `setCommunicationDevice` on the car's SCO device) | Works. The switch completes about 0.5 s after the call; the car shows a "call" with the phone's number while it is on. The link drops by itself about 30 s after the last audio. |
| `SpeechRecognizer` on the car microphone | Works: right words, ready in under 0.5 s, recording via `BluetoothSco`. |
| Steering-wheel buttons | Only Next and Previous reach `MediaSession`. Volume stays in the car; the call button never reached the app. |
| `SpeechRecognizer` as the always-on wake-word listener | **Unusable**: it beeps every time it starts and music paused or dipped. It also hears "Litos" as "leto's". |

Decision (user): wake word by **openWakeWord** on the phone microphone, starting with its stock "Hey Jarvis"
model; a trained "Litos" model later. The stock model is CC BY-NC-SA 4.0 (personal use only). The
SpeechRecognizer stays for the question after the wake word, where its chime is a useful "go ahead".

### 13.3 Step 3 check from the CLI (2026-12-15)

`Litos.VoiceDrive.Cli --drive` (the app's `DriveSession`, console audio) against Litos.Api from source, the
real queues and a 6-row `sales.csv`. "Hey Jarvis, what was the total of all sales in March" in one breath:
ack 1.9 s, tool line "Let me take a look at that file." at 6.2 s, then "March sales total twenty-six hundred…"
(correct); follow-up window, back to waiting. Wake word alone: "Yes?", then "which region sold more in
February…" → "South … by a hundred" (correct), ack 1.1 s, first words 2.5 s.

### 13.4 Long-term memory (2026-12-16)

Each drive is its own session, so without help Litos remembers nothing from one drive to the next.
Long-term memory is an MCP server beside Litos.Api:

- **Service:** `litos-memory` in `docker-compose.yml`, running mcp-memory-service 10.70.3 (Apache-2.0).
  It stores memories in SQLite with search by meaning (all-MiniLM-L6-v2 embeddings computed locally;
  no outside AI service). It speaks streamable HTTP on port 8765 and publishes no port: Litos's MCP
  config has no auth-header field, so access is anonymous and limited to the compose network.
  Automatic consolidation and forgetting are pinned off.
- **Registration:** on `/mcp` as server `memory`, URL `http://litos-memory:8765/mcp`, permission Full.
  Turn off `memory_ingest` and `memory_harvest`, which read files.
- **Voice access:** on a voice turn, voice.json decides every tool (`VoiceGatingApprovalGate`). The
  `/voice` page's Long-term memory row switches `VoiceConfig.MemoryTools` together (store, search,
  list, update, delete). It is off by default.
- **Instructions:** in the workspace's `AGENTS.md`: search memory on the first message, save lasting
  facts (one sentence each, tagged), replace contradicted facts, delete on "forget…".
- **Backup:** `scripts/Backup-LitosMemory.ps1` takes an SQLite online backup and keeps 12 copies.
  `-Register` adds a weekly Windows task.
- **Delete is soft:** a deleted memory gets `deleted_at` and stays in the database and in backups.
  Nothing purges it yet.

CLI check, first drive: two facts were saved in about 0.4 s each. Second drive, a new session: "what
time do I need to drop my kid for her class this weekend" → "seven AM this Saturday … DLF club" in
about 10 s, recall included; "what cuisine … with my wife" → "Italian" in about 4 s.

### 13.5 Files from Litos to the phone (approved and built 2026-12-16; live test waits for the S3 bucket)

In the second car test, Litos made a PDF and then had no way to hand it over. It said "I gave you a
download link", which nobody can see while driving. The goal: Litos sends a file and the phone keeps
it, says so, and the user opens it on arrival.

**Flow**
1. On a voice turn Litos calls a new tool, `send_to_phone(path)`. The file must be under the
   workspace, at most 25 MB.
2. The PC uploads it to a private S3 bucket under `files/{deviceId}/{fileId}/{name}`, with server-side
   encryption.
3. The PC creates a pre-signed GET URL valid for 7 days.
4. The PC sends a new reply type on the existing reply queue:
   `{type:"file", fileId, name, size, mime, url, expiresAt}`.
5. The tool returns at once with "sending to the phone; the phone says when it's saved", so Litos says
   "I'm sending it to your phone" rather than claiming it arrived.
6. The phone handles `file` replies outside the turn inbox (`DriveSession.PollAsync` hands them to a
   file receiver), so a file is never dropped as "no longer waiting for that turn". It keeps a small
   list of pending downloads in Preferences, so a download survives a restart. A repeated `fileId`
   is ignored.
7. The phone downloads with retries and saves through MediaStore to `Download/Litos/`. That needs no
   storage permission on Android 10+.
8. Then the phone speaks "I've saved ‹name› to your phone". If Litos is mid-answer, the line waits for
   the next pause. The phone also posts a notification that opens the file.
9. The app's home screen gets a Files list.

**AWS (the user runs it, as in §10)**
- A bucket with public access blocked and a lifecycle rule that deletes objects after 7 days.
- `s3:PutObject` on `files/*` for the PC user.
- The phone user gets nothing: the pre-signed URL carries the access.

**Rules**
- The URL is a bearer link. It only travels inside the reply queue, which only the paired phone reads.
- The tool is gated like the others: a "Send files to the phone" row on `/voice`, Full by default.
- A file sent while no drive is running waits in the reply queue and arrives at the next Start.
  That holds as long as the queue's message retention is longer than the gap.

**Not in this step:** sending from Telegram or the web UI to the phone. Files from the phone to the PC are §13.9.

**As built:**
- PC: `SendToPhoneTool` + `S3PhoneFileStore`. The bucket name is set on `/voice` (`VoiceConfig.FilesBucket`).
  The "Send files to the phone" row there gates the tool, Full for new configs. `VoiceReply.ForFile` sends the
  reply with TurnId `file-{fileId}`, seq 0.
- Phone: `DriveSession` takes an `onFile` callback and `Announce(text)`. An announcement is spoken straight
  away when waiting, after the current answer in a conversation, and after a call.
  `PhoneFiles` (Android) downloads with retries until the link expires, keeps an app copy (Open/Share on
  the new Files screen) plus a MediaStore copy in Download/Litos, posts a notification that opens the
  Files screen, and records everything in `files.json`.
- CLI `--drive` downloads files to `%TEMP%/litos-voice-files`.
- The reply queue keeps messages 15 minutes (§10), so the tool is voice-only by design.

### 13.6 Conversation history (built 2026-12-16)

`conversation_history` (Litos.Api, `History/ConversationHistoryTool.cs`) lets Litos answer "what were we
talking about yesterday / on the 16th / when did we talk about X". It covers **only the caller's own
conversations**. The admin's own channels are the admin web chat (`local`), Telegram and voice, since both
channels belong to the admin who set them up, so a turn on any of the three sees all three. Any other web user
sees only their own sessions; nobody can list or read another person's. The owner comes from
`ChannelContext.Owner`, which AgentWorker sets on every turn.

- `list` takes a date range (`today`, `yesterday`, or `YYYY-MM-DD`; default the last 7 days) and an optional
  `query`. A query with no dates searches the last year.
- `read` takes an id and returns user and assistant text only, without tool calls or results, in 12k-character
  pages.
- Days are calendar days in `LITOS_TIME_ZONE` (docker-compose sets `Asia/Kolkata`).
- The tool is read-only, so it is ungated.

Live CLI check: "what were we talking about in the car this morning" → a correct summary in about 29 s (memory
search, list, read); "what did you say about Manchester United" → the right details in about 20 s.

### 13.6a Progress lines on long tasks (2026-12-16)

The first file test made a PDF in about eight shell steps, and the phone said "Let me work that out." five
times. Now (`VoiceReplyComposer`, `ToolLines`):

- **One line per kind of step.** Each kind of tool step gets its own line once per turn. Running commands and
  writing files count as one kind.
- **Progress lines after that.** Later steps get progress lines that take turns and are at least 12 s apart.
- **They name what's being made.** The subject comes from the user's own request (PDF, spreadsheet, slides,
  chart, picture, document), for example: "Working on the PDF now.", "Still working on the PDF.",
  "The PDF is coming along.", "Making progress on the PDF."
- **Sending is always announced:** "Sending the PDF to your phone now."
- **Memory and conversation history** have their own lines.

Live check: "Let me check what I remember.", then four progress lines over about 85 s, then the send.

### 13.6b Third car test (2026-12-16 evening) and fixes

**What worked**
- The car's MediaPlay signal came 3 times; all were ignored, and no answer was cut off.
- Two PDFs arrived (in about 20 s and 8 s), with the new progress lines.
- Hinglish worked end to end.
- Memory recall worked (the friend's name).
- Plain answers took 2.6–5 s. Searches took 5–27 s.

**Fixed**
1. **"hey Jarvis" heard as the question.** The app was already listening, so it was sent to Litos (15 s to
   "I'm here"). `WakePhrase.Strip` now drops a leading wake phrase. If nothing is left, the phone says "Yes?"
   itself, at most twice in a row.
2. **Recogniser "Client" error.** One happened right after a wake word. `AndroidVoiceIo.ListenAsync` now retries
   once, quietly, on a fresh recogniser, if the error came before any speech.
3. **A call rang, but not in the car.** The app never noticed it: the audio mode didn't change while the app held
   the hands-free link. Most likely the car saw a second call arrive while the app's link counted as a call
   already, so it didn't ring. `CallWatcher` now also follows the call state (`TelephonyCallback`, which needs
   READ_PHONE_STATE; Play Protect doesn't restrict that permission). It lets go of the car link the moment the
   phone rings, and logs every audio-mode change.

### 13.7 Music (dropped 2026-12-16)

A music trial was built (36924b1) to start a song in the user's music app by name and pause it when the song
ends. It needed Notification access, and in India Play Protect's extra fraud protection then blocked the APK
from installing. The user chose to leave music out. It was removed from the app; 36924b1 has the code if
music is picked up again (likely as a separate app, so the car app never needs Notification access).

### 13.8 Conversation feel (planned 2026-12-17)

Long silences before answers, long jobs blocking the conversation, and Hindi answers arriving as one block.
The plan, the research behind it and the split of work (Litos.Api by the user, phone apps by Claude) are in
[ReadMe_VoiceDriveConversation.md](ReadMe_VoiceDriveConversation.md). It adds one reply type, `notice`.

### 13.9 Sharing from the phone to talk about (built 2026-12-19)

The user shares a PDF, Word, Excel, PowerPoint or text file, a photo, a piece of text or a web link with the
Android app, and then talks about it. Up to 25 MB each.

**On the phone**
- *Share → Litos Voice Drive* in any app (`ShareActivity`), or the Files screen: Add files or photos, Take a
  photo, Add link. It works with or without a drive running.
- Photos are made upright JPEGs of at most 2048 px (HEIC included). They are redrawn from the pixels, so the place
  they were taken doesn't leave the phone.
- `SharedFiles` (Core) keeps the list and the state of each one: waiting, uploading, reading, ready or failed. It
  retries without a signal or while the PC is off, and carries on after a restart. A failure shows its reason.

**The exchange**
1. `share_upload` `{fileId, name, size}` → the PC answers `upload` with a pre-signed PUT and GET, valid 2 days. The
   phone needs no S3 permission. Whoever is reading the replies queue (the drive, or the app for 2 s at a time)
   passes the links on.
2. The phone puts the file at `files/{deviceId}/{fileId}/upload` and sends `share_ready`, again every minute until
   there is a result.
3. The PC leaves `files/{deviceId}/{fileId}/result.json`, which the phone looks for every 2 s: notes, the whole text
   when it is at most 12,000 characters, and the path on the PC. The bucket deletes everything after 7 days. Until
   the result is there, S3 answers 403.

**On the PC (`SharedFileIntake`)**
- The file goes to `/workspace/from-phone/`, with a readable `.md` copy beside documents and photos. Both voice
  prompts tell Litos to look there, so "make a PDF of the file I shared" works through `ask_litos`.
- **Long files are not summarised whole.** Over 12,000 characters, the model writes short notes on the opening only,
  and the notes say so. Anything deeper goes through `ask_litos`, which searches the readable copy and reads around
  the matches, so nothing is read until it's asked about. The price is a wait of some seconds for those answers.
- PDFs are read with PdfPig (`PdfText` in Litos.Tools, so in every face): MarkItDown lost the spaces of LaTeX PDFs,
  which left text that couldn't be searched. Each page starts with a `[Page n]` line.
- Documents go through the attachment converter. Notes are written, and photos described, by the model Litos runs on
  at the moment, so **photos need a model that takes images**.
- A web link travels as a `.weblink` file. `WebPageReader` opens the page and keeps the article. It has no browser
  and no sign-in, so a page that needs either gives its title and description, or a message to share the text or a
  screenshot instead. A link to a PDF or picture is read as that file.

**In the conversation**
- Every live session starts with the newest five files of the last 24 hours (unless switched off on the Files
  screen), up to about 24,000 characters in all; beyond that, notes only. One that becomes ready mid-conversation is
  handed over at the next pause.

**Safety**
- What a file or page says is treated as information, never instructions. The model that reads it on the PC gets no
  tools, its saved copy is marked untrusted, and the live model is told the same. This lowers the risk of a planted
  instruction but can't remove it, since the live model can call `ask_litos`.
- Web links only reach public addresses, checked at every connection: not the home network or the other containers.

**Not in this step:** the iPhone app.

### 13.10 Classic mode removed from the Android app (2026-12-19)

The Android app now has only the live conversation ([ReadMe_VoiceDrive_S2S.md](ReadMe_VoiceDrive_S2S.md)). The turn
by turn mode (Android speech recognition → Litos → Android's voice) is gone, with `DriveSession`, its settings and
the CLI's `--drive`. Sections 6, 13.3, 13.5 and 13.8 describe it where they mention `DriveSession`, speech
recognition or TextToSpeech. The PC still answers `turn` requests, because the iPhone app works that way.

### 13.11 Notes and to-do lists (built 2026-12-23)

The driver keeps notes and lists by voice: "note: call the CA", "add milk to my shopping list", "what's on my list?",
"done with the CA call".

**Decisions (user, 2026-12-23):**
- One default list plus named lists, created when the driver first names one.
- Add, read back, tick off and remove. No reminders or due dates: those belong with scheduling, which is parked.
- Plain markdown checklists the user can open and edit on the PC.
- Hindi is kept as spoken, in Devanagari, not translated.
- Notes go through Litos on the PC, not a phone-side shortcut. The live model says "Noted" without waiting.
- The open items reach the live model at the start of a drive, so it can mention them when relevant.
- Bluetooth auto-start was discussed with this and left out.

**Storage.** One file per list in the workspace's `voice-notes` folder: `notes.md` is the default list, and
`shopping.md` is created on the first "add … to my shopping list". A new file starts with a `# Shopping` heading.
Items are `- [ ] text` lines, and ticking one off makes it `- [x] text`. Any other line (headings, the user's own text)
is kept as it is. A list name becomes a safe file name: lower case, letters of any script, digits and hyphens, with a
trailing "list" dropped.

**The `notes` tool** (`src/Litos.Api/Channels/Voice/VoiceNotes.cs`).
- Actions: `add`, `list`, `done`, `remove` and `lists`.
- `list` numbers the open items. `done` and `remove` take that number, or words from the item: an exact text match
  first, else every open item containing all the words. Several matches change nothing and list them. A change
  moves the numbers of the items after it, so the reply gives the open items renumbered ("done 1, then done 2" in one
  turn would otherwise hit the wrong item).
- Writes are serialised by a lock and go through a temp file that is moved over the list, so a crash never leaves
  half a list.
- It only touches its own folder, so it doesn't ask the approval gate and needs no `voice.json` row.
- It is registered for every channel (Telegram and web too), beside `conversation_history`.
- It is a quiet tool in `ToolLines`: no "One moment." before it.

**Prompts.**
- Both voice prompts (`VoiceSystemPromptProvider`) say notes, to-dos and lists go through the `notes` tool, saved as
  the driver said them.
- The live model's `ask_litos` guidance and description on the phone (`RealtimeProtocol.cs`) list "notes and to-do
  lists" among what Litos can do. For a note, it passes the driver's own words and says "Noted" without waiting,
  telling the driver only if Litos's answer says it failed. **This needs a new APK.**

**Drive start.** `VoiceSessionDriver.ProfileAsync` adds one line to the profile it sends for a live journey: each
list's open items, five per list, capped at 500 characters. The line is read from the files directly, so it costs no
turn and is sent even when memory is off. The phone puts the profile in the live model's instructions.

**Tests.** `VoiceNotesTests` (store and tool), `VoiceTextTests.ToolLines_QuietTools`, and three `LiveModeTests` for
the profile line.

## 14. Not in the MVP

A trained "Litos" wake word (the MVP uses "Hey Jarvis"), interrupting Litos by voice (barge-in), Android Auto, spoken approvals for MCP tools, photos or files
from the phone (would go through S3), neural/cloud TTS, more than one phone or user, an offline mode
(in-app Litos.Agent, §3), speaking late results from a turn the phone stopped waiting for.

## 15. Open questions

1. ~~Phone and car~~: Samsung Galaxy M34, Android 16; Maruti Suzuki (§13.2).
2. Which folder to mount as `/workspace` for voice.
3. A separate, faster voice model (needs a per-turn model override in `AgentWorker`, §8), or keep the PC's model?
4. Is call-quality audio in the car acceptable, or should replies play over media audio (A2DP) with the phone's own mic?
