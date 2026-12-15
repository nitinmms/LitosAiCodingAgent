# Litos Voice Drive — talk to Litos from the car

**Status:** design only, 2026-12-14. Nothing built yet.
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
| `tool` | `ToolCallStarted` | Speaks the short line in `text`, e.g. "Let me run the numbers on that spreadsheet." At most one per 5 s. |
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

## 6. Phone app (`Litos.VoiceDrive`, MAUI Blazor Hybrid, `net10.0-android`)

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
| `TELEGRAM_BOT_TOKEN` in `.env` | `AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY`, `AWS_REGION` (the `litos-voice-pc` user) in `.env`; bridge registered only when present |
| `TelegramConfig` / `TelegramConfigStore` → `/data/telegram.json` | `VoiceConfig` / `VoiceConfigStore` → `/data/voice.json`: `Enabled`, queue URLs, paired devices, `ToolPermissions`, voice model |
| `TelegramSetup.razor` | `VoiceSetup.razor`: Enabled toggle, queue URLs, "Test queues" button, tool permissions, paired phones, pairing QR |
| `TelegramPairing` (QR links a chat) | `VoicePairing`: the page shows a QR with region, queue URLs and a new `deviceId`; the admin may paste the phone user's key so it goes into the QR too (used to draw the QR, never saved). The app scans it, so nothing is typed on the phone. Requests from unknown `deviceId`s are dropped. |
| `TelegramGatingApprovalGate` (Deny/Ask/Full per tool) | `VoiceGatingApprovalGate` with the same Deny/Ask/Full model (§8) |
| Restarted at boot if Enabled | Same |

New folder `src/Litos.Api/Channels/Sqs/`, modelled on `Channels/Telegram/`:

| Class | Job |
|---|---|
| `VoiceConfig`, `VoiceConfigStore`, `VoicePairing` | As in the table above |
| `SqsBridge : IChannelBridge` | Long-polls the request queue (20 s), drops stale messages and unknown devices, deletes each request **as soon as it is accepted** (a long turn would outlast the visibility timeout and run twice), hands it to the driver. Registered next to `TelegramBridge` in `Program.cs`. |
| `SqsVoiceDriver` | Sends `ack`, calls `AgentWorker.StartOrSteerTurn` inside `ChannelContext.RunAsAsync("voice", deviceId, …)` with a per-turn `CancellationTokenSource` (so `cancel` works and the phone's connection never matters), and reads the event stream. |
| `SentenceChunker` | Collects `TextDelta`s; emits a sentence at `. ? !` + whitespace or a line break, at least ~20 characters, or after 1.5 s without a boundary. |
| `SpeakableText` | Strips markdown; replaces code blocks with "I've put the details in the conversation log"; shortens URLs to their site name; leaves numbers to the TTS engine. |
| `ToolLines` | Maps `ToolCallStarted` to a spoken line (e.g. `shell` → "Let me work that out."), building on `ToolCallSummary`. |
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

A fast model for voice sessions (e.g. `claude-haiku-5-5`), set separately from the PC's normal model,
because time to first sentence matters more than depth in a car.

### Tools and approvals (`VoiceGatingApprovalGate`)

Same Deny/Ask/Full per-tool model as `TelegramGatingApprovalGate`, set on `VoiceSetup.razor` and
saved in `voice.json`. Read-only tools (`read_file`, `list_directory`, `grep`, `web_search`) never
reach a gate, as with Telegram.

| Tool | MVP default | Notes |
|---|---|---|
| `shell`, `write_file`, `edit_file` | Full | **The container is the boundary:** only the mounted folder is visible. Needed for calculations. |
| MCP tools | Deny ("That isn't available by voice yet.") | — |
| Any tool set to Ask | Treated as Deny in the MVP | Later: spoken "Shall I? Yes or no." resolved through `PendingApprovalStore`, the same store Telegram's Approve/Deny buttons use |

`Program.cs` currently wraps the Telegram gate in `McpAwareApprovalGate`; it needs a small
dispatcher that picks the Telegram or voice gate by `ChannelContext.Current`.

## 9. Projects

| Project | Target | Contents |
|---|---|---|
| `src/Litos.VoiceDrive.Contracts` | `net10.0` | Message records (§5), JSON options, protocol version |
| `src/Litos.Api/Channels/Sqs/` | existing | §7 |
| `src/Litos.VoiceDrive` | `net10.0-android` | MAUI Blazor Hybrid app (§6) |
| `src/Litos.VoiceDrive.Cli` | `net10.0` | Console stand-in for the phone: type a line, see `ack`/`tool`/`say`/`done`. Used to build and test §7 without a phone or car. |
| `tests/Litos.Api.Tests` (Sqs) | existing | `SentenceChunker`, `SpeakableText`, stale-drop, unknown-device drop, accept-then-delete, cancel, `VoiceGatingApprovalGate`, `VoiceConfigStore` load/save, contract round-trips |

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

`litos-voice-pc`: the same with the two queues swapped.

**Cost:** an idle phone polling every 20 s makes about 180 requests an hour; a day of driving stays
far inside the SQS free tier of 1 million requests a month.

## 11. PC setup

- Litos.Api container with `--restart unless-stopped`, the `litos-voice-pc` AWS key in its `.env`
  (everything else is set on `VoiceSetup.razor`), and **only**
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
| **0. Car audio spike** | Throwaway MAUI app on the user's phone, in the user's car | (a) `SpeechRecognizer` hears the **car** microphone in hands-free mode; (b) steering-wheel button reaches `MediaSession` while hands-free audio is active; (c) listen/speak loop survives 20 min with the screen locked |
| 1. AWS | Queues + IAM users (§10) | `aws sqs send-message` / `receive-message` work with each user's key. **Done 2026-12-15** (`us-east-1`, policies use `*` for region/account): ping and ack round trip passed; phone reading requests, phone sending replies, PC sending requests, PC reading replies, `list-queues` and S3 all refused; queue settings match §10. |
| 2. Contracts + bridge | §5, §7, §8 with unit tests; `VoiceSetup.razor`; `Litos.VoiceDrive.Cli` | From the CLI: "what's the total of column B in sales.xlsx" gets a correct spoken-style answer; `cancel` stops a long turn; a request older than 60 s is dropped |
| 3. Phone app | §6 | Full loop on the phone at a desk, Bluetooth speaker standing in for the car |
| 4. Drive test | Real commute | One calculation on a mounted file, one web question, one deliberate dead zone; log time from end of speech to first spoken word |

Step 0 is the only real feasibility risk; steps 1–2 can run in parallel with it.

## 14. Not in the MVP

Wake word, interrupting Litos by voice (barge-in), Android Auto, spoken approvals for MCP tools, photos or files
from the phone (would go through S3), neural/cloud TTS, more than one phone or user, an offline mode
(in-app Litos.Agent, §3), speaking late results from a turn the phone stopped waiting for.

## 15. Open questions

1. Phone model and Android version, and the car (for the step 0 spike).
2. Which folder to mount as `/workspace` for voice.
3. Voice model: `claude-haiku-5-5`, or something else?
4. Is call-quality audio in the car acceptable, or should replies play over media audio (A2DP) with the phone's own mic?
