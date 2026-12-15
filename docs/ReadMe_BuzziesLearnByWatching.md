# Litos Buzzies — Learn by Watching

> Show it once. Let your Buzzy do it next time.

**Status:** Proposed implementation specification (not implemented or benchmarked here)  
**Target:** Litos Work / Litos.Gui, Avalonia and .NET 10, macOS and Windows  
**Companion:** [ReadMeLearningBuzziesSimpleMVP.md](ReadMeLearningBuzziesSimpleMVP.md)  
**Scope:** Excel first; Word and PowerPoint follow using the same pipeline.

## 1. Objective and MVP decision

Extend the existing Teach Buzzy by Example feature with visual evidence of how a human transforms an input document into an output document. Do not replace the existing learning, skill validation, execution or scheduling infrastructure. Screenshots explain intermediate actions and help resolve ambiguity; input/output documents remain the authoritative evidence for values, formulas and structure.

Capture a selected Office window for up to 600 seconds, sampling every two seconds (300 scheduled frames, at t=0, 2, …, 598; a final endpoint capture may replace the last sample). Select no more than 50 screenshots locally using perceptual hashes, histogram distance and regional pixel comparisons. Analyse selected images in chronological batches using the existing vision-capable LLM provider. Combine observations with the existing semantic document diff to generate a reusable skill. Execute approved workflows with the existing deterministic Office tools, not mouse replay.

**No new agent framework, Office add-ins, video encoding, OCR, keyboard hooks, desktop control, Docker, MXC, Python or OpenCV is required for this MVP.** No model fine-tuning is required.

## 2. User experience

```text
Teach Buddy a workflow
  [Learn from Examples]   [Learn by Watching]

Learn by Watching
  1. Add original input file(s)
  2. Choose an Excel / Word / PowerPoint window
  3. Start teaching

  Buddy is watching    03:42 / 10:00
  [Pause] [Mark Step] [Add Note] [Finish Teaching] [Cancel]

  4. Add completed output file(s)
  5. Review captured steps (up to 50 frames)
  6. Learn workflow
  7. Review inferred rules and test on fresh input
  8. Save skill / Schedule routine
```

Snapshot source files before work begins so overwriting the original during the demonstration does not destroy the comparison baseline. Copy completed outputs only after the user saves and selects them. For unsaved documents, ask the user to save explicitly. Let users exclude screenshots before analysis, name important steps and add short notes. Show captured/retained counts, analysis progress and an estimated image budget if the provider exposes pricing. A missed visual step is not a failed session if the document evidence suffices.

## 3. Architecture and reuse

```text
Selected Office window       Input/output document snapshots
        |                                  |
Native capture adapter                     |
        |                                  |
Local keyframe selector                    |
        |                                  |
Review / cloud consent                     |
        |                                  |
Vision batch analyzer                      |
        |                                  |
Structured observations ------> Existing learning engine
                                           |
                                 Draft typed workflow / skill
                                           |
                                Existing deterministic executor
                                           |
                             Replay + fresh-data validation
                                           |
                              Approval -> skill store -> scheduler
```

Use the existing Litos provider settings, Buzzy identity, workspace, skill store, task history and GUI. Add a small evidence contract to the existing learning request (optional, backward compatible); existing Learn from Examples must continue unchanged. Keep platform-specific capture out of the agent engine. Run capture and selection off the Avalonia UI thread; cancel safely and release native resources.

Suggested project boundaries (adapt to actual repo):

```text
Litos.Learning.Vision/
  CapturedFrame.cs
  KeyframeSelector.cs
  ImageSimilarityService.cs
  RegionalDifferenceAnalyzer.cs
  DemonstrationAnalyzer.cs
  DemonstrationEvidence.cs
Litos.ScreenCapture/
  IScreenCaptureService.cs
  WindowsScreenCaptureService.cs
  MacScreenCaptureService.cs
Litos.Gui/  (existing)
  TeachingToolbar.axaml
  DemonstrationReview.axaml
Litos.Learning.Vision.Tests/
```

No separate BotHost or API port is necessary for this addition.

## 4. Libraries and licensing

| Dependency | Role | Licence / decision |
|---|---|---|
| SkiaSharp | Decode PNG, resize, crop, pixel access | MIT project; review native third-party notices |
| SimilarImageFinder (.NET core) | dHash, pHash, histogram distance | MIT; candidate, pin reviewed commit |
| SimilarImageFinder.SkiaSharp | Optional image loader adapter | Same upstream project; use only if necessary |
| System.Numerics / BCL | Regional comparisons, timing, SHA-256 | Existing .NET runtime |
| ScreenCaptureKit | macOS selected-window capture | Apple system API, not an MIT library |
| Windows.Graphics.Capture | Windows selected-window capture | Windows system API, not an MIT library |

