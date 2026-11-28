# Learning Buzzies (Word reports): implementation design

Spec stage 5 of `ReadMeLearningBuzziesSimpleMVP.md` §7 ("Word: monthly inspection report"). It builds on the finished Excel MVP (`LearningBuzzies_ExcelDesign.md`, steps 0–11, up to 0dadb5a and 32c3e19). Status: **approved 2026-11-28; W1–W7 built and tested. The wizard window itself hasn't been clicked through, and macOS is unchecked (§9).**

## 0. Decisions (user, 2026-11-28)

1. **Fields are inferred from the example.** Litos matches values from the source table, and values it computed from that table, to text in the completed `.docx`. It proposes each match as a field, and the user confirms it. Nobody types `{{markers}}`.
2. **Source data is an Excel table only.** Litos reuses `ExcelReader` and `Table`. JSON input is out of scope.
3. **v1 has scalar fields plus one repeating table.** One Word table gets one row per output row (or per group), with an optional total row. Paragraph, header and footer text gets scalar fields.

## 1. The idea: a Word report is a new output step on the same plan

A learned Word skill runs the same typed plan as an Excel one: filter → group/aggregate → sort → derived columns. Only the last step changes, from `writeWorkbook` to **`writeDocument`**. Three things follow:

- **Inference is reused unchanged.** The report's repeating table becomes a `Table` and goes to `CandidateInference.Infer(source, exampleTable, exampleTotal)` exactly as the completed Excel sheet does today. The rule slots, questions, model draft, `PlanAssembler` and `ReplayVerifier` stay the same.
- **Validation is reused.** The written `.docx` is read back with the same Word table reader, and the resulting `Table` goes to `ValidationRunner.Run(..., writtenBack)`. Row accounting, totals and reconciliation are checked by the same code that checks Excel.
- **Routines need no change.** Inputs are still `.xlsx`, so `RoutineInputSelector`, `BuzzyDb` v3, `LearnedWorkflowRunner` and scheduling keep working as they are. Only the output file type differs.

Alternatives considered:

- **A separate Word pipeline with its own plan type.** It would duplicate the inference, validation and runner. Rejected.
- **"Excel skill, then mail-merge into Word" as two skills.** That is two teaching sessions for one report, and the Word side would still need field inference. Rejected.

## 2. What v1 supports, and what it refuses

| Supported | Refused or flagged (spec §7: flag unsupported fields, tracked changes, embedded objects) |
|---|---|
| `.docx` (macro-free), body, headers, footers | `.docm`/`.dotm`/`.doc` refused by the gate |
| One repeating data table (the best header match); other tables kept as fixed content | Tracked changes (`w:ins`, `w:del`, `w:moveFrom`/`To`) refused: "Accept or reject all changes in Word first" |
| Scalar fields in paragraphs, headers and footers, and in table cells outside the data table | `INCLUDETEXT`, `INCLUDEPICTURE`, `LINK`, `DDE`/`DDEAUTO` fields and `altChunk` refused (they reach outside the file) |
| `PAGE`/`NUMPAGES`/`DATE` fields kept as-is (Word updates them itself) | Other fields (`MERGEFIELD`, `REF`, …) kept as fixed text, with a warning |
| Images, styles, numbering, section properties, content controls (as plain content) | Embedded OLE objects (`w:object`, `embeddings/`) refused |
| An optional total row at the bottom of the data table | A report with no table whose headers match the source: "Not supported yet", with the reason |
| | Text already containing `{{` (it would collide with placeholders), refused |
| | External relationships: an `attachedTemplate` link is dropped from the stored template with a note; any other external target is refused |

## 3. `Litos.Office` additions

### `Word/WordGate.cs`
- `WordGate.Check(byte[] bytes, string fileName, OfficeLimits?)` → `GateResult`. It mirrors `WorkbookGate`:
  - zip and part-count limits, then the content-type check (`application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml` only);
  - the refusals in §2;
  - `Finding.Warning` for the kept-but-flagged cases.
- `OfficeLimits` gains `MaxParagraphs` (default 20 000) and `MaxTableRows` (default 5 000).

