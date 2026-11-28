# Learning Buzzies (PowerPoint decks): implementation design

This is spec stage 6 of `ReadMeLearningBuzziesSimpleMVP.md` §7 ("PowerPoint: Monthly management review"). It builds on the Excel MVP (`LearningBuzzies_ExcelDesign.md`) and on Word reports (`LearningBuzzies_WordDesign.md`, steps W1–W7, up to f89d36b). Status: **approved 2026-11-28; P1–P5 built and tested. The wizard window itself hasn't been clicked through, and macOS is unchecked (§10).**

## 0. Decisions (user, 2026-11-28)

1. **Decks with charts are refused in v1.** The message says to remove or replace the chart. A deck must never show this month's numbers in its text and last month's in a chart. Updating charts is a later step.
2. **There is one repeating table, as in Word.** The best-matching PowerPoint table gets one row per output row, plus a totals row.
3. **Overflow rules:**
   - a table that would run off the bottom of its slide **fails** the run;
   - text that grows well past the example's length gets a **warning**. This is an estimate, because nothing is rendered;
   - the test page asks for a visual check of every slide.
4. **The source is an Excel table only**, as for Word. The spec's "update existing slides, not unrestricted slide design" holds: slides are never added, removed or reordered.

## 1. The idea: the Word design again, with a PowerPoint writer

A learned deck runs the same typed plan: filter, then group and total, then sort. Its last step is **`writePresentation`**. Almost everything above the file format is reused unchanged:

- **The deck is read into the same shape as a Word report.** That shape is `LoadedReport`: tables as `ReportTable`, and text as `TextSpan(Part, Paragraph, Text, Table)`. Here a "part" is a slide, and a paragraph is an `a:p` within it.
  - `ChooseDataTable`, `CandidateInference`, `FieldInference` (with its `fixed` kind, `Widen` and `Replay`), `PlanAssembler`, `ReplayVerifier`, the prompt, `TeachingFlow` and the questions then work as they are.
- **Checks:** the value checks in `ValidationRunner` stay. On top of them, an exact text read-back, a placeholder check and a check for new package errors, as in Word. A layout check is new.
- **Routines, the scheduler, Run again, the Learned skills menu and the store's versioning:** no change beyond a third manifest kind.

**New code:** a PowerPoint gate, text helpers, reader, template extractor, writer and report check.

**Why not one abstraction over Word and PowerPoint text?** They use different element models:
- Word puts a break inside a run (`w:br`), while DrawingML puts it between runs (`a:br`);
- run properties are placed differently;
- fields are marked differently: complex fields in Word, `a:fld` in DrawingML.

A shared interface would leak at every one of these. So `PptText` mirrors `WordText` method for method (pieces, `ReplaceSpan`, `SetCellText`, `SetText`), with mirrored tests. That is about 150 lines. Only the placeholder syntax and its regex are shared code.

## 2. What v1 supports, and what it refuses

**Supported:**
- `.pptx` files without macros;
- text in shapes and placeholders on slides;
- one repeating data table, chosen as the best header match across all slides; other tables are kept as fixed content;
- scalar fields in any slide text and in table cells outside the data table;
- slide-number and date fields (`a:fld`), kept as they are (PowerPoint updates them);
- masters, layouts, themes, images, media, transitions and animations, all kept untouched;
- speaker notes, kept as fixed text. The review says so, because notes can hold example figures.

**Refused or flagged** (spec §7: "advanced charts, linked objects and animations remain out of scope"):
- `.pptm`, `.ppsm`, `.potx` and `.ppt` are refused by the gate, also when renamed to `.pptx`;
- **charts** are refused (`graphicData` with a chart URI, or a `ppt/charts/` part), with "remove or replace the chart" (decision 1);
- embedded OLE objects (`p:oleObj`, `ppt/embeddings/`) and ActiveX are refused;
- external relationships (a linked picture, video or OLE link) are refused; ordinary hyperlinks are fine;
- SmartArt is kept unchanged with a warning that its text isn't updated, and its numbers never become fields;
- comments (legacy and modern) are warned about and dropped from the stored template;
- text that already contains `{{` or `}}` is refused;
- a deck with no table whose headings match the source gets "Not supported yet" with the reason, as in Word;
- a data table with merged cells (`gridSpan`, `rowSpan`, `hMerge` or `vMerge`) can't be the data table, and the reason is given.

