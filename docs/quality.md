# Quality gates

Follow the [worktree, review and push rules](../AGENTS.md). Run these checks and the [scoped mutation checks](#scoped-mutation-checks) from the repository root using the [native build and disposable Linux setup](testing.md). No global .NET tools are required. Run formatting after a build or restore.

```shell
dotnet eng/guard.cs origin/main
dotnet eng/quality.cs coverage
dotnet eng/metrics.cs
dotnet eng/duplication.cs
dotnet eng/test-duplication.cs
dotnet eng/test-architecture.cs
dotnet eng/test-arguments.cs
dotnet eng/test-guard.cs
dotnet eng/test-self-improvement.cs
dotnet eng/test-mutation.cs
dotnet eng/test-mutation-feedback.cs
dotnet format whitespace DevTunnelSvc.slnx --no-restore --verify-no-changes
```

## Scoped mutation checks

Local agents and the Self-improvement implementer must mutate **only affected production files**, including the behavior exercised by changed tests. Apply this during development, before pushing and on revisions or rebases. Skip Stryker if no measured code is affected, for example on documentation-only changes. The mutation fixtures above use synthetic reports, not the full suite.

Use the `mutation` artifact from a successful, comparable `main` [CI](../.github/workflows/ci.yml) run, preferably the base SHA. Download it once into a fresh directory. For example, on Linux x64:

```shell
gh run download <run-id> -n mutation -D artifacts/mutation-base
dotnet eng/mutation-scope.cs --reference artifacts/mutation-base/score.json DevTunnelSvc/Core/Apps/AppHandoff.cs
```

Pass literal repository-relative `.cs` paths, not test names or globs. The driver groups them by project and writes separate `<component>-scope` reports. Inspect survivors, uncovered mutants and files without a kill. Strengthen behavioral tests where needed.

The estimate replaces the reference's per-file counts with the measured counts, adds new files and drops deleted ones. Compare the summed detected/valid counts with the [threshold](#scope-and-diagnostics), not an average of percentages. Untested files and timeout behavior can change. Without a comparable reference, omit `--reference` and report the measured scope and uncertainty. Never fill gaps by running the full suite, even one shard at a time. Only CI can confirm the gate.

## Automated self-improvement

[Self-improvement](../.github/workflows/self-improvement.yml) runs Sundays at 02:00 UTC or from **Actions > Self-improvement > Run workflow** on `main`. Select `review_only` to get a report, including model recommendations, without edits or publication. The default is to implement and publish. Runs queue rather than cancel one another. Copilot uses the runner's `copilot-requests: write` permission and consumes AI credits. Missing model access stops the run.

The three-hour proposal step gives Copilot the tracked file inventory, the last 20 completed main CI runs, failed check annotations and the newest available `code-quality` and `mutation` artifacts. It uses [AGENTS.md](../AGENTS.md#coding-conventions) to prioritize changes. Read the run summary for findings, deferred work and the outcome. Copilot may edit only ordinary product source files, C# tests, `README.md` and `ARCHITECTURE.md`. Only the controller may update [model profiles](#model-profiles) or [mutation shard counts and assignments](#mutation-rebalancing), even when no product change is warranted. Instructions, automation code, build settings and gates remain off limits.

The implementer runs `dotnet eng/duplication.cs` after C# edits and uses the scoped checks above with the supplied `artifacts/audit/<run>/mutation/score.json` when available. An unpublished commit travels between isolated jobs as a Git bundle. Binary changes and `Quality-Exception` trailers are prohibited.

Before requesting independent review of a C# change, the controller reruns the duplication gate in the candidate checkout. Confirmed clones go back for revision with file and line locations. A missing or inconsistent report stops the run. A clean result still requires a fresh read-only reviewer from a different vendor to check the full diff. Review findings go back to Copilot for revision.

If the approved candidate is still current, the same CI jobs as a push run on clean checkouts of that exact commit. Only the publisher can update `main`; it checks the parent and SHA again, pushes without tags and explicitly starts main CI because pushes by `GITHUB_TOKEN` do not trigger workflows. This cannot publish a release.

If only the combined mutation gate fails, the run stays red and nothing is pushed. The controller verifies the failed step and the report's base and candidate SHAs, then queues a revision of that checkpoint. Copilot receives the rejection and `artifacts/audit/mutation/` reports, including the rejected score for extrapolation. Each repair needs a new diff, independent review and full candidate CI. Repeat until green or blocked, without a retry limit. Missing evidence, unrelated failures and unsafe or unchanged repairs stop publication.

If `main` advances, including during the push, the publisher dispatches another run with the checkpoint, not a new audit. Git rebases the proposal; only actual conflicts go to Copilot to reconcile both sides. Every revision or rebase needs fresh review and CI. There is no retry count limit for a moving `main`. Ambiguous conflicts, rewritten history, missing evidence of approval and unrelated push errors stop publication. Inspect the failed run and its candidate artifact before intervening. Never force-push.

### Model profiles

Use the strongest available **OpenAI** model for `implement` (audit, edits and revisions), `report` (read-only audit) and `resolve` (source conflicts). Use the strongest available **Anthropic** model for `review` (independent, read-only). Keep separate [profiles](../eng/model-profiles.json) with `max` reasoning and long context. Each run uses the triggering `main` revision's profiles, never the proposal's.

The controller queries the runner's Copilot catalog through the SDK and the workflow's verified CLI. Proposal and review each get fresh `artifacts/audit/models.json` evidence. Consider only enabled, vendor-matched models with both capabilities. Prefer a different family **only** when catalog evidence, such as an explicit successor recommendation or a higher capability tier, clearly establishes an improvement for the role. Price, list order and version numbers across families do not establish that. Explain the choice in the report; the reviewer must independently reach the same conclusion.

When uncertain, take the newest eligible numeric release in the current family, or keep the pin if none is newer. The controller applies this default automatically. Only justified exceptions go in the ignored `artifacts/audit/model-choices.json` during implementation. A revision starts with no nominations, so omitting a rejected choice restores the default. Only model IDs can change. Profile changes require the same review and CI as product code and take effect on subsequent runs. Profile conflicts stop the rebase for manual review.

### Mutation rebalancing

Keep the slowest shard's median `Run mutation tests` step **below 15 minutes** for Core and Relay independently. This is a self-improvement target, not a job timeout or a score gate. Exclude queue time, setup and uploads. Use the latest five successful `main` runs with complete, positive timings and the same partition, tracked sharded source paths and CI configuration. Require at least three.

- **15 minutes or more:** try moving one file from the slowest shard to the fastest. If that cannot meet the target, redistribute files across the existing shards. Only then consider adding one shard, and only if it improves on both the current and rebalanced peaks.
- **10 to under 15 minutes:** leave the layout alone, even if the shards differ in duration.
- **Under 10 minutes:** consider removing one shard if the estimated peak stays below 15 minutes. Keep at least one numbered shard per component.

The [controller](../eng/MutationBalance.cs) needs all shards' reports from one matching `mutation` artifact. Stryker does not time individual files. To estimate a file's share of its shard's median, the controller averages its shares of tested mutants, timeouts and covering-test counts, omitting unavailable signals. When redistributing work, it assigns the most expensive files first to the lightest shard and keeps measured work in every part.

Review the estimates in `artifacts/audit/mutation-balance.json`. Report the current and projected peaks and defer if the evidence is weak. Accept a proposal by writing its component and proposed count to `artifacts/audit/mutation-choices.json`, for example `{"Relay":3}`. This includes same-count rebalances. Only the controller writes the [layout](../eng/mutation-shards.json). It recomputes each accepted plan for independent review. If `main` changes the layout, stale plans are dropped before retrying the remaining edits. The full candidate matrix must pass before publication; `review_only` just reports.

## Change review

`eng/guard.cs` compares committed changes to the specified revision. CI checks each commit in the push or PR. Tags recheck all commits since the guard's introduction, including failed releases. The line-based checks flag common suppressions, ignored tests, exclusions, test selection and relaxed thresholds. They supplement human and agent review; they cannot prove that an arbitrary build edit preserves verification.

Remove an unintended exception. Otherwise document each reason in the introducing commit's trailer `Quality-Exception: <key> <reason>`, using the reported file:line or baseline key. For a corrective commit use `Quality-Exception: <sha>:<key> <reason>` with the full original SHA. Recheck the keys after rebase. Reasons remain visible to reviewers and do not waive actual tests or thresholds.

Edit [code-metrics-baseline.props](../code-metrics-baseline.props) to change numeric thresholds. MSBuild and engineering scripts read the same literal integers; CI never rewrites them. Review baseline changes explicitly. The production build generates the analyzers' `CodeMetricsConfig.txt` under `obj/`.

## Scope and diagnostics

- **Architecture:** `DTS001` rejects unexpected direct project references; `DTS002` keeps Windows-specific packages in the Windows host. See the [dependency rules](../ARCHITECTURE.md#dependency-direction). Keep all production projects in the solution and `Repository.Components` except the standalone BrowserSsh. CI builds it separately and runs [SSH and web preview tests](testing.md#browser-viewers) on affected changes.
- **Coverage:** line and branch coverage must each meet their minimum across Core, RelayProtocol, Relay and the native host combined. All four must be measured. Exclude only the framework-generated JSON serializers and native interop stubs, not handwritten code.
- **CRAP:** no method may exceed `crapMethodThreshold`. Coverage must match production methods; total CRAP load must be zero. The Linux analysis includes Windows source, even though the Windows host has no Linux coverage.
- **Mutation:** the aggregate detected/valid ratio must meet `detectedMutants / validMutants` without rounding. Every file with valid mutants needs a kill and empty runs fail. `mutationReportHigh` only colors the report.
- **Duplication:** no repeated non-overlapping sequence of `minCloneTokens` or more identical C# tokens within or across production, Windows, tests and `eng/`. The [AuthBridge rule](https://github.com/VasiliyNovikov/AuthBridge/blob/e06413cd564f62da46bf656a0365dd679fac2763/duplication.cs) uses Roslyn with `WINDOWS` defined. Select platform-specific test files in the test project rather than hiding files behind `#if !WINDOWS`. Using directives, comments and whitespace don't count; identifiers and literals must match exactly. Hidden directories and build/test outputs are skipped. Extract shared behavior instead of adding exclusions or raising the threshold.
- **Maintainability:** production builds enforce Roslyn complexity, inheritance, coupling and maintainability limits. `eng/metrics.cs` also caps source and executable lines per declared method. It runs on Linux and Windows x64 and includes BrowserSsh.
- **Argument names:** `DTS003` checks handwritten production calls to repository APIs. Name literal `bool` and `bool?` flags (`Forward(host: true)`). For multiple `int` port parameters name the argument unless its identifier or member already matches the parameter (`LocalPort: clientListenPort`).

Inspect `artifacts/coverage/` for Cobertura XML and CRAP JSON, `artifacts/metrics/report.json` for symbol measurements, `artifacts/duplication/report.json` for copy locations and `artifacts/mutation/<component-or-shard>/reports/` for Stryker HTML and JSON. GitHub Actions uploads Linux x64 reports as `code-quality` and `mutation`.

## Parallel mutation runs

CI runs `dotnet eng/quality.cs mutation-matrix` on the commit under test, including unpublished candidates. This lists numbered Core and Relay shards plus the whole native host (Linux in CI) and RelayProtocol. Each runs `dotnet eng/quality.cs mutation <target>` in a separate checkout because Stryker modifies the shared test build. An unnumbered component selects the entire component; omitting the target runs all components. Neither is a substitute for `mutation-scope.cs` during iteration.

[MutationTarget.cs](../eng/MutationTarget.cs) partitions tracked C# files, not tests. Stage new files before reproducing a shard. Directory defaults and [file exceptions](../eng/mutation-shards.json) determine ownership. Matrix planning reports inactive exceptions and rejects empty shards. The controller retires overrides for deleted or renamed paths without requiring a timing plan and defers plans that depended on those paths. Stryker includes even filtered files in every report, so the gate checks the file inventory and verifies that each shard mutated only its assigned files. See [mutation rebalancing](#mutation-rebalancing) for how the assignments evolve.

The `mutation` job downloads the original HTML and JSON reports from the same run into `artifacts/mutation/`. All jobs must succeed. `dotnet eng/quality.cs mutation-check --sharded` scores the entire configured matrix without rerunning Stryker and writes per-file counts and gate failures to `score.json`. The gate sums counts, not percentages. Timeouts count as detections but not as kills.

## Changed-line mutation feedback

CI runs `dotnet eng/mutation-feedback.cs --sharded` on the full reports and the same committed sources. Never feed partial or mixed reports to the gate or reporter. The reporter checks the source snapshot before matching each surviving or uncovered mutant to the first added or modified line inside its span. Deletions have no destination line. The report covers the same components as Stryker, not Windows-only or WebAssembly-only code on Linux.

Review the first ten grouped locations in the log or GitHub annotations. `artifacts/mutation/changed-lines.json` in the `mutation` artifact contains all findings with source path, line, operator and Stryker ID. Look up each ID in the component or shard named by `report`. Add a behavioral assertion if the mutation represents a real missed case. Findings are advisory; they neither fail the build nor replace the full mutation gate.

The conventions and gates adapt [AuthBridge's contributor guidelines](https://github.com/VasiliyNovikov/AuthBridge/blob/f2b94d2a5aec4db6fd622a4b134941e40273b319/AGENTS.md).