### `Word/WordReader.cs`
- `WordReader.Read(bytes, fileName, limits, ct)` → `LoadedReport`.
- `LoadedReport` holds:
  - `Tables`: each as `Table` plus `ColumnFormats`, the header row index and whether it has a total row;
  - `Texts`: every paragraph in the body, headers, footers and non-data table cells, as `TextSpan(PartUri, ParagraphPath, Text)`, with run boundaries kept;
  - `Findings`.
- Cell text → `CellValue` goes through **`Data/TextValues.cs`** (new, shared by Word and, later, PowerPoint):
  - `TryParseNumber(text, out decimal, out NumberFormat)` accepts an optional currency prefix or suffix (`₹ $ € £ Rs.`), Western `1,234,567.50` or Indian `12,34,567.50` grouping, an optional `%` and a leading `-` (built W1: parenthesised negatives such as `(1,234)` stay text, taken from cut item 3);
  - `TryParseDate(text, out DateTime, out DateFormat)` accepts only the fixed pattern list `yyyy-MM-dd`, `dd/MM/yyyy`, `d MMMM yyyy`, `d MMM yyyy`, `dd-MMM-yyyy`, `MMMM yyyy`, `MMM yyyy`, in invariant English;
  - `NumberFormat(int Decimals, Grouping Grouping, string Prefix, string Suffix)` and `DateFormat(string Pattern)`, where `Pattern` must come from that list (`PlanValidator` checks it). `Format(...)` reproduces the matched text exactly.
  - **Ambiguity:** `03/04/2026` is read as `dd/MM` only (an Indian-first product). The `MM/dd` reading is never inferred. If a column's values parse only as `MM/dd`, the column stays text.
- The repeating table is the table whose header cells best match the source columns, or the computed-column names that `CandidateInference` would accept. A tie is a blocker: "Two tables look like the data table; delete one from the example."

### `Learning/FieldInference.cs`
- `FieldInference.Infer(CandidateSet set, LoadedReport report, Table source)` → `IReadOnlyList<CandidateSlot>`, new slots of `SlotKind.Field`, appended to the set.
- **Scalar sources** are symbolic, so a changed row rule is caught by replay rather than going stale:
  - `GrandTotal(column)`, `OutputRowCount`, `IncludedRows`, `ExcludedRows`, `SourceRows`;
  - `ColumnMin(column)` and `ColumnMax(column)` of a source date or number column;
  - `RunDate` and `RunMonth`, and `PreviousMonth`, the month before the run (a report for November usually runs in early December);
  - `Fixed`, which keeps the text as it is.
- **Matching.** Number and date tokens in each `TextSpan` are found with `TextValues`. Each token is compared against every data-derived source, computed on the source file with the *preferred* plan. For each token:
  - **exactly one data source matches:** a slot whose preferred option is that source, with `Fixed` as the alternative;
  - **several match:** an ambiguous slot, so the question machinery asks it (spec §12, "asks focused clarification");
  - **a date that matches no data:** an ambiguous slot with options `RunDate`, `RunMonth`, `PreviousMonth` and `Fixed`, and no preferred data option. The example's creation date is unknown, so this is always asked;
  - **a number that matches nothing:** fixed text, listed under Assumptions as "These stay the same in every report: …".
- At most `InferenceLimits.MaxFields` (default 40) field slots are created. Any further tokens are fixed text, with a warning.
- `CandidateSet.WithFilter` keeps field slots as they are, because their sources are symbolic.

### `Word/WordTemplateExtractor.cs`
- `Extract(byte[] exampleBytes, LoadedReport report, IReadOnlyList<FieldSpan> fields)` → `byte[] template`.
- **Run normalisation.** Each field's span is merged into one run carrying the formatting of its first run, then that run's text is replaced with `{{f<n>}}`. The text outside the span keeps its original runs.
- **The data table** keeps its header rows, **one row template** (the first data row, each cell's text replaced by `{{c<i>}}` in that cell's first run, other runs emptied), and the total row if there is one (`{{t<i>}}` in numeric cells). The other data rows are deleted.
- The `attachedTemplate` relationship is removed. The document is otherwise byte-for-byte untouched.
- No example data is stored. The template holds only the header, the boilerplate and placeholders. As with Excel, other tables and paragraphs keep the example's fixed text, so the Review page says plainly that the report's fixed wording is stored.