## 3. `Litos.Office` changes

### P1: a shared shape for report-like documents (refactor, behaviour unchanged)
- Move `LoadedReport`, `ReportTable`, `TextSpan`, `ColumnFormat` and `FieldSpan` from `Litos.Office.Word` to a new `Litos.Office.Reports` namespace.
- Move `ChooseDataTable` and `HeadingOf`'s normalisation into a new `ReportTables` class. Move the placeholder syntax into a new `Placeholders` class (`Field`, `Cell`, `Total`, the regex).
- Add an abstract `WriteFilledStep : WriteStep` with `Fields`. Both `WriteDocumentStep` and the new `WritePresentationStep` derive from it.
- Point `ScalarValues`, `FieldInference.Replay`, `WordWriter` and the validator's field rules at `WriteFilledStep`.
- `PlanAssembler`'s `document` parameter becomes `ReportShape(ReportKind Kind, IReadOnlyList<ColumnFormat> Formats)`, so it can emit either step.
- The Word tests must pass unchanged, apart from `using` lines.

### P2: `Pptx/PresentationGate.cs`, `Pptx/PptText.cs`, `Pptx/PptReader.cs`
- **`PresentationGate.Check(bytes, fileName, limits)`** mirrors `WordGate`:
  - the shared `PackageChecks` checks;
  - the main content type must be `presentationml.presentation.main+xml`;
  - it scans `ppt/slides/*.xml` (and layouts and masters, for charts and OLE) with a DTD-free reader, applying the refusals in §2;
  - `OfficeLimits` gets `MaxSlides` (default 200).
- **`PptText`**:
  - `PiecesOf(A.Paragraph)` returns the text of `a:r/a:t` runs; `a:br` reads as `\n`, and `a:fld` text is left out;
  - `ReplaceSpan`, `SetCellText` and `SetText` mirror `WordText`;
  - `ParagraphsOf(slide)` is in document order, and `SlidesOf(presentation)` follows `p:sldIdLst` order (the order shown), not part names.
- **`PptReader.Read(bytes, fileName, limits, ct)`** returns a `LoadedReport`:
  - every `a:tbl` across slides, in slide order and then shape order, typed through `ReadTable`, which is lifted from `WordReader` into `ReportTables`;
  - a `TextSpan` per non-empty paragraph, with `Part` = the slide's URI and `Table` = the global table index;
  - findings.
- **Layout facts per table**, kept for the overflow check: the frame's top and height (`p:xfrm`), each row's height (`a:tr/@h`) and the slide height (`p:sldSz/@cy`).

### P3: `Pptx/PptTemplateExtractor.cs`, `Pptx/PptWriter.cs`, `Pptx/PptReportCheck.cs`
- **The extractor** follows Word:
  - field spans become `{{fN}}`;
  - the data table keeps its heading row, one row template (`{{cI}}`) and the totals row (`{{tI}}`); the other rows are deleted;
  - comments are dropped. Nothing else changes.
  - The frame's height is reduced by the deleted rows' heights, so the template opens tidily.
- **The writer** follows Word's order: fields first, then rows cloned from the template row, then the totals row. Problems are collected the same way.
  - It also sets the frame's height (`a:ext/@cy`) to the sum of the row heights. PowerPoint draws rows past a frame that is too short, but other tools don't.