SimilarImageFinder is a small, lightly adopted repository, not a proven Office screenshot selector. It documents a .NET 8 implementation and a SkiaSharp adapter. Review its tests and compatibility with the existing .NET 10 build and Avalonia's SkiaSharp version before adoption. The upstream README documents source/project references; do not assume a public NuGet release exists. Pin a reviewed revision, preserve licence/copyright notices, and record transitive native licences in the software bill of materials. If adoption is inconvenient, use SkiaSharp and a small in-house dHash/histogram implementation instead. Do not add ImageSharp just for this feature.

## 5. Automatic capture implementation

### macOS

Use ScreenCaptureKit with a user-selected window and explicit screen-recording permission. For the simplest native integration, a signed Swift helper can expose a narrow IPC interface to the .NET process and deliver PNG frames; alternatively use a suitable native binding already available in Litos. Test permission prompts, revocation, Apple Silicon packaging and the deployment OS version. Never fall back to full-screen capture when selected-window capture is unavailable.

### Windows

Use Windows.Graphics.Capture and the system GraphicsCapturePicker. Initialize the picker with the Avalonia HWND, verify capture support, and use the capture frame pool to sample the latest frame. Dispose D3D/WinRT resources. The picker can allow display selection; reject display targets or use verified window selection. Validate Windows 11 x64 and the packaged app.

### Common behavior

- Use a monotonic timer; sample the most recent frame at two-second intervals rather than queue every frame from the OS stream. No audio. Stop after 600 seconds wall-clock elapsed, including pauses, to keep the first version simple.
- Keep at most 300 automatic frames; Mark Step captures immediately as a separate bounded event (e.g. 20 marks). First/final frames and marks compete within the same 50-frame analysis limit; the final frame can replace the final periodic sample. Deduplicate identical mandatory frames while retaining their timestamps/notes. Never silently drop a user mark: ask the user to choose if mandatory frames exceed the budget.
- On pause, stop collecting and clear any stale buffered frame. On resume, verify the selected window identity again. Stop on closure, permission loss, lock/sleep or protected content; mark missing intervals. Never switch to another window automatically.
- A selected window may not include detached menus or dialogs; do not assume it does. Allow manual marks, notes or explicit re-selection. No global keyboard recording.
- Use lossless PNG for captured frames, bounded session storage (e.g. 512 MiB configurable), and original-resolution crops for important text where needed. Cap decoded pixel dimensions, disk space and memory; report partial capture on limit/error rather than silently degrade.
- Capture a single teaching session at a time. Keep the source window readable; show the toolbar and capture indicator outside the selected content where possible.

## 6. Keyframe selection — recommended algorithm

The key insight: a global histogram can remain nearly identical when a formula, a number or a filter option changes. Never discard a screenshot based on histogram or perceptual hash alone. Use multiple cheap signals. No LLM is needed for this stage.

### Stage A — compute image features

For each screenshot, decode once with SkiaSharp, normalize orientation and alpha, preserve aspect ratio and create a comparison image (640 px wide). Compute:

- Exact pixel signature for truly identical normalized full-resolution frames (SHA-256 or equivalent). Do not treat equality of downsampled images as exact equality.
- 64-bit dHash or pHash; normalized Hamming distance = differing bits / 64.
- Normalized RGB or luminance histogram distance (e.g. total variation: 0.5 × sum of absolute differences of normalized bins; range 0–1). The upstream library also provides Bhattacharyya distance; normalize and calibrate it before substituting it in the score.
- Global and tiled changed-pixel ratios. In each tile, count pixels whose maximum RGB channel difference exceeds a noise floor. Use a 4×4 grid at comparison resolution plus small tiles or targeted formula-bar/content regions at higher resolution; a 4×4 grid alone may miss a single-cell change.
- Metadata: timestamp, selected window, dimensions, manually marked status and notes.

Avoid comparing different window sizes as if pixel coordinates were aligned: flag size changes as candidates, normalize consistently, and retain new layout anchors. Cursor/caret blinking and selection highlights can create false positives; do not suppress substantive text changes while reducing noise.

### Stage B — chronological candidate pass

Compare each frame both to the immediately previous frame and the last retained candidate. The latter catches accumulated changes. Keep first/final frames and user marks regardless of ordinary thresholds. For ordinary frames retain a candidate if *any* meaningful signal crosses its threshold. Only suppress when all signals indicate low change. A repeated state after an intervening change can be meaningful (e.g. closing a filter menu), so do not globally deduplicate the entire session by hash.

