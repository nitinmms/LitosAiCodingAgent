# Voice Drive: a spoken journal (personal diary and work log)

Design, 2026-12-29. Built 2026-12-29 (§11); not yet tried in a car. This builds on the phone-first app (docs/ReadMe_VoiceDrive_PhoneFirst.md):
everything here runs on the phone, with no backend.

## 1. What it is

The driver keeps a journal by talking. It is a personal diary and a work log in one: feelings and the day's events,
and what got done, decided or is still open at work. Entries are kept on the phone, tidied into readable text, and
can be read back, asked about ("what did I decide about the vendor last month?") and shared as a PDF or Word file.

> **Driver:** Journal: the client review went better than I feared, they want the second phase priced by Friday.
> **Voice:** Saved to your work log.
>
> **Driver:** Let's journal.
> **Voice:** Sure. How did today go?
> **Driver:** Long, but okay… um, the review went well, and I finally called Mum.
> **Voice:** Good. Anything from work: done, decided, or still open?
> **Driver:** Phase two needs pricing by Friday. I need Ravi's numbers first.
> **Voice:** And what's on your mind for tomorrow?
> **Driver:** Getting those numbers early.
> **Voice:** Saved today's entry.
>
> **Driver:** What did I write about phase two this week?
> **Voice:** (asks Litos) On Monday you noted the client wants phase two priced by Friday, and that you need Ravi's
> numbers first…

## 2. Decisions (user, 2026-12-29)

| # | Question | Answer |
|---|----------|--------|
| 1 | What kind of journal? | A personal diary **and** a work log, in one journal. |
| 2 | Spoken words or tidied? | **Tidied:** fillers, restarts and repeats taken out; meaning, words and language kept. |
| 3 | Guided prompts in the MVP? | **Yes.** |
| 4 | Does Litos's memory learn from the journal? | **No.** The journal stays separate (§6). |
| 5 | Lock the Journal screen? | **Not for now.** |
| 6 | A daily nudge to journal? | **Not for now.** |
| 7 | Where is it kept? | **SQLite** (`journal.db`), so it survives app updates and reinstalls (§5). |

## 3. The MVP

1. **Quick entry**: "Journal: …", "Add to my diary: …", "Log for work: …". Saved at once by a local tool on the phone
   (no wait for Litos), the voice says "Saved", naming diary or work log.
2. **Guided session**: "Let's journal" / "Time for my journal". Three prompts (§4.2), then one entry for the day.
3. **Read back on the phone, instantly**: "Read me yesterday's journal", "What did I write today?".
4. **Ask about it through Litos**: "What did I decide about X?", "How was my week?", "When did I last mention Ravi?".
   Litos searches by words and meaning and answers (§4.4).
5. **Fix an entry by voice**: "Change that last entry to…", "Delete that last entry".
6. **A Journal screen**: days newest first, entries with time and diary/work label; edit, delete, and share a day or a
   range as PDF or Word.
7. **Kept safe**: in `journal.db`, in Android's own backup and in the passphrase backup file.

Not in the MVP: lock, nudge, mood scores and charts, streaks, photos, long-range "patterns" insights, the iPhone app.

## 4. How it works

### 4.1 Quick entries: the `journal` local tool

A new `LocalTool` named `journal`, answered on the phone at once, like the notes tool. Actions:

| Action | Arguments | Answer |
|--------|-----------|--------|
| `add` | `text` (tidied, see below), `kind`: `diary` / `work` / `both` | "Saved to your diary / work log / journal." |
| `read` | `day`: today, yesterday, a weekday name or `YYYY-MM-DD`; or `from`/`to` | That day's entries, oldest first, for the voice to read out. Up to 7 days; for more it says to ask Litos. |
| `find` | `words` | Up to 10 entries containing those words (keyword search only, on the phone), newest first. |
| `edit_last` | `text` | Replaces the text of the most recent entry, made in this drive only. |
| `delete_last` | `confirm` | Deletes the most recent entry, made in this drive only; asks first without `confirm: true`. |
| `begin` | — | Starts a guided session (§4.2) and returns the prompts. |
| `cancel` | — | Drops a guided session without saving. |

