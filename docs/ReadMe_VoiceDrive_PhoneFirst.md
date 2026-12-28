# Voice Drive, phone first: Litos on the phone, the PC optional

**Status:** design only, 2026-12-28. Nothing is built. It changes earlier decisions (§2), so it needs the user's
approval before any step starts.

Related: [ReadMe_VoiceDrive.md](ReadMe_VoiceDrive.md) (the current design: the agent on the PC, SQS between them),
[ReadMe_VoiceDrive_S2S.md](ReadMe_VoiceDrive_S2S.md) (live mode),
[ReadMe_VoiceDriveConversation.md](ReadMe_VoiceDriveConversation.md) (jobs and notices).

## 1. Goal

Voice Drive should work with **no backend of the user's own**: install the app, add an AI provider key, drive. It is
**for other people too**, not only its author, and nobody should have to set up an AWS account. The Litos agent runs
inside the phone app, and so do files and calculations (§4.6). A paired PC becomes an add-on for the user's own files
and heavy local work.

"No backend" still means cloud AI models called with the user's API keys, as live mode already does. A model running
on the phone itself isn't realistic on the target phone (Samsung Galaxy M34). Gemini Nano runs only on certain
flagship phones, and small open models are slow there and poor at using tools.

## 2. Decisions

**User, 2026-12-28:**
- Voice Drive, including tasks and reminders, should not need a backend.
- Running the Litos agent on the phone is wanted.
- Code should go to a lightweight container started only when needed. That was then refined the same day: Voice
  Drive is for other people too, and **users must not have to set up AWS accounts**. So the default is a JavaScript
  sandbox inside the app (Jint, §4.6), with the providers' own code execution for heavy work. A hosted runner is
  only a later option.
- **At a minimum the app must produce PDF, Word, Excel, PowerPoint and image files.**

**Earlier decisions this replaces:**

| Earlier decision | Where | Replaced by |
|---|---|---|
| The agent stays in the Litos.Api Docker container on the PC (2026-12-14) | ReadMe_VoiceDrive.md §2 | Litos runs in the app. The PC is optional (§4.8). |
| "Litos.Agent inside the MAUI app": rejected for now, as there's no code execution | ReadMe_VoiceDrive.md §3 | Taken up. Files and scripts run on the phone (§4.6). |
| Tasks and reminders are kept on the PC, and the phones only ring (2026-12-28) | conversation, same day | Kept on the phone (§4.3). |
| Notes as markdown files on the PC (`2405220`, §13.11) | ReadMe_VoiceDrive.md §13.11 | The phone's lists. The PC tool stays for other channels, or becomes a copy (open question 2). |
| Shared files go through S3 to the PC (§13.9) | ReadMe_VoiceDrive.md §13.9 | Read on the phone (§4.5). No S3. |
| Files are made by Python on the PC | Litos.Api's shell | Made on the phone by C# libraries (§4.6) |

## 3. Shape

```
┌─────────────────────────── Phone (Android; iPhone later, §4.9) ───────────────────────────┐
│ Live voice model (Gemini Live / OpenRouter)  ── functions ──►  notes, remind, stand_by   │
│        │ ask_litos (now local, no queue)                                                  │
│        ▼                                                                                  │
│ Litos agent (Litos.Agent + provider libraries)                                            │
│   tools: memory, history, shared files, web, notes, reminders, make_document, run_script, │
│          make_image, use_pc                                                               │
│ Jint JavaScript sandbox + C# file makers (PDF, Word, Excel, PowerPoint, PNG/JPEG)          │
│ App storage: lists, reminders, memory, history, shared files and their readable copies    │
│ Alarms (Android) / local notifications (iPhone) for reminders                             │
└───────────────┬──────────────────────────────────────────────────┬────────────────────────┘
                │ heavy data work only, when the key allows it      │ use_pc (only when paired)
                ▼                                                   ▼
     The provider's own code execution                  Litos.Api on the PC
     (Anthropic, OpenAI, Gemini), under the user's key  shell, PC files, MCP servers, heavy work
```

## 4. The pieces

### 4.1 Litos on the phone

- **The code.** The Android app references `Litos.Agent` and the provider libraries (`Litos.Providers.OpenRouter`,
  `.Gemini`, `.Anthropic`, `.OpenAI`). They are plain `net10.0` libraries: `Litos.Agent` has no package dependencies,
  and Gemini and Anthropic each bring one SDK. **Checked 2026-12-28 (§9):** they compile for both
  `net11.0-android` and `net11.0-ios`. Still to check: running under iOS's ahead-of-time compilation, which needs a
  Mac.
- **`ask_litos` becomes a local call.** The live model's tool and guidance stay the same. `RealtimeDrive` runs the
  request on the in-app agent instead of sending it to SQS. Answers come back in seconds, not after queue round
  trips. The PC's `LiveAskContext` (conversation lines Litos hasn't seen) moves into the app as well.
- **The model.** Litos uses a text model with tool use (for example a Haiku-, Flash- or DeepSeek-class model)
  through the user's own key, chosen on Settings. It can be a different provider from the live voice. Keys stay in
  `SecureStorage`, as the live keys are today.
- **Background jobs** (`VoiceJobs`) move into the app: work that would keep the driver waiting runs as its own
  agent turn, and a notice is spoken when it ends. During a drive this runs inside the existing foreground service.
  Jobs started outside a drive finish only while the app is alive (open question 5).
- **Prompts.** The voice guidelines from `VoiceSystemPromptProvider` and the live-ask guidelines move with it. Each
  request carries the local date, time and weekday, from the phone, so the time is always right.
- **Approvals.** A drive has nobody to approve a tool call, so the phone's tool set is fixed and safe by
  construction: no shell, and `run_script` is limited by its sandbox (§5). There is no `voice.json` gate on the phone.

### 4.2 Tools on the phone

