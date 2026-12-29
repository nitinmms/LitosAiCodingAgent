# Litos Chat | API-first implementation guide

First extend Litos.Api to run independently configured agents in one process. Then extend the existing BlazorChat example into a .NET 10 team application inside LitosAiCodingAgent. Preserve the standalone example as a reference client. Humans collaborate in channels and direct messages. They can invite named Litos agents, delegate work, close their browsers and return to a reviewable result in the originating thread.

**Pilot goal** — 10–20 invited users, three built-in agents plus custom profiles, one web instance, one independent worker and PostgreSQL. The six-week Chat plan begins after the API foundation. Budget roughly 1–2 additional weeks for the workspace-funded API slice or 3–5 weeks for broader isolation and BYOK, subject to baseline test results. These are estimates, not deadlines. A working, permission-tested vertical slice takes priority over extra features.

## Start here, coding agent

1. Inspect the target repository, its instructions and uncommitted changes. Use the existing repository solution and add the production projects under src/. Keep the existing Litos.Api host and example buildable. Reuse the engine over HTTP.
2. Record the actual Litos commit, SDK, API configuration and deviations from the source notes below in docs/litos-contract.md. Run the upstream example against a disposable workspace before extracting the shared client. Prove one text turn, a follow-up and a history read under the same authenticated owner. If credentials are unavailable, continue with fixtures and mark the live checks pending.
3. Complete Phase 1 and its compatibility gate first. Then use the weekly plan in Phase 2. At every milestone update docs/progress.md with changed paths, migrations, commands, test results, remaining risks and the next executable step. Keep each milestone runnable. Never report fixture results as live runs.
4. Keep the pilot web-first. Defer calls, native clients, marketplace, automated merging, autonomous agent chains, billing and multi-node deployment. If time is tight, drop semantic search and extra agent profiles before cutting access checks or recovery tests.

## Source findings that affect the design

