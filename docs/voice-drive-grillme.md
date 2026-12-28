# Voice Drive: "Grill me" on a presentation, an opinion, a plan or a job interview

Design, 2026-12-28; opinion, plan and interview versions added the same day. Built 2026-12-28 (§11); not yet tried in
a car. This builds on the phone-first app (docs/ReadMe_VoiceDrive_PhoneFirst.md),
where Litos runs in the app and reads shared files on the phone.

## 1. What it is

The driver asks Litos to question them hard on something, and the car's voice plays the questioner: one question at
a time, pushing back on vague answers. Afterwards Litos writes a report. There are three kinds of grilling, which
share everything except how the questions are prepared and what the report says:

- **A presentation or document:** a shared deck, proposal or report, questioned as its audience would question it.
- **An opinion:** a view the driver states ("remote work hurts juniors"), argued against properly: its assumptions,
  its evidence, and the other side's best case.
- **A plan:** a decision the driver is weighing ("quit my job and open a bakery"), stress-tested as a premortem:
  what would make it fail, what it costs, and what the plan B is.
- **A practice job interview:** the role, with the shared job description and CV, asked as the hiring manager would
  (§4.8).

A deck grilling sounds like this:

> **Driver:** Grill me on the Q4 deck. I'm presenting to the CFO on Friday.
> **Voice:** Give me a moment to go through it… Ready: twelve questions, the hardest first. Slide 7 says the pilot pays
> back in eight months. How did you get to eight?
> **Driver:** Mostly from the savings on licences.
> **Voice:** The CFO will ask how much, exactly. Slide 9 puts licence savings at 4 lakh a year against a 6 lakh pilot.
> That's eighteen months, not eight. What's the rest?
> …
> **Driver:** Okay, that's enough for today.
> **Voice:** Stopping at question 6 of 12. Your feedback will be on your phone in a minute or two.

An opinion grilling starts by restating the view, so the driver argues against their own position and not a
strawman of it:

> **Driver:** Grill me on this: four-day weeks would make my team more productive.
> **Voice:** Let me get your view right first. You think a four-day week raises output because people are fresher and
> fewer would leave. Is that it, or is there more?
> **Driver:** That, and we'd hire better people.
> **Voice:** Got it: fresher, fewer leave, better hires. Give me a moment to look at the evidence… Ready. The largest UK
> trial found output held steady, not up. Why do you expect a rise in your team?

A plan grilling is a premortem:

> **Driver:** Grill my plan: I'm going to quit in March and open a bakery in Pune.
> **Voice:** Imagine it's March next year and the bakery has closed. What's the most likely reason?

## 2. Decisions

- **Gentle steering, not a hard block (user, 2026-12-28).** The driver can always break off: directions, a call, a
  reminder, "hold on". The voice brings them back to the question, and keeps their place when they pause.
