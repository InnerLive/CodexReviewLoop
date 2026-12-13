# Role and workflow parity

Reference **5246aaa992f3db78a675b9a32a482f31d80bd7f1**. The entries describe
the PowerShell implementation at that revision. They are inspection criteria,
not results of executing a replacement. Line numbers refer to that tree.

Sources use the file stem under `src/` with extension `.ps1`. Test locators
under `tests/` use **M** for `CodexReviewLoop.Tests.ps1`, **A** for
`ArchitectureWork.Tests.ps1`, **T** for `Reliability.Tests.ps1` and **O** for
`Operator.Tests.ps1`. See [workflow](../how-it-works.md), [configuration](../configuration.md)
and [recovery](../operations.md). Test locators identify related examples.
Some negative cases below require additional probes.

## Assignment and role calls

| ID | Trigger and purpose | Expected behavior | Counterexample to reject | Source and tests |
|---|---|---|---|---|
| R01 | First review needs a shared goal even without a task | Architect inspects branch changes, commits, code, tests and docs. Record intended outcome, sources and uncertainties, with necessary corrections in separate orders. Persist orientation before review. | Turn a defect, current implementation or acceptance claim into the goal. | Roles:893,1124 · State:730 · A158,174 · M2663 |
| R02 | Resume must preserve the assignment | Omission inherits TaskContext. A changed explicit value including empty reopens all orders, revises work, requires orientation and invalidates overall and clean evidence. Reassess prepared work when necessary. | Delete closed orders or reuse old acceptance after a change. | Loop:4972,5085 · A298,345,360,486,518 |
| R03 | Keep exceptions and non-goals visible across calls | Send complete assignment, goal, sources, uncertainties and compact open orders to Reviewer, Architect, Fixer, Critic and Lessons Learned. Filter only Fixer orders to selected IDs. ReviewClassifier gets review text without shared context. | Truncate the task, serialize snapshots in shared instructions or let task guidance suppress findings. | Roles:10,72,690 · A319 · T5190,5232,5251 · d138870 |
| R04 | Compose each call reproducibly | Load versioned Markdown, substitute original placeholders once, fail on missing values. Supply common shell guidance and role responsibilities on structured calls, plus configured gates except to classifier and Critic. Feed structured prompts on stdin. Validate closed schemas and role semantics. | Interpolate braces in user content, accept extra properties or treat malformed output as advice. | Roles:34,114,351,690 · Cli:219,1161 · M1898,2427–2488,2572,2586 · A630 |
| R05 | Preserve role memory without cross-role contamination | Separate durable Architect, Fixer, ReviewClassifier and LessonsLearned threads. Architect spans orientation, advice, assessment and completion. Fixer spans attempts and clusters. Native review starts fresh. Each new critique starts fresh. | Share one thread or resume yesterday's Reviewer. | State:11,45 · Roles:520 · M425,1521,1714,1781 · T270,2598 |
| R06 | Recover interrupted work exactly once | Save stable call identity and repository baseline before dispatch, checkpoint observed thread immediately, retain pending model and thinking. Resume matching work. Restart a threadless call only with safe evidence. Matching legacy Verifier transitions to Architect assessment. | Adopt a changed HEAD or reuse mismatched Verifier evidence. | Roles:442–686 · M2056 · T2754,3335,3401 · f3b55e7 |
| R07 | Reuse completed calls only in the same context | Match success, role, call ID, execution fingerprint, critique ID, Operator and work revisions, and repository snapshot. A stale snapshot on a clean tree prompts a fresh call. Stop on dirty mismatch. Preview Architect semantics before success and generic cache reuse. Correct invalid cached decisions in their original thread or stop if unavailable. | Accept an unknown order after restart or label an old result with new feedback. | Roles:351–439,526 · T342,382,1290,1350 · O738 |
| R08 | Protect ownership through success, failure and interruption | Reviewer and Critic restore and verify their baseline before consumption. Preserve owned dirty work, index and refs through backup. Other analysis mutations fail. Fixer owns edits, never commits or refs. Persist identity violations and refuse ordinary resume. | Accept feedback despite unverifiable cleanup or overwrite unrelated dirty work. | Roles:226,579,742 · Loop:585,791 · A537 · T526,544,755,1013,1033,1770,2032,2498 · 333d202,46fc048 |
| R09 | Separate technical recovery from a new decision | Default three CLI attempts for transient, timeout, invalid output, invalid structured output, input write or failed turn. Back off 2 then 4 seconds. Resume known thread or retry with original task when safe. Native retries stay promptless. A service safeguard is terminal at the adapter. | Count exploratory command errors as a failed final turn, accept turn.failed on exit zero or silently switch model. | Cli:978,1223 · Roles:835 · M1215,1931 · T1071,1236,1272,1601,1661 |