- **`PptReportCheck`** has Word's three checks:
  - an exact text read-back of the table (`roundtrip`);
  - `placeholders_filled`;
  - `valid_package` (`OpenXmlValidator` on a `PresentationDocument`; only errors the template doesn't already have count).

  It adds two layout checks:
  - **`layout_fits` (fail):** the data table's frame top plus the sum of its row heights is beyond the slide's height. The message names the slide and says how many rows fit: "The table on slide 3 has room for 9 rows; this file gives 14."
  - **`text_growth` (warn):** a field's or cell's text is more than 30% and 4 characters longer than the longest example text it replaced, in a shape whose `a:bodyPr` has no `normAutofit` or `spAutoFit`.

  The test page already requires "I checked the output". For a deck its hint reads "Open the deck and look at every slide", which is the spec's "require human visual review".
- **The runner** gains a `WritePresentationStep` case. `OutputPublisher.NameFor` already takes the extension.

### Plan and validator
- **`writePresentation`** has the same JSON shape as `writeDocument`. The template is `report-template.pptx` (a new `PlanValidator.PresentationTemplateFileName`), the output format is `pptx`, and the file pattern must end in `.pptx`.
- The field and format rules are the shared `WriteFilledStep` rules.

## 4. `Litos.Gui` changes
- **`SkillLearner.Analyze`**:
  - `.pptx` examples take the Word path's shape with `PptReader`;
  - `ReportKind` gains `PowerPoint`, and `WordExample` is renamed `ReportExample`;
  - the example line reads "slide 3, table 1".
- **`LearnedSkillStore`**: a manifest kind `office-powerpoint`, with `TemplateFileOf` and `KindOf` extended. SKILL.md wording: "Write the PowerPoint deck: one row of its table per result row…; f1 is …".
- **`TeachBuzzyWindow`**:
  - the example picker accepts `*.pptx` too;
  - the sheet-name box is hidden for decks as for Word;
  - the test-page hint for decks asks for a look at every slide;
  - layout warnings show in the validation list like any warning.
- **`TeachingFlow`, routines, Run again and the menu:** no change.

## 5. Security mapping (spec §11)
As for Word:
- a cell's text is only ever text, written through the SDK;
- the model sees bounded, quoted samples inside untrusted markers;
- SKILL.md quotes every name.

The gate refuses everything that reaches outside the file: linked media, OLE links and external relationships. It refuses charts and embeddings, so no embedded workbook is ever opened or carried along with stale data. Outputs go only to `workspace/reports/`.

## 6. Test plan
- **`PptxFixtures`** builds decks in memory with the Open XML SDK:
  - a title slide;
  - a KPI slide with text split over runs and a bold run;
  - a table slide with a totals row;
  - notes;
  - the hostile cases: a chart, an OLE object, a linked picture, `{{` text, a renamed `.pptm` and comments.
- **`PresentationGateTests`:** every refusal and warning in §2, and the expansion and slide limits.
- **`PptTextTests`:** pieces with `a:br` and `a:fld`; `ReplaceSpan` across runs keeps the first run's `a:rPr`.
- **`PptReaderTests`:**
  - table typing, including Indian grouping;
  - tables across slides get global indices in `sldIdLst` order;
  - spans per slide;
  - field text is left out;
  - merged cells make a table unusable.
- **`PptReportTests`:**
  - the extractor leaves no example data in the template;
  - the spec's §6 sales fixture, end to end on a fresh file;
  - malicious cell text stays literal;
  - **`layout_fits` fails** when more rows than fit are written, and passes at exactly the limit;
  - `text_growth` warns;
  - the output passes `OpenXmlValidator`;
  - a tampered template fails.
- **P1 regression:** every existing Word and Excel test passes.
- **`FieldInference` over a deck:** fields are found across two slides, and values inside the data table are never fields.
- **Gui:**
  - `SkillLearner` on a `.pptx` example;
  - `TeachingFlow` saves an `office-powerpoint` skill that loads;
  - a scheduled deck routine runs with a provider that throws if called;
  - hardening: a hostile heading stays quoted in SKILL.md.
- **Live pass:**
  - PowerPoint 16 builds the example deck itself through COM (title, KPI text, table, notes);
  - the headless teaching path learns it;
  - PowerPoint opens the output with no repair (`Presentations.Open(path, ReadOnly, Untitled, WithWindow: false)`);
  - check COM availability first.

## 7. Build sequence (each step ends green)

| # | Step | Days |
|---|---|---|
| P1 | Shared `Reports` namespace, `ReportTables`, `Placeholders`, `WriteFilledStep`, `ReportShape`; all Word and Excel tests still pass | 0.75 |
| P2 | `PptxFixtures`, `PresentationGate`, `PptText`, `PptReader` + tests | 1.5 |
| P3 | `WritePresentationStep` rules, `PptTemplateExtractor`, `PptWriter`, `PptReportCheck` with the layout checks, runner case + end-to-end tests | 1.75 |
| P4 | `PlanAssembler` for `pptx`; Gui: `SkillLearner` branch, store kind, SKILL.md, wizard picker and hints + tests | 0.75 |
| P5 | Hardening, live pass with PowerPoint 16, fixes | 0.75 |

That is about 5.5 days, against the spec's 3–5. Most of the reuse comes from Word. The extra time is the layout check and a second text model. Commit milestones are after P3 and P5.

**Cut order if time runs short:**
1. `text_growth` warnings (keep `layout_fits`);
2. SmartArt warnings (refuse SmartArt instead);
3. tables outside the data table that hold field values (fields in text boxes only).

## 9. Built differently from the design
- **`ReportFormat`, not `ReportKind`.** The Probe projects already have a `ReportKind`. `LearningAnalysis.Word` became `Report` (a `ReportExample` with `Format`, `Document`, `Table` and `Fields`), and `SkillLearner.FormatOf` and `ExtensionOf` decide by extension in one place.
- **`FilledReportChecks` and `DocumentWrite` moved to `Litos.Office.Reports`.** The placeholder, read-back and package-diff checks are shared by Word and PowerPoint; `WordReportCheck` is now a thin wrapper. `OpenXmlValidator` takes any `OpenXmlPackage`.
- **`text_fits` estimates capacity instead of growth over the example.** By the time a run happens, the stored template no longer holds the example's text, so "30% longer than the example" can't be computed. Instead it warns when:
  - a filled table cell is wider than its column, which means it wraps and the row grows taller than `layout_fits` assumed;
  - a shape that held a field needs more lines than it has room for, and doesn't autofit.

  Character width is 0.45 em, measured at 0.44 on a PowerPoint 16 render of the live pass. 0.5 warned about a cell that visibly fit.
- **The deck fixture is raw PresentationML** (theme, master and layout written once). It passes `OpenXmlValidator`, and the Gui tests share it through a linked file.

## 10. Live pass (2026-11-28)
- **PowerPoint 16 built the example through COM:**
  - a title slide;
  - a KPI slide with a bold month, "Rs. 600" in a sentence, and speaker notes that mention "Rs. 400";
  - a table slide in PowerPoint's default table style, with a bold totals row.
- **The headless Gui teaching path learned it:**
  - the table was named "slide 3, table 1";
  - three field slots, all on slide 2;
  - the notes weren't offered as fields;
  - replay passed.
- **The test on a fresh file** (four regions, one value of 12 lakh, one 33-character region name) passed all 13 checks: `layout_fits` passed, and `text_fits` warned about the long name.
- **PowerPoint 16 opened the output** read-only and windowless with no repair. It had three slides and six table rows; the month was still bold, the notes were unchanged, and the total read "Rs. 12,34,777 across 4 regions".
- **Rendered to PNG,** the slides look right, and the long name fits on one line. That measurement led to the 0.45 factor above.
- **Not done:**
  - clicking through `TeachBuzzyWindow` in the running Gui (the deck changes are the picker filter, the hidden sheet box and the slide-check hint);
  - macOS;
  - a real scheduler tick of a deck routine (`BuzzyRunExecutor` is covered with a provider that throws if called).

## 8. Not verified (check when implementing)
- **Whether `OpenXmlValidator` (3.4.1) flags PowerPoint 16 decks** that PowerPoint itself opens. The new-errors-only rule from Word should cover it.
- **Placeholder text.** Placeholder shapes inherit their text formatting from the layout, so a run may have no `a:rPr`. The extractor must still put each placeholder in the run its value starts in.
- **Row heights.** A PowerPoint table row's `h` is a minimum. A row whose text wraps is drawn taller, so `layout_fits` can pass a table that still overflows. That is why `text_growth` and the visual check exist. The live pass should test a wrapping cell.
- **Whether PowerPoint COM can save a deck with notes and a table headless** (`Visible` false) for the live fixture.