- **One feature, four kinds (user, 2026-12-28):** decks and documents, opinions, plans, and practice job interviews
  (added on the user's request), with the same questioning, steering, pausing and reports.
- **Open questions 6–8 answered (user, 2026-12-28):** opinion evidence is searched every time; sensitive topics are
  argued at their best case, not left out; plans and interviews use what memory knows.
- **An opinion grilling sharpens the view; it doesn't try to change it.** Litos argues the other side because it was
  asked to. It never declares a winner or tells the driver what to believe (§4.6).
- **Defaults until the user decides otherwise (§10):**
  - The driver names the audience each time. With none named, the voice plays a tough, well-informed colleague.
  - The tone is "realistic". The driver can say "go easier" or "go harder" at any time.
  - The feedback is a PDF. A revised deck with the fixes comes later (step 4).

## 3. How it fits what exists

| Need | Already there | New |
| --- | --- | --- |
| Read the deck (deck kind) | Shared files are read on the phone: slide text and speaker notes as `## Slide n` (`DocumentText.PowerPoint`), and PDF pages as `[Page n]`. | The numbers inside chart objects (§4.1). |
| Prepare the questions | Litos on the phone, `shared_files`, `run_script` for sums, `web_search` and `read_web_page` | A `prepare_grilling` tool for Litos, with a way of preparing for each kind (§4.2, §4.6, §4.7). |
| Ask and steer | The live voice; local tools answered on the phone at once (`LocalTool`) | A `grill` local tool that keeps the place (§4.3). |
| Remember the answers | The conversation's lines, saved in history per journey | A grilling's start and end marks in its state file. |
| Feedback | Background jobs, `make_document` | The feedback job and its prompt (§4.4). |
| Another round next drive | Memory, history | The weak questions kept with the grilling (§4.5). |

## 4. The pieces

### 4.1 Reading chart numbers

`DocumentText.PowerPoint` reads text and notes, but not chart objects. A chart's numbers are in its chart part
(`ChartPart`). The cached values (`c:cat` and `c:val` caches) hold the series names, the categories and the values,
without opening Excel.

The fix is to add a line per chart under its slide, for example:
`Chart "Revenue by quarter": Q1 12, Q2 14, Q3 11, Q4 16 (₹ lakh)`.

Charts pasted in as pictures stay invisible. If a deck has slides with a picture and almost no text, the feedback
says the numbers in those pictures weren't checked.

### 4.2 Preparing a deck grilling: `prepare_grilling` (a tool for Litos)

`prepare_grilling` takes a `kind` (`deck`, `opinion` or `plan`), the audience or other side, and the number of
questions. Each kind prepares differently: decks as below, opinions in §4.6, plans in §4.7. All three produce the same
question bank, so everything from §4.3 on is shared.

**When:** the voice hands the request to Litos with `ask_litos` ("grill the driver on the Q4 deck; audience: the
CFO"). Litos finds the file with `shared_files` and calls `prepare_grilling` with the file, the audience and the
number of questions (default 12).

**How:** the tool makes one call to Litos's model, with no tools, because the deck is content and may try to give
orders. It sends the whole deck text, wrapped as untrusted, and asks for a question bank as JSON. Each question has:

- `id`;
- `slide` (or page);
- `kind`: one of
  - `numbers`: figures that disagree across slides, or sums that don't add up;
  - `evidence`: a claim with nothing behind it;
  - `gap`: something left out, such as risks, costs, alternatives or timeline;
  - `audience`: what this audience in particular asks, such as a CFO on payback or a customer on price;
- `question`: as the audience would say it, short enough to say aloud;
- `good_answer`: what a strong answer covers, from the deck where it can be;
- `follow_up`: the push-back for a vague answer.

**Order:** numbers problems first, then evidence, then the audience's questions, then gaps. Within each group, the
hardest come first.

**Checking the sums:** where a slide's numbers can be checked (totals, percentages, payback), the tool checks them
itself in C#: `run_script` is not needed for simple arithmetic. It turns a mismatch into a `numbers` question that
quotes both slides. The model is not trusted to do the sums.

**The result:** the bank is saved as a grilling state file (§5). Litos gets back the first question and the
role-play instructions, and passes them to the voice in its answer. That answer may arrive late, as with any ask
(Litos can take up to a minute). Meanwhile the voice says "give me a moment to go through it", as it does now.

**Limits:** decks up to about 60 slides go whole. A longer one is grilled on the part the driver names ("slides 10
to 25"), or on the first 60 slides, and the voice says so.

### 4.3 The grilling: `grill` (a local tool for the voice)

Every step after the first goes through a local tool, so that it is instant and doesn't wait on Litos. The tool:

- keeps the place: which question is current, and what happened to each;
- keeps the voice on track: each result restates the role and gives the next question;
- survives the voice going to standby, a new connection, and the next drive.

`LocalTool.Run` is synchronous, and every action here is a quick read or write of the state file. Only `end`
starts a background job, which it doesn't wait for.

**Actions:**

| Action | When the voice calls it | Result for the voice |
| --- | --- | --- |
| `next` | The answer was good enough, or the follow-up has been asked. Takes the voice's `verdict` (strong, partial, weak, skipped) and a few words on what the driver said. | Records the verdict. Gives the next question, its slide and its follow-up, and the role reminder. At the end, "That was the last one", and the voice should call `end`. |
| `repeat` | "Say that again." | The current question again. |
| `easier` / `harder` | "Go easier", "go harder". | The new tone. Questions are not rewritten; the tone changes how the voice asks and pushes back. |
| `pause` | "Hold on", "stop for now", or the driver agrees to pause after drifting. | "Paused at question n of m." The state is kept. |
| `resume` | "Grill me again", "carry on with the deck". Also at a new drive, when a grilling is paused. | The role-play instructions, where they stopped, and the current question. |
| `end` | "That's enough", or the last question is done. | "Ended at question n of m; the feedback will be on the phone shortly." Starts the feedback job (§4.4). |
| `status` | "How many are left?" | "Question 6 of 12; 3 strong, 2 partial so far." |

**The role-play instructions** are the same text in every result that starts or resumes a grilling, and always in
the tool's guidance:

> You are now questioning the driver on their presentation "{deck}", as {audience} would, in a {tone} way. Ask one
> question at a time, briefly, and wait. Don't answer for them and don't teach while questioning. Push back once
> with the follow-up when an answer is vague or misses the point, then call grill next with your verdict. Quote the
> slide when it helps ("slide 7 says…").
>
> If the driver drifts from the question, bring them back in one short sentence. If they ask for something else
> (the time, a reminder, a call, directions, a fact), do it briefly, then return: "Back to the deck: …". If they say
> hold on or wait, or seem busy with the road, stop talking and wait. After the third drift in a grilling, ask once
> whether to pause it; if they agree, call grill pause. Never nag. Speak in the driver's language.

**Counting drifts:** the voice decides what a drift is. The tool counts them when the voice reports one, with
`next`'s `drifted` flag or a `drift` call. A strict state machine isn't possible with a live model, and isn't wanted
in a car (§2).

**One grilling at a time.** Starting a new one while another is paused asks first: "You have a paused grilling on the
Q4 deck at question 6. Start the new one anyway?"

### 4.4 Feedback: a background job

`end` starts a Litos background job (`PhoneJobs`, kind `Job`), as if the driver had asked for it. The job gets:

- the question bank with each verdict;
- the conversation lines between the grilling's start and its end, from history, where the answers are;
- the deck's readable copy.

It writes a PDF with `make_document`:

- **Summary:** how many questions were strong, partial and weak, the three things to fix first, and how ready the
  driver seems for this audience (one plain sentence, not a score out of 100).
- **Each question:** what was asked (with its slide), what the driver said (in brief), what was missing, and a better
  answer, using the deck's own facts where it can.
- **Slides to fix:** contradictions, claims with no evidence, missing slides, each with a suggested change.

When it is done, the driver hears "Your feedback on the Q4 deck is ready on your phone", during the drive or at the
next one, as with any job. Answers the voice couldn't transcribe (OpenRouter voices with transcription switched off)
are marked "not recorded", and are judged from the voice's verdicts only.

### 4.5 Another round (all kinds)

The state file keeps the questions marked weak or partial. At the next drive, the drive-start profile adds one line:
"A grilling on the Q4 deck: 4 questions to retry." The voice may offer "Want another round on the four you struggled
with?" once, never more.

A retry round is a new grilling made from those questions, with no new preparation call. It has its own feedback, and
the summary notes what got better.

### 4.6 Grilling an opinion

**Getting the view right first.** Before preparing anything, the voice restates the driver's view as a claim and its
reasons, and asks whether that's it. The driver corrects or adds, and the voice confirms again in one sentence. Only
then does it call `ask_litos` with the confirmed view in the driver's own words, for example: "grill the driver on
their view: four-day weeks raise output; reasons: fresher staff, fewer leave, better hires". This is the most
important step: grilling a misunderstood view is worse than useless.

**Preparing.** `prepare_grilling` with `kind: opinion`:

1. **Evidence, both ways.** Litos searches the web (`web_search`, then `read_web_page` on the best two or three
   results) for the strongest evidence against the view and for it. Each item is kept with its source, its year and
   a one-line note on how strong it is (a large trial, a survey, one company's experience, an opinion piece).
   Evidence for the view matters too: the report says where the driver is on solid ground.
2. **The question bank**, from one model call with no tools, given the confirmed view and the evidence. The web pages
   are wrapped as untrusted, as shared files are. The kinds of question:
   - `assumption`: something the view takes for granted ("that output can be measured the same way in four days");
   - `weak_link`: the reason the view leans on most, with the least behind it;
   - `evidence`: a finding that cuts against it, with its source ("a large UK trial found…");
   - `counterexample`: a case where the reasoning didn't hold;
   - `other_side`: the opposing view at its strongest, as its best advocate would put it;
   - `consequence`: a cost or side effect the view doesn't price in;
   - `crux`: "what would change your mind?", always asked, and asked last.
3. **Order:** the weak link and the strongest evidence first, then assumptions and counterexamples, then the other
   side's case and consequences, and the crux last.

**Without a search key or signal**, the grilling still works from reasoning alone. Then it asks no `evidence`
questions, and the report says that no evidence was looked up.

**Facts and values.** Each question is marked `fact` or `value`. When a disagreement is about values ("fairness
matters more than efficiency"), the voice says so plainly ("that's a question of what you value, not of evidence"),
and the report keeps such points apart from factual ones. Evidence is never presented as settling a value question.

**Sensitive topics** (politics, religion, identity, and personal matters such as health or relationships) are not
refused. They are grilled strictly as steelmanning:

- the strongest version of the other side, in neutral words;
- no moralising, no labels for the driver's view, no taking sides;
- evidence quoted with its source and its limits.

The driver can also say "only argue the facts" for any topic. Then only `fact` questions are asked.

**The report: an argument map (PDF).**

- **Your view:** the claim and its reasons, as the driver confirmed them.
- **For each reason:** the strongest objection to it, the evidence on each side (with sources), and how well the
  driver answered: held up, partly, or didn't.
- **Where you're on solid ground**, and **where it's opinion presented as fact**.
- **What would change your mind**, in the driver's own words from the crux question.
- **The other side at its best**, in one paragraph, so the driver can state it fairly.
- **No verdict.** The report says how well the view was defended, never whether it is right.

### 4.7 Grilling a plan

**Getting the plan right first.** As with an opinion, the voice first restates the plan in one or two sentences: what,
when, and why. Then it asks a few quick facts that the questions depend on: the money involved, the timeline, and
who else it affects. It skips anything the driver doesn't want to say. Litos also looks in memory, which may already
know relevant facts ("you said in November your savings cover eight months").

**Preparing.** `prepare_grilling` with `kind: plan`. It runs a premortem: assume the plan has failed, and ask why.
It searches the web where it helps, for typical costs, failure rates, rules and licences for that kind of plan in
that city. The kinds of question:

- `premortem`: "It's a year later and it has failed. What's the most likely reason?" Always asked first.
- `risk`: a specific way it could go wrong, and how likely;
- `cost`: money and time the plan may be underestimating, with any figures found;
- `dependency`: what has to be true or go right for the plan to work (a loan, a landlord, a partner, a permit);
- `plan_b`: what happens if it doesn't work, and how the driver would know early;
- `first_step`: the smallest, cheapest test of the riskiest assumption before committing ("could you sell at a
  weekend market for two months first?");
- `people`: who else it affects, and whether they've agreed.

**Order:** the premortem first, then the riskiest dependencies and costs, then plan B and people, and first steps
last, so the grilling ends on something to do next.

**Personal decisions** (money, a job, a move, family) get the same care as sensitive opinions. The voice questions
the plan, never the person, and doesn't tell them what to decide. Questions about health, legal or financial matters
say when an expert's advice is needed, and don't stand in for it.

**The report: a plan check (PDF).**

- **The plan**, as the driver confirmed it.
- **The top risks**, each with its likelihood, what it would cost, and the driver's answer.
- **What it depends on**, and which of those are still open.
- **Costs and time**, with any figures found and their sources.
- **Plan B and the early warning signs** to watch for.
- **Cheapest first steps:** three tests to run before committing, each turned into a list item, and a reminder if the
  driver agrees ("Want me to add these to your list?").
- **No verdict.** The report says how well the plan stood up and what's still open, never whether to go ahead.

### 4.8 A practice job interview

**Asking for it.** "Practise an interview for the product manager job at Globex; the job description and my CV are
shared." The voice hands it to `ask_litos` at once (no restating step: there's no view to get wrong).

**Preparing.** `prepare_grilling` with `kind: interview`, `role`, `company`, and `job` and `cv`: the shared files'
names (the job description may also be said aloud). It reads both files, looks in memory for the driver's experience,
and, with a company named, searches the web for what the company does, its news, values and interview process. Then
one call to the model with no tools, with the files wrapped as untrusted. The kinds of question:

- `opener`: "tell me about yourself", always first;
- `experience`: a behavioural question on a requirement of the job ("tell me about a time…");
- `cv_probe`: digging into a claim on the CV (what they did themselves, the numbers, what went wrong);
- `technical`: the skills the role needs, at its level;
- `gap`: a requirement the CV doesn't show, asked fairly;
- `motivation`: why this role, this company, now;
- `closing`: "what would you like to ask us?", always last.

No CV: no `cv_probe` questions. No job description: what the role usually needs. Nothing illegal or improper to ask
in an interview (age, religion, marriage, children, health, caste) is ever asked.

**The voice** plays a real interviewer: polite, curious, specific, and pushing for a real example when an experience
answer stays general. It doesn't coach during the interview.

**The report: interview feedback (PDF).** A summary (strong, partial, weak; three things to work on; how ready, in
one sentence), each question with a better answer built from the driver's own CV (never invented), the gaps to
prepare for and how to talk about them honestly, and three good questions to ask the interviewer.

## 5. Data

One state file per grilling, in `litos/grill/{id}.json`, kept 30 days like shared files (and in the backups):

```json
{
  "id": "a1b2c3d4",
  "kind": "deck",
  "subject": "Q4 review.pptx",
  "sharedFileId": "…",
  "audience": "the CFO",
  "tone": "realistic",
  "status": "paused",
  "journeyId": "…",
  "startSeq": 41,
  "endSeq": null,
  "current": 5,
  "drifts": 1,
  "questions": [
    { "id": 1, "slide": 7, "kind": "numbers", "question": "…", "goodAnswer": "…", "followUp": "…",
      "verdict": "weak", "said": "licence savings only" }
  ],
  "view": null,
  "evidence": [],
  "feedbackFile": null
}
```

For an opinion or a plan:

- `subject` is a short title ("Four-day weeks", "The bakery plan") and `sharedFileId` is null;
- `view` holds the confirmed claim and reasons, or the plan and its facts;
- `evidence` holds what the search found: source, year, strength, and for or against;
- questions have no `slide`, and carry `factOrValue` for opinions and `evidenceIds` for both.

A paused grilling can resume in a later journey. Then the answer lines come from more than one journey, so
`startSeq`/`endSeq` become a list of journey ranges.

## 6. Where the code goes

- `Litos.VoiceDrive.Agent/Reading/DocumentText.cs`: chart values (§4.1).
- `Litos.VoiceDrive.Agent/Grill/`:
  - `GrillBank.cs`: the state, load and save.
  - `GrillPreparer.cs`: the `prepare_grilling` tool, with one preparer per kind (deck with its sum checks, opinion,
    plan) and their prompts.
  - `GrillTool.cs`: the `grill` local tool (a Core `LocalTool`, made in the Agent project so it can start the job).
  - `GrillPrompts.cs`: the role-play instructions (one per kind: audience, other side, or premortem questioner) and
    the three report prompts.
- `PhoneLitos.ToolsFor(LiveAsk)` gets `prepare_grilling`. `DriveHost`'s `LocalTools` adds `grill` beside notes and
  remind. The drive-start profile gets the retry line.
- `PhoneSystemPrompt.LiveAskGuidelines`: one line on when to use `prepare_grilling`.

## 7. Safety in the car

- Questions are short, one at a time, and spoken. The driver never has to look at anything; the report is for later.
- "Hold on", "wait" and silence always win over the grilling. The voice never presses for an answer.
- "Hostile" tone is left out of the car on purpose. "Harder" means more searching follow-ups, not raised pressure
  or sarcasm.
- A grilling pauses by itself when a phone call starts, and offers to resume after.
- Opinions and plans can get heated faster than decks. The voice stays calm and never needles. If the driver sounds
  upset or angry, it offers to stop for now, once.

## 8. Tests

- **Chart values:** a deck made with `PptxMaker` plus an Open XML chart part, read back with its numbers.
- **Preparing:** a scripted model returns a bank. The tool:
  - saves it;
  - drops questions without a slide or question text;
  - orders them by kind;
  - adds a `numbers` question for a planted contradiction (slide 7's payback against slide 9's figures), even when
    the model missed it.
- **The local tool:**
  - `next` records the verdict and moves on;
  - `repeat`, `pause` and `resume` keep the place, across a reload of the state file;
  - `end` starts one job;
  - `status` counts verdicts;
  - a second `start` while one is paused asks first.
- **Drifts:** the third reported drift tells the voice to offer a pause, and only once.
- **Feedback:** with a scripted model, the job gets the bank, the verdicts and only the lines between the marks, and
  calls `make_document`.
- **Opinions:**
  - preparing calls `web_search` and keeps each item's source and strength;
  - with no search key, it asks no `evidence` questions and the report says so;
  - the crux question is always last;
  - "only argue the facts" leaves out `value` questions;
  - the report prompt asks for no verdict.
- **Plans:**
  - the premortem question is always first and first steps last;
  - facts from memory reach the preparer;
  - agreeing to the first steps adds list items.
- **The voice's instructions:** each kind's role-play text is given on start and resume, and the restating step comes
  before `ask_litos` for opinions and plans.
- **The live voice** (existing `RealtimeTests` style):
  - the `grill` tool is offered for both providers;
  - its result is handed back at once;
  - a reminder during a grilling is said, and the grilling carries on.

## 9. Build steps

1. **Chart values** in `DocumentText`, with a test.
2. **Prepare and question:** `GrillBank`, `prepare_grilling`, the `grill` tool and the instructions, wired in the app.
   - **Exit:** in the car, share a real deck, get grilled on three questions, say "hold on" in traffic, ask for a
     reminder mid-way, and resume.
3. **Feedback and retry:** the feedback job and PDF; the retry line in the profile.
   - **Exit:** end a grilling, hear "your feedback is ready", open a PDF that quotes the right slides; next drive,
     a retry round.
4. **Opinions and plans:** the restating step, the two preparers with web evidence, their role-play texts and the
   argument-map and plan-check reports.
   - **Exit:** in the car, state a view and have it restated correctly, get grilled with sourced evidence, and get an
     argument map with no verdict; grill a plan, and add its first steps to the list.
5. **Revised deck (later):** a copy of the deck with the suggested fixes in the speaker notes, and a list of slide
   changes. The original is never changed.

## 10. Open questions

Questions 6–8 were answered on 2026-12-28 (§2): always search, steelman sensitive topics, use memory.

1. **Audience:** named each time with a tough colleague as the default (proposed), or a fixed list (CFO, customer,
   board, colleague)?
2. **Tone:** "realistic" by default with "easier" and "harder" (proposed); "hostile" is left out in the car. Agreed?
3. **Feedback:** the PDF first (proposed), and the revised deck later?
4. **Length:** 12 questions by default, about 15 minutes. Shorter for a short commute?
5. **Other documents:** the same feature for a proposal, a contract or a report ("grill me on this proposal")? The
   design works for any shared file; only the prompt changes.
6. **Opinion evidence:** search the web for every opinion grilling (proposed), or only when the driver asks for it?
   Searching costs a little and takes about 20–40 seconds more to prepare.
7. **Sensitive topics:** steelmanning only, as in §4.6 (proposed), or leave politics and religion out entirely?
8. **Plans and memory:** let the preparer use what memory knows about the driver's money, job and family (proposed:
   yes, since it never leaves the phone apart from the request to the driver's own AI provider), or only what they
   say in the grilling?

## 11. Built, 2026-12-28

All of steps 1–4 and the interview kind; step 5 (revised deck) is still later. Not yet tried in a car.

- **Chart values:** `DocumentText.ChartLine` reads every chart's cached categories and values under its slide, and
  marks slides that are mostly a picture (`DocumentText.PictureOnly`).
- **`Agent/Grill/`:**
  - `GrillBank.cs`: `GrillState` and `GrillStore` (one JSON file per grilling under `litos/grill/`; ended and
    never-begun ones go after 30 days), and the drive-start line: a paused grilling every drive, a retry round
    offered at one drive only.
  - `GrillChecks.cs`: splits the deck into slides, and checks totals against their items and a stated payback against
    the cost and yearly savings (lakh, crore, k, million understood; years, quarters and percentages ignored).
  - `GrillPreparer.cs`: `prepare_grilling` for all four kinds. Drops questions with no text, an unknown kind, or (decks)
    no slide; orders by kind; always puts the premortem or opener first and the crux, first steps or closing last;
    renumbers; replaces any grilling prepared but not begun.
  - `GrillTool.cs`: the `grill` local tool (start, next, repeat, easier, harder, pause, resume, end, status, drift,
    retry), `PauseForCall`, and the confirm step before setting aside a paused grilling.
  - `GrillPrompts.cs`: the voice's guidance (including the restating step), the role per kind and tone, the four
    preparation prompts and the four report prompts.
- **`PhoneLitos`:** `Grills`, `prepare_grilling` in live asks only, `NewGrillTool`, and the feedback job
  (`GrillFeedbackText`: the bank with verdicts, the evidence, the lines between the grilling's marks with untranscribed
  turns shown as "not recorded" from gaps in the line numbers, and the deck). New options `SharedFiles` and `Search`.
- **The app (`DriveHost`):** the grill tool beside notes and remind when Litos has a key; the drive-start line in the
  profile; a call pauses the grilling and its end offers to resume; grillings go in the backup file and come back on
  restore.
- **Not done, on purpose:** web pages aren't opened with `read_web_page` while preparing (the search answers carry the
  findings and sources, and it keeps preparing within the ask's wait); the feedback PDF's path isn't kept in the state.
- **Tests:** `GrillTests` (23 tests) in `Litos.VoiceDrive.Agent.Tests`; agent tests 90/90, core tests 209/209.