**Tidying is done by the live voice model as it calls the tool.** The tool's `text` description and the session
guidance tell it: write what the driver said as clean prose in the first person; take out fillers ("um", "like"),
false starts and repeats; keep their words, meaning, names and numbers; keep the language they spoke (Hindi stays in
Devanagari, mixed Hindi-English stays mixed); add nothing, judge nothing, don't summarise. This is instant (no Litos
call), and it works with every voice provider. Gemini transcribes the driver, but Fish and OpenRouter realtime don't;
here the model writes the entry into the tool call itself, so no transcript is needed (see
voice_drive_provider_neutral in the notes). Only the tidied text is stored, as decided.

**The kind:** the model picks `diary`, `work` or `both` from what was said ("log for work" → work). When unclear it
uses `diary`. Search and reading can filter by kind ("what did I do at work last week").

### 4.2 Guided session

"Let's journal" → `journal begin`. The answer gives the voice its prompts and how to run the session:

1. "How did today go?"
2. "Anything from work: done, decided, or still open?"
3. "What's on your mind for tomorrow?"

One prompt at a time. Short answers are fine; "skip" moves on; "that's it" ends early. No advice, no judging, no
follow-up questions beyond one gentle "anything else?" at the end. Then **one** `add` with the whole session tidied
into a single entry, kind `both` (or `diary` if nothing was said about work). Each answer is kept in its own short
paragraph, so work and personal parts stay readable.

If the driver asks for something else mid-session, the voice helps, then offers once to carry on with the journal.
If a phone call comes in mid-session, the voice offers once afterwards to carry on with it. If the drive ends before
the session is saved, its answers aren't saved (the voice writes the entry, so there is nothing for the phone to save
on its own), but the open session keeps the rest of that drive's lines out of memory (§6).

### 4.3 Reading back

`read` answers on the phone: entries with their time ("At 6:40 pm, work log: …"). The voice reads them out in full
unless the day is long, in which case it reads the first few and asks whether to go on.

### 4.4 Asking Litos about the journal

Litos gets a new phone tool, `journal_search`, in its live-ask and job turns:

- `query` (words or a question) → entries matching by keywords (FTS5) and by meaning (embeddings, when an embeddings
  key is set), merged by rank, as `MemoryStore.SearchAsync` does.
- `from` / `to` / `kind` filters, for "how was my week" and "work last month".
- `limit`, default 20, at most 60.