## Review and repair

| ID | Trigger and purpose | Expected behavior | Counterexample to reject | Source and tests |
|---|---|---|---|---|
| R10 | Review the full branch candidate | Start clean or with the exact retained snapshot. Use native review --base with supplemental developer instructions only. Check HEAD and worktree again after review and classification. Save review text before classification. | Positional prompt, schema, JSONL or output-file switch on native review. | Roles:296,986 · Cli:62–117 · M1184,1197 · T2253,2529 |
| R11 | Classify without suppressing a reported problem | Empty and explicit failed, cancelled or interrupted responses invalidate the saved success. Check finding signals before established English and German clean patterns. Only ambiguous prose goes to the boolean helper. Retry a failed helper using saved native text. | Treat a mixed clean sentence and priority bullet as clean, or ask Architect to break a tie. | Roles:919–1084 · M2892–3001,4213,4262,4298,4351 |
| R12 | Apply the current review independently of history | A nonclean review produces one record titled by cycle with the whole text, even for multiple bullets. Supersede prior pending, open, fixing and blocked entries. Reopen matching IDs, reset attempts and verification, track recurrence and prior resolution. A clean merge supersedes old active findings. | Hide a recurring resolved or duplicate entry, mark supersession as verified resolution or count each native bullet as a ledger record. | Roles:1085 · State:142,265,350 · Loop:5510 · M1267–1314,4387 |
| R13 | Bundle necessary work even on clean review | Select one cluster from sorted finding and open order IDs. Architect gets current text and repository context. Merge necessary orders by stable ID with objective, rationale, evidence and completion criterion. Select unique open IDs. Ordinary advice without findings requires a selection. | Drop omitted orders, reuse closed IDs or partially register an invalid plan. | Loop:3685,3782 · Roles:1214 · State:677–762 · A391,470,579 · M1815 |
| R14 | Allow independent implementation | Send current findings and compact advice for new work. In continuing Fixer feedback calls with no Architect Operator revision, send the delta. Preserve partial work. Git determines changed paths including staged and new files. | Require adherence to an inferior plan or trust model-reported paths. | Roles:1304,1340 · Loop:2428,3147 · M1781,2611,4387 · T2235,2248 · 8e645cc |
| R15 | Obtain independent test evidence | Execute one available program plus argument array with a durable recovery snapshot. Unavailable proceeds as unavailable. Observe execution and verify repository after policy cleanup. Reuse only successful evidence matching call, attempt, Fixer revision, snapshot, execution, test and policy. | Treat exploratory output as authoritative or reuse a result after the tested candidate changes. | Loop:1051,3167 · T2208,4321,4394 · O1249,1812 |
| R16 | Distinguish correction from rejection | Missing or unresolvable executable, malformed arguments or test exit −1 allow up to two technical corrections with distinct IDs on the same semantic attempt. Ordinary failed tests bypass assessment and send feedback to the next attempt. Architect rejection and retryable gate failure also return feedback. Gate exit −1 stops. | Replay the original Fixer result for a correction or proceed to commit after test failure. | Loop:1087,3040,3193,3465,3674 · Roles:1323 · T2639,2677 · M4085 · A332 |
| R17 | Assess the actual result independently | Architect receives Fixer result with test evidence. Restore findings, advice and scope if threadless. Bind assessment to the actual Fixer call and Operator revision. Inspect the tree, accept a better deviation or reject with feedback. Propose semantic commit text on acceptance. | Let Critic approve work, rely only on green tests or use a different attempt's acceptance. | Roles:1340 · Loop:3205 · M2611,4387 · T2754,2897 · O1693 |
| R18 | Keep architecture work explicit and atomic | Preview new orders and outcomes together. Reject unknown or duplicate outcomes and blank evidence. Acceptance covers every selected order. Overall completion also requires acceptance and outcomes for every open order. Close as accepted or withdrawn only after successful gates and any required commit at matching work revision. | Apply partial outcomes after failed validation or close omitted work. | State:763–829 · Loop:2491 · A332,391,414,579 · T1290 · e966460 |
| R19 | Finalize accepted work once | Run current gates against the accepted snapshot, including no-ops. Resolve on existing HEAD if clean. Otherwise require the exact verified commit. Record verification and resolution SHA, count only distinct new commits, clear active work and reset clean passes. | Empty commit, direct resolution by edit or counting an unrelated concurrent commit. | Loop:2458,2491,3039 · T3094,3457,4197 · M1616 |
| R20 | Enforce live MaxFixAttempts per round, default two | At exhaustion reset active finding attempts, keep them open, back up and fingerprint the complete owned dirty candidate including index and new files. Keep work IDs, strategy and Fixer evidence. Request another native review on the same base. | Discard the patch, permanently block a finding or adopt concurrent changes. | Loop:3302,3564 · State:891 · M4155 · A212,286 · O1848 |
| R21 | Recover a threadless partial Fixer safely | On unsafe_partial_mutation preserve recovery evidence and use one fresh Fixer for the same attempt. If that recovery fails, retain current owned work for native review. Exhausted Fixer inactivity also requests review. Reject an unproven interrupted dirty checkpoint. | Blindly rerun edits before preserving the candidate. | Cli:1231 · Loop:3379,3455,3628,3855 · T1528 · M3875,3937,3985 |
| R22 | A clean retained candidate still needs acceptance | Match candidate and last clean review snapshots. With valid prior Fixer output, return through test, independent assessment, gates and commit. New Fixer evidence routes to Fixer. Missing success or rejection falls back to cluster work. | Count the dirty review toward ordinary clean passes or trust a stale Fixer result. | Loop:3723,5528 · A212,286 · O1090,1431 |