### `Plan/` changes (schema stays v1, with one new op)
```json
{ "op": "writeDocument",
  "template": "report-template.docx",
  "table": { "columns": [ { "from": "Region", "as": "Region", "number": null },
                          { "from": "Total Sales", "as": "Total Sales",
                            "number": { "decimals": 2, "grouping": "indian", "prefix": "₹", "suffix": "" } } ],
             "includeGrandTotal": true },
  "fields": [ { "id": "f1", "source": { "kind": "grandTotal", "column": "Total Sales" },
                "number": { "decimals": 0, "grouping": "western", "prefix": "", "suffix": "" } },
              { "id": "f2", "source": { "kind": "previousMonth" }, "date": { "pattern": "MMMM yyyy" } } ] }
```
- `WriteDocumentStep(Template, DocumentTable Table, IReadOnlyList<DocumentField> Fields)`, registered as `[JsonDerivedType(typeof(WriteDocumentStep), "writeDocument")]`.
- `PlanValidator`:
  - the last step is exactly one of `writeWorkbook` or `writeDocument`;
  - for `writeDocument`, input stays `xlsx`, output is `docx`, the template is `report-template.docx` (the new `PlanValidator.DocumentTemplateFileName`), and the file pattern ends in `.docx`;
  - field ids are unique, match `f\d+` and are at most 40;
  - date patterns come from the fixed list;
  - decimals are 0–6, and the prefix and suffix are at most 8 characters, with no `{` or `}`;
  - a `grandTotal`, `columnMin` or `columnMax` column exists in the output or source schema, as `SchemaContext` already checks for columns.

### `Word/WordWriter.cs` and the runner
- `WordWriter.Write(template, WriteDocumentStep, ExecResult, ScalarValues, ct)` → `byte[]`. It clones the row template once per output row and fills the `{{c}}`, `{{t}}` and `{{f}}` placeholders. If the total row is off, it is removed. Values are escaped by the SDK's text API, so no XML is built by hand.
- `ScalarValues.Compute(plan, source, result, now)`: the field values for a run, in one tested place.
- `OfficeWorkflowRunner.Run` dispatches on the last step:
  - the Excel path is unchanged;
  - the Word path is write → `WordReader.Read` back → data table to `Table` → `ValidationRunner.Run(..., writtenBack)`, followed by two Word-only checks: **no `{{` remains** in any part, and **`OpenXmlValidator` finds no errors**. Only then does it publish through the same `OutputPublisher`.
- `RunInputs.Layout` becomes `TemplateLayout?`. The Excel path still requires it, and Word doesn't use it.

## 4. `Litos.Gui` changes

- **`SkillLearner.Analyze`** branches on the example's extension, and `LearningAnalysis` gains `ReportKind Kind` (`Excel`/`Word`).
  - The Excel fields stay as they are.
  - The Word path fills `ExampleSheet` from a synthetic `LoadedSheet` built from the data table, so `LearningPrompt` and `ExcelInspector.Summarize` work unchanged. It also adds `LoadedReport? Report` and the field slots.
  - `LearningPrompt` lists the field slots after the rule slots, with each token's surrounding text bounded and quoted through `UntrustedText`.
- **`TeachBuzzyWindow`** page 1: the completed-example picker accepts "Excel workbook or Word document" (`*.xlsx`, `*.docx`). Review: field slots reuse the existing per-slot `ComboBox` and question UI, under a new "Fields" heading that shows each field's quoted context ("…total sales of **₹12,34,567** for…"). The Assumptions list shows fixed text.
- **`TeachingFlow`**: no new states. Default report name: `"{title} {date}.docx"`.
- **`LearnedSkillStore`**: `LearnedManifest.Kind` is `office-word` when the plan ends in `writeDocument`, the template file name comes from the plan, and `TemplateLayout` is nullable. `Load` accepts both kinds.
- **`SkillMarkdown.Describe`** gets `writeDocument` wording: "Write the Word report: one row per region in the table; 'f1' is the grand total of Total Sales."
- **`RunLearnedAgainAsync`, `LearnedWorkflowRunner`, `LearnedReportView`**: no change beyond the nullable layout. "Open output" opens the `.docx`.