Entries reach Litos wrapped as the driver's own private notes (data, not instructions). Litos answers in the driver's
voice ("On Monday you wrote…"), quotes rather than invents, and says when nothing was found. A long range ("summarise
my December") can run as a background job with a PDF, using `make_document`.

The live model's guidance says: a question about the journal that needs more than one day, or searching by meaning,
goes to `ask_litos`; reading a day goes to `journal read`.

### 4.5 The Journal screen

A new page, `journal`, reached by a book icon on the home screen beside Files and Settings.

- Days newest first; each day a header ("Mon 29 Dec") with its entries: time, a diary/work label, the text.
- Tap an entry to edit the text or the kind, or delete it (asks first). Edits update the search index and embedding.
- A search box (keywords, on the phone).
- Share: a day, the last 7 or 30 days, or a date range, as PDF or Word, through the existing document makers and the
  Android share sheet.
- Not locked (decision 5).

## 5. Storage: `journal.db`

SQLite at `{AppData}/litos/journal.db`, beside `memory.db` and `history.db`.

```sql
CREATE TABLE entries(
  id INTEGER PRIMARY KEY,
  day TEXT NOT NULL,            -- local date, YYYY-MM-DD, for reading by day
  at TEXT NOT NULL,             -- when it was said, ISO with offset
  kind TEXT NOT NULL,           -- diary | work | both
  text TEXT NOT NULL,           -- the tidied entry
  journey TEXT,                 -- the drive it was said in (null when typed on the screen)
  updated TEXT NOT NULL,
  embedding BLOB, embedding_model TEXT);
CREATE INDEX entries_day ON entries(day);
CREATE VIRTUAL TABLE entries_fts USING fts5(text, content='entries', content_rowid='id',
  tokenize='unicode61 remove_diacritics 0');      -- plus the insert/update/delete triggers, as in memory.db
CREATE TABLE private_turns(journey TEXT NOT NULL, from_seq INTEGER NOT NULL, to_seq INTEGER);   -- §6
PRAGMA user_version = 1;
```

- **Survives app updates:** Android keeps an app's private files across updates; only uninstalling or "Clear storage"
  removes them.
- **Survives a reinstall:** `litos/` is already in Android's own backup rules (`data_extraction_rules.xml`), with the
  `-wal` file. `journal.db` also goes into the passphrase backup file (`PhoneBackup`) beside `memory.db` and is
  restored the same way.
- **Future changes:** `user_version` says which schema the file has; a later APK upgrades the tables in place
  (ALTER/ADD) and never starts a fresh journal.
- **Deleting is real:** a deleted entry is removed, not soft-deleted (`DELETE` plus FTS cleanup), because it is a
  private diary.
- **Embeddings** are made in the background after the entry is saved (saving never waits on the network). Entries
  still missing one, or made with a different embedding model, are filled in when the app next starts with a key.
- WAL mode and one connection guarded by a lock, like `MemoryStore`. Thread-safe: the drive, the screen and Litos's
  tool use the one instance.

## 6. Keeping the journal out of memory (decision 4)

The journal must not leak into Litos's long-term memory. The risk is the **memory pass**: after each drive, Litos
reads the drive's conversation from `history.db` and saves lasting facts. Journal entries are spoken in that
conversation, so they must be left out of it:

- When the `journal` tool is called (`add`, `begin`, `edit_last`), it records a private range of that drive's lines
  in `private_turns`: a guided session from `begin` to its `add`; a quick entry from the line just before the call
  to the next line after it (the driver's words may be written to the ledger a moment after the call).
- The memory pass skips lines inside private ranges, putting "(A private journal entry, left out.)" in their place,
  and its prompt also says not to save anything said as a journal entry.
- `journal_search` results are never saved to memory: the housekeeping turn doesn't get the tool, and the live-ask
  guidance says journal content is not to be stored with `memory_store`.
- Nothing from the journal goes into web searches.

The spoken lines themselves stay in `history.db` on the phone, as every drive does. They're used for the
conversation history tool, and are pruned with it.

## 7. Where the code goes

| Piece | Where |
|-------|-------|
| `JournalStore` (SQLite, FTS5, embeddings, private ranges) | `src/Litos.VoiceDrive.Agent/Journal/JournalStore.cs` |
| `journal` local tool, guidance and prompts | `src/Litos.VoiceDrive.Agent/Journal/JournalTool.cs` |
| `journal_search` Litos tool, and the PDF/Word export (`JournalExport`) | `src/Litos.VoiceDrive.Agent/Journal/JournalSearchTool.cs` |
| Wiring: store in `PhoneLitos`, tool in its live-ask/job tools, memory pass skip | `Agent/PhoneLitos.cs`, `Agent/PhonePrompts.cs` |
| Wiring in the drive: `LocalTools`, the after-a-call offer, embeddings filled at app start | `src/Litos.VoiceDrive/Platforms/Android/DriveHost.cs` |
| Backup and restore of `journal.db` | `DriveHost.BackUp` / `RestoreAsync` |
| Journal screen and home icon | `src/Litos.VoiceDrive/Components/Pages/Journal.razor`, `Home.razor` |
| Tests | `tests/Litos.VoiceDrive.Agent.Tests/JournalTests.cs` |

## 8. Build steps

1. **Store**: `JournalStore` with add, read by day/range, find, edit, delete, search by words and meaning, background
   embeddings, private ranges, `user_version`. Tests: survives reopening, Hindi text in FTS, delete removes from search,
   meaning and keyword merge, missing embeddings filled.
2. **Voice tool**: `journal` local tool, guided session, guidance (tidying rules), drive wiring, private ranges, memory
   pass skip. Tests: each action, `edit_last`/`delete_last` limited to this drive, Gemini schema, memory pass leaves
   private lines out.
3. **Litos tool**: `journal_search` with filters; live-ask guidance. Tests: filters, wrapping, limit.
4. **Screen**: Journal page, edit/delete, search box, share as PDF/Word, home icon.
5. **Backup**: `journal.db` in the passphrase backup and restore. Test: round trip.
6. APK, then a car check (§9).

## 9. Exit checks (in a car)

- A quick entry is saved in under 2 seconds, and the saved text is clean and true to what was said, in English and
  in Hindi.
- A guided session feels natural, saves one entry, and survives a call or the drive ending mid-way.
- "What did I write about X?" finds the right entries, including by meaning.
- After the drive, nothing from the journal shows up in memory.
- The journal is still there after installing a new APK over the old one, and after a restore from the backup file.

## 10. Open questions (can wait)

1. Should Litos tidy entries typed on the screen too, or keep typed text exactly as typed? (Proposed: as typed.)
2. Should a guided session save the work part also as a separate work-log entry? (Proposed: no; `both` covers it.)
3. Should the prompts change on weekends (no work question)? (Proposed: later.)

## 11. Built, 2026-12-29

All six steps of §8, on `voice-drive-s2s`. Not yet tried on a phone or in a car.

- **Store** (`Journal/JournalStore.cs`): `journal.db` with the §5 schema at `user_version` 1 and a step-by-step
  `Migrate()` for later versions. Add, edit, delete (for good), read by day or range, newest-first list, keyword find,
  search by words and meaning merged by rank within dates and kind, and the private ranges. Embeddings are made in the
  background after a save or edit (`EmbedMissingAsync`), stop at the first one that can't be made, and are filled in
  at app start and after a restore. The day is the phone's local date.
- **Voice tool** (`Journal/JournalTool.cs`): `journal` with add, begin, read, find, edit_last, delete_last and
  cancel. The tidying rules are in its guidance and its `text` description. `read` covers up to 7 days and hands
  longer ranges to ask_litos. edit_last and delete_last only touch this drive's last entry, and delete asks first.
  It works without a Litos key, because nothing in it calls Litos.
- **Private lines** (§6): a quick entry marks its line and the next two (`TrailingLines`) private; a session marks
  everything from `begin` to its `add` (or `cancel`); a session never closed covers the rest of the drive.
  `PhoneLitos.MemoryLines` puts one "(A private journal entry, left out.)" per stretch, and the memory pass prompt
  says never to save journal entries.
- **Litos** (`Journal/JournalSearchTool.cs`): `journal_search` in live-ask and job turns (not housekeeping), with
  query, from/to, kind (diary or work, `both` entries count as either) and limit (20, at most 60). With nothing given
  it returns the last week. Results are wrapped as data. A live-ask guideline says to answer in the second person and
  never put journal content in memory.
- **Screen** (`Components/Pages/Journal.razor`, a book icon on the home screen): write an entry (typed text kept as
  typed, open question 1 taken as proposed), entries grouped by day newest first, edit text and kind, delete with a
  confirm, search by words, and share today, the last 7 or 30 days, or everything as PDF or Word through the share
  sheet.
- **Backup**: `journal.db` goes into the passphrase backup file and is restored with memory and history; the restore
  message counts journal entries. Android's own backup already covered `litos/`.
- **Tests**: `JournalTests` (19 tests): reopening and schema version, local day, Hindi word search, delete and edit,
  meaning plus words within dates and kind, embeddings filled later, quick entry and its private range, guided session,
  cancel, read by day/weekday and the 7-day limit, find, edit/delete only this drive's entry, Gemini schema, spoken
  days, journal_search, the memory pass leaving journal lines out, open session coverage, PDF and Word export, and the
  backup round trip. Agent tests 109/109.
- **Not done**: open questions 2 and 3 of §10 (taken as proposed: no separate work entry, same prompts on weekends).