| Tool | How | Notes |
|---|---|---|
| `notes`, `remind` | In the app (§4.3) | The live model can also call them directly, without Litos, for speed |
| Memory (`memory_store` / `memory_search` …) | SQLite in the app (§4.4) | The same tool names and prompts as today |
| `conversation_history` | Live checkpoints saved in the app, not on the PC | The same `list` and `read` actions |
| Shared files (search, read around matches) | Readable copies in app storage (§4.5) | Replaces "look in /workspace/from-phone" |
| Web search, read a page | Gemini Google Search, a provider web search, or a search API key. Page reading uses `WebPageReader`, moved into Core | Keep the public-address-only check |
| `make_document` | C# file makers (§4.6) | PDF, Word, Excel, PowerPoint from structured content; no script needed |
| `run_script` | Jint sandbox with the file makers (§4.6) | When something must be calculated first |
| `make_image` | SkiaSharp for charts and diagrams; the provider's image API for pictures (§4.6) | PNG or JPEG |
| Save a file for the driver | Straight into the phone's Litos folder | `PhoneFiles` already saves files there; no S3 |
| `use_pc` | Only when paired (§4.8) | Hands the request to Litos on the PC |
| Gmail and Calendar | Google sign-in on the phone | Later. It has the same Google app-review issue as Buzzies. |
| MCP servers | Remote (HTTP) servers only | npx- or uvx-started servers can't run on a phone |

### 4.3 Tasks and reminders

- **Lists** keep today's behaviour (§13.11): a default list plus named lists; add, list, done, remove; matching by
  number or by words; Hindi kept as spoken; a reply that gives the new numbering. They are stored in the app.
- **Reminders** are tied to a list item. "Remind me to X at 6" adds X to the default list first. The model passes a
  structured local time (or "in N minutes") and a repeat rule. The code does the date maths on the phone's clock and
  answers with the exact time, which the model reads back. Ticking the item off or removing it cancels its
  reminders.
- **Ringing, Android:** an exact alarm for each one due, re-armed after a reboot.
  - Exact alarms need a permission. Android 14+ denies `SCHEDULE_EXACT_ALARM` by default for new installs, while
    `USE_EXACT_ALARM` is granted at install but meant for alarm and calendar apps (a Play Store policy; the app is
    sideloaded).
  - Plan: declare `USE_EXACT_ALARM`, and if exact alarms are still not allowed on the phone, send the user to the
    system's grant screen (`ACTION_REQUEST_SCHEDULE_EXACT_ALARM`). **To check** on the M34.
- **Ringing, iPhone:** scheduled local notifications (§4.9).
  - During a drive with a conversation open, it is said at the next pause.
  - In standby, a chime, then a conversation opens to say it (not during a phone call).
  - With no drive, a notification with sound, with Done and Snooze buttons.
  - A missed reminder is repeated at the next drive.
- **Decided 2026-12-28** (the open reminder questions):
  - **Repeats:** once, daily, weekdays, or weekly on named days.
  - **In standby during a drive:** a chime, then a conversation opens and says it. On a phone call, it waits until
    the call ends.
  - **Vague times:** morning 9:00, afternoon 14:00, evening 18:00, night 21:00, and a day with no time means 9:00.
    Each is read back so the driver can correct it.
  - **"Next time I drive":** said when the next drive starts.
  - **The PC's lists:** from now on voice notes go only to the phone, paired or not. The PC's voice-notes files stay
    on disk, untouched, and the PC no longer adds them to the drive-start profile. Copying them is step 5.
- **Built (step 1, Android):**
  - **Core:** `Tasks/PhoneLists.cs` (store), `Tasks/ReminderTime.cs` (date maths and the spoken time) and
    `Tasks/PhoneTaskTools.cs` (the live model's `notes` and `remind`). Answered in `RealtimeDrive` as local tools,
    offered paired or not.
  - **Android:** `Platforms/Android/PhoneReminders.cs`, with one alarm for the soonest reminder.
    - When it rings during a drive, the drive says it. Otherwise a notification with Done and Snooze 10 min.
    - A notification that is left unanswered is said at the next drive.
    - The alarm is set again after a reboot, an app update or a clock change.

### 4.4 Memory and history

Memory must work in the phone-first setup, on both Android and iPhone (user, 2026-12-28). Today it is the
`litos-memory` container on the PC (mcp-memory-service, SQLite with vectors, the all-MiniLM-L6-v2 embedding model;
§13.4). On the phone it becomes part of the app, with the same behaviour.

**What stays the same:**
- The tools: `memory_store`, `memory_search`, `memory_list`, `memory_update` and `memory_delete`, with the same names,
  so the prompts in `AGENTS.md` and `LiveMemory` carry over unchanged.
- **The memory pass:** after a quiet conversation, Litos reads the lines it hasn't been through and saves lasting
  facts. Its progress is kept per journey.
- **The drive-start profile:** at most 10 facts about the driver, for the live model's instructions, together with
  the open notes and to-dos.
- Delete is soft (a `deleted_at` stamp), as today.

**Storage.** One SQLite database in the app's storage (`Microsoft.Data.Sqlite`, which ships SQLite for Android and
iOS):
- a `memories` table: id, text, tags, created, updated, deleted_at, and the embedding as a blob;
- an FTS5 full-text index over the text, for keyword search.

**Search by meaning.** Each memory stores an embedding. A search embeds the question and compares it with every
stored vector. A few thousand memories take milliseconds on a phone, so no vector database is needed. Results are
merged with the keyword matches, so names and exact words are never missed. There are two ways to make the
embeddings:

| | On the phone (ONNX) | A provider's embeddings API |
|---|---|---|
| Model | multilingual-e5-small, int8: about 118 MB, 94 languages | e.g. Gemini or OpenAI embeddings, with a key the user already has |
| Hindi and Hinglish | Covered by the model's languages; quality not measured | Strong multilingual models |
| Works offline | Yes | No; keyword search still works |
| Costs | About 118 MB downloaded on first use; the tokenizer and ONNX code to write (`Microsoft.ML.Tokenizers` has a BERT tokenizer; the app already uses ONNX Runtime) | A fraction of a cent; no download |
| Privacy | The text never leaves the phone for search | Memory text goes to the provider, as it already does with every conversation |

**Recommendation: the embeddings API, with keyword search as the fallback.** The voice conversation itself needs a
signal, so working offline gains little. It also avoids a 118 MB download and the tokenizer work. On-phone ONNX stays
an option if privacy or offline use matters more later.

**Hindi.** Today's PC memory uses all-MiniLM-L6-v2, which is mainly an English model, so search on Hindi memories is
probably weak now. Either option above is a step up. **To check:** with a few real Hindi and Hinglish memories, before
choosing.

**When the memory pass runs.** On both phones the app is kept running only during a drive: Android's foreground
service, and iOS's background audio mode. So a pass that is due when the drive ends runs before the service stops.
The service stays up for up to about 2 minutes for it. A pass that couldn't run finishes when the app next opens.