[litosai.dev](https://litosai.dev/) links to [nitinmms/LitosAiCodingAgent](https://github.com/nitinmms/LitosAiCodingAgent). The public master tree returned revision `d277c036365ee37fd266c55132f5b75b7fa7b1b6` during review. The links below follow master. Confirm them against your checkout, especially if working on a feature branch.

| Inspect under [src/Litos.Api](https://github.com/nitinmms/LitosAiCodingAgent/tree/master/src/Litos.Api) | How to use it |
|---|---|
| [examples/BlazorChat](https://github.com/nitinmms/LitosAiCodingAgent/tree/master/src/Litos.Api/examples/BlazorChat) | Start with LitosClient/LitosApiClient.cs, AgentEventStreamParser.cs, AgentEventDto.cs and TurnOutcome.cs. Study Auth/JwtRefreshHandler.cs and Components/Pages/Chat.razor. Extract or adapt the client into Litos.Api.Client, preserving upstream notices. Keep execution outside Razor components. |
| [Turns/TurnsEndpoints.cs](https://github.com/nitinmms/LitosAiCodingAgent/blob/master/src/Litos.Api/Turns/TurnsEndpoints.cs) and Turns/TurnRequest.cs | Authoritative request, response, attachment and history shapes. |
| [AgentWorker.cs](https://github.com/nitinmms/LitosAiCodingAgent/blob/master/src/Litos.Api/AgentWorker.cs) | Turns are keyed by owner and session ID. An active turn may accept steering. The running turn links to request cancellation. |
| [Program.cs](https://github.com/nitinmms/LitosAiCodingAgent/blob/master/src/Litos.Api/Program.cs), Auth/AdminAuthEndpoints.cs and Auth/CurrentSessionOwner.cs | Check authentication, tool registration, approval gates and host-wide configuration. The non-Telegram fallback wraps AutoApprovalGate with McpAwareApprovalGate. Ordinary tool calls can run automatically. |

**Important consequence** — a review button in Chat cannot prevent a tool that already ran. Begin with a deterministic fake. Enable live turns only in a restricted host with unsafe tools removed or denied and no production access. Test denials at the execution boundary. Treat any new Litos.Api capabilities below as explicit extensions.

## Phase 1 — Multi-agent Litos.Api in one running instance

**Exit scenario.** Run a database assistant and a coding assistant concurrently on one host. They must use different prompts, models, tool grants and transcripts. At the same time an unchanged BlazorChat client must complete a normal turn using the host defaults. Changing the default in Settings must leave both named agents unchanged.

This section specifies new work against the reviewed source. All names and routes below are proposed unless explicitly marked existing. Recheck the checkout before making changes. Reuse capabilities that already exist on the target branch. Keep Litos.Api independently usable without deploying Litos.Chat.

### 1A. Freeze the existing contract

Start with a clean baseline build in the existing solution. Locate its actual solution path and test projects. From the repository root run the following in a shell with SOLUTION set to that path.

~~~bash
git status --short
git rev-parse HEAD
dotnet --info
dotnet restore "$SOLUTION"
dotnet build "$SOLUTION" --no-restore
dotnet test "$SOLUTION" --no-build
dotnet build src/Litos.Api/examples/BlazorChat/Litos.Examples.BlazorChat.csproj
~~~

Record SDK, operating system, skipped platform-specific projects and existing failures. Capture sanitized HTTP fixtures with the unmodified client and a disposable provider. Include login, refresh, status, list, history, JSON and multipart turns, SSE payloads, steering and queue responses. Save a read-only copy of a legacy transcript and an upgrade database containing users and refresh tokens. Retain the pre-change client binary for compatibility testing.

| Existing surface | Compatibility invariant |
|---|---|
| BlazorChat and external HTTP clients | Preserve GET /status, GET /sessions, GET /sessions/{id}/history and POST /sessions/{id}/turns, including body limits, error semantics, event names, JSON property casing and HTTP 202 behavior. No new required fields or headers. |
| API admin UI and authentication | Keep existing tokens, cookie and JWT flows, configuration keys, provider selection and Settings page. Existing provider/model switches affect subsequent default turns only. |
| Telegram | Preserve the bridge, SessionOwner.Telegram, steering, attachments and channel approvals. Never route a Chat approval to Telegram by default. |
| Console, Avalonia GUI and VS Code host | Preserve public constructors, shared DI registrations, current factory signatures, tool discovery, PTC/kernel path and provider defaults. Build each actual entry point on supported platforms. |
| Storage | Retain existing owner/session names, JSONL paths, scratch folders and legacy history reads. Existing installations must work without new profile records or an enabled Chat service. |

Introduce an opt-in flag such as MultiAgent__Enabled, default false. Gate new routes, registrations and readiness checks. With it off, legacy startup must require no new secret, table, workspace, migration or network dependency. With it on, legacy sessions still take the original path. A failed managed lookup must never fall back to the default agent.

### 1B. Add profile data and ownership boundaries

Extend src/Litos.Api/Data/LitosDbContext.cs using additive EF Core migrations. Preserve existing Users and RefreshTokens. A JSONB policy column or existing store is acceptable where it reduces schema churn. The logical records below describe the minimum responsibilities.

| Litos.Api record | Required fields or constraints |
|---|---|
| AgentProfiles | Workspace, profile ID, creator, name, version, instructions, connection reference or funding policy, model, context limit, concurrency cap, enabled flag. Use optimistic concurrency. |
| AIConnections | Workspace, owner or shared scope, provider, approved endpoint alias, model allowlist, default model, secret reference and rotation version. Permit aliases for existing host-configured providers. |
| AgentToolPermissions | Profile, canonical tool ID, Deny/Ask/Full, resource constraints. Unique per profile and tool. |
| AgentMcpBindings | Profile, approved server and permitted tool or resource scope. Bind the connection identity independently of the LLM credential. |
| AgentSessions | Server-issued opaque ID, workspace, profile/version, authenticated execution owner, authorized actor or shared thread binding, task reference and remote transcript key. Prevent reassignment. |
| AgentUsage | Workspace, profile, invoking user, task, attempt, provider call ID, model, token totals and cost state. Deduplicate provider calls. |

Chat owns human roles, workspaces, channel membership, display handles, visibility, messages, tasks, review UI and sharing requests. Store the remote profile ID and expected version in Chat. Litos.Api owns executable settings, credentials, tool enforcement and transcripts. Do not maintain two editable copies of a prompt or grant list. Use a pending Chat identity while profile provisioning completes, a stable idempotency key and retryable reconciliation. Publish the identity only after an authorized API acknowledgment. Disable access before retiring a profile.

Use a trusted backend integration identity restricted to managed routes. Bind each request to an authenticated workspace, subject, action and resource through a validated short-lived delegation grant or equivalent server-side authorization lookup. During Phase 1 use a test grant issuer and two fixture workspaces. Never trust identifiers in a request body as proof of membership. Reject missing actor identity rather than using SessionOwner.Local. Keep managed transcript keys in a separate server-controlled namespace or storage root, inaccessible through all legacy routes, including history, steering, file retrieval and session lists. Preserve previously valid legacy IDs.

### 1C. Change the smallest execution surface

| Source under src/ | Change |
|---|---|
| Litos.Api/Program.cs | Keep one hosted AgentWorker. Register an execution resolver and managed endpoint group behind the flag. Use a fresh DI scope per operation for EF. Never inject a scoped DbContext into the singleton worker or share one across streams. |
| Litos.Api/AgentWorker.cs | Keep StartOrSteerTurn and its legacy callers. Add a named managed path that resolves a trusted immutable execution snapshot before dispatch. Keep a unique owner/session key, or extend both active and pending keys consistently if namespaces overlap. |
| Litos.Host/ChatProviderFactory.cs and LitosHostBuilder.cs | First reuse Resolve(providerName) and existing keyed provider clients for centrally configured credentials. Use an additive resolver for other credentials. Do not change existing IChatProviderFactory implementers. |
| Litos.Agent/Tools/ToolRegistryFactory.cs | Keep Create(). Add CreateForAgent(policy) or an equivalent adapter. Combine static tools and current MCP sources, filter, wrap and materialize once. The advertised schemas and Resolve lookup must use the same objects. |
| Litos.Host/LitosHostBuilder.cs and LitosSystemPromptProvider.cs | Add AgentLoopFactory.CreateForAgent with a per-turn ISystemPromptProvider. Preserve both existing Create overloads, including the kernel delegate. A distinct name avoids ambiguous null calls. |
| Litos.Api/Turns/TurnsEndpoints.cs | Share the existing multipart validation, attachment builder, SSE serializer and turn result mapping with new routes. Authorize before starting, queuing or steering. |
| Litos.Tools.Mcp/McpAwareApprovalGate.cs and API approvals | Reuse existing MCP decisions as a ceiling. Add managed invocation checks for all tool types. Leave the legacy gate registration unchanged. |

**Turn order**

1. Authenticate, validate the workspace and agent/session binding, then authorize the actor. Verify the expected profile version, enabled state, budget and concurrency allowance. Reject stale versions with a conflict. Perform this before checking for steering or adding pending attachments.
2. Resolve the immutable snapshot containing profile version, actor, task, connection version, provider, model, context length, prompt policy, effective grants, approved MCP bindings and isolated workspace handle. Store references only. Load secrets in the authorized server-side provider adapter. Never mutate singleton settings, a shared client's authentication headers, environment variables or the process current directory.
3. Start a fresh loop with the resolved provider, filtered tool registry and agent prompt. Pass the snapshot model and context length to the existing RunTurnAsync. Continue using its transcript replay, accounting, streaming and compaction. Scope skills and project instructions too. A general-purpose assistant must not inherit unrelated coding instructions or host files.
4. Pin normal configuration for the turn. Check revocations at tool and provider boundaries. Only accept follow-ups matching the original permissions and session. Never move pending content into a differently configured turn. Rotate the session for material identity, credential, knowledge or permission changes. Clear or quarantine invalidated pending content.
5. Cover model resolution, provider construction, registry creation and execution with cleanup. In the reviewed worker some initialization precedes the existing try block. On any failure complete channels, remove only the matching active entry, release capacity exactly once and report a sanitized failure. Verify a subsequent turn can start. Preserve legacy disconnect cancellation. The Chat worker owns the managed stream.

### 1D. Independent credentials and safe tools

**First working slice.** Use two already configured workspace providers or deterministic fake providers with distinct model IDs. No per-agent process or SDK rewrite is required. Explicitly reject unavailable models and missing connections. The current worker expects a configured provider at startup. Keep that behavior for legacy mode. If supporting BYOK-only startup, add a separate managed readiness path and test legacy routes when a default is unavailable.

**Credential extension.** After the workspace slice passes, add protected connection references for personal keys, invoking-user funding and approved local endpoints. Isolate any cached client by tenant, endpoint, provider, credential identity and rotation version. Validate SDK concurrency or create scoped clients. Invalidate on rotation. Never silently charge another account. When sharing a personal profile strip its private connection and require an approved workspace, invoking-user or local binding. The UI may display masked metadata only. Defer BYOK if the protected store is unavailable and disclose the disabled capability. Do not block the workspace pilot on it.

**Tools.** Intersect workspace, requester, agent, MCP and resource policies. Deny overrides Ask, which overrides Full. Absence of a managed grant means deny. Check actual arguments and resources immediately before execution. Enforce Ask once per bound invocation and recheck after approval. Ordinary non-Telegram auto-approval must never satisfy managed Ask. Deny file, shell, skill, external sharing, kernel and indirect tool paths until they enforce equivalent restrictions. A registry filter cannot confine an unrestricted shell. Use a controlled task filesystem or isolated runner and restricted database identity. Keep one API host while isolating the tool processes that need it. A session directory or prompt alone cannot enforce isolation.

### 1E. Additive HTTP contract

Use the proposed prefix /api/v1 for new routes only. Document actual names and sample requests in docs/litos-contract.md. Require authorization on every operation. The minimal proof needs seeded profiles, a create-session route, a turn route and history. Add management and discovery before connecting the wizard.

| New route relative to /api/v1 | Behavior |
|---|---|
| GET /agents and POST /agents | List authorized profiles or create a validated one. Return its ID and version. |
| GET, PUT, DELETE /agents/{agentId} | Read, update with expected version or disable. Reject unauthorized changes and stale writes. Preserve history according to retention policy. |
| GET /providers, /providers/{id}/models, /tools, /mcp/servers | Return only authorized choices and capabilities. No secret values or raw connection strings. |
| GET and POST /connections | List safe metadata or register an authorized protected credential reference. Rotation and revocation must be possible before enabling BYOK. |
| POST /agents/{agentId}/sessions | Bind the caller, agent and task. Return a server-issued session ID. Deduplicate repeated creates for the same request. |
| POST /agents/{agentId}/sessions/{sessionId}/turns | Accept the existing input JSON or multipart format. Bind the expected version and task attempt via trusted metadata. Stream the existing agent-event SSE format. |
| GET /agents/{agentId}/sessions/{sessionId}/history | Validate the complete binding. Return the existing history projection. |
| POST /agents/{agentId}/sessions/{sessionId}/approvals/{callId} | When Ask is enabled, accept an authorized, expiring, single-use decision bound to the pending action. Reject replay and stale decisions. |

A managed client must fail closed if the feature is unavailable. Never retry a managed call through a legacy endpoint. Return 401 for missing authentication, 403 for denied operations or 404 for concealed resources, 409 for stale configuration and 429 for exceeded limits. Avoid automatic retries of a potentially started turn.

### 1F. Tests and release gate

Run the baseline suite twice, first with the feature disabled and then enabled. Add integration tests using real PostgreSQL and deterministic recording providers. Use barriers to overlap turns and inspect their requests directly. A sequential demo cannot prove isolation.

- [ ] Run profiles A and B with different providers, models, prompts, context lengths and tool sets, plus a legacy turn. Switch default settings during execution. Verify correct request snapshots and distinct histories. Repeat with the same provider and two credentials before enabling BYOK.
- [ ] Attempt cross-agent and cross-workspace access with identical client labels. Verify rejection before steering, attachment queuing, approval, list, history or file access. Ensure the shared integration principal cannot enumerate unrelated sessions.
- [ ] Verify denied tools disappear from schemas and cannot be invoked by name. Test MCP refresh, revoked permissions, unrelated project instructions, delayed approval, cancellation and failed provider construction. No active-turn or budget reservation may leak.
- [ ] Run the original BlazorChat binary against the upgraded host. Compare status, authentication, JSON, multipart, SSE, 202 steering and queuing, transcript replay and approval flows against baseline fixtures. Exercise Telegram and shared-library consumers on their supported platforms. Record pending checks explicitly.
- [ ] Upgrade a disposable copy of the original database and replay old JSONL sessions. Disable managed dispatch, drain or reconcile active work and run the previous API binary against the additive schema. Verify old clients still work and managed histories remain inaccessible.

**Release sequence.** Back up data, apply reviewed additive migrations once, deploy disabled, verify legacy traffic, enable a restricted pilot and monitor errors by route family. To roll back, stop new managed dispatch, resolve active runs and approvals, disable the flag and restore the previous compatible image if needed. Keep new tables intact. Never run a destructive downgrade automatically.

Proceed to the Chat pilot only when the workspace-funded path and affected legacy tests pass. Keep incomplete capabilities disabled. Mock UI work may continue while platform or credential-dependent tests are pending.

## Phase 2 — Six-week Litos Chat implementation

All week and day numbers below refer to this phase. Use the Phase 1 API for every managed execution. The embedded demo remains a visual reference and uses simulated responses.


## UI specification — match the interactive demo

Open the [private Litos Chat demo](https://litos-chat-demo-k84n.nitinshalini78.chatgpt.site) or use the complete offline copy in Appendix A. The reference is the published version 4 source, commit `6307b4ea68649dfe041064ce705da623bc202b14`. Use it for exact dimensions, icons, wording, colors, fixture messages and click behavior. No login to the demo is needed for the offline copy.

**First UI implementation step.** Extract the appendix into a test fixture. Run from the directory containing this guide with Python 3, adjusting the filename if renamed.

~~~python
from pathlib import Path
from hashlib import sha256
guide = Path("ReadMe(20261223-044918).md").read_bytes()
html = guide.split(b"<!-- LITOS_UI_BEGIN -->\n```html\n", 1)[1].split(b"```\n<!-- LITOS_UI_END -->", 1)[0]
assert sha256(html).hexdigest() == "f5e6d1cd0e5aeeb93391506e67be3689a9dc5f9ec6d34f8d7d2a00690141f7f5"
target = Path("tests/Litos.Chat.Browser/Fixtures/litos-chat-v4.html")
target.parent.mkdir(parents=True, exist_ok=True)
target.write_bytes(html)
~~~

Open that HTML file locally. Implement the interface in Razor with the existing BlazorChat client. Keep the reference fixture outside wwwroot. Do not ship an iframe, duplicate its JavaScript state store or insert untrusted HTML. Use the CSS and inline SVG paths as the visual baseline. Scope styles to the chat shell and prevent Bootstrap defaults from changing controls. Preserve the reference view in demo mode. Production uses real authorized records and events. The access, approval and recovery rules in this guide always apply.

### Component and layout map

| Razor component | Demo reference | Implementation |
|---|---|---|
| ChatShell, WorkspaceNav | #app, nav, bars(), av() | Fill 100dvh. Navy sidebar with mint L mark, Litos Chat, Demo badge, My tasks count, Channels, Direct messages, AI agents and bottom user block. Select #erpplus initially. Maintain per-room drafts. |
| ConversationHeader | #head | Show room name and subtitle, Tasks with conversation count and + Delegate. My tasks and Tasks both open the workspace list in the reference. Filter every listing by current access. |
| MessageTimeline, MessageRow | #feed, render() | Today divider, rounded avatars, online dots, bold names, AI badge, timestamps, highlighted mentions. Put Delegate ↗ below each human message. Keep agent cards inside the message column. |
| MessageComposer | .compose, .box | Anchor beneath the scrolling feed. Text area above + Delegate task, @ and the right-aligned green Send button. Preserve Shift+Enter and IME input. Show the simulated-workspace hint only in demo mode. |
| TaskCard | card(), summary() | Task icon and display ID, right-aligned state pill, bold instruction, progress or summary and Review proposal or View task link. Both links open details. |
| TaskDrawer, TaskList | #side, panel(), result() | One right panel switches between My tasks and Task details. Include close, ID, status, title, assignee, requester, conversation, activity timeline, conditional actions and simulation notice. Selecting a list entry navigates to its room. |
| DelegateDialog, MentionPicker, ProposalDialog | popup(), assign(), pick(), review() | Centered white modal, 460px maximum width, 94vw limit, dark translucent backdrop. Use keyboard focus containment, Escape, labelled close and focus return. |

Use system UI fonts from the fixture, 14px base, 1.5 line height, #202936 text, #142331 navigation, #21504e selected row, #087b61 primary actions, #f8fafb details background and #e4e8ed borders. Match 72px headers, 37px message avatars, 24px navigation avatars, 13px card corners and 14px composer corners. Keep independent scrolling for the feed, navigation and details.

| Viewport width | Required layout |
|---|---|
| Above 1060px | 225px sidebar, flexible conversation, 315px details open on first load. |
| 931–1060px | 195px sidebar, flexible conversation, 280px details. |
| 691–930px | Keep sidebar. Details opens as a right overlay up to 350px wide, initially hidden. |
| 690px and below | Collapsed 240px navigation drawer, menu button, 62px header, hidden subtitle, 31px message avatars and 12px horizontal feed padding. Keep details as an overlay. |

New production features should fit this shell. Use the same right panel for thread replies, restoring the previous thread when returning from a task. Put extended management screens outside the initial demo view. Keep the reset arrow and sample names exclusive to fixtures. Never reset production data on reload.

### Delegation interaction contract

1. **Start.** Header + Delegate and composer + Delegate task open the same dialog. Default to LitosCoder with the current draft or example. A message's Delegate ↗ copies its text into the instructions. Clicking an agent in the sidebar preselects that agent. The @ picker inserts the agent mention and returns focus to the composer.
2. **Confirm.** Sending an agent mention opens the dialog with the mention removed from the editable task body. Display the current conversation, all eligible agent rows, selected checkmark, instruction field with a 600-character limit and Assign to [agent] →. Switching agents swaps a default example and preserves custom text. Reject blank input. On dismissal retain unsent work. Plain human messages send directly. Multiple eligible mentions require choosing a single agent.
3. **Assign once.** Generate an idempotency key per confirmed submission. Disable repeat clicks until acknowledged. Atomically persist the human request with resolved mention, task, original message link when delegated from a message, acknowledgment and outbox entries. Return server IDs and render one card with “Task accepted.” Open details. Use the same task ID in the feed, list and panel. Display LT numbers independently of UUID keys.
4. **Follow progress.** Apply versioned updates to all three surfaces. Keep unrelated conversations and drafts untouched. Show Cancel task while active and New task for [agent] in details. Do not let a late progress event overwrite cancellation. Use actual progress when available and indeterminate progress otherwise.
5. **Review.** Click Review proposal on the card to open details, then Review proposal → to open the diff. Reject in either place or approve in the dialog. Show the decision in the conversation. Live approval uses the exact reviewed artifact, base revision and authorized reviewer. Enable the handoff only once the review snapshot is ready.
6. **Hand off.** Send to LitosTester → creates one linked child in the same conversation and thread. Bind the approved artifact digest, parent ID and test instructions. Open the child immediately. Replace the parent action with View test results → pointing to that child. Enforce uniqueness for the same handoff on the server. A separate explicit retry can create another attempt. No model-generated text triggers delegation.

### State labels and timeline

| Demo label | Server meaning | Display and actions |
|---|---|---|
| Assigned | Queued | Blue badge, task assigned, Cancel task |
| In progress | Running | Blue badge, Inspect code, Run test cases or Compare options |
| Needs review | Waiting for approval | Amber badge, Review proposal and Reject proposal |
| Approved | Proposal approved and isolated review snapshot ready | Mint badge, Send to LitosTester or View test results |
| Completed | Tester or researcher finished | Mint badge, Deliver result and Completed, result card |
| Cancelled | Confirmed cancellation or rejected proposal | Red badge. Preserve the distinct reason in audit history. |

Store approval separately from execution status. While applying an approved patch show In progress. For live-only conditions add Waiting for input, Cancel requested, Failed and Needs reconciliation with the safe actions from week 4. Never infer success from elapsed time. The demo's four-step timeline and 20% then 65% progress values belong to deterministic fixtures only.

### Exact walkthrough and regression tests

- **Initial state.** Seed a dedicated demo workspace matching Appendix A. Nitin Sharma is the workspace owner. Include #erpplus, #general, #product, Sumit Gaur and Sachin. In #erpplus replay the four messages from 10:02 AM to 10:08 AM. LT-1024 starts in Needs review with “Fix the Excel export failure for 100,000 records” and “2 files changed · 12 checks passed”. Open details by default on desktop.
- **Approval.** Open Review LT-1024. Compare ItemExport.cs and WorkbookWriter.cs to the fixture diff. Approve demo proposal changes the parent to Approved. Rejection on a fresh fixture cancels it without creating a child.
- **Tester.** Send to LitosTester creates LT-1025 with “Test the Excel export with 200,000 records”. Use a fake clock to assert Assigned immediately, In progress at 1.1 seconds and Completed at 4.2 seconds from assignment. Check 10,000, 100,000 and 200,000 rows, matching counts, headers and both task counts. Return to the parent and reopen the same child.
- **Additional paths.** Test all delegation entry points, custom text, switching agents, @LitosResearch, cancelling before completion, dismissing a dialog, sending an ordinary message, switching channels, DM drafts and reopening a task after reconnect. Keep tests for live persistence separate from demo reset.
- **Visual checks.** In Playwright render the offline fixture and seeded Razor app with identical browser, OS fonts, zoom, locale, fixed time, DPR 1 and reduced motion. Capture initial state, assignment dialog, progress, review diff, approved parent, tester results and My tasks at 1440×900, 1024×768, 820×1024 and 390×844. Also check both sides of each breakpoint. Open hidden drawers explicitly before comparing details. Wait for transitions to settle. Compare screenshots and inspect differences in alignment, wrapping, colors, clipping and controls. Record expected differences by screen. Do not replace reference images with app output to make a test pass.

### Delivery order

Week 1 delivers the reference fixture, visual shell and initial seeded screen. Week 2 connects navigation, messages and drafts. Week 3 connects assignment, cards and progress. Week 4 synchronizes the drawer and recovery. Week 5 enforces review and cancellation. Week 6 delivers linked testing, result views and the full screenshot comparison report.


## Direct messages and private AI conversations

**Version 4 walkthrough.** Under Preview as, select Member (Sachin). Open Asha under Direct messages, send a message, then switch to Admin (Asha). Open Sachin’s unread conversation and reply. Switch back to Member to see both messages. Choose Private AI chat → LitosCoder, send a short phrase, then select “What was my previous message?” Repeat with a different agent or persona to verify separation. Use the plus beside Direct messages to select one or several teammates.

The demo simulates multiple people in one browser tab. Conversations, drafts and unread counts reset on reload. Attach shows a filename only. Replies are scripted and use no provider. All fixture users share #erpplus. Do not enter confidential information. Production must enforce the following rules on the server with independent authenticated sessions.

| Conversation | Who may participate | Behavior |
|---|---|---|
| Human DM | Two eligible people in one workspace | Both can start, read and reply. No AI dispatch, even for @mentions. |
| Private group | Three or more eligible non-guests | Fixed participant set. Changing membership starts a new conversation with no inherited history. |
| Personal agent chat | Its creator and the named agent | Separate conversation and memory for each agent. No automatic sharing. |
| Shared agent chat | One authorized human and one eligible channel or workspace agent | Independent history for each user. Neither agent authors nor channel members inherit access. |

Owners, admins, channel managers and members have equal human messaging rights. Administrative roles never confer access to other people's private conversations. Guests default to no DMs. The independent “Guests may DM shared-channel teammates” switch permits one-to-one human messages only while a shared channel exists. Check both directions and revoke on policy or membership change. Guests cannot join private groups in the pilot. The existing guest delegation switch separately controls access to eligible shared agents. Do not expose another person's personal agents.

### Interaction and execution

- Direct messages shows eligible peers, groups, per-conversation unread badges and recent private agent chats. Exclude self. Preserve a separate unsent draft per workspace, user and conversation. Clear local state on logout. Pin the recipient name and a private indicator in the header.
- Human DM and group composers offer Send and authorized file attachments. Never interpret mentions as agent requests. Exclude human DMs from agent context, summaries, embeddings, automatic indexing for AI and tool inputs. Apply the week 2 attachment checks to uploads, previews and downloads. Default guest attachments off in production.
- Private AI chat lists owned personal agents and authorized shared agents. A channel agent requires an active membership in a bound channel and permission for private use. Check this again on every turn. Do not import the channel transcript. A plain message starts a conversational turn with the selected agent, without requiring an @mention. Use the existing tool and budget gates. Delegate explicitly creates a tracked job for that same agent. The job and result stay private.
- Private review never silently adds a moderator or a second agent. If another reviewer is required, keep the proposal unapplied. Any future sharing flow must preview the exact material, authorize the destination and require explicit confirmation. Never share the full transcript automatically.
- Private means participant-only access through the app. In production disclose the selected model provider and retention policy before first use. The service and selected inference provider process agent messages. Do not claim end-to-end encryption.

### Implementation and verification

1. **Week 2** — Add DirectMessageList, NewConversationDialog and PrivateAgentPicker. Implement authenticated OpenDirect, OpenGroup, OpenAgentChat, SendMessage and MarkRead commands. Use conversation kinds HumanDirect, HumanGroup and AgentDirect alongside channels. Use unique workspace-qualified keys for sorted human pairs, canonical group participant sets and (human member, agent identity) pairs. Resolve concurrent opens to the same ID. Create memberships transactionally. Preserve existing human DM history.
2. **Weeks 3–4** — Bind each private AI conversation to its own Phase 1 managed session keyed by workspace, actor, conversation, agent and profile version. Serialize ordinary follow-ups, use independent task sessions for explicit delegation and rotate on authorization or configuration changes. Never reuse a channel, personal or another user's transcript. Scope queues, drafts, summaries, files, tasks and search to the same boundary.
3. **Weeks 4–5** — Persist a monotonic read sequence per participant. Count unseen messages from others only. Advance on visible read, restore after reconnect and synchronize across devices. Authorize before displaying even titles, badges, message snippets or task counts. Send SignalR notices to current participants only and recheck on fetch. Revoke stale subscriptions, cached data and pending access after removal. Keep private text out of logs.
4. **Week 6** — Test all twelve directed combinations of the four regular personas. Verify one canonical thread per pair, replies, duplicate-send protection, group isolation, guest toggles, role changes, reconnect, removal and unread counts. Confirm a third user including an admin cannot guess IDs to retrieve messages, files, task details or notifications.
5. Use unique markers in two users' chats with the same agent and in one user's chats with two agents. Verify separation in the actual outbound model requests, histories and search results, including after compaction. Assert zero Litos calls for an @mention in a human DM. Verify a private agent job finishing after logout is visible only to the initiating user on return.


## Agent ownership, visibility and permissions

**Implement this contract for all entry points.** The demo uses Preview as to switch between five fictional sessions. In production resolve the actor from the authenticated principal and PostgreSQL membership. Exclude the switcher, sample identities and localStorage policy code from production builds. Channel manager is a per-channel grant on a member. Sumit manages #erpplus and has ordinary member privileges elsewhere.

### Default permissions

| Action | Owner | Admin | Channel manager | Member | Guest |
|---|---|---|---|---|---|
| Human direct messages | Yes | Yes | Yes | Yes | Shared channel policy, off |
| Create private groups | Yes | Yes | Yes | Yes | No |
| Private AI chats | Eligible agents | Eligible agents | Eligible agents | Eligible agents | Shared only if enabled |
| Create a personal agent | Yes | Yes | Yes | Yes | No |
| Create and assign channel agents | Yes | Yes | Managed channels | Policy, off | No |
| Publish workspace agents | Yes | Yes | No | No | No |
| Change shared tools | Within policy | Within policy | Managed channels only | Own eligible agents only | No |
| Delegate work | Yes | Yes | Yes | Yes | Policy, off |
| Manage API credentials | Workspace and own | Workspace and own | Own if enabled | Own if enabled | No |
| Set workspace limits and policy | Yes | Yes | No | No | No |
| Decide on sharing requests or approve pilot code proposals | Yes | Yes | No | No | No |

All grants require current access to the affected workspace, conversation and resources. An administrator cannot read another user's personal messages by virtue of the role. Owner-only workspace ownership transfer and last-owner protection remain in force. Separate agent administration from permission to read task content.

- **Personal** belongs to one user. Use an owner-only conversation, isolated memory, tasks, attachments and credentials. Clicking the agent opens Personal chat. Exclude it from channel mentions and other identities' discovery, task counts, search and notifications.
- **Channel** requires one or more explicit channel bindings. Every target must be manageable by the actor. Reject a mixed authorized and unauthorized selection atomically. Never combine context across those channels. For a manager to change a shared profile, the manager must control all its bindings. An authorized member may change only their own channel agents.
- **Workspace** is discoverable to authorized members throughout the workspace. It receives only the current permitted conversation context. Publication grants neither blanket channel membership nor access to DMs. Check guest delegation separately.

### Screens to implement

1. **Workspace navigation.** Show Preview as and Agent permissions above My tasks in demo mode. Group agents under Personal, Channel and Workspace. Show Create agent when at least one scope is allowed. Use a gear for editable profiles. The Agents button lists agents available in this channel. Explain unavailable actions without exposing private agent details.
2. **Create agent → Profile.** Choose visibility, a unique handle, role and instructions. Offer the LitosDBA preset. Disable unauthorized visibility choices. Keep scope immutable after creation. Use a separate copy for sharing.
3. **Tools & access.** Match the fixture selectors. Channel history supports Off or Read. Project files support Off, Read or Propose edits. Web search supports Off or Search. PostgreSQL supports Off or Read only. Run tests supports Off or Run in sandbox. The pilot gives admins all five choices, managers all except test execution, members history, read-only files and web search, and guests no direct tool grants. No role can enable database writes. Show Ask before each tool run. Always require review of edits.
4. **Channels.** Show creator-only confirmation for personal agents, authorized checkboxes for channel agents and workspace-wide availability for workspace agents. Present an access summary before saving. After creation offer immediate delegation. Recheck access on every edit, assignment, @mention and tool invocation.
5. **Agent permissions.** Owners and admins can change the personal creation, manager creation, member channel management, guest delegation, sharing approval and personal-key policies. Default respectively to on, on, off, off, on and on. Show a monthly workspace cap of USD 25 as an editable example. Other roles see read-only settings. The demo records policy choices locally. No keys are collected and no billing occurs. In production use secret references, audited rotation and the spending controls in week 5. Never grant a shared agent access to a creator's personal API key.

### Sharing and review

Open a personal agent's gear, choose Share a channel copy and select the destination. Copy the role, reviewed instructions and permitted tools. Exclude chats, credentials, artifacts, memory, task history and existing sessions. Keep the original private. Show the exact instructions to the creator before submission in production, since they may contain sensitive material.

Require approval for non-admins when sharing review is enabled or the requester lacks target management rights. A request grants no access. Owners and admins see pending requests under Agent permissions and can approve or decline. On approval recheck the immutable snapshot, source owner, destination, policy version, reviewer authority and tool limits. Create one new channel identity and fresh sessions. Require resubmission after material changes. Declining leaves the source intact. Disabling review never bypasses channel management permissions. Workspace publication remains an explicit admin operation.

### Implementation contract for the coding agent

- **Week 1.** Add workspace memberships, per-channel manager grants, guest restrictions and a versioned workspace agent policy. Implement a scoped IAgentAuthorizationService with CanCreate, CanEdit, CanBind, CanDiscover, CanDelegate, CanShare, CanReview and AllowedTools. Use the same service in Razor, application handlers, SignalR subscriptions and workers.
- **Weeks 2–3.** Persist Chat agent_identities with owner_member_id, scope, normalized_handle, remote_profile_id, remote_version and disabled_at. Add agent_channel_bindings, agent_share_requests and channel_manager_grants. Send executable instructions and tool policies to the Phase 1 API. Use workspace-qualified foreign keys and unique bindings. Enforce scope invariants transactionally. Keep existing built-ins as workspace profiles. Migrate prior user-created profiles as channel agents with their existing bindings, leaving unbound or ownerless records disabled pending review.
- **Week 4.** Key personal sessions by workspace, owner and agent version. Key shared sessions by workspace, conversation, thread, task and agent version. Apply access filters before pagination, totals, replay, attachment retrieval and context building. Never transfer a private transcript during sharing.
- **Week 5.** Enforce the intersection of policy, current requester rights, agent tool grants, target permissions and execution-host capabilities. Resolve actual tool identifiers, operation and resource server-side. Never use the demo's keyword classification as authorization. Deny unsupported tools. Restrict PostgreSQL through a read-only database identity and approved views. Bind Allow once to the exact tool invocation. Revoke stale approvals, refresh active circuits, recheck queued jobs and stop further unauthorized actions when access changes. Audit decisions without secrets.
- **Week 6.** Run the walkthrough below in the offline fixture and the Razor pilot with separate real login sessions. Test direct HTTP and hub attempts that bypass disabled buttons. Include forged scope, cross-tenant binding, stale approvals, duplicate approvals, revoked membership and concurrent policy changes. Require zero unauthorized tool calls or disclosure.

### Role walkthrough and acceptance tests

1. As Owner, create a Workspace agent. Switch to Member and verify discovery in #general and #product. Workspace publication remains unavailable.
2. As Member, open MyNotes or create a personal assistant. Delegate a task. Switch to Owner and verify the private agent, messages and task are absent. Return to Member, use the gear and request a copy in #erpplus. Approve as Admin. Verify the shared copy works in #erpplus only and the original remains private. Repeat with a different destination and decline.
3. As Channel manager, create a Channel agent in #erpplus. Verify #general and #product are disabled and workspace scope is unavailable. Try LitosDBA with PostgreSQL Read only. Confirm a simulated query can require Allow once, and a database write is refused.
4. As Guest, try delegating and verify denial. Enable guest delegation as Owner. Return to Guest and verify a permitted assignment succeeds without granting agent creation or tool-management rights. Restore defaults.
5. Enable member channel management, create an agent as Member and disable the setting again. Verify management is revoked. Check the role selector, dialog, channel list and review inbox on the mobile and desktop breakpoints in the visual test plan.


## Architecture

~~~mermaid
flowchart TD
    B[Browser] <-->|Blazor circuit| W[Chat Web]
    B <-->|SignalR notifications| H[Chat Hub]
    W --> D[(PostgreSQL)]
    D --> O[Web outbox dispatcher]
    O --> H
    D <--> J[Chat Worker]
    J <-->|HTTP and SSE| L[Litos.Api]
    L --> S[Isolated task workspace]
    L --> P[Model provider]
    J --> F[Private artifact storage]
    W --> F
~~~

- **Litos.Chat** owns the browser session, Blazor Interactive Server pages, application commands, authorized downloads and the SignalR hub. Use a scoped application service for Blazor actions. Create short-lived EF contexts through IDbContextFactory per operation. Never share a DbContext between parallel callbacks.
- **Worker** claims PostgreSQL jobs, assembles context, owns the streaming HTTP request and persists progress. A browser disconnect must never cancel that request. The worker can run on a different machine.
- **Web outbox dispatcher** reads committed events from both processes, publishes small invalidation notices via IHubContext and marks deliveries. A worker-local IHubContext cannot reach the web process. Assume at-least-once delivery. Clients deduplicate by event ID and fetch authoritative rows.
- **Litos.Api** owns provider calls, transcripts and tools. Keep provider keys there. Run multiple agents on one host within each trust boundary. A session ID separates transcripts but cannot isolate files, process-wide settings or credentials.

## Bootstrap and repository layout

Use the repository SDK and package conventions with .NET 10, PostgreSQL 18, Docker Compose, EF Core 10 and a compatible Npgsql provider. Respect existing solution filters, central package files and tool manifests. Use xUnit, PostgreSQL Testcontainers and Playwright. Keep all paths below relative to the repository root.

### Promote the sample without breaking it

1. Build and smoke-test the original project first. Capture login, session selection, history, attachment submission and streaming behavior. Record pre-existing failures separately.
2. Copy tracked sample sources and static assets to src/Litos.Chat. Exclude secrets, local configuration, generated files, build output, transcripts and databases. Rename the copied project to Litos.Chat.csproj. Update namespaces, Razor imports, assembly references, scoped CSS bundle, launch profile, ports and relative project paths. Check for parent build rules inherited from src/Litos.Api. Preserve the sample's Interactive Server setup. Do not generate a new Blazor template.
3. Create src/Litos.Api.Client as a plain .NET library. Extract LitosApiClient, AgentEventDto, AgentEventStreamParser, TurnOutcome and supporting wire records once. Keep the parser independent of Razor, EF, cookies and circuit state. Accept an injected HttpClient. Reference the library from the sample and production adapter. Keep sample changes limited to references, imports and wiring. Verify the example still builds and runs independently within the repository.
4. In the production copy split Chat.razor into ConversationPage, MessageList, MessageComposer, ThreadPanel and TaskCard. Adapt ChatMessageView and ChatTextRenderer with sanitized rendering. Keep login and layout components. Replace the sample session sidebar with workspaces, channels, DMs and My Tasks. Load these from PostgreSQL. Never expose the service account's remote session list.
5. Move the sample's turn submission and stream consumption into the worker through ILitosGateway. The composer submits a Chat command, immediately renders the persisted message and watches SignalR updates. Remove the copied direct turn path so one click cannot launch two requests. Preserve the original example's direct behavior.

| Project | Responsibility and references |
|---|---|
| src/Litos.Chat | Extended Blazor Server UI, hub and outbox dispatcher. References Core and Data. |
| src/Litos.Chat.Core | Commands, domain rules and gateway interfaces. No UI or database dependency. |
| src/Litos.Chat.Data | EF context, migrations, queue, storage, fake and live gateway adapters. References Core and Litos.Api.Client. |
| src/Litos.Chat.Worker | Independent BackgroundService. References Core and Data. |
| src/Litos.Api.Client | Shared transport and parser. No reference to the Litos.Api executable. |

Run the following once for missing projects after copying the sample. Set SOLUTION to the existing solution path. Inspect existing directories before scaffolding. Add project references from the table and the sample reference before building.

~~~bash
dotnet build src/Litos.Api/examples/BlazorChat/Litos.Examples.BlazorChat.csproj
for name in Litos.Api.Client Litos.Chat.Core Litos.Chat.Data; do
  dotnet new classlib -n "$name" -o "src/$name" -f net10.0
done
dotnet new worker -n Litos.Chat.Worker -o src/Litos.Chat.Worker -f net10.0
for name in Unit Integration Browser; do
  dotnet new xunit -n Litos.Chat.$name -o tests/Litos.Chat.$name -f net10.0
done
dotnet sln "${SOLUTION:?Set SOLUTION to the repository solution}" add src/Litos.Chat*/*.csproj src/Litos.Api.Client/*.csproj tests/Litos.Chat.*/*.csproj
~~~

Reference Core from Unit, Data and Worker from Integration, and the web project from Browser. Add a local dotnet-ef tool if missing. Provide PowerShell equivalents, CI and Dockerfiles. Update Docker build contexts to include the shared project. Test existing Litos.Api builds as well as both clients.

### Authentication decision in week 1

Start with the example's AuthEndpoints, LitosLoginService, LitosUserSession, LitosAuthClaims and JwtRefreshHandler. Verify the API supplies a stable authenticated user identifier and supports refresh, expiry, logout and disabled-account handling. Map the verified issuer and subject to a local Chat user with a unique constraint. Never key membership by display name or email. Keep browser sessions in secure HTTP-only cookies and upstream tokens in protected server-side storage. Revalidate long-lived circuits and remove access on revocation.

Keep invitations, workspace roles and channel permissions in Chat PostgreSQL. A Litos login alone grants no workspace access. Run the worker under a separately provisioned restricted identity so jobs survive sign-out. Never copy a user's circuit token into a job. If the existing flow cannot satisfy these checks, document the gap and prefer a small compatible auth extension. Use separate ASP.NET Core Identity only as a documented fallback. Maintain one human sign-in flow.

Create compose.yaml with a healthy db service, persistent volumes and a loopback-only development port. Add web, worker and a one-shot migration service for deployment. Example configuration names follow. Values with angle brackets are placeholders. Use user secrets locally and injected secrets in deployment.

~~~dotenv
ConnectionStrings__Chat=Host=localhost;Database=litoschat;Username=chat;Password=<secret>
Litos__Mode=Fake
Litos__BaseUrl=http://localhost:8080/
Chat__StorageRoot=<absolute-private-directory>
Chat__MaxConcurrentRuns=2
Chat__TaskTimeoutMinutes=30
Chat__MaxUploadMiB=10
Chat__AllowExternalActions=false
~~~

Use a separate port for Chat, for example https://localhost:7240. In containers use private DNS service names instead of localhost. Keep execution credentials in the worker. The web host handles only human authentication. Reject fake mode in production unless explicitly designated a demo. Provide these commands after scaffolding and configuring the projects.

~~~bash
docker compose up -d db
dotnet tool restore
dotnet restore
dotnet ef migrations add InitialChat --project src/Litos.Chat.Data --startup-project src/Litos.Chat
dotnet ef database update --project src/Litos.Chat.Data --startup-project src/Litos.Chat
dotnet build "$SOLUTION"
dotnet test "$SOLUTION"
# In separate terminals
dotnet run --project src/Litos.Chat
dotnet run --project src/Litos.Chat.Worker
~~~

Generate InitialChat once. Subsequent installations apply committed migrations. Supply an idempotent development seed command creating two workspaces, three humans, a public channel, a private channel and three visibly labelled AI identities. Generate temporary credentials outside source control. Disable seeding in production.

## Week 1 — Extend BlazorChat with workspaces and channels

**Days 1–2.** Bootstrap and test the solution. Complete the source checks above. Run the sample regression checks and authentication decision above. Use the selected cookie login, invitation-only registration, expiring single-use invites, workspace selection and Owner, Admin, Member and Guest roles with per-channel manager grants. Protect the last owner from removal. Public channels are discoverable inside a workspace. Require membership before reading or posting. Private channels require explicit invitation.

**Days 3–4.** Build the workspace sidebar, channel list, paginated timeline and keyboard-accessible composer. Enter sends, Shift+Enter inserts a line. Show pending, sent and retry states. Implement SendMessage with a client-generated UUID. In one transaction validate membership, allocate the next conversation sequence with a row update, insert the message and outbox notice, then commit. A retry returns the original result.

**Day 5.** Verify persisted chat in two browsers using manual refresh. Prepare the hub contract for week 2.

**Week 1 exit test** — both clients build, the original sample retains its baseline behavior and two invited users can reload saved messages. An uninvited user cannot read them.

## Week 2 — Human messaging, SignalR, threads and notifications

**Day 1 — live delivery.** Map an authenticated hub at /hubs/chat. Use a small browser SignalR JS client with same-origin auth and automatic reconnect. Register once after interactive rendering and dispose handlers on navigation. Use user-targeted event IDs and opaque conversation IDs only for current recipients. On notification invoke a Blazor refresh through JS interop, marshal via InvokeAsync and authorize each read. On reconnect or a sequence gap reload after the last persisted cursor. Avoid a server-to-server connection per Blazor circuit.

**Week 2 live delivery test** — two users exchange messages without reload. A third user in the other workspace cannot retrieve history or receive message content. Disconnect one browser, send ten messages and reconnect. Verify ten ordered messages without duplicates, including after a web restart.

- **Days 1–2** — complete live delivery above and implement human DMs, private groups, private agent conversations, single-level threads, reply counts, last reply preview and deep links. Store each reply against the root in the same conversation. Provide a right-hand thread panel and full-screen thread view on narrow screens.
- **Day 3** — autocomplete mentions using current members. Store resolved IDs and validated text spans. Ignore quoted text, inline code and fenced code. Add unread badges, mention inbox, monotonic read cursors, mute settings and approximate presence with a short heartbeat expiry. Read cursors must reflect content actually displayed.
- **Day 4** — stream attachments into private storage using random keys. Start with text, CSV, PDF, PNG and JPEG. Validate type, signature where applicable, size and count. Quarantine pending scan, reject executable content and serve authorized downloads as attachments. Disable live forwarding when scanning is unavailable. Clean orphaned objects.
- **Day 5** — test keyboard navigation, time zones, narrow screens, long histories and sanitized Markdown with raw HTML disabled. Add basic PostgreSQL text search scoped to readable conversations.

**Exit test** — a private thread, search hit, attachment, notification and DM remain inaccessible through guessed URLs after removal. Sending plain human chat produces zero Litos calls.

## Week 3 — Delegate a task to Litos

**Days 1–2.** Add agent directory, profile editor, channel invitations and task cards. Support one explicitly selected agent per assignment initially. Multiple agent mentions open a chooser. An agent DM implicitly selects its recipient. Human DMs and groups never trigger delegation. Only authenticated human actions can create jobs. Ignore agent output, system notices, edits and quoted mentions as triggers. Show an explicit Follow up action for an existing task.

**Day 3.** Persist source message, unique task and outbox notice together. Use the task row as the queue. Build a fake gateway that emits progress, clarification, failure, delayed completion and a reviewable artifact on command. Keep it available for CI.

**Days 4–5.** Extend the extracted library with a separate managed client. Connect the worker to that client and leave the standalone sample on the original transport. Enable MultiAgent__Enabled=true for the managed test host only after Phase 1 migration and authorization setup. Run this from the Litos repository, creating the environment file only when absent.

~~~bash
test -f src/Litos.Api/.env || cp src/Litos.Api/.env.example src/Litos.Api/.env
# Configure a disposable host and provider privately before launching.
dotnet run --project src/Litos.Api
~~~

### Live HTTP contract for Chat

Use /api/v1/agents/{agentId}/sessions to create each managed session through POST. Authenticate the worker with the delegated actor binding from Phase 1. The original user token flow below remains for browser sign-in.

| Request | Implementation rule |
|---|---|
| GET /status | Authenticated host probe. Host activity alone cannot determine one task's outcome. |
| POST /auth/token and POST /auth/token/refresh | Follow the upstream user JWT flow. Provision a restricted integration identity per isolation boundary. Keep refresh material server-side. Never expose ADMIN_TOKEN or accept a caller-supplied host. |
| POST /api/v1/agents/{agentId}/sessions/{sessionId}/turns | Send JSON `{"input":"Summarize the supplied text"}` or multipart with input and files. Escape the opaque ID. The reviewed host limits uploads to five files of 20 MiB each. Enforce the smaller Chat limit first. |
| GET /api/v1/agents/{agentId}/sessions/{sessionId}/history | Returns role, text, attachments count and timestamp for the resolved owner. Use for recovery, with authorization. It is an incomplete projection of execution. |
| GET /sessions | Legacy clients only. Do not mirror a shared service account's session list into the UI. |

Use HttpCompletionOption.ResponseHeadersRead and an explicit job deadline. On a streamed success read text/event-stream events named agent-event. Reuse the example's shape-based parser. The serialized payload lacks a type discriminator. Handle Text, CallId, ToolName, Arguments, Result, Reason, Message with Usage, Exception and TokensBefore. Preserve usage fields that the sample DTO discards. Test split UTF-8, multiline events, unknown fields and interrupted streams. Never broadcast raw arguments, tool output, internal reasoning or exceptions. Show safe labels and batch visible text updates about every 300 ms.

A message completion event may precede further tools. Require a successful stream end plus a validated final assistant result. Send an ambiguous ending to reconciliation. HTTP 202 can mean text steered into an active turn or attachments queued for a future turn. Neither is final success. Serialize ordinary follow-ups locally. On unexpected 202 retain the original run, check history and flag for review if unresolved. Never blindly resubmit.

**Exit test** — submit a ten-minute simulated job and close the browser. Reopen from another device as the same user and see exactly one result in the original thread. Separately verify one real read-only turn and follow-up. Record the actual host revision and observed event shapes.

## Week 4 — Make work durable and context private

**Days 1–2.** Implement leases, recovery and the state machine below. Add My Tasks with agent, status, requester, elapsed time, last update, usage, cost estimate and a link back to the thread. Scope dashboard queries to current membership and task visibility. Provide clarification, retry and cancel actions with server authorization.

**Day 3.** Persist a session binding for each task with workspace, conversation, root, agent profile version, authenticated Litos owner, host and opaque remote ID. Request a new server-issued session from Litos.Api for every independent assignment. Continue the same session only for explicit follow-ups with unchanged access. Rotate on membership or permission changes that invalidate earlier context. Never share a DM session with a channel.

**Days 4–5.** Build context in this order.

1. Apply trusted profile instructions and server-enforced tool policy. Record agent configuration version.
2. Include approved workspace guidance and facts scoped to the conversation. Treat uploaded content, retrieved documents and all chat text as untrusted data.
3. Add a thread summary with source IDs, unresolved questions and decisions, followed by recent authorized messages and the new request. Avoid replaying messages already present in the remote session.
4. Reserve model capacity for output and tools. When estimated input exceeds 70% of the configured window, compact older material, preserve decisions and store the summary watermark. Invalidate summaries on source deletion or access changes. Account for the remote transcript as well. Start a fresh session with a bounded summary if necessary.
5. Start with scoped SQL retrieval. Optional pgvector retrieval must apply equivalent access filters before ranking. Never copy private facts into broader summaries.

**Exit test** — answer a follow-up about a prior decision after compaction and worker restart. Place a unique marker in a different DM and prove that the assembled request, retrieved summaries and visible result exclude it.

### Queue and state machine

~~~mermaid
flowchart TD
    Q[Queued] --> R[Running]
    R --> I[Waiting for input]
    I --> Q
    R --> A[Waiting for approval]
    A -->|Approved proposal| Q
    A -->|Rejected| X[Cancelled]
    R --> C[Completed]
    R --> F[Failed]
    R --> U[Needs reconciliation]
    U -->|Verified result| C
    U -->|Verified failure| F
    R --> S[Cancel requested]
    S -->|Confirmed stopped| X
    S -->|Uncertain| U
~~~

Queued and paused tasks can be cancelled directly when no remote work is active. Terminal states are immutable. An explicit retry creates a linked task with a new attempt identity. Requeueing after input or approval advances the step and consumes the decision once. An approved proposal enters a dedicated apply step. It must never repeat the original planning prompt.

Claim in a short PostgreSQL transaction. Example assumes snake_case and string statuses.

~~~sql
WITH candidate AS (
  SELECT id FROM agent_tasks
  WHERE status = 'Queued' AND available_at <= now()
  ORDER BY available_at, id
  FOR UPDATE SKIP LOCKED LIMIT 1
)
UPDATE agent_tasks t
SET status = 'Running', lease_owner = @worker,
    lease_until = now() + interval '60 seconds',
    generation = generation + 1
FROM candidate c WHERE t.id = c.id
RETURNING t.*;
~~~

- Reserve budget and capacity under locks in the same transaction. Roll back or defer ineligible jobs without starving other tenants. Commit before network I/O. Heartbeat every 15 seconds. Guard every write by lease owner, generation and expected state. Stop dispatch if lease renewal fails.
- Persist an attempt record before sending. Recover expired claims with no possible dispatch by requeueing. If dispatch might have occurred, reconcile with history and artifacts. Without remote idempotency or unambiguous proof, require human review. Disable automatic retries on turn POSTs. Retry transient reads with bounded backoff.
- Persist completion, final message, usage settlement and notification together. Enforce one final message per task. Cancel through a persisted request observed by the worker. Abort the linked HTTP stream and verify tool termination. A disconnected stream alone cannot prove rollback or cancellation.

## Week 5 — Control what agents can do

**Day 1.** Enforce the intersection of requester rights, agent allowlist, conversation policy and execution-host capabilities. Recheck at enqueue, dispatch, artifact access and approval. Inviting an agent never grants workspace-wide access. Apply the scope and role rules in the agent permissions matrix. Restrict task cancellation to requester or authorized moderator. Record actor, time, resource and outcome in a redacted audit log.

**Day 2.** Run code jobs in disposable non-root containers with a dedicated copy or worktree at a pinned commit. Isolate the process actually executing tools. Do not mount the host Docker socket, production credentials, other projects or writable production volumes. Limit CPU, memory, disk, process count, time and outbound destinations. Give the model host only required provider access. Isolate tool processes from provider secrets. Collect a diff and test report, then clean up.

**Day 3.** Implement proposal review first. No production writes, external sending or merging in the pilot. Show exact target, base revision, patch digest, requested action, requester, approver and expiry. Bind approval to these immutable values. Detect stale revisions and invalidate changed proposals. Apply once to a disposable review branch using a constrained executor. Reject, expire or revoke without applying. Separate reviewer and requester for privileged actions.

For live pre-tool approval, integrate Chat with the Phase 1 default-deny gate at the actual Litos invocation boundary covering ordinary and MCP tools. Correlate each pending call to the authenticated owner, session, task and call ID. Persist decisions, authenticate the bridge, expire unresolved requests and deny on restart unless safely reconciled. A suspended tool call needs its original worker stream and lease kept alive. Resolve it in place instead of requeueing the turn. Keep privileged tools disabled until the integration test proves denial before execution.

**Day 4.** Enforce per-user, per-agent and workspace limits. Set configurable maximum concurrent jobs, model tokens, tool calls and runtime. Reserve a worst-case cost before dispatch, settle from reported usage and versioned pricing, and keep unknown usage flagged. A hard spending cap requires enforcement before every provider call inside Litos or a provider gateway. Disable paid execution under a hard cap if this cannot be enforced. Never switch a shared host's global model mid-run to satisfy a profile.

**Day 5.** Test revoked membership, forged agent identities, stale approvals, simultaneous decisions, budget races, cancellation during a tool call, unsafe uploads and denied filesystem access. Confirm no sensitive data in notifications, rendered errors or logs.

**Exit test** — a denied action leaves the target unchanged. Two simultaneous approvals apply an authorized patch only once. A worker crash after dispatch cannot cause a second write. An ordinary user cannot select a different workspace by changing request IDs.

## Week 6 — Pilot and release

**Days 1–2.** Add three profiles with clear capability labels. Coder proposes a patch in a sandbox. Tester runs an approved test suite against a selected snapshot. Researcher summarizes approved documents with source links. Offer a human-triggered Send to LitosTester action that creates a child task carrying a specific artifact digest, parent task ID and permitted context. Recheck access. Never parse agent replies as fresh assignments.

**Day 3.** Polish responsive navigation, empty states, connection indicators, retry messages, accessible focus, status announcements and result cards. Show actual versus estimated costs. Add a service health view for queue age, failed runs, stale leases, outbox lag, model latency and live versus simulated mode.

**Day 4.** Deploy Compose to a staging Linux host. Expose only the HTTPS frontend. Configure trusted proxy headers and WebSocket upgrades. Keep Litos and PostgreSQL private. Persist ASP.NET Core data-protection keys, PostgreSQL data and private artifacts. Run migrations once before startup. Provide liveness and readiness probes. If Litos is unavailable, keep chat usable and show agent status. Back up database, artifact manifest, files and required keys. Restore to a clean staging environment before pilot sign-off.

**Day 5.** Run the acceptance script below. Publish a pilot runbook with provisioning, credential rotation, disabling new jobs, draining workers, reconciling uncertain tasks, restoring backups and rolling back to compatible application images. Do not automatically downgrade a live schema. Deploy to users only after recording a passing staging run.

### Acceptance script

1. Nitin invites Sumit and Sachin into ERPPlus. Only Nitin and Sumit join a private channel. Verify Sachin cannot read its history or files.
2. Nitin posts “@LitosCoder investigate the large Excel export failure” against a fixture repository. Sumit replies “CSV works” and explicitly submits the detail as a follow-up. Confirm one task and a serialized follow-up.
3. Close every browser. Reopen and review the patch, base commit and test output. Reject a modified proposal. Approve a fresh one for a review branch. Send the exact snapshot to Tester.
4. Restart the worker during an isolated test run. Verify a recovered result or visible reconciliation state with no duplicate dispatch. Restore normal service. Confirm human conversations continue during a simulated Litos outage.
5. Run 20 connected users for 15 minutes with two fake jobs and 1,000 human messages. Target p95 under one second from commit to visible message on the staging network. Record hardware, sample count and observed latency. Require zero missing committed messages after catch-up and zero unauthorized deliveries. Measure live provider latency separately.

## Persistence checklist

Use UUID identifiers, UTC timestamptz, explicit version columns and database constraints. Put workspace_id on tenant-owned rows and enforce matching workspace IDs through composite foreign keys. Use the local Chat user ID for memberships. Add migrations as features land.

| Tables | Minimum constraints and indexes |
|---|---|
| workspaces, members, invitations | Unique human or agent identity per workspace, exactly one identity kind per member, unique invitation token hash with expiry |
| conversations, conversation_members | Channel, HumanDirect, HumanGroup or AgentDirect kind, unique workspace-scoped participant keys, unique member per conversation, next sequence and last-read cursor |
| messages, mentions, attachments | Unique conversation sequence, unique sender/client message ID per conversation, same-conversation root FK, index root and sequence, private object key and scan status |
| agent_identities, session_bindings | Remote profile ID and version, host alias and owner reference, unique host/owner/remote ID, no plaintext credentials |
| agent_tasks, attempts, task_events | Unique assignment key for source/agent/action, parent ID, step, lease, generation, partial queued index, ordered event sequence per task |
| approvals, artifacts | Unique decision per task/step/call, immutable digest and base revision, private storage key, expiry and reviewer |
| summaries, usage_ledger, budget_reservations | Scope and source watermark, usage per attempt, currency and price revision, unique reservation per attempt |
| outbox, notifications, audit_log | Unique event ID, pending delivery index, recipient/read cursor, append-only redacted audit trail |

## Required handoff

- [ ] Record evidence of participant-only messaging, separate agent histories, per-user unread counts and guest restrictions using distinct authenticated sessions.

- [ ] Include the Phase 1 baseline, additive migration, documented managed contracts, parallel isolation tests, old-client compatibility matrix, feature-flag instructions and rollback evidence.

- [ ] Include demo parity screenshots, visual difference report and automated LT-1024 to LT-1025 walkthrough.

- [ ] Original BlazorChat and production Litos.Chat both pass regression tests against the shared transport. Verify login, expiry, history, streaming, attachments and exactly one dispatch per assignment.
- [ ] Clean checkout starts with documented development commands and no paid model key in fake mode.
- [ ] CI builds and runs unit, real PostgreSQL integration, HTTP fixture and two-browser tests. A separate opt-in live suite records upstream revision and redacted evidence.
- [ ] Source includes migrations, seed scripts, sample configuration, deployment files, permission matrix and a tested recovery runbook.
- [ ] Report which capabilities are live, simulated, disabled or awaiting an upstream change. Document any Litos.Api patch separately and rerun upstream tests.
- [ ] Pilot owner can trace a request from message to task, attempt, artifact, decision and final reply without reading provider secrets or private prompts.

## Appendix A — complete offline UI reference

The fenced HTML below is the version 4 demo. Use the extraction script above to run it locally. All responses, timings and results in this fixture are simulated.

<!-- LITOS_UI_BEGIN -->
```html
<!doctype html><html lang=en><meta charset=utf-8><meta name=viewport content="width=device-width,initial-scale=1"><title>Litos Chat · Workspace demo</title>
<style>
*{box-sizing:border-box}body{margin:0;font:14px/1.5 -apple-system,BlinkMacSystemFont,"Segoe UI",Arial,sans-serif;color:#202936;--green:#087b61;--line:#e4e8ed}button,input,textarea{font:inherit;color:inherit}button{background:none;border:0;cursor:pointer;padding:7px 10px;border-radius:8px;display:inline-flex;align-items:center;justify-content:center;gap:8px;font-weight:550}button:hover{background:#edf3f3}button:active{transform:translateY(1px)}svg{width:18px;height:18px;flex:none;vertical-align:middle}#app{display:flex;height:100dvh;overflow:hidden}nav,main,aside{display:flex;flex-direction:column;min-width:0}nav{background:#142331;color:#c1ced9;width:225px;flex:none;padding:0 13px;overflow:auto}header,.brand{height:72px;flex:none;display:flex;align-items:center;gap:10px;padding:0 22px;border-bottom:1px solid var(--line)}.brand{padding:0 10px;color:white;font-size:21px;font-weight:700;letter-spacing:-.7px;border-color:#ffffff18;margin-bottom:18px}.brand svg{width:31px;height:31px}nav button{justify-content:start;font-weight:450;padding:9px 12px;gap:11px;flex:none}nav button:hover{background:#ffffff12}nav .active{background:#21504e;color:#acffe0;font-weight:600}nav label{font-size:11px;color:#92a6b8;text-transform:uppercase;letter-spacing:1.3px;font-weight:600;margin:24px 12px 7px}.push{margin-left:auto}.user{margin-top:auto;display:flex;gap:10px;align-items:center;padding:18px 6px;border-top:1px solid #ffffff20;color:white}.user small{display:block;color:#aabcc9}.av{display:inline-grid;place-items:center;flex:none;width:37px;height:37px;background:#f7dcc4;color:#844c29;font-weight:650;font-size:13px;border-radius:12px;position:relative}.av svg{width:75%;height:75%}nav .av{width:24px;height:24px;border-radius:8px;font-size:10px}.av:after{content:"";position:absolute;bottom:-2px;right:-2px;width:7px;height:7px;background:#21be8e;border:2px solid white;border-radius:50%}nav .av:after{border-color:#142331}.a0{background:#cdf4e7;color:#09725d}.a1{background:#e7dfff;color:#6740b9}.a2{background:#d5eaff;color:#255d9c}.a4{background:#ffdfd8;color:#9b422d}.a5{background:#e2e7ff;color:#414e9c}main{flex:1}h1,h2,h3,p{margin:0}h1{font-size:18px;letter-spacing:-.45px}h2{font-size:16px}h3{font-size:14px}small,time,.sub{color:#707d8a;font-size:12px;font-weight:400}header .sub{font-size:12px}.primary{background:var(--green);color:white}.primary:hover{background:#075b4d}.outline{border:1px solid #dbe2e6;background:white}#feed,#details{overflow:auto;flex:1;padding:20px 25px;overflow-wrap:anywhere}.date{display:flex;align-items:center;gap:15px;color:#788492;font-size:12px;margin:0 0 24px}.date:before,.date:after{content:"";flex:1;height:1px;background:var(--line)}article{display:flex;align-items:flex-start;gap:12px;margin-bottom:24px}article>div{flex:1;min-width:0}article p{margin-top:4px;color:#344050;white-space:pre-wrap;font-size:14.5px}time{margin-left:9px;font-size:11px}.tag,.status{display:inline-block;font-weight:600;border-radius:6px;color:#087359;background:#e0f6ee;font-size:11px;padding:2px 6px;vertical-align:middle}.tag{margin-left:6px}.mention{color:#04765c;background:#e3f7f0;font-weight:600}.card{border:1px solid #dce5e4;border-radius:13px;padding:15px;margin-top:11px;background:white;box-shadow:0 2px 4px #15252705}.row{display:flex;align-items:center;gap:9px;flex-wrap:wrap}.card .row{font-size:12px;color:#667481}.card h3{margin:9px 0}.link{color:var(--green);padding:5px 0;font-size:13px}.card .link{margin-top:9px}.track{height:5px;background:#e7efed;border-radius:10px;overflow:hidden;margin:12px 0 6px}.track div{height:100%;background:#16ab87;transition:width .4s}.compose{margin:0 22px 17px}.box{border:1px solid #cfd9dc;border-radius:14px;padding:10px;box-shadow:0 3px 12px #233c4b08}.box:focus-within{border-color:#169779}textarea{resize:none;width:100%;height:49px;border:0;outline:none;padding:5px;background:transparent}.hint{font-size:12px;color:#687786;margin:6px 0 0}.box .outline{font-size:12px;padding:6px 10px}aside{width:315px;flex:none;background:#f8fafb;border-left:1px solid var(--line)}aside header{padding:0 18px}#details{padding:20px}#details h2{font-size:18px;line-height:1.4;margin:14px 0}#details p{font-size:13px;margin:10px 0;color:#546273}.meta{margin:18px 0;border-block:1px solid var(--line);padding:14px 0;display:grid;grid-template-columns:85px 1fr;align-items:center;gap:12px;font-size:13px}.meta .av{width:25px;height:25px;border-radius:8px}.step{position:relative;padding:0 0 21px 31px;font-size:13px}.step:before{content:"";position:absolute;left:9px;top:19px;height:calc(100% - 19px);border-left:1px solid #ccd7db}.step:last-child:before{display:none}.dot{position:absolute;left:0;top:0;width:19px;height:19px;display:grid;place-items:center;border-radius:50%;border:1px solid #ccd7db;color:#929fa8;font-size:11px}.done{background:#0a8869;border:0;color:white}.current{border:5px solid #c3f3e3;background:#0a8869}.wide{width:100%;margin-top:8px;font-size:13px}.review{background:#fff1d7;color:#965507}.running{background:#e2edff;color:#285db1}.cancel{background:#fee7e6;color:#98453e}dialog{border:0;border-radius:18px;padding:24px;width:min(460px,94vw);color:inherit;box-shadow:0 20px 90px #13243840}dialog::backdrop{background:#10263166}dialog textarea{border:1px solid #ccd7db;border-radius:9px;height:95px;padding:12px;margin:10px 0}.choice{width:100%;justify-content:start;text-align:left;margin:4px 0;border:1px solid var(--line)}.choice.selected{border-color:#098369;background:#effbf7}.choice small{display:block}pre{background:#172735;color:#aff5da;white-space:pre-wrap;padding:15px;border-radius:10px;font-size:12px;overflow-wrap:anywhere}.mobile{display:none}aside.hide{display:none}.demo{font-size:11px;padding:4px 7px;border:1px solid #ffffff33;border-radius:6px;color:#bdd1d9;letter-spacing:0}#list{position:relative}.spacer{min-height:26px}.muted{color:#6b7786}.taskrow{display:block;text-align:left;width:100%;margin-bottom:10px}.taskrow b{display:block;margin:7px 0}
@media(max-width:1060px){nav{width:195px}aside{width:280px}#feed{padding:17px}.compose{margin:0 15px 12px}}
@media(max-width:930px){aside{position:fixed;right:0;top:0;bottom:0;z-index:3;width:min(350px,100%);box-shadow:-10px 0 50px #13243820}aside:not(.show){display:none}}
@media(max-width:690px){nav{display:none;position:fixed;inset:0 auto 0 0;width:240px;z-index:4;box-shadow:0 0 0 100vw #13243866}nav.show{display:flex}.mobile{display:inline-flex}header{height:62px;padding:0 10px;gap:4px}header .sub,.desktop{display:none}article{gap:9px}.av{width:31px;height:31px}#feed{padding:15px 12px}.compose{margin:0 10px 10px}.card{padding:11px}h1{font-size:16px}.hint{font-size:11px}}
nav .create{background:#224c48;color:#acffe0;margin:5px 0}.a6{background:#ffeac6;color:#975317}.field{display:block;margin-top:12px;font-weight:600}.field input,select{border:1px solid #cfd9dc;background:white;border-radius:8px;padding:9px;font:inherit;color:inherit}.field input{width:100%;margin-top:6px;font-weight:400}.field textarea{font-weight:400}.steps{display:flex;justify-content:space-between;margin:14px 0 22px;color:#667582;font-size:12px}.steps span{padding:7px 2px;border-bottom:3px solid #ebefef}.steps .here{border-color:#078165;color:#087b61;font-weight:bold}.tool{display:flex;align-items:center;gap:8px;border-bottom:1px solid #e5eaed;padding:10px 0}.tool select{margin-left:auto;font-size:13px}.tool input{accent-color:#087b61;width:17px;height:17px}#err{color:#b53932;margin:14px 0}dialog p{margin:10px 0}dialog{overflow-wrap:anywhere}.agentline{display:flex}.agentline button:first-child{flex:1;min-width:0;overflow-wrap:anywhere}.agentline button:last-child{padding:4px}.agentline{flex:none}nav button{overflow-wrap:anywhere}.brand{font-size:18px}@media(max-width:690px){.agentBtn{font-size:0;gap:0}header button{padding:6px}.tool select{max-width:55%}}
.rolebox{padding:8px;background:#203546;border-radius:10px;margin:0 0 10px}.rolebox small,.group{color:#9bbac9}.rolebox select{width:100%;background:#142331;color:white;border:1px solid #456071;padding:6px}.rolebox button{font-size:12px;padding:7px 0 0}.group{padding:6px 12px 2px;font-size:11px;letter-spacing:1px;text-transform:uppercase}.field select{display:block;width:100%;margin-top:6px;font-weight:400}nav label{margin-top:12px}nav button{padding:6px 10px}.brand{margin-bottom:8px;height:59px}nav .agentline button:first-child{font-size:13px}#modal{max-height:94dvh}
.dmTitle{display:flex;align-items:center;color:#a6bdcc;font-size:11px;text-transform:uppercase;font-weight:600;letter-spacing:1px;padding-left:12px;margin-top:10px}.dmTitle button{font-size:18px;padding:2px 7px}.count{background:#86ebcb;color:#10382e;padding:1px 6px;border-radius:10px;font-size:11px}.trim{white-space:nowrap;text-overflow:ellipsis;overflow:hidden}.privateBtn{color:#9ff2d9;background:#234945;margin:10px 0 4px}.privateNote{padding:20px;margin:0 auto 24px;max-width:480px;border-radius:14px;background:#f1f7f6;text-align:center}.privateNote p{margin:6px 0;color:#506775;font-size:13px}.dmFile{display:inline-flex;cursor:pointer;color:#087b61;padding:5px 9px}.dmFile input{display:none}main.human .box button:not(.primary),main.human header .primary,main.human .agentBtn,main.direct .box button[title],main:not(.human) .dmFile{display:none}main.direct h1{overflow-wrap:anywhere;font-size:16px}main.direct header>div{min-width:0}main.direct header{height:auto;min-height:72px}nav{scrollbar-width:thin}nav .privateBtn{flex:none}.agentline button{min-width:0}nav .rolebox{flex:none}main.human header .outline:not(.agentBtn){display:none}@media(max-width:690px){main.direct header .outline{display:none}main.direct header{min-height:62px}}
</style>
<div id=app><nav id=nav></nav><main id=main><header id=head></header><div id=feed></div><div class=compose><div class=box><textarea id=input aria-label="Message"></textarea><div class=row><label class=dmFile>＋ Attach<input type=file onchange="attach(this)"></label><button class=outline onclick="assign()">＋ Delegate task</button><button onclick="pick()" title="Mention agent">@</button><button class="primary push" onclick="send()" aria-label="Send message">Send ➤</button></div></div><div class=hint id=note>Demo workspace · Use Preview as in the sidebar to compare roles</div></div></main><aside id=side><header><h2 id=title>Task details</h2><button class=push onclick="closeSide()" aria-label="Close panel">✕</button></header><div id=details></div></aside></div><dialog id=modal></dialog>
<script>
const $=id=>document.getElementById(id),esc=s=>String(s).replaceAll('&','&amp;').replaceAll('<','&lt;').replaceAll('>','&gt;')
const names=['LitosCoder','LitosTester','LitosResearch','Nitin Sharma','Sumit Gaur','Sachin'],roles=['Propose code changes','Verify a build or patch','Compare options and summarize'],examples=['Fix the Excel export failure for 100,000 records','Test the Excel export with 200,000 records','Compare CSV and Excel for large reports'],rooms=['erpplus','general','product','Sumit Gaur','Sachin'],desc=['Development, testing and releases','Team announcements','Product planning','Direct message','Direct message']
const icon=d=>'<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round"><path d="'+d+'"/></svg>'
function person(j){return '<span class="av a3">'+people[j].split(' ').map(x=>x[0]).join('')+'</span>'}
function av(i){return '<span class="av a'+(i>=6?6:i)+'">'+(i<3||i>=6?icon('M12 7V4m-1 0h2M6 7h12q3 0 3 3v7q0 3-3 3H6q-3 0-3-3v-7q0-3 3-3M8 12v2m8-2v2M10 17h4M1 12v3m22-3v3'):['NS','SG','S'][i-3])+'</span>'}
let room=0,active=0,view='detail',chosen=0,drafts={},tasks=[{agent:0,room:0,text:examples[0],phase:2,sample:true}],messages=[[[4,'The ItemMaster export fails at 100,000 rows. CSV still works.','10:02 AM'],[5,'I reproduced it on staging. Smaller Excel files export fine.','10:04 AM'],[3,'@LitosCoder Please investigate the Excel export failure and prepare a fix.','10:06 AM'],[0,'I found a memory spike while building the workbook. The proposed fix writes rows in batches.', '10:08 AM',0]],[[4,'Welcome to Litos Chat! Try assigning a task with @LitosCoder.','9:30 AM']],[[5,'Could we compare export formats for large reports?','9:45 AM']],[[4,'I can review the export changes today.','9:55 AM']],[[5,'The staging dataset is ready.','9:58 AM']]]
const toolsList=['Channel history','Project files','Web search','PostgreSQL','Run tests']
const modes=[['Off','Read'],['Off','Read','Propose edits'],['Off','Search'],['Off','Read only'],['Off','Run in sandbox']]
const profiles=[]
let draft,editing
function install(p){
 let i=profiles.length+6;profiles.push(p);names[i]=p.name;roles[i]=esc(p.role);examples[i]=p.example||'Summarize the key points and suggest next steps.'
}
const titles=['Owner','Admin','Channel manager','Member','Guest'],people=['Nitin Sharma','Asha','Sumit Gaur','Sachin','Visitor'],scopes=['Personal','Channel','Workspace']
let who=0,policy={personal:true,manager:true,member:false,guest:false,review:true,keys:true,cap:25},requests=[]
const admin=()=>who<2,canRun=()=>who!==4||policy.guest,manage=r=>admin()||who===2&&policy.manager&&r===0||who===3&&policy.member&&r<3
const create=s=>admin()||who!==4&&(s===0?policy.personal:s===1&&manage(0))
const limits=()=>admin()?[1,2,1,1,1]:who===2?[1,2,1,1,0]:who===3?[1,1,1,0,0]:[0,0,0,0,0]
const mine=p=>p.owner===who,show=p=>p.scope===0?mine(p):p.scope===2||p.channels.includes(room)||admin()||mine(p)
const edit=p=>p.scope===0?mine(p)&&create(0):admin()||p.scope===1&&p.channels.every(manage)&&(who===2||mine(p))&&create(1)
const conversations={},readAt={},draftMap={}
function dmOK(a,b){return a!==b&&(![a,b].includes(4)||policy.guestDM&&[a,b].every(i=>[0,1,2,3,4].includes(i)))}
function privateOK(i){let p=profiles[i-6];return canRun()&&(i<3||p&&(p.scope===2||p.scope===0&&mine(p)||p.scope===1&&p.channels.some(r=>r<3)))}
function canSee(r){let c=conversations[r];return r<3||!!c&&c.ids.includes(who)&&(c.ai!=null?privateOK(c.ai):c.ids.every(x=>x===who||dmOK(who,x)))}
const visible=t=>canSee(t.room)
function register(ids,ai=null,r=rooms.length){
 let c={ids:[...ids].sort(),ai};conversations[r]=c;messages[r]??=[];rooms[r]=ai!=null?names[ai]:ids.map(i=>people[i]).join(', ');desc[r]=ai!=null?'Private AI chat · Only you and '+names[ai]:ids.length>2?'Private group · '+ids.length+' participants':'Private conversation · Only you and this teammate'
 return r
}
register([0,2],null,3);register([0,3],null,4)
for(let i=0;i<5;i++)for(let j=i+1;j<5;j++)if(i!==0||![2,3].includes(j))register([i,j])
function roomTitle(r){const c=conversations[r];return c&&c.ai==null?c.ids.filter(j=>j!==who).map(j=>people[j]).join(', '):rooms[r]}
function privateRoom(ai){let k=Object.keys(conversations).find(r=>conversations[r].ai===ai&&conversations[r].ids[0]===who);return k==null?register([who],ai):+k}
function talk(i){if(!privateOK(i))return deny();$('modal').close();go(privateRoom(i));$('input').focus()}
function unread(r){let n=messages[r].length-(readAt[who+':'+r]||0);return n>0&&room!==+r?'<span class="push count">'+n+'</span>':''}
function directList(){
 let html='<div class=dmTitle>Direct messages '+(who!==4||policy.guestDM?'<button class=push onclick="newDM()" aria-label="New direct message">＋</button>':'')+'</div>'
 let list=Object.keys(conversations).map(Number).filter(r=>canSee(r)&&conversations[r].ai==null)
 return html+(list.length?list.map(r=>{let ids=conversations[r].ids.filter(x=>x!==who);return '<button class="'+(r===room?'active':'')+'" onclick="go('+r+')">'+(ids.length===1?person(ids[0]):'<span class=av>'+ids.length+'</span>')+'<span class=trim>'+roomTitle(r)+'</span>'+unread(r)+'</button>'}).join(''):'<small>Guest messaging disabled</small>')+
 (canRun()?'<button class=privateBtn onclick="agentPicker()">✧ Private AI chat</button>':'')+
 Object.keys(conversations).filter(r=>canSee(r)&&conversations[r].ai!=null).map(r=>'<button class="'+(+r===room?'active':'')+'" onclick="go('+r+')">'+av(conversations[r].ai)+rooms[r]+unread(r)+'</button>').join('')
}
function newDM(){popup('New direct message','<p>Select one teammate or several for a private group.</p>'+people.map((v,i)=>dmOK(who,i)&&(who!==4&&i!==4||policy.guestDM)?'<label class=tool><input class=peer type=checkbox value="'+i+'">'+person(i)+v+'</label>':'').join('')+'<div id=err></div><button class="wide primary" onclick="startDM()">Open conversation →</button>')}
function startDM(){let ids=[who,...Array.from(document.querySelectorAll('.peer:checked'),e=>+e.value)].sort()
 if(ids.length<2||ids.length>2&&ids.includes(4))return $('err').textContent='Choose a teammate. Guests can only use one-to-one messages.'
 let key=Object.keys(conversations).find(r=>conversations[r].ai==null&&conversations[r].ids.join()===ids.join())
 $('modal').close();go(key==null?register(ids):+key)}
function agentPicker(){popup('Private AI chat','<p>Choose an agent. Each chat has its own history. Nothing is posted in a channel.</p>'+roles.map((v,i)=>privateOK(i)?'<button class=choice onclick="talk('+i+')">'+av(i)+'<span>'+names[i]+'<small>'+v+'</small></span><small class=push>'+scopes[profiles[i-6]?.scope??2]+'</small></button>':'').join(''))}
function privateReply(i,v){
 const r=room,history=messages[r],prev=history.filter(x=>x[4]===who).at(-1)
 history.push([3,v,clock(),null,who])
 let answer=i===0?'For the export issue, stream rows in batches and compare peak memory before and after.':i===1?'I suggest testing 10,000, 100,000 and 200,000 rows, checking headers and totals.':i===2?'CSV works well for raw data. Streaming XLSX preserves formatting for large reports.':'I can help with '+(profiles[i-6]?.role||'your request')+'. What outcome would you like?'
 if(/previous|last message|remember/i.test(v))answer=prev?'Your previous message here was “'+prev[1]+'”':'There are no earlier messages from you in this chat.'
 else if(/^(hello|hi|hey)\b/i.test(v))answer='Hi '+people[who]+'! What would you like to work on privately?'
 history.push([i,answer,clock()]);render(true)
}
function persist(){try{localStorage.setItem('litosRoles3',JSON.stringify({profiles,policy,requests}));return true}catch{return false}}
try{let data=JSON.parse(localStorage.getItem('litosRoles3'));if(data){Object.assign(policy,data.policy);requests=data.requests}
for(let p of data?.profiles||JSON.parse(localStorage.getItem('litosCustomV1')||'[]'))if(/^[a-z][a-z0-9_]{1,19}$/i.test(p.name))install({owner:0,scope:1,...p})}catch{}
function seed(name,scope,owner,role,channels){if(!names.includes(name))install({name,scope,owner,role,channels,tools:[1,0,0,0,0],ask:true,instructions:'Summarize updates and list action items.',example:'Summarize recent updates.'})}
seed('MyAssistant',0,0,'Private assistant',[])
seed('ERPHelper',1,2,'ERP project assistant',[0])
seed('MyNotes',0,3,'Private notes',[])
function allowed(i,r=room){if(r>=3)return canSee(r)&&conversations[r].ai===i;if(i<3)return true;let p=profiles[i-6];return !!p&&(p.scope===2||p.scope===1&&p.channels.includes(r))}
function deny(s='Your role cannot perform this action.'){popup('Access restricted','<p>'+s+'</p><button class="wide outline" onclick="settings()">View permissions</button>')}
function swap(v){$('modal').close();drafts[room]=$('input').value;draftMap[who]=drafts;who=+v;drafts=draftMap[who]||{};$('input').value='';room=0;$('input').value=drafts[0]||'';active=0;view='list';closeSide();$('nav').classList.remove('show');render()}
function roleBox(){return `<div class=rolebox><small>Preview as</small><select aria-label="Preview as" onchange="swap(this.value)">${titles.map((v,j)=>'<option value="'+j+'" '+(who===j?'selected':'')+'>'+v+'</option>').join('')}</select><button onclick="settings()">⚙ Agent permissions ${admin()&&requests.length?'('+requests.length+')':''}</button></div>`}
function settings(){
 let opts={guestDM:'Guests may DM shared-channel teammates',personal:'Allow personal agents for non-admins',manager:'Managers can create channel agents',member:'Members can manage their channel agents',guest:'Guests can delegate',review:'Require admin review for personal sharing',keys:'Allow personal API keys'}
 popup('Agent permissions',`<p><b>${titles[who]}</b> · ${people[who]}${who===2?' · Manages #erpplus only':''}</p><div class=card>Create · ${scopes.filter((s,i)=>create(i)).join(', ')||'None'}<br>Delegate · ${canRun()?'Allowed':'Disabled'}<br>Keys · ${admin()?'Workspace':policy.keys&&who!==4?'Own only':'Disabled'}<br>Tools · ${toolsList.filter((v,i)=>limits()[i]).join(', ')||'None'}</div>
 ${admin()?requests.map((q,j)=>'<div class=card>'+people[q.owner]+' requests @'+q.name+' in #'+rooms[q.target]+'<p>'+esc(q.role)+' · '+esc(q.instructions)+'</p>'+access(q)+'<div class=row><button class=primary onclick="decide('+j+',true)">Approve</button><button onclick="decide('+j+',false)">Decline</button></div></div>').join(''):''}
 <p class=muted>Workspace policy · ${admin()?'Applies immediately':'Only owners and admins can edit'}</p>${Object.entries(opts).map(([k,v])=>`<label class=tool><input type=checkbox ${policy[k]?'checked':''} ${admin()?'':'disabled'} onchange="updatePolicy('${k}',this.checked)">${v}</label>`).join('')}
 <label class=field>Monthly workspace limit (USD)<input type=number min=1 max=10000 value="${policy.cap}" ${admin()?'':'disabled'} onchange="updatePolicy('cap',Math.min(10000,Math.max(1,+this.value)))"></label><p class=hint>Demo only. No keys collected or billing performed.</p><button class="wide primary" onclick="document.querySelector('dialog').close()">Done</button>`)
}
function updatePolicy(k,v){if(admin()){policy[k]=v;if(!canSee(room))go(0);persist();render();settings()}}
function share(i){let p=profiles[i-6];if(!mine(p)||p.scope!==0||who===4)return deny()
 popup('Share a channel copy',`<p>Share @${p.name}’s role, instructions and permitted tools. Private messages, memory and keys stay separate.</p><label class=field>Destination<select id=dest>${rooms.slice(0,3).map((r,j)=>'<option value="'+j+'">#'+r+'</option>').join('')}</select></label><button class="primary wide" onclick="requestCopy(${i})">Continue →</button>`)}
function requestCopy(i){let p=profiles[i-6],target=+$('dest').value
 if(!mine(p)||p.scope!==0||!create(0))return deny()
 let q={...p,name:p.name.slice(0,13)+'Team'+target,scope:1,channels:[target],target,ask:true}
 if(names.includes(q.name)||requests.some(x=>x.name===q.name))return deny('A copy already exists or is awaiting review.')
 let pending=!admin()&&(policy.review||!manage(target))
 if(pending)requests.push(q);else install(q)
 persist();render();popup(pending?'Awaiting approval':'Channel copy created','<p>@'+q.name+' · #'+rooms[target]+'</p>'+(pending?'<p>Switch to Owner or Admin and open Agent permissions to review.</p>':''))}
function decide(j,yes){if(!admin())return;let q=requests.splice(j,1)[0];if(yes&&!names.includes(q.name))install(q);persist();render();settings()}
function directory(){return '<label>AI agents</label>'+(scopes.some((v,j)=>create(j))?'<button class=create onclick="setup()">＋ Create agent</button>':'<small>Creation restricted</small>')+scopes.map((s,j)=>{
 let items=roles.map((r,i)=>{let p=profiles[i-6];if(i<3?j!==2:p.scope!==j||!show(p))return ''
 return `<div class=agentline><button onclick="useAgent(${i})">${av(i)}${names[i]}</button>${p&&edit(p)?'<button aria-label="Edit '+p.name+'" onclick="setup('+i+')">⚙</button>':''}</div>`}).join('')
 return items?'<small class=group>'+s+'</small>'+items:''}).join('')}
function useAgent(i){if(!canRun())return deny();if(room>=3&&privateOK(i))return talk(i);let p=profiles[i-6];if(p?.scope===0&&mine(p))return talk(i);else if(!allowed(i)){if(p?.scope===1&&p.channels.length)go(p.channels[0]);else if(p?.scope===1)return setup(i);else go(0)}assign(i)}
function scopeChoice(){return '<label class=field>Visibility<select id=scope '+(editing>=0?'disabled':'')+' onchange="draft.scope=+this.value">'+scopes.map((s,i)=>'<option value="'+i+'" '+(draft.scope===i?'selected':'')+' '+(create(i)?'':'disabled')+'>'+s+' · '+['Only me','Selected channels','All workspace members'][i]+'</option>').join('')+'</select></label>'+(editing>=0&&draft.scope===0?'<button class=link onclick="share('+editing+')">Share a channel copy →</button>':'')}
function setup(i=-1){
 if(i>=0?!profiles[i-6]||!edit(profiles[i-6]):!scopes.some((s,j)=>create(j)))return deny();editing=i;draft=i<0?{owner:who,scope:create(1)&&room<3&&manage(room)?1:create(0)?0:1,name:'',role:'',instructions:'',tools:[1,0,0,0,0],channels:room<3&&manage(room)?[room]:[],ask:true,example:''}:structuredClone(profiles[i-6])
 $('nav').classList.remove('show');stage(0)
}
function template(){
 draft={...draft,name:'LitosDBA',role:'Database analyst',instructions:'Review slow queries, explain likely causes and suggest safe improvements. Never modify production data.',tools:[1,0,0,1,0],example:'Review the slow ItemMaster query and suggest improvements.'};stage(0)
}
function stage(n){draft.tools=draft.tools.map((v,j)=>Math.min(v,limits()[j]));
 let p=draft
 popup(editing<0?'Create agent':'Edit '+p.name,`<div class="steps">${['Profile','Tools & access','Channels'].map((v,i)=>'<span class="'+(i===n?'here':'')+'">'+(i+1)+' '+v+'</span>').join('')}</div>`+
 (n===0?`<div class=row>${av(6)}<b>Agent profile</b>${editing<0?'<button class="link push" onclick="template()">Use DBA example</button>':''}</div>
 ${scopeChoice()}<label class=field>Agent name<input id=an maxlength=20 placeholder="e.g. LitosDBA" ${editing>=0?'readonly':''}></label><small>Use 2–20 letters, digits or underscores. Start with a letter.</small>
 <label class=field>Role<input id=ar maxlength=52 placeholder="Database analyst"></label>
 <label class=field>Instructions<textarea id=ai maxlength=1200 placeholder="What should this agent do?"></textarea></label>`:
 n===1?`<b>What can @${p.name} use?</b><p class=muted>Unavailable options are restricted for your role.</p>${toolsList.map((v,i)=>`<label class=tool>${v}<select aria-label="${v}" onchange="draft.tools[${i}]=+this.value">${modes[i].map((x,j)=>'<option value="'+j+'" '+(j>limits()[i]?'disabled ':'')+(p.tools[i]===j?'selected':'')+'>'+x+'</option>').join('')}</select></label>`).join('')}
 <label class=tool><input type=checkbox ${p.ask?'checked':''} onchange="draft.ask=this.checked">Ask before each tool run</label><small>Edits always need review. Database writes are unavailable.</small>`:
 `<div class=row>${av(6)}<b>@${p.name}</b> · ${esc(p.role)}</div><p class=muted>${p.scope===0?'Personal · Only you in your private chat':p.scope===2?'Workspace · Available in all workspace channels':'Channel · Select where this agent can work'}</p>${p.scope===1?rooms.slice(0,3).map((v,i)=>`<label class=tool><input type=checkbox ${manage(i)?'':'disabled'} ${p.channels.includes(i)?'checked':''} onchange="draft.channels=this.checked?[...draft.channels,${i}]:draft.channels.filter(x=>x!==${i})"># ${v}</label>`).join(''):''}<div class=card><b>Access summary</b><p>${access(p)}</p><small>${p.ask?'Approval before each run':'Automatic within limits · Edits require review'}</small></div><small>Visibility never grants access to private conversations.</small>`)+
 `<div id=err role=alert></div><div class=row>${n?'<button class=outline onclick="stage('+(n-1)+')">Back</button>':''}<button class="primary push" onclick="nextStep(${n})">${n===2?(editing<0?'Create agent':'Save changes'):'Continue →'}</button></div><div class=hint>Demo only · Saved in this browser · No live connections</div>`)
 if(n===0){$('an').value=p.name;$('ar').value=p.role;$('ai').value=p.instructions}
 $('modal').scrollTop=0
}
function access(p){return p.tools.map((x,i)=>x?toolsList[i]+' · '+modes[i][x]:'').filter(Boolean).join('<br>')||'Message only · No tools'}
function nextStep(n){
 let p=draft
 if(!n){
 p.name=$('an').value.trim();p.role=$('ar').value.trim();p.instructions=$('ai').value.trim()
 if(!/^[a-z][a-z0-9_]{1,19}$/i.test(p.name)||names.some((x,i)=>i!==editing&&x.toLowerCase()===p.name.toLowerCase()))return $('err').textContent='Choose a valid, unique agent name.'
 if(requests.some(q=>q.name.toLowerCase()===p.name.toLowerCase()))return $('err').textContent='This name is pending review.';if(!p.role||!p.instructions)return $('err').textContent='Enter a role and instructions.'
 }
 if(!create(p.scope))return deny()
 if(n<2)return stage(n+1)
 if(p.scope===1&&(!p.channels.length||!p.channels.every(manage)))return $('err').textContent='Choose at least one channel you can manage.'
 if(p.scope!==1)p.channels=p.scope===2?[0,1,2]:[]
 if(p.tools.some((v,j)=>v>limits()[j]))return deny()
 let i=editing<0?6+profiles.length:editing,old=profiles[i-6]?.channels||[]
 if(editing<0)install(p);else{profiles[i-6]=p;roles[i]=esc(p.role)}
 let saved=persist()
 for(let r=0;r<3;r++)if(old.includes(r)!==p.channels.includes(r))messages[r].push([3,(p.channels.includes(r)?'Added @':'Removed @')+p.name+(p.channels.includes(r)?' to ':' from ')+'#'+rooms[r]+'.',clock(),null,who])
 let r=p.scope===0?privateRoom(i):p.channels.includes(room)?room:p.channels[0];if(r!=null)go(r);render(true)
 popup(editing<0?'Agent created':'Changes saved',`<p><b>@${p.name}</b> ${p.scope===0?'is ready in your personal chat':p.channels.length?'is available in '+p.channels.map(x=>'#'+rooms[x]).join(', '):'is currently unassigned'}.</p><div class=card>${access(p)}</div>${!saved?'<p>Session only. Browser storage unavailable.</p>':''}${r!=null?'<button class="primary wide" onclick="assign('+i+')">Delegate to '+p.name+' →</button>':''}<button class="outline wide" onclick="setup(${i})">Edit tools & channels</button>`)
}
function channelAgents(){
 popup('Agents in '+rooms[room],roles.map((r,i)=>!allowed(i)?'':'<button class=choice onclick="useAgent('+i+')">'+av(i)+names[i]+'<small class=push>'+scopes[profiles[i-6]?.scope??2]+'</small></button>').join('')+(manage(room)?'<button class="primary wide" onclick="setup()">＋ Create channel agent</button>':'<p>Channel management restricted.</p>'))
}
function customRun(a,text){
 let p=profiles[a-6];if(!allowed(a)||!canRun())return deny()
 let req=/query|sql|database/i.test(text)?3:/web|search online/i.test(text)?2:/run tests/i.test(text)?4:/file|edit/i.test(text)?1:/history/i.test(text)?0:-1
 if(/delete from|drop table|update database/i.test(text)||req>=0&&!p.tools[req]||/edit files/i.test(text)&&p.tools[1]<2)return popup('Permission denied','<p>This request exceeds the agent’s simulated permissions. No task was started.</p><button class="wide outline" onclick="setup('+a+')">Edit permissions</button>')
 let tool=req>=0?req:p.tools.findIndex((v,k)=>v&&limits()[k]);if(tool>=0&&p.tools[tool]>limits()[tool])return deny('Your role does not allow this tool.')
 let run=()=>{if(!allowed(a))return; $('modal').close();let i=launch(a,text);tasks[i].used=tool<0?'Message only':toolsList[tool]+' · '+modes[tool][p.tools[tool]];render(true)}
 if(tool>=0&&(p.ask||tool===1&&p.tools[1]===2)){popup('Approve tool use','<p>@'+p.name+' in '+rooms[room]+'</p><div class=card><b>'+toolsList[tool]+' · '+modes[tool][p.tools[tool]]+'</b><p>'+esc(text)+'</p></div><button id=once class="wide primary">Allow once</button><button class="wide outline" onclick="document.querySelector(\'dialog\').close()">Deny</button><small>Simulation only. No external action will occur.</small>');$('once').onclick=run}else run()
}

const clock=()=>new Date().toLocaleTimeString('en-US',{hour:'numeric',minute:'2-digit'}),status=t=>'<span class="status '+['running','running','review','','cancel'][t.phase]+'">'+['Assigned','In progress','Needs review',t.agent===0?'Approved':'Completed','Cancelled'][t.phase]+'</span>',id=i=>'LT-'+(1024+i)
function bars(){
$('nav').innerHTML='<div class=brand><svg viewBox="0 0 32 32"><path fill="#54e2bc" d="M3 3h10v16h16v10H8a5 5 0 0 1-5-5Z"/><path fill="#e5fff8" d="M22 1l2.6 6.4L31 10l-6.4 2.6L22 19l-2.6-6.4L13 10l6.4-2.6Z"/></svg>Litos Chat <span class="push demo">Demo</span><button class=mobile onclick="navToggle()">✕</button></div>'+roleBox()+'<button onclick="allTasks()">'+icon('M4 4h16v16H4zM8 12l3 3 5-6')+'My tasks <span class=push>'+tasks.filter(visible).length+'</span></button><label>Channels</label>'+rooms.slice(0,3).map((r,i)=>(i===3?'<label>Direct messages</label>':'')+'<button class="'+(room===i?'active':'')+'" onclick="go('+i+')">'+(i<3?icon('M10 3L6 21M18 3l-4 18M4 9h17M3 15h17'):av(i+1))+r+'</button>').join('')+directList()+directory()+'<div class=spacer></div><div class=user>'+person(who)+'<div>'+people[who]+'<small>'+titles[who]+'</small></div><button class=push title="Reset demo" onclick="location.reload()">↻</button></div>'
$('head').innerHTML='<button class=mobile onclick="navToggle()">☰</button><div><h1>'+(room<3?'# ':'')+roomTitle(room)+'</h1><div class=sub>'+desc[room]+'</div></div><span class=push></span>'+(room<3?'<button class="outline agentBtn" aria-label="Channel agents" onclick="channelAgents()">'+icon('M12 7V4M6 7h12q3 0 3 3v7q0 3-3 3H6q-3 0-3-3v-7q0-3 3-3M8 12v2m8-2v2')+' Agents</button>':'')+'<button class="outline" onclick="allTasks()">Tasks '+tasks.filter(t=>t.room===room).length+'</button><button class=primary onclick="assign()">＋ Delegate</button>'
$('input').placeholder='Message '+(room<3?'#':'')+rooms[room]+' or @mention an agent'
}
function render(scroll=false){if(!canSee(room))room=0;readAt[who+':'+room]=messages[room].length;bars();$('input').placeholder=canRun()?$('input').placeholder:'Guest · Chat only';let f=$('feed'),old=f.scrollTop,c=conversations[room];$('main').className=c?(c.ai==null?'direct human':'direct'):'';if(c)$('input').placeholder='Message '+roomTitle(room);$('note').textContent=c?(c.ai==null?'Private · Only participants see this conversation · AI is off':'Private · Simulated replies · Delegate for a task'):'Demo workspace · Use Preview as to compare roles';f.innerHTML='<div class=date>Today</div>'+(c?'<div class=privateNote><b>'+roomTitle(room)+'</b><p>'+desc[room]+'</p>'+(c.ai!=null?'<button class=outline onclick="remember()">What was my previous message?</button>':'<small>Switch roles to read and reply as the other participant.</small>')+'</div>':'')+messages[room].map(([a,m,time,i,actor])=>'<article>'+(actor!=null?person(actor):av(a))+'<div><b>'+(actor!=null?people[actor]:names[a])+'</b>'+(a<3||a>=6?'<span class=tag>AI</span>':'')+'<time>'+time+'</time><p>'+esc(m).replace(/@[A-Za-z0-9_]+/g,'<span class=mention>$&</span>')+'</p>'+(i!=null?card(i):room<3&&a>=3&&a<6?'<button class=link onclick="fromMsg('+messages[room].findIndex(x=>x[1]===m)+')">Delegate ↗</button>':'')+'</div></article>').join('');f.scrollTop=scroll?f.scrollHeight:old;panel()}
function card(i){let t=tasks[i];return '<div class=card><div class=row>'+icon('M4 5h16v14H4zM10 9l-3 3 3 3m4-6 3 3-3 3')+id(i)+'<span class=push>'+status(t)+'</span></div><h3>'+esc(t.text)+'</h3>'+(t.phase<2?'<div class=track><div style="width:'+(t.phase?65:20)+'%"></div></div>':t.phase!==4?'<small>'+summary(t)+'</small><br>':'')+'<button class=link onclick="openTask('+i+')">'+(t.phase===2?'Review proposal':'View task')+' →</button></div>'}
function summary(t){if(t.agent>=6)return 'Simulated run · '+t.used;return t.sample?['2 files changed · 12 checks passed','3 of 3 export checks passed','CSV uses less memory. Excel preserves formatting.'][t.agent]:['Sample proposal ready for review','Simulated verification complete','Sample research outline ready'][t.agent]}
function navToggle(){$('nav').classList.toggle('show')}
function go(i){if(!canSee(i))return deny();drafts[room]=$('input').value;room=i;$('input').value=drafts[i]||'';$('nav').classList.remove('show');view='list';closeSide();render(true)}
function closeSide(){$('side').className='hide'}
function allTasks(){view='list';$('nav').classList.remove('show');$('side').className='show';panel()}
function openTask(i){if(!visible(tasks[i]))return deny();if(room!==tasks[i].room)go(tasks[i].room);active=i;view='detail';$('side').className='show';panel()}
function panel(){let t=tasks[active],a=t.agent,n=t.phase,d=$('details');$('title').textContent=view==='list'?'My tasks':'Task details'
if(view==='list'){d.innerHTML='<small>All conversations · '+tasks.filter(visible).length+' tasks</small>'+tasks.map((x,i)=>!visible(x)?'':'<button class="card taskrow" onclick="openTask('+i+')">'+id(i)+' · '+rooms[x.room]+'<b>'+esc(x.text)+'</b>'+status(x)+'</button>').reverse().join('');return}
let steps=['Task assigned', ['Inspect code','Run test cases','Compare options'][a]||'Check tool access',a===0?'Review proposal':'Deliver result',a===0?'Approve changes':'Completed']
d.innerHTML='<div class=row><small>'+id(active)+'</small><span class=push>'+status(t)+'</span></div><h2>'+esc(t.text)+'</h2><div class=meta><small>Assigned to</small><div class=row>'+av(a)+names[a]+'</div><small>Requested by</small><span>'+people[t.by??0]+'</span><small>Conversation</small><span>'+(t.room<3?'# ':'')+rooms[t.room]+'</span></div><h3 style="margin-bottom:16px">Activity</h3>'+steps.map((s,i)=>'<div class=step><span class="dot '+(n===4?'':i<n||n===3?'done':i===n?'current':'')+'">'+(n!==4&&(i<n||n===3)?'✓':'')+'</span>'+s+'</div>').join('')+(n===2&&t.room>=3?'<p>Private proposal · No changes applied. Review stays private.</p>':n===2&&!admin()?'<p>Owner or admin review required.</p>':n<2?'<button class="outline wide" onclick="change(4)">Cancel task</button>':n===2?'<button class="primary wide" onclick="review()">Review proposal →</button><button class="wide muted" onclick="change(4)">Reject proposal</button>':n===3?(a===0?(t.child!=null?'<button class="primary wide" onclick="openTask('+t.child+')">View test results →</button>':'<button class="primary wide" onclick="handoff()">Send to LitosTester →</button>'):'<div class=card>'+result(t)+'</div>'):'<p>No changes applied.</p>')+'<button class="wide outline" onclick="assign('+a+')">New task for '+names[a]+'</button><p>Simulation only · No live tools connected.</p>'}
function result(t){if(t.agent>=6)return '<b>'+t.used+'</b><p>'+(t.used.startsWith('PostgreSQL')?'Demo finding · Check the ItemMaster query plan for a full table scan. No data was changed.':'Simulation completed within the selected access limits. No live tools ran.')+'</p>';return t.sample?[summary(t),'✓ 10,000 rows<br>✓ 100,000 rows<br>✓ 200,000 rows<br><br>All row counts match. No missing headers.',summary(t)+' Use CSV for raw data and streaming XLSX for formatted reports.'][t.agent]:'Demo result for “'+esc(t.text)+'”. '+['A review step has been prepared.','Example checks passed. No tests actually ran.','Compare the options by cost, reliability and effort. No live sources queried.'][t.agent]}
function popup(title,html){$('modal').innerHTML='<div class=row><h2>'+title+'</h2><button class=push onclick="this.closest(\'dialog\').close()">✕</button></div>'+html;if(!$('modal').open)$('modal').showModal()}
function pick(){if(!canRun())return deny();popup('Mention an agent',roles.map((r,i)=>!allowed(i)?'':'<button class=choice onclick="mention('+i+')">'+av(i)+names[i]+'</button>').join(''))}
function mention(i){$('modal').close();$('input').value='@'+names[i]+' '+$('input').value;$('input').focus()}
function fromMsg(i){assign(0,messages[room][i][1])}
function assign(i=0,text=$('input').value.trim()||examples[i]){if(!canRun())return deny('Guests can read channels. An administrator can enable delegation.');if(!allowed(i)&&i===0&&room>=3){i=roles.findIndex((v,k)=>v&&allowed(k));text=$('input').value.trim()||examples[i]}if(!allowed(i))return deny('This agent is unavailable here. Select its name in the sidebar to open its permitted conversation.');chosen=i;$('nav').classList.remove('show');popup('Delegate a task','<p class=muted>In '+rooms[room]+' · Select an AI teammate</p>'+roles.map((r,j)=>!allowed(j)?'':'<button class="choice '+(i===j?'selected':'')+'" onclick="switchTo('+j+')">'+av(j)+'<span>'+names[j]+'<small>'+r+'</small></span>'+(i===j?'<span class=push>✓</span>':'')+'</button>').join('')+'<textarea aria-label="Task instructions" id=work maxlength=600>'+esc(text)+'</textarea><button class="primary wide" onclick="submitTask()">Assign to '+names[i]+' →</button><p class=hint>Simulated run · No repository or API access</p>')}
function switchTo(i){let v=$('work').value;assign(i,examples.includes(v)?examples[i]:v)}
function submitTask(){if(!allowed(chosen)||!canRun())return deny();let v=$('work').value.trim();if(!v)return $('work').focus();$('modal').close();if($('input').value.trim()===v)$('input').value='';chosen>=6?customRun(chosen,v):launch(chosen,v)}
function remember(){$('input').value='What was my previous message?';send()}
function attach(e){let file=e.files[0];if(!file||!canSee(room)||conversations[room]?.ai!=null||room<3)return;messages[room].push([3,'📎 '+file.name+' · Demo attachment, filename only',clock(),null,who]);e.value='';render(true)}
function send(){let v=$('input').value.trim();if(!v||!canSee(room))return;if(room>=3){$('input').value='';let c=conversations[room];if(c.ai!=null)return privateReply(c.ai,v);messages[room].push([3,v,clock(),null,who]);render(true);return}let a=names.findIndex((x,i)=>(i<3||i>=6)&&new RegExp('@'+x+'\\b','i').test(v));$('input').value='';if(a>=0)return assign(a,v.replace(new RegExp('@'+names[a],'i'),'').trim()||examples[a]);messages[room].push([3,v,clock(),null,who]);render(true)}
function launch(a,text,parent){let i=tasks.length,t={by:who,room,agent:a,text,phase:0,sample:examples.includes(text),parent};tasks.push(t);messages[room].push([3,'@'+names[a]+' '+text,clock(),null,who],[a,'Task accepted. '+(parent!=null?'Using the approved proposal from '+id(parent)+'.':''),clock(),i]);render(true);openTask(i);setTimeout(()=>{if(!t.phase){t.phase=1;render()}},1100);setTimeout(()=>{if(t.phase!==1)return;t.phase=a?3:2;messages[t.room].push([a,id(i)+' · '+summary(t),clock()]);render(room===t.room)},4200);return i}
function review(){if(room>=3||!admin())return deny('Only owners and admins can approve this proposal.');let t=tasks[active];popup('Review '+id(active),'<p>'+esc(t.text)+'</p>'+(t.sample?'<pre>ItemExport.cs\n− LoadAllRows()\n+ StreamBatches(2000)\n\nWorkbookWriter.cs\n− BuildInMemory(rows)\n+ WriteRowsToStream(rows)</pre><p>12 simulated checks passed. Approval creates a demo review branch.</p>':'<p>Sample plan</p><pre>1. Inspect the relevant code\n2. Prepare an isolated patch\n3. Run regression checks</pre>')+'<button class="wide primary" onclick="change(3)">Approve demo proposal</button><button class=wide onclick="change(4)">Reject</button>')}
function change(n){if(!admin()&&(tasks[active].phase===2||tasks[active].by!==who))return deny();$('modal').close();let t=tasks[active];t.phase=n;messages[t.room].push([3,id(active)+(n===3?' approved for review.':' cancelled.'),clock()]);render(true)}
function handoff(){if(room>=3||!canRun())return deny();let i=active,t=tasks[i];t.child=launch(1,t.sample?examples[1]:'Verify proposal '+id(i)+' — '+t.text,i);render(true)}
$('input').onkeydown=e=>{if(e.key==='Enter'&&!e.shiftKey&&!e.isComposing){e.preventDefault();send()}}
render()
</script></html>
```
<!-- LITOS_UI_END -->
