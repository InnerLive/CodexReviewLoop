# Behavioral reference

The sole baseline is [5246aaa](https://github.com/InnerLive/CodexReviewLoop/tree/5246aaa992f3db78a675b9a32a482f31d80bd7f1). A new run format and CLI spelling are intentional changes. Existing runs finish with the original tool. Profiles require an explicit one-time import. Unexplained behavior is preserved. Any correction needs evidence and a regression test.

## Reading the inventory

- [Review, work orders and role contracts](roles.md)
- [Process, repository safety and recovery](recovery.md)
- [Configuration, supervision and operator actions](operator.md)

Follow the source and test references at the pinned revision. These describe expected outcomes, not successful test executions. The four original suites declare 180 main, 149 reliability, 28 architecture and 89 operator cases. Six additional cases cover the working agreements installer.

## Cross-cutting acceptance

| ID | Input and observable result | Counterexample and evidence |
| --- | --- | --- |
| X01 | Pausing before commit saves exactly the verified candidate and never authorizes a new patch. | A changed index on resume must fail. See Operator.ps1, Loop.ps1 and Operator.Tests.ps1. |
| X02 | A new reassessment published before HEAD advances supersedes preparation. After advancement the exact commit survives and the request remains due. | Ordinary evidence cannot invalidate sealed work. See Complete-ReviewLoopPendingCommit and Close-ReviewLoopOperatorBoundary. |
| X03 | An unsuccessful Fixer attempt that reaches the limit preserves files, new paths, index and provenance. Review the same base again. | A clean result for a retained candidate cannot bypass independent assessment or tests. See Restart-ReviewLoopReviewRound and Invoke-ReviewLoopRetainedAssessment. |
| X04 | Requalification of a proven external ref change needs an exact package. A dry run performs no transitions. | New or missing deltas, changed HEAD or evidence do not qualify. See Invoke-ReviewLoopExternalRefRequalification. |
| X05 | User pauses additionally need express release. Previously saved results survive. | Normal resume, duplicate or wrong-run consent cannot release another pause. This is a new requirement. |
| X06 | Only one execution owns the repository. UI and CLI share delivery rules and provide progress without a receipt requirement. | A stale process observation or closing a browser does not transfer ownership. See OperatorStatus.ps1. |