## Boundaries and completion

| ID | Trigger and purpose | Expected behavior | Counterexample to reject | Source and tests |
|---|---|---|---|---|
| R23 | Bound native review expenditure per invocation | Default MaxReviewCycles is 12. Increment durable cycle and invocation count on entering a new review. Resume with zero spent, or one for continuing reviewing. Finish pending repair and check completion before returning limit_reached (4). Defer new criticism. | Charge classification or retrospective calls, lose findings or reset durable review IDs. | Loop:5185,5343–5491 · M3546,3690 · T296 · O598 |
| R24 | Schedule criticism at safe boundaries | Count distinct successful review IDs. From five by default, critique each uncovered finished round before the next review. Zero disables automatic starts. Coalesce pending explicit requests with any due call. Bind the selection across interruption. Later arrivals wait. Completion supersedes outstanding requests. | Interrupt fixing or a transaction, count a retry twice or drop a failed request. | State:20–44 · Loop:4281,4502 · T270–335,442,507 · O401–478,612,673 · 67b8173 |
| R25 | Keep criticism advisory and attributable | Supply run evidence, timings, usage, artifact paths, instructions, prior critiques and selected requests. Persist covered count, success and request consumption together. Deliver only latest addressed nonblank feedback with ID and age until replaced. Preserve two-recipient v1 history. Recipients explain action or inapplicability. | Create a finding, veto acceptance, reset passes or invent legacy Fixer feedback. | Roles:72,779 · Loop:4350 · M336 · T342–415,622 · f481149,dc788c1 |
| R26 | New Operator evidence must reach the intended decision | Bind one-time inputs per recipient. Required deliveries can return to Reviewer, Fixer or Architect before sealing. Targeted reassessment survives orientation and reaches advice or assessment even during prepared commit or completion. Preserve candidate and matching tests. Honor pause checkpoints without repeating finished calls. | Treat an Operator message as assignment replacement or grant acceptance based on a superseded decision. | Roles:340,1257 · Loop:3040,5343 · O722,878,1198,1249,1268,1448,1759,2128 · 99d3e15 |
| R27 | Establish clean evidence | Count consecutive clean native reviews on unchanged HEAD only with no active findings, open work or retained candidate. Default two. Reset for intervening work, changed execution or required Reviewer evidence. | Complete after a single clean pass following an ordinary repair with threshold two. | Loop:5085,5345,5528 · M3240 · A212,345 · O1023 |
| R28 | Decide whether durable guidance is justified | At clean gate reload threshold (six verified unique loop commits by default, zero disables). Require exact root AGENTS.md tracked in HEAD and phase incomplete. Capture trigger HEAD, count, attempt and ReviewAfterLessonsLearnedCommit before reading evidence. | Trigger on user commits, no-ops, nested instructions or a completed phase. | Loop:3899,4382 · M1541,1590,1616,3263 |
| R29 | Analyze only evidenced work | Build chronological retrospective with review results, ledger, advice including reassessments, attempts, assessments, resolution commits, failure counts and diff growth. Include loop SHAs and subjects. Exclude raw diagnostics and previous analyses. LessonsLearned remains read-only. | Promote a process diagnosis alone to product work or mutate files during analysis. | Loop:4064,4421 · M2623,2747,3523 · c2972df |
| R30 | Translate justified lessons into normal work | Empty changes complete analysis directly. Otherwise create a finding per proposed guidance change, pass full structured diagnosis to Architect and use the standard repair path. Prompt restricts add, update, consolidate and delete to applicable AGENTS.md or repository skills. Exhausted rounds leave lessons pending. | Implement from summary alone, bypass gates or declare rejected lessons complete. | Loop:3350,4447 · M3263,3490 · T3587 |
| R31 | Preserve finality across restart | Completed lessons on the current HEAD allow direct progression to goal judgment unless requalification is due or a real commit requires new clean reviews under the captured setting. Accepted no-op needs no new review. Never repeat a completed phase. | Re-read the switch retroactively or skip overall goal acceptance. | Loop:3945,5370 · M3439 · T3506,3550 · A345 · a29a293 |
| R32 | Prove overall completion on the exact tree | Reuse matching overall approval only for clean HEAD, worktree, index, refs, work and Architect Operator revisions without pending work or transactions. Otherwise obtain Architect goal assessment and run gates on acceptance. Withheld completion must identify necessary work. Seal delivery and recheck late reassessment before completed (0). | Complete on stale acceptance or ask an extra judge to break a tie. | State:830 · Roles:1147 · Loop:4502 · A379,470,579 · O1042,1476,1865 |