## 5. Security mapping (spec §11)
- The template is the user's own document minus data rows. Nothing in a cell or paragraph is ever executed or read as an instruction. Cell text reaches the model only as bounded, quoted samples (`UntrustedText`), and reaches SKILL.md only through `SkillMarkdown.Q`.
- Fields that reach outside the file (`INCLUDE*`, `LINK`, `DDE`, `altChunk`, external relationships) are refused at the gate, so a learned template can't fetch anything when Word opens it.
- Outputs go only to `workspace/reports/` through `OutputPublisher`, and the input is only ever bytes.

## 6. Test plan (`Litos.Office.Tests`, plus `Litos.Gui.Tests` for the Gui parts)
- **`DocxFixtures` helper** builds documents with the Open XML SDK in tests: paragraphs with text split across runs, a header and footer, tables with and without a total row, a tracked change, `INCLUDETEXT`, an OLE object, `altChunk` and `attachedTemplate`.
- **`TextValuesTests`**: Western and Indian grouping, currency prefix and suffix, `%`, parentheses for negatives, round-trip `Format(Parse(x)) == x` for each format, every date pattern, and `dd/MM` only.
- **`WordGateTests`**: each refusal and warning in §2, `.docm` by content type even when renamed `.docx`, and zip-bomb limits.
- **`WordReaderTests`**: data-table selection and ties, total row detection, header/footer spans, and run boundaries.
- **`FieldInferenceTests`**: a unique match, an ambiguous match (a total equal to a row count), an unmatched date asked as run date / previous month, an unmatched number kept fixed, the `MaxFields` cap, and `WithFilter` keeping field slots.
- **`WordTemplateExtractorTests`**: a field split over three runs keeps the first run's bold, only placeholder text changes, data rows are removed, and no example data value remains in the template (scan every part).
- **`WordWriterTests` / end to end**: the spec §6 sales fixture rendered as a Word report. Replay matches, a fresh file with different rows gives correct table rows and totals, a missing column stops with a diagnostic, and a failed validation publishes nothing. The output passes `OpenXmlValidator`, and a malicious cell (`{{f1}}`, `<w:p>`, `INCLUDETEXT "C:\\…"`) is written as literal text.
- **`PlanValidatorTests`**: `writeDocument` rules, mixed write steps refused, and a bad date pattern refused.
- **Gui**:
  - `SkillLearnerTests` for the Word branch;
  - `LearnedSkillStoreTests` (an `office-word` round trip, and a hash mismatch refused);
  - `TeachingFlowTests` (a field question blocks Save until it's answered);
  - `BuzzyRunExecutorLearnedTests` (a scheduled Word skill runs with a throwing provider).
- **Live pass**: teach the inspection-report example in the real Gui (driven as on 2026-11-27), and open the output in Word 16 with no repair prompt.

## 7. Build sequence (each step ends green)

| # | Step | Days |
|---|---|---|
| W1 | `TextValues`, `DocxFixtures`, `WordGate` + tests | 1.0 |
| W2 | `WordReader` (tables → `Table`, text spans) + tests | 1.0 |
| W3 | `WriteDocumentStep`, `PlanJson`/`PlanValidator` rules, `ScalarValues` + tests | 0.75 |
| W4 | `WordTemplateExtractor`, `WordWriter`, `OfficeWorkflowRunner` Word path + end-to-end tests | 1.5 |
| W5 | `FieldInference`, `PlanAssembler` emitting `writeDocument`, `LearningPrompt` field slots + tests | 1.25 |
| W6 | Gui: `SkillLearner` branch, `LearnedSkillStore` kind, wizard picker and Fields section, SKILL.md wording + tests | 1.0 |
| W7 | Hardening (hostile documents, malicious cells), live pass, fixes | 0.75 |

That's about 7 days, against the spec's 2–3. The extra time goes on run normalisation, number and date formats, and the gate, which are where Word reports go wrong. Commit milestones after W4 and W7.

**Cut order if time runs short:**
1. `ColumnMin`/`ColumnMax` scalar sources;
2. fields in headers and footers (body only);
3. Indian grouping (Western grouping only). Parenthesised negatives were already cut in W1.

## 7a. Built differently from the design
- **Shared step base.** `WriteWorkbookStep` and `WriteDocumentStep` share an abstract `WriteStep` (template, columns, grand total, label), so the executor and `ValidationRunner` don't branch. Column formats live on `ColumnMap` as optional `number`/`date`, so they are null and omitted for Excel and an Excel plan's JSON is unchanged. There is no separate `DocumentTable` record.
- **The read-back compares text, not values.** The Word path runs `ValidationRunner` without `writtenBack` and adds `WordReportCheck`'s three checks:
  - the saved table reads back as exactly the text written (`roundtrip`);
  - every placeholder is filled, as the writer reports it (`placeholders_filled`). A value that happens to contain `{{f1}}` is therefore just text and can't block a run;
  - `OpenXmlValidator` finds no error the template didn't already have (`valid_package`). This filtering is how the first open question in §8 was handled.
- **Edits work on text pieces.** `WordText.PiecesOf` underlies the reader, the extractor and the writer. A span only rewrites `w:t` elements, so proofing marks and bookmarks inside it survive (§8, second item). Each placeholder goes into the run its value started in.
- **Smaller fixes and additions.**
  - `ReportTable` carries `FirstDataRow` and `TotalRow` positions.
  - Dates use a column-level `CommonDateFormat`, because "12 Nov" reads as both `d` and `dd`.
  - `OutputPublisher.NameFor` takes the extension.
  - `RunInputs.Layout` is nullable, and only the Excel path needs it.
  - A `ColumnMin`/`ColumnMax` field is taken over all source rows.

- **W5–W6**
  - **A `fixed` source kind** (`ScalarSource.Text`). "Keep it as it is" writes the example's own text back, so the template is cut once, at analysis, with a placeholder for every proposed field. The text is bounded, on one line, and has no braces.
  - **A count match is always asked.** A "2" is as likely to be "Section 2" as the number of rows. A unique total is proposed outright.
  - **`TextValues.Widen`.** A format learned only from values under 1,000 shows no grouping, so it takes the grouping of the table column it totals. Failing that, rupee amounts get Indian grouping and others Western. Without this, next month's ₹12,34,567 would have come out as ₹1234567.
  - **No-break hyphens read as U+2011.** That way a matched value can never cross into a piece that isn't `w:t`.
  - **`FieldInference.Replay`.** It checks the data fields against the example the way `ReplayVerifier` checks the table, so a different row rule that changes a total is caught before Save.
  - **Two Gui fixes.** `TeachingFlow.NameIssue` passes the Word formats; without them a `.docx` name was refused as "must end in .xlsx". Field slots get their own "Fields in the report's text" section, the sheet-name box is hidden for Word, and the example picker accepts `.docx`.
- **W7 hardening found one real bug.** A table heading typed over two lines is normalised to one line when read, but the read-back compared the raw text, so every run of such a skill would have failed. Both now use `WordReader.HeadingOf`.

## 9. Live pass (2026-11-28)
- **Word 16 wrote the example itself through COM**, with a Title style, a bold month, the total in italics ("Rs. 600"), a "Grid Table 4" table with a bold totals row, a header, and a footer with a PAGE field.
- **The headless Gui teaching path learned it** (`SkillLearner` → `TeachingFlow` → test on a fresh file):
  - three field slots: the month (asked), the total (proposed) and the region count (asked);
  - "1800" noted as fixed text;
  - the footer's PAGE field correctly not offered as a field;
  - replay passed, and all 11 checks passed.
- **Word 16 opened the output with no repair and alerts off.** It showed "Rs. 12,34,767 across 3 regions", three rows in the original table style, the bold month, and the header and footer. "Page 0" in the footer is Word recomputing the PAGE field without pagination in a hidden session: the field's XML is identical in the example and the output.
- **Not done:**
  - clicking through `TeachBuzzyWindow` in the running Gui (its changes are the picker filter, the Fields section and the hidden sheet box);
  - macOS;
  - a real scheduler tick of a Word routine. `BuzzyRunExecutor` is covered by `LearnedRunnerTests` with a provider that throws if called.

## 8. Not verified (check when implementing)
- Whether `OpenXmlValidator` (3.4.1) flags documents saved by current Word 16 that Word itself opens happily. If it does, filter to the error ids the Excel pass found harmless, and record which.
- How Word splits runs in real documents (proofing marks `w:proofErr`, `w:bookmarkStart` inside a span). The extractor must skip non-run siblings inside a span, not only `w:r`.
- `PreviousMonth` versus the user's real reporting cadence. It is always asked, never assumed, but the right wording for the question is a guess until the live pass.