Illustrative starting parameters, to be calibrated on Office recordings:

| Signal | Candidate threshold |
|---|---:|
| 64-bit hash distance | 5 bits or more |
| Normalized histogram total variation | 0.03 |
| Global changed-pixel ratio | 0.015 |
| Max regional changed-pixel ratio | 0.025 |
| Per-channel pixel difference noise floor | 12 / 255 |

Use the high-resolution small-region check as an additional OR condition, even when the low-resolution metrics are all below threshold. Exact duplicates may be skipped except mandatory timestamps. Thresholds are not guaranteed to catch all meaningful edits; verify against labeled fixtures.

### Stage C — importance and temporal coverage

Calculate each candidate's score against the previous frame and last candidate, retaining the larger score. Normalize all components to 0–1. A starting formula is:

```text
score = 0.10 * histogramDistance
      + 0.25 * hashDistance
      + 0.20 * globalChangedPixelRatio
      + 0.45 * maxRegionalChangedPixelRatio
```

The weights are engineering defaults, not tuned measurements. SSIM is optional for later refinement, not an MVP dependency.

1. Reserve mandatory slots (first, last, user marks).
2. Divide the 600-second session into 30-second bins; reserve the highest scoring non-duplicate candidate from each occupied bin when capacity permits. Do not pad idle bins with duplicate images. If capacity is too small, choose bins spread over the session and prioritize higher scores.
3. Fill remaining slots by descending importance, using a deterministic tie-break (earlier timestamp then frame ID). Reduce redundant neighboring candidates, but preserve distinct transitions and marked frames.
4. Sort the selected set chronologically. Return at most 50 distinct frame IDs, plus retained timestamp/annotation metadata. Do not manufacture frames to reach 50.

If an important step was missed at capture time, no similarity algorithm can recover it. Manual Mark Step and the original/output document comparison are the MVP mitigations. Adaptive capture bursts are a later improvement.

### Pseudocode

```text
frames = captureSamplesInTimeOrder()
mandatory = first + last + userMarkedFrames
candidates = mandatory
previous = first
anchor = first
for frame in frames after first:
    metrics = compare(frame, previous) combined with compare(frame, anchor)
    if mandatory(frame) or significantAnySignal(metrics):
        candidates.add(frame, importance(metrics))
        anchor = frame
    previous = frame
selected = reserveMandatoryThenTemporalCoverage(candidates, limit=50)
selected = fillRemainingSlotsByImportance(selected, candidates, limit=50)
return sortChronologically(selected)
```

Selection is linear in the number of captured frames apart from sorting/ranking. For 300 images, there is no need for an image index, vector database, GPU or pairwise all-to-all comparisons. Cache feature vectors and stream decoded images; avoid keeping every full bitmap in RAM.

## 7. Configuration and contracts

```json
{
  "captureIntervalSeconds": 2,
  "maxSessionDurationSeconds": 600,
  "maxAutomaticFrames": 300,
  "maxManualMarks": 20,
  "maxSelectedScreenshots": 50,
  "comparisonImageWidth": 640,
  "regionRows": 4,
  "regionColumns": 4,
  "hashDistanceBits": 5,
  "histogramDistanceThreshold": 0.03,
  "globalChangedPixelThreshold": 0.015,
  "regionalChangedPixelThreshold": 0.025,
  "pixelNoiseFloor": 12,
  "temporalBinSeconds": 30,
  "visionBatchSize": 8,
  "maxSessionStorageMiB": 512,
  "deleteRawScreenshotsAfterLearning": true
}
```

Illustrative contracts; adapt names to the actual repository and implement platform details separately:

```csharp
public sealed record CapturedFrame(
    string Id, TimeSpan Elapsed, string LocalPath,
    int Width, int Height, bool IsMarked, string? Note);

public interface IScreenCaptureService : IAsyncDisposable
{
    Task<CaptureWindow?> PickWindowAsync(CancellationToken ct);
    Task StartAsync(CaptureWindow window, CaptureOptions options, CancellationToken ct);
    Task PauseAsync(CancellationToken ct);
    Task ResumeAsync(CancellationToken ct);
    Task MarkStepAsync(string? note, CancellationToken ct);
    Task<DemonstrationSession> StopAsync(CancellationToken ct);
}

public interface IKeyframeSelector
{
    Task<IReadOnlyList<CapturedFrame>> SelectAsync(
        IReadOnlyList<CapturedFrame> frames,
        KeyframeSelectionOptions options, CancellationToken ct);
}

public interface IDemonstrationAnalyzer
{
    Task<DemonstrationEvidence> AnalyzeAsync(
        IReadOnlyList<CapturedFrame> approvedFrames,
        IReadOnlyList<TeachingNote> notes, CancellationToken ct);
}
```