## Resource and evidence boundaries

Active phase templates in `prompts/` map to closed schemas in `schemas/`.
Append `.md` and `.schema.json` respectively.

| Template | Schema |
|---|---|
| architect-orientation | architecture-orientation-v1 |
| architect | architecture-advice-v3 |
| architect-assessment, architect-completion | architecture-assessment-v2 |
| fixer | fixer-result-v3 |
| review-classifier | review-classification-v1 |
| critic | critic-v2 |
| lessons-learned | lessons-learned-v2 |

- **R10**. The documented base is pinned. Loop:4914–4952 retains both the
  symbolic name and commit. Roles:893 computes context using the commit,
  while Roles:1005 passes the potentially moving name to native review.
  T4743 checks ledger location only. A moving-ref probe must distinguish these.
- **R13**. The workflow document still describes up to 50 ledger entries.
  Commit e966460 removed that prompt input. M1815 explicitly excludes history
  from both first and subsequent advice. The unused helper at Roles:862
  does not establish a delivery requirement.
- **R22**. Loop:3775 can request ordinary advice with zero findings after a
  failed retained Fixer. If no orders remain, Roles:1240 and State:744 require
  selection of newly proposed work. Test this edge separately from A212,
  which exercises a successful Fixer with rejected assessment.
- **R30**. The schema validates surfaces and action enums but target strings
  have no path pattern. The placement rule is prompt guidance. No path
  enforcement can be inferred from schema success alone.