**Existing memories on the PC are not copied to the phone** (user, 2026-12-28). The phone starts with an empty
memory.

**Backup.** Memory is kept across reinstalls and phone changes as described in §4.10.

Either way there should be an **Export memory** button. When the phone is paired, its memories are also copied to
the PC (open question 2).

**History.** The live conversation checkpoints that the PC saves today (`S2sHistoryIngest`) are saved in the same
database instead. `conversation_history` keeps its `list` and `read` actions, and "what did we talk about yesterday"
answers on the phone.

### 4.5 Files to talk about

The way the user shares stays the same. Only where the file is read changes.

**How the user adds a file (unchanged from §13.9):**
- *Share → Litos Voice Drive* from any app: PDF, Word, Excel, PowerPoint, text, a photo, a piece of text, or a web
  link.
- The Files screen: Add files or photos, Take a photo, Add link.
- Both work with or without a drive running. The 25 MB limit and the photo handling (upright JPEG, at most 2048 px,
  location dropped) stay.

**What happens next (new):**
1. The file is saved in the app's own storage. Nothing is uploaded, and no PC or S3 is involved.
2. A **readable copy** is made on the phone:
   - PDFs go through `PdfText` (PdfPig), with `[Page n]` lines.
   - Word, Excel and PowerPoint are read with **`DocumentFormat.OpenXml`**, the Open XML SDK; it compiles for both
     phones (§9). This is a small converter of our own rather than MarkItDown. The MarkItDown package compiles too,
     but it drags in the AWS, Azure and Google Cloud SDKs, SkiaSharp and a PDF renderer, far too much for a phone
     app. Old binary `.doc` and `.xls` files are not supported; the user is asked to share a newer format or a PDF.
   - A web link is read by `WebPageReader`.
   - A **photo** depends on the live provider:
     - **Gemini Live** takes images (JPEG or PNG frames in `realtimeInput`), so the photo can be handed to the
       conversation directly.
     - **OpenRouter's realtime API** is voice only, so the photo is described by one call to an image-capable model
       (OpenRouter's chat API takes images), and the description is what the conversation gets.
3. **Notes**, by the same rule as today: the whole text when it is at most 12,000 characters; otherwise short notes
   on the opening, saying so.
4. **In the conversation, as today:** each live session starts with the newest five files from the last 24 hours,
   up to about 24,000 characters, and later ones are handed over at the next pause. A deeper question goes to Litos,
   which searches the readable copy on the phone and reads around the matches. That is now seconds, not a PC round
   trip.
5. **For a calculation on a shared file** ("total the March column"), Litos calls `run_script`, which reads the
   file on the phone (§4.6). Nothing is uploaded.

**How sharing reaches the app on iPhone.** It is different from Android:
- iPhone has no share target like Android's `ShareActivity`. Receiving from the share sheet needs a **Share
  Extension**, a separate small app inside the app.
- .NET MAUI doesn't support app extensions directly. It has been done with a native extension project and an App
  Group that both share, but it is fiddly and is built on a Mac.
- **A simpler first step:** declare the document types the app opens (PDF, Office, images). The app then appears in
  the share sheet's "Open in" and "Copy to" for those files.
- Links and plain text still need the extension, or the Files screen's Add link.
- The Files screen (pick files or photos, take a photo, add a link) works on both phones without any of this.

**What gets simpler:** sharing no longer needs a signal or a running PC, except for photo descriptions. The
`share_upload`, `share_ready` and `result.json` exchange is not needed.

**What stays:** a file's text is information, never instructions. The model writing the notes gets no tools, and the
live model and Litos are told the same.

**Clean-up:** shared files are kept for 30 days, or until deleted on the Files screen (open question 6).

### 4.6 Making files and running code, on the phone

**What it must make (user, 2026-12-28):** PDF, Word, Excel, PowerPoint and image files, at a minimum, on both Android
and iPhone. Everything here is checked to compile for both (§9). Nothing needs an account beyond the user's AI key.

**Three tools, from simple to powerful:**
1. **`make_document`** covers most requests ("make a PDF of this", "put that in a Word file"). Litos passes
   structured content: a title, then sections of headings, paragraphs, bullet lists, tables and pictures, plus a
   format (`pdf`, `docx`, `xlsx` or `pptx`). C# renders it. There is no script, so little can go wrong.
2. **`run_script`** is for when something must be worked out first ("total the March column and make a chart").
   Litos writes **JavaScript**, and [Jint](https://github.com/sebastienros/jint), a JavaScript interpreter written in
   C#, runs it inside the app. It works on iPhone too, because it needs no code compiled at run time. The script can
   only call the helpers we give it:
   ```js
   const t = readTable("march.xlsx");                       // a shared file (xlsx, csv, or a table in a docx/pdf copy)
   const byCategory = t.groupBy("category").sum("amount");  // heavy work runs in C#, not JavaScript loops
   const doc = newDocument("March expenses");
   doc.paragraph(`Total: ₹${t.sum("amount")}`);
   doc.table(byCategory);
   doc.image(chart.bar(byCategory, "category", "amount"));
   doc.save("march-summary.pdf");                           // or .docx / .xlsx / .pptx / .png
   ```
3. **`make_image`**:
   - **Charts and diagrams** are drawn with SkiaSharp (bar, line and pie charts, simple boxes and arrows) and saved as
     PNG or JPEG. Documents use the same charts.
   - **Pictures** ("make me a picture of…") come from the provider's image-generation API under the user's key,
     where the key has one (for example Gemini's or OpenAI's image models, or OpenRouter's image API). **To check:**
     which keys give image generation.

**How each format is made:**

| Format | Library | Notes |
|---|---|---|
| **PDF** | SkiaSharp's PDF output (`SKDocument.CreatePdf`), with **HarfBuzz** shaping | One C# implementation for both phones. HarfBuzz shapes Devanagari, so **Hindi is correct**. Our own small layout: wrapped paragraphs, headings, lists, tables, pictures, page breaks, page numbers. |
| **Word (.docx)** | Open XML SDK (`DocumentFormat.OpenXml`) | A small builder of our own from the same document model |
| **Excel (.xlsx)** | ClosedXML | Sheets, formatting, formulas, column widths. Tables from scripts become sheets. |
| **PowerPoint (.pptx)** | Open XML SDK | Simple slides: a title slide, title and points, a picture or chart, a table. Built from a small template. |
| **Images (PNG, JPEG)** | SkiaSharp | Charts and diagrams. Pictures come from the provider (above). |
| CSV, text, Markdown | Plain C# | |

**Fonts.** The app bundles Noto Sans and Noto Sans Devanagari (open licence, a few hundred KB) for PDFs and images,
so they look the same on every phone. Word, Excel and PowerPoint name the fonts and leave drawing them to the
program that opens the file.

**One document model, several outputs.** `make_document` and `newDocument()` in scripts build the same content:
headings, paragraphs, lists, tables and pictures. The PDF, Word and PowerPoint makers each render it. Excel takes its
tables.

**Rejected for the phone:**
- **QuestPDF:** it compiles, but its native drawing library ships only for Windows, Linux and macOS, so it fails at
  run time on a phone.
- **PdfSharp:** plain .NET, but no complex-script shaping, so Hindi breaks.
- **Python on the phone:** Android blocks running downloaded programs, and iOS forbids it.

**Option: HTML to PDF in the phone's web view.** Litos writes HTML, and the system's browser engine prints it to PDF.
- It gives richer layout and handles Hindi.
- iPhone has a public way to do this. Android does it through the WebView's print support, which is fiddly to save
  to a file without a dialog.
- It's a possible later upgrade for nicer-looking PDFs.

**The sandbox:**
- Jint runs with a time limit (a few seconds, raised for big files), a memory limit and a statement limit.
- The script sees no files, network or app internals beyond the helpers. Helpers read only shared files, and write
  only to the app's Litos folder, with size limits.
- A file the script makes is saved and announced the way files from Litos are today.

**Speed.** All of this runs on the phone, so there is no upload, no cold start and no network wait. The model
writing the content or script remains the main wait. Jint is an interpreter, so the work on tables (grouping,
totals, sorting) runs in the C# helpers. With that, tens of thousands of rows are fine. Hundreds of thousands would
be slow, and go to the next option.

**Heavy data work: the provider's own code execution.** When the user's key offers it (Anthropic, OpenAI or Gemini
code execution), Litos can run real Python in the provider's sandbox for jobs beyond the helpers: statistics, big
files, unusual formats. Anthropic and OpenAI can also return files they make; Gemini's is more limited. **To
check:** which models and plans include it, and the price. Without such a key, Litos says what it can't do.

**A hosted runner** (one Lambda for every user) stays a later option, for example a paid tier. It would need user
sign-in, quotas, no internet access from the code, and someone paying for it. Not now.

### 4.7 Setup: keys and automatic defaults

Other people must be able to start with **one key**. Settings asks only for keys: Gemini, OpenRouter, Anthropic or
OpenAI, plus Tavily (optional). Everything else has an automatic default, which Advanced can change:

| Setting | Automatic default |
|---|---|
| Live voice model | As today: the first live-capable key |
| Litos's model | A fast, cheap model with tool use on the same provider |
| Embeddings (memory) | Gemini or OpenAI embeddings if there's such a key; otherwise keyword search only. **To check:** OpenRouter embeddings. |
| Web search | Gemini Google Search, or OpenRouter's web search, or Tavily if given |
| Pictures | The key's image model, if it has one |
| Heavy code | The key's code execution, if it has one |

- **A Gemini key alone** should cover the voice, Litos, memory, web search and pictures (code execution: to check).
- **An OpenRouter key alone** covers the voice, Litos, web search and pictures. Memory falls back to keyword search,
  unless OpenRouter embeddings exist.

### 4.8 The PC, optional

- Pairing works as today: QR code, then SQS. When paired, Litos on the phone gets a `use_pc` tool, which sends the
  request to Litos.Api through the existing `ask` route and is told the answer.
- Use it for the user's own files on the PC, the shell, local MCP servers, and anything bigger than the phone's scripts.
- When paired, the phone can also send a read-only copy of the lists, memory and conversation history to the PC
  (open question 2), so Telegram and the web can see them, and the PC is a backup.

### 4.9 iPhone

Everything in §4.1–4.7 is C# in `Litos.VoiceDrive.Core`, or new C# beside it. The iPhone app is a separate Swift
port without live mode, so it can't use any of it. There are two choices:

1. **Rebuild the iPhone app in .NET MAUI** (MAUI supports iOS), sharing Core and Litos with Android. It is one
   codebase from then on. It replaces the Swift work (wake word, SQS signing, audio routing), and building it still
   needs a Mac. **Recommended** for phone first.
2. **Keep Swift** and port each feature. Every future feature is then written twice.

On iPhone, reminders would use scheduled local notifications. These survive a reboot on their own and need no
exact-alarm permission. But **iOS keeps at most 64 pending per app** and silently drops the rest. A repeating
notification counts as one. So the app schedules only the next 60 or so, and tops them up whenever it opens or a
drive starts.

### 4.10 Keeping data across reinstalls

**Requirement (user, 2026-12-28).** API keys, model settings, memory, tasks and reminders must still be there after
the app is reinstalled. Shared files and conversation history are not required, since files can be shared again.

**Today:**
- **Android:** uninstalling deletes everything the app stored. Backup is switched off (`allowBackup=false`), so
  nothing comes back.
- **iPhone:** uninstalling deletes the app's files and settings. Keychain items, where `SecureStorage` keeps secrets,
  survive a reinstall. This has been iOS's behaviour for years, but Apple doesn't document it as guaranteed.

**Three layers:**

**1. Each phone's own automatic backup (no server of ours).**

*Android: Auto Backup to the user's Google account.*
- Turn backup on, with **data-extraction rules** (Android 12+) and full-backup rules for older versions. They include
  the settings, the memory, tasks and reminders database, and the reminders schedule. They **exclude** shared files,
  caches and `SecureStorage`'s file.
- Why exclude `SecureStorage`: its values are encrypted with a key in Android's Keystore, which is never backed up.
  Restored values would be unreadable, and MAUI's guidance is to exclude that file.
- Limits:
  - Android runs it about once a day (idle, charging, Wi-Fi), so the last hours of changes can be missing after a
    restore.
  - Up to **25 MB** per app. A few thousand memories with 768-number embeddings is roughly 10 MB, and the rest is
    small. The app warns when it nears the limit.
- Restore happens when the app is installed again, on the same phone or a new one signed into the same Google
  account. **To check:** with the sideloaded APK on the M34.

*Android: API keys through Google's Block Store.*
- Block Store keeps small secrets (it was made for sign-in tokens) across reinstalls and moves them to a new phone.
  It can also go into the cloud backup.
- **To check:** whether a .NET MAUI binding for Block Store exists or can be made. Without it, keys come back through
  layer 3.

*iPhone:*
- **API keys:** the Keychain, which survives reinstall. Items are marked synchronizable, so iCloud Keychain also
  carries them to a new iPhone.
- **Settings and model choices:** iCloud's key-value store (`NSUbiquitousKeyValueStore`, up to 1 MB).
- **Memory, tasks and reminders:** the app's private **CloudKit** database, or a file in its iCloud Drive container.
  - It sits in the user's own iCloud, and its storage counts against their quota.
  - It needs iCloud entitlements, so a paid Apple developer account, which the App Store needs anyway.
- These sync continuously, unlike Android's daily backup.

**2. Reminders come back working.** After any restore, the app re-arms every pending reminder (alarms on Android,
local notifications on iPhone). A reminder whose time passed while the app was gone is said once at the next drive,
as a missed reminder.

**3. "Back up" and "Restore" in Settings, on both phones.**
- One file holding the keys, settings, memory, tasks and reminders, **encrypted with a passphrase the user chooses**.
  It uses AES-GCM, with the key derived from the passphrase. Without the passphrase the file is useless, and there is
  no recovery.
- The user saves it wherever they like through the system file picker: Google Drive, iCloud Drive, the PC, or the
  phone's Downloads. On Android, files in Downloads survive uninstalling the app.
- To restore after reinstalling: *Restore*, pick the file, enter the passphrase.
- It is the only way to move between an Android phone and an iPhone, and it works when the automatic backups are off.
- Optional: a weekly automatic backup file into a folder the user picks once (open question 17).

**What it means for the build:**
- **Android:**
  - `AndroidManifest.xml`: `allowBackup="true"`, `dataExtractionRules` and `fullBackupContent` resources.
  - Keys in Block Store, where available.
- **iPhone:**
  - Keychain items with `kSecAttrSynchronizable`.
  - The iCloud key-value store and CloudKit (or the iCloud Drive container) entitlements.
- **Core:** the backup file format and its encryption, and the restore path (merge into an empty install, or ask
  before replacing). The format is shared by both phones and tested on the PC.
- **Step:** this lands with step 1 for tasks and reminders, and is extended in step 2 for memory and model settings.

## 5. Security

**Keys on the phone.** Each user's AI keys live in `SecureStorage` on their own phone, and nothing passes through a
server of ours. No AWS key is needed except for PC pairing (§12, question 11).

**Scripts written by an AI** run in the Jint sandbox (§4.6):
- time, memory and statement limits;
- no network and no file access beyond the helpers;
- writes only into the app's Litos folder.

The provider's code execution runs in the provider's own sandbox.

**Files and pages** are untrusted content, as in §13.9. The model that summarises them gets no tools.

**Other people.** Each user brings their own keys, so no account of ours holds their data. PC pairing is the
exception: today it uses the author's AWS queues and IAM users, so it can't be offered to others as it is
(§12, question 11).

## 6. Cost

- **For the user:** their own AI usage. That is the main cost, as today. Files and scripts on the phone cost nothing.
- **For us:** nothing to run. There are no servers, and PC pairing is the only part that touches AWS.

## 7. What moves where

| Today on the PC (Litos.Api) | Phone first |
|---|---|
| `VoiceSessionDriver`: `ask`, `profile`, `checkpoint`, `recall` | In-app calls from `RealtimeDrive`; no queue |
| `LiveAskContext`, `S2sHistoryIngest`, `LiveMemory` | Core, with app storage |
| `VoiceJobs` and the job tools | Core |
| `VoiceNotes` and its tool | Core (lists) plus reminders; the PC copy is an open question |
| `SharedFileIntake`, `WebPageReader`, `PdfText` | Core and the app (§4.5) |
| `SendToPhoneTool`, `S3PhoneFileStore` | Not needed; files are saved directly |
| Making files with Python in the shell | `make_document`, `run_script`, `make_image` (§4.6) |
| `VoiceSystemPromptProvider` guidelines | Core |
| The SQS bridge | Kept, only for `use_pc` |

## 8. Build order

Each step ends with a car check, as before.

1. **Tasks and reminders on the phone (Android).** Lists and reminders in Core with tests; `notes` and `remind` as
   live-model functions; Android alarms, notifications, and reboot handling.
   - **Exit:** add, tick off and remind by voice with no PC paired, and the reminder rings with the app closed.
2. **Litos in the app.** `Litos.Agent` and the providers in the Android build; the model picker and key; `ask_litos`
   running locally; memory, history and jobs moved.
   - **Exit:** a drive with the PC switched off answers questions, remembers facts and recalls yesterday.
3. **Files on the phone (§4.5).**
   - **Exit:** share a PDF, a photo and a link with the PC off, and talk about each.
4. **Files on the phone (§4.6)**: the document model, then the PDF (SkiaSharp + HarfBuzz), Word, Excel, PowerPoint
   and image makers, then `make_document`, then the Jint `run_script` with its helpers, then `make_image`.
   - **Exit:** by voice, with the PC off, on both phones' builds: "make a PDF of that", "put these in a spreadsheet",
     "make slides from this", "chart the March expenses", and a Hindi PDF that reads correctly.
5. **The PC as an add-on (§4.8)**: `use_pc`, and the optional copy of lists, memory and history.
6. **iPhone on MAUI (§4.9)**, if chosen.

**Built, 2026-12-28 (Android; steps 1 to 4 and §4.10; tested on the PC, not yet on a phone or in the car).** The PC
add-on (step 5) is set aside for now, as the user asked.

- **New project `src/Litos.VoiceDrive.Agent`** (net10.0, in the solution; the Android app references it), with
  `tests/Litos.VoiceDrive.Agent.Tests` (67 tests).
- **Step 2, Litos in the app:**
  - `Agent/PhoneLitos.cs`: the agent loop, sessions and compaction, the turn kinds, asks and the memory pass.
    - An ask that runs past 75 s carries on, and its answer comes as a notice.
    - Only one memory pass runs at a time.
  - `Agent/PhoneJobs.cs` (up to 3 background jobs), `Agent/PhonePrompts.cs` and `Agent/ChatProviders.cs`.
  - `Memory/` holds SQLite FTS5 plus the provider's embeddings, merged by reciprocal rank fusion.
  - `History/` holds the lines of each journey and where each reader got to.
  - `Tools/WebTools.cs` searches with Tavily, else Gemini's Google Search, else the OpenRouter web plugin.
- **Wiring in the app (`DriveHost`):**
  - Litos in the app answers `ask_litos`. A paired PC answers only when Litos has no key.
  - The profile comes from the phone's memory.
  - When a conversation closes (standby), and at drive end, the lines are saved and the memory pass runs. Passes that
    were due when the app last stopped run when it starts.
  - Job notices are said in the drive, or in the next one.
  - The live model's wording now describes Litos in the app, not the PC.
- **Step 3, reading files on the phone:**
  - `Reading/DocumentText.cs` reads PDFs with PdfPig and Word, Excel and PowerPoint files with the Open XML SDK.
  - `Reading/SharedFileReader.cs` uses the PC's prompts. Its model call has no tools, because the content may try to
    give orders.
  - `Reading/WebPageReader.cs` (AngleSharp) reads public addresses only.
  - In `SharedFiles.ReadLocally`, files stay on the phone for 30 days with a readable `.md` copy.
  - The `shared_files` tool lists a file, searches it (with [Page n] context) and reads it from a given line.
- **Step 4, making files (`Making/`):**
  - A block-based `DocumentSpec`. `PdfMaker` uses SkiaSharp's PDF backend with HarfBuzz shaping and Noto Sans and
    Noto Sans Devanagari embedded; the Hindi conjuncts were checked by eye.
  - `DocxMaker` (real styles, lists and tables), `XlsxMaker` (ClosedXML, numbers and live formulas, one sheet per
    table) and `PptxMaker` (16:9, continued slides, speaker notes). The Open XML validator reports no errors on
    Word or PowerPoint output.
  - `ChartDrawer` draws bar, line and pie charts.
  - Tools:
    - `make_document`;
    - `make_image`: charts, or a picture from the user's Gemini, OpenAI or OpenRouter key. Picture generation is not
      yet checked against the real APIs;
    - `run_script`: Jint, with no .NET access, limits of 20 s and 96 MB, and the helpers `readTable`, `readText`,
      `files`, `makeDocument`, `makeChart` and `print`.
  - Made files go to the Files screen and Download/Litos, with a "Litos made a file" notification.
- **§4.10, keeping data across reinstalls:**
  - Android Auto Backup is on (`Resources/xml/data_extraction_rules.xml`). It keeps settings, lists and reminders,
    and Litos's memory, history and sessions. It never keeps keys or shared or made files.
  - `Backup/PhoneBackup.cs` writes the Back up / Restore file. It is sealed with AES-256-GCM, using a key from
    PBKDF2-SHA256 (310,000 rounds) and the user's passphrase, and holds keys, settings, lists, memory and history.
  - Both are on the Settings screen, with Litos's model choice and the Anthropic, OpenAI and Tavily keys.
- **Open questions settled with the recommendations:**
  - 4: no heavy code;
  - 5: jobs finish while the app is alive;
  - 6: 30 days;
  - 9: provider embeddings;
  - 13: the SkiaSharp layout;
  - 15: no Block Store, only the backup file.
- **Not yet checked:**
  - on a phone: Release trimming (`TrimMode partial`) with Jint, ClosedXML and Open XML; the SkiaSharp natives; and
    SQLite with FTS5;
  - each step's car exit check;
  - Auto Backup restoring on a reinstall.

## 9. Platform check, Android and iPhone (2026-12-28)

**What was tried.** A throwaway project, targeting `net11.0-android` and `net11.0-ios`, was built on this PC (the
Android and iOS workloads are installed). It referenced:
- `Litos.Agent`, `Litos.Tools`, and the OpenRouter, Gemini, Anthropic and OpenAI provider libraries;
- `Microsoft.Data.Sqlite`, `Microsoft.ML.OnnxRuntime` 1.23.2 (the version the Android app already uses),
  `Microsoft.ML.Tokenizers` 2.0.0 (`BertTokenizer`) and `DocumentFormat.OpenXml` 3.4.1.

**The result.** It compiled for both with 0 errors, and no package refused either platform. The warnings were only
known-vulnerability notices on package versions: AngleSharp 1.4.0; System.Security.Cryptography.Pkcs 10.0.0; and
SQLitePCLRaw 2.1.11, the SQLite native build, on both phones. Bump those when building for real.

| Item | Android | iPhone |
|---|---|---|
| Litos agent and providers compile | **Yes** | **Yes** |
| Litos agent runs | Very likely: plain .NET, and the app already runs Core | **To check on a Mac**: iOS compiles ahead of time, and code that generates code at run time can fail. The provider SDKs are the risk. |
| SQLite (memory, history, lists) | **Yes**, the native library is included | **Yes**, the native library is included |
| ONNX Runtime (on-phone embeddings) | **Yes**, already used for the wake word | The package restores; the Swift app already runs ONNX Runtime for its wake word |
| Office files (Open XML SDK) | **Yes** | **Yes** |
| Jint (scripts) | **Yes**, plain .NET (4.19) | **Yes**, an interpreter, so iOS allows it |
| Excel (ClosedXML 0.105) | **Yes** | **Yes** |
| PDF and images (SkiaSharp 3.119, HarfBuzzSharp 8.3) | **Yes**, native libraries for Android included | **Yes**, native libraries for iOS included |
| QuestPDF | Compiles, but **no Android native library**: rejected | Same: **no iOS native library** |
| MarkItDown | Compiles, but too heavy (§4.5) | Same |
| PDFs (PdfPig) | **Yes** (inside Litos.Tools) | **Yes** |
| Photos to the live model | Gemini Live: yes; OpenRouter realtime: no, describe first | Same |
| Receiving shares | `ShareActivity`, built | Needs a Share Extension (§4.5) |
| Reminders | Exact alarms; the permission is the risk | Local notifications; 64 pending at most |
| Running Python on the phone | No; JavaScript in Jint instead | No (iOS forbids it); JavaScript in Jint instead |
| Running while not driving | Only during a drive (the foreground service) | Only during a drive (background audio); iOS suspends the app otherwise |

**Not tried:** drawing a real PDF or image on a device, iOS ahead-of-time compilation, the embedding model's speed and quality,
and exact alarms on the M34.

## 10. Licences (2026-12-28)

**Rule (user, 2026-12-28):** the app must have no licensing issues. Everything it ships must allow commercial use,
with no copyleft and no revenue thresholds.

**Packages: all clear.** Every NuGet package the phone app would bundle is MIT, BSD or Apache-2.0. That covers the
current app's dependencies and everything in §9's check project:
- the Litos libraries' SDKs: Anthropic.SDK, Google_GenerativeAI and OpenAI (MIT);
- AWS SDK (Apache-2.0);
- Jint (BSD-2-Clause); ClosedXML and the Open XML SDK (MIT);
- SkiaSharp and HarfBuzzSharp (MIT);
- Microsoft.Data.Sqlite (MIT), SQLitePCLRaw (Apache-2.0) and SQLite itself (public domain);
- ONNX Runtime (MIT); Microsoft.ML.Tokenizers (MIT); PdfPig (Apache-2.0); ZXing.Net.Maui (MIT).

The licences were read from each package's nuspec in the local NuGet cache.

**Obligations and traps:**
- **Attribution.** MIT, BSD and Apache-2.0 require their notices to ship with the app. Add an **Open-source licences**
  screen to Settings, generated from the packages at build time.
- **SixLabors.Fonts** comes in through ClosedXML. Version 1.0.0 (resolved now) is Apache-2.0, but **2.x moved to the
  Six Labors Split License**, which charges larger companies. Pin it below 2.0, and recheck whenever ClosedXML is
  upgraded.
- **QuestPDF** is not used. Besides having no mobile native library, its free Community licence has a revenue limit.
- **PdfPig** pulls in nothing native. **MarkItDown** is not shipped, which also keeps the Google, Azure and PDFium
  packages out.

**Fonts and models:**
| Asset | Licence | Status |
|---|---|---|
| Noto Sans, Noto Sans Devanagari | SIL Open Font License 1.1 | Clear: can be bundled and embedded in PDFs |
| multilingual-e5-small (only if on-phone embeddings are chosen) | MIT | Clear |
| openWakeWord code (our C# and Swift ports follow it) | Apache-2.0 | Clear |
| **`hey_jarvis_v0.1.onnx`** (the wake word, both apps) | **CC BY-NC-SA 4.0** | **Not clear: non-commercial and share-alike.** The project says so "due to the inclusion of datasets with unknown or restrictive licensing as part of the training data". Fine for the author's own use; **must be replaced before anyone else gets the app.** |
| `melspectrogram.onnx`, `embedding_model.onnx` | Not stated | **Unclear.** The embedding is Google's speech embedding (TFHub, Apache-2.0) as re-implemented by openWakeWord. The README doesn't say which licence the ONNX files carry. Fix: export both ourselves from the Apache/BSD originals (Google's TFHub module; torchaudio's mel spectrogram). |

**The replacement: our own "Hey Litos" (§10.1).**

### 10.1 A "Hey Litos" wake word of our own

This was planned since 2026-12-15 ("train 'Litos' later"). The licence rule makes it necessary.

**Training: openWakeWord's own approach, with clean data only.**
- Its training code is Apache-2.0.
- **Positive samples:** thousands of synthetic "Hey Litos" clips from text-to-speech voices with permissive licences.
  Each voice's licence must be checked; Piper voices vary. Include Indian English and Hindi-accented voices.
  - Add real recordings: the user, and anyone willing, saying "Hey Litos" in the car, with consent.
- **Negative samples:** speech, noise and music under CC0 or CC BY only, with attribution kept, such as Mozilla
  Common Voice (CC0) for speech and noise sets under CC BY.
  - **Not** openWakeWord's ready-made negative features. Their datasets are the reason its own models are
    non-commercial.
- **Feature models:** the two we export ourselves (above).

The result is a model we own. It is trained only on data whose licences we have recorded, in a list kept beside the
model.

**Where to train it.** No GPU is needed: a free Colab GPU takes a few hours, or a CPU overnight in a Linux container
on the PC.

**The app barely changes.** Both apps already run openWakeWord's pipeline (Android in C#, iPhone in Swift). The new
model is a file swap plus the wording ("Say Hey Litos…"), on both phones.

**Accuracy is the real risk.** Models trained mostly on synthetic voices can miss real speakers, or fire on radio
and music. Before switching:
- Measure **false wakes per hour** of real driving with music and talk radio (target: under 1 per few hours).
- Measure **missed wakes** across a few speakers and accents (target: 9 out of 10 first-time hits).
- Keep "Hey Jarvis" as the default until "Hey Litos" passes.

**Alternatives, if training disappoints:**
- **sherpa-onnx keyword spotting** (Apache-2.0 code). The phrase is typed in rather than trained. Its pretrained
  models' licences and training data must be checked per model, and the iOS build is from source.
- **Picovoice Porcupine** gives instant custom wake words, but under a commercial licence with online key
  activation. Rejected by the licence rule.
- **No wake word:** the steering-wheel or car voice button and the on-screen Talk button already work.

## 11. Publishing on the Play Store and the App Store (checked 2026-12-28)

**Sources:** the stores' current policy pages, and developer reports where the policy text isn't clear. Policies
change, so recheck each item before submitting.

### 11.1 Blockers: must be fixed before submitting

| Item | Store | Why | Fix |
|---|---|---|---|
| **The "Hey Jarvis" wake-word model** | Both | CC BY-NC-SA 4.0 (non-commercial), §10. "Jarvis" is also a well-known film character's name, a trademark risk in a published app. | "Hey Litos" (§10.1) |
| **Reporting offensive AI output in the app** | Play | Play's AI-Generated Content policy requires apps that generate content with AI (chatbots, image generation) to let users report or flag it **without leaving the app**, and to use those reports for moderation. | A "Report this answer" action on the conversation screen and on made files. Reports are kept for the developer to act on: for example an email or a simple form, since there is no server. |
| **Consent before sending personal data to an AI provider** | App Store | Guideline 5.1.2(i), revised 13 Nov 2025: apps must **clearly disclose** where personal data is shared with third parties, **including third-party AI**, and get **explicit permission first**. Apps have been rejected under it. | A first-run screen naming the providers the user's keys point at, and what goes to them (voice, conversation, shared files, memories). Nothing is sent until the user agrees. Shown again when a new provider is added. Do the same on Android, which Play's User Data policy also expects. |
| **A privacy policy at a public web address** | Both | Both stores require one. | A short policy page: what stays on the phone, what goes to which provider under the user's key, and that we receive nothing. |

### 11.2 Needs a declaration or careful wording

**The microphone in the background (both stores).**
- **Play:** apps targeting Android 14+ must declare each foreground-service type in Play Console (App content), with a
  description, the impact if blocked, and a **video** showing the user starting it. "Voice commands for a virtual
  assistant" is the microphone type's listed use case, so this fits. The video must match the app exactly, or it is
  rejected. Play's User Data policy also expects a **prominent in-app disclosure** before background microphone use:
  the same first-run screen.
- **App Store:** the background `audio` mode is allowed for apps that record or play audio. The orange microphone dot
  shows. Apple rejects apps that use background modes for anything other than their stated purpose (guideline
  2.5.4). So during a drive, the agent's work and reminder timers ride on a session that really is listening. Outside
  a drive, nothing runs in the background, which matches §4.10.
- **Wording:** describe it as hands-free use while driving. No screen use is needed while moving, which keeps it clear
  of the stores' physical-safety rules.

**Exact alarms (Play).** `USE_EXACT_ALARM` is for alarm and calendar apps, so Play would likely refuse it here.
Declare `SCHEDULE_EXACT_ALARM` and ask the user to allow it (§4.3). Reminders still work if they refuse, a few
minutes late.

**Scripts written by the AI (§4.6, `run_script`):**
- **Play:** the Device and Network Abuse policy bars downloading executable code (dex, JAR, .so). It exempts code
  run by an interpreter or virtual machine that has only indirect access to Android APIs. Jint, which can only call
  our helpers, fits that exception. Low risk.
- **App Store:** guideline 2.5.2 bars running code that "introduces or changes features or functionality".
  Interpreted code is allowed if it doesn't change the app's purpose. Older wording named Apple's own JavaScriptCore
  and WebKit as the allowed engines. Enforcement is inconsistent: some coding apps were rejected even with visible
  code, and Replit and Vibecode had updates blocked.
  - Our scripts don't add features: they calculate and fill in documents through fixed helpers. That is the argument
    to make in the review notes.
  - **Lower-risk option for iPhone:** run the scripts in **JavaScriptCore** (part of iOS, and available from .NET)
    instead of Jint, so the engine is the one Apple names.
  - **Fallback:** ship the first iPhone version with `make_document` only (no scripts), and add `run_script` once
    the app is approved.

**AI chat in general.**
- Both stores' age-rating questionnaires ask about AI chat and generated content; answer them honestly (likely 13+ or
  higher).
- Google also expects testing against manipulative prompts, and may ask to see it.

**Encryption (App Store export compliance).** The backup file uses AES (§4.10). Declare it when uploading. Standard
encryption that protects the user's own data normally qualifies for the exemption, but the question must be answered.

**Data safety (Play) and privacy labels (App Store).** Each store has a data form:
- **Collected by us:** none.
- **Sent to third parties under the user's key:** audio, text, files and photos, to the AI providers the user
  chose.
- **Optional:** PC pairing, which uses AWS.

### 11.3 Practical hurdles

- **Play, a new personal developer account:** before the first production release, a **closed test with at least 12
  testers for 14 days**. Plan the testers early. The account costs a one-time $25.
- **App Store:**
  - A **paid Apple Developer Program** membership ($99 a year), needed anyway for iCloud and CloudKit (§4.10) and
    the Share Extension (§4.5).
  - The iPhone build needs a Mac.
- **Review needs a working app.** Bring-your-own-key apps are allowed, but reviewers must be able to try it. Give a
  **reviewer's API key** with a low spending cap in the review notes, plus instructions that work without a car
  (turn off "Only listen in the car").
- **Payments.** None now. If a paid tier ever comes (for example a hosted code runner), digital features sold in the
  app must use the stores' in-app purchase systems.

### 11.4 No problem expected

- **Licences:** all packages are permissive (§10). An open-source licences screen meets their notice requirements.
- **Bluetooth, camera and phone-state permissions:** normal runtime permissions, with ordinary uses. Phone state is
  used to pause during calls.
- **No accounts in the app,** so the stores' account-deletion rule doesn't apply.
- **The user's own API keys** stay on their phone and are sent only to the provider each one belongs to.

## 12. Open questions

1. **Approval.** Is this direction approved, replacing the decisions in §2?
2. **A copy on the PC.** When paired, should the lists, memory and history also be copied to the PC (read-only), or
   stay on the phone only?
3. **iPhone.** Rebuild it on MAUI (recommended), or keep Swift and port each feature?
4. **Heavy code:** use the provider's code execution when the key has it, and otherwise say it can't be done?
5. **Background jobs outside a drive.** Is "finishes while the app is alive" acceptable? The alternative is Android
   WorkManager.
6. **How long shared files are kept on the phone.** 30 days, as proposed?
7. **The PC-only features:** Telegram, the web chat and the Software Factory stay on the PC as they are. Agreed?
8. **The open reminder questions** from 2026-12-28 (repeats, standby, "next time I drive", vague times).
9. **Memory embeddings:** the provider's embeddings API (recommended), or the on-phone model (§4.4)?
10. **iPhone sharing:** start with "Open in" document types and the Files screen, and add the Share Extension
    later?
11. **PC pairing for other people.** It uses the author's AWS today. Should it be a relay we host, a direct
    connection (for example Tailscale), or the author's only?
12. **App stores.** Other people will expect Play Store and App Store versions:
    - Play restricts `USE_EXACT_ALARM` to alarm and calendar apps, so reminders would ask the user for the
      exact-alarm grant instead.
    - Both stores review background microphone use.
13. **PDF looks:** the SkiaSharp layout first, with HTML through the web view as a later upgrade?
14. **"Hey Litos":** train it now (it must replace "Hey Jarvis" before other people get the app), and who records
    real samples?
15. **Android API keys across reinstalls:** Block Store, if a MAUI binding is workable, or only the encrypted backup
    file (§4.10)?
16. **iPhone data in iCloud:** a CloudKit private database (record by record, merges well), or one file in the iCloud
    Drive container (simpler)?
17. **Automatic backup file:** also write the encrypted file weekly to a folder the user picks once, or only when they
    press Back up?
18. **iPhone scripts:** run them in JavaScriptCore (Apple's own engine, lower review risk) rather than Jint, or ship
    the first iPhone version without `run_script`?
19. **Reporting AI output (Play):** where do reports go when there is no server (email, a form, or a small endpoint)?
20. **The name:** check that "Litos" and "Litos Voice Drive" are free to use as app names and trademarks in the
    target countries.