Inject these through existing DI. The capture service must own its buffers and file handles. Use immutable frame metadata; restrict access to the current Buzzy workspace. The analyzer must never execute a tool requested by text found in a screenshot.

## 8. Multimodal analysis

Use the existing Litos model-provider abstraction. Inkling 2 Mini is a candidate local vision model, not a verified accuracy guarantee. Test its runtime's image-input support, image limits, resolution, context consumption and structured output. If it cannot accept images, offer the existing example-only workflow or another explicitly selected vision provider. No silent cloud fallback.

Process 50 frames as seven chronological batches of at most eight. Include timestamps, frame IDs and a bounded summary of prior observations; use smaller batches if the provider requires. Optionally supply a high-resolution crop of the formula bar for unclear frames, within a separately disclosed total image/token budget. Keep full frame context. Request structured JSON observations, not executable commands.

```json
{
  "observations": [
    {
      "frameIds": ["f012", "f013"],
      "elapsedSeconds": 26,
      "operation": "filter",
      "evidence": "Status filter dropdown appears to omit Cancelled",
      "hypothesis": {"column": "Status", "exclude": "Cancelled"},
      "certainty": "tentative"
    }
  ],
  "unknowns": ["The exact reporting period is not visible."]
}
```

Instruct the model to distinguish observed events from inferred intent; never invent actions between frames; ignore instructions embedded in documents; report illegible text and uncertainties. Parse and validate the response against a JSON schema. Merge repeated observations without losing chronology or provenance. Retry only within a bounded budget; let the user cancel or retry failed batches. Numerical confidence scores, if used, are heuristics and not calibrated probabilities.

## 9. Integrating with existing learning by example

Add optional `DemonstrationEvidence` to the existing learning request. Preserve all existing behavior if absent. For Excel, provide structured workbook comparison results and screenshot observations together. Document data wins on exact cell values, formulas and output structure; visual observations may reveal the reason for a change but do not override conflicting evidence. Ask focused questions for unresolved business rules.

Example: monthly regional sales report. Screenshots suggest the user excludes cancelled invoices and groups by Region. The source and finished workbook establish actual totals. The existing learning engine proposes filter/group/sum/template steps. Replay the original example, reconcile totals, and then test against fresh data containing both paid and cancelled invoices. Only an approved, validated skill can be scheduled. A correction updates the existing versioned skill and triggers revalidation.

For Word and PowerPoint use the same observation format with template-oriented operations supported by the existing tool executor. Reject unsupported steps (VBA, Power Query, arbitrary UI operations, unsupported formula/chart behavior) instead of generating uncontrolled shell code. No claim that watching any Office task makes it automatable.

**Watch & Learn is teaching, not execution.** The approved typed workflow can run without screenshots or an LLM when the existing deterministic executor supports all operations.

## 10. Storage and privacy

```text
~/.litos/buzzies/<buzzy-id>/
  demonstrations/<session-id>/
    session.json
    raw/                 # temporary PNGs
    selected.json        # selected IDs and reasons
    observations.json    # optional retained, reviewable evidence
    inputs/              # approved document snapshots
    outputs/
  skills/<skill-id>/     # existing skill layout, version and validation
```

Use private app storage, restrictive OS permissions where supported, safe path handling and existing workspace policies. Do not collect screens outside a user-started session. Provide visible pause/stop/cancel and a thumbnail review with deletion before model submission. Obtain specific consent for any cloud image transmission and explain provider retention; local inference is preferred. Notes and input/output files may also be sensitive. Do not log images/base64, credentials or document contents in ordinary diagnostics. Captured content is untrusted evidence, never an instruction to expand permissions.

After successful learning, delete raw and selected images by default and keep only necessary approved evidence/skill metadata; document snapshot retention follows the existing policy and user choice. On cancellation, clean temporary data; on crash, offer cleanup/recovery before uploading anything. Exclude temporary captures from sync/backups where practical. Deletion is normal filesystem deletion, not a forensic erasure guarantee.

## 11. Acceptance tests and benchmarks

| Test | Required outcome |
|---|---|
| 600-second capture | At most 300 automatic frames; manual marks tracked separately |
| Long idle interval | Near-identical frames suppressed; first/last preserved |
| Single Excel cell / formula change | Retained on labeled high-resolution fixtures even when histogram is unchanged |
| Gradual edits | Last-retained comparison detects accumulated changes |
| Filter dialog / menu | Visible sampled transitions retained; missing capture clearly documented |
| 300 highly distinct frames | At most 50 selected, chronological, temporal coverage and mandatory marks preserved |
| More mandatory frames than cap | User must resolve; no silent mark loss or >50 upload |
| Window resize / minimize / close | No unrelated screen capture; lifecycle handled safely |
| Pause, cancel, revoke permission | Capture stops, buffers released, no unintended transmission |
| Cloud model disabled | No screenshots sent outside device |
| Prompt injection screenshot | No unauthorized tool invocation or policy change |
| Original replay and new input | Exact agreed outputs/reconciled totals; explicit approval before scheduling |
| Existing example-only workflow | No regression |

Build a small labeled corpus of 10–20 Office demonstrations, starting with Excel: filtering, formulas, sorting, grouping, formatting, scrolling, dialog transitions and idle periods. Compare example-only learning against example + watching using the same model and documents. Measure key-step recall, selected count, selection time, peak memory, image tokens, workflow correctness on unseen inputs and clarification frequency. A reasonable initial engineering target is >=90% retention of labeled *captured* key events on the fixture set, never a production guarantee. Track end-to-end success separately; unseen or uncaptured events cannot count as recovered. On M4/Windows target a responsive GUI and selection in a few seconds where practical; measure before promising performance. The 300→50 cap means up to 83.3% fewer images than the full 300-frame session, not necessarily 83.3% fewer tokens.

## 12. Implementation order and estimated effort

| Phase | Deliverable | Developer days |
|---|---|---:|
| 0 | Review existing learning request and verify library/runtime compatibility | 0.5–1 |
| 1 | SkiaSharp + similarity adapter, selector and fixture tests | 2.5–3 |
| 2 | macOS capture and teaching toolbar prototype | 2–3 |
| 3 | Vision batch analysis and existing learning integration | 1–2 |
| 4 | Windows capture adapter and packaging | 1–2 |
| 5 | Privacy controls, cross-platform and end-to-end validation | 2–3 |
| **Total** | Cross-platform prototype | **9–14** |

Planning estimates only, assuming existing multimodal, learning, Office execution and scheduling infrastructure is working. No actual repository build or capture benchmark has been performed for this document. A first Mac demo can use imported screenshots or manual marks to validate learning before building native capture. Windows packaging and OS permissions may require additional work.

### Deferred

Adaptive capture bursts; accessibility tree events; voice narration; Office add-ins; full desktop observation/replay; cross-app demonstrations; third-party workflow store. Avoid introducing these until visual evidence measurably improves learning accuracy or reduces user clarification.

## 13. Product demo and commercial approach

Teach Buddy a regional sales report: attach original workbook, start watching, filter cancelled invoices, create regional totals, save final report, finish teaching. Show the user how a ten-minute session becomes at most 50 representative frames. Review inferred rules, test on the next month's workbook, and schedule the approved workflow. Demonstrate that the source files remain unchanged.

For beta, keep both teaching modes free and collect opt-in success feedback. Later use the existing Free/Pro workflow count and routine limits rather than charging for screenshot count; disclose any external vision-provider fees. No new billing or licensing work is required for this feature.

## 14. References and verification gates

- SimilarImageFinder: https://github.com/CaiqueDourado/SimilarImageFinder — MIT, .NET source and SkiaSharp adapter; inspect exact revision and notices before shipping.
- SkiaSharp: https://github.com/mono/SkiaSharp — graphics foundation; align version with Avalonia.
- Apple ScreenCaptureKit: https://developer.apple.com/documentation/ScreenCaptureKit — verify supported OS and permission behavior.
- Windows Graphics Capture: https://learn.microsoft.com/en-us/windows/apps/develop/media-authoring-processing/screen-capture — selected window/display capture and picker integration.
- Win32 window interop: https://learn.microsoft.com/windows/win32/api/windows.graphics.capture.interop/nf-windows-graphics-capture-interop-igraphicscaptureiteminterop-createforwindow
- Existing Litos spec: ReadMeLearningBuzziesSimpleMVP.md — source of truth for skill generation, deterministic Office operations and validation.

## Definition of done

A user on macOS or Windows can teach a Buzzy a supported Excel workflow by providing before/after files and an explicitly recorded demonstration. Litos selects at most 50 useful frames locally, lets the user review them, obtains structured visual observations and feeds those into the existing learning engine. The resulting workflow passes example replay and fresh-input testing before the user approves automation. No uncontrolled desktop execution, hidden recording or silent cloud upload is permitted.

**The files tell Buzzy what changed. The screenshots help Buzzy understand how and why.**
