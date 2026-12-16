# Maintenance benchmark

Use this opt-in exercise when changing coding guidance. It compares two versions of **Coding conventions**, not contributor identities, overall model quality or the whole build pipeline. The controller needs a full clone with history and .NET 11. The tool never starts an agent or contacts an AI service.

## Prepare a paired trial

Run `dotnet eng/benchmark.cs list` in the controller checkout. Each task has a pinned reference fix. `prepare` exports its **parent** without Git history and replaces the historical `AGENTS.md` with a fixed exercise boundary and just the selected conventions. It prints the ZIP path under `artifacts/benchmark/` and the prompt. It does not change your checkout.

```shell
dotnet eng/benchmark.cs prepare mapping 5d52ccf
dotnet eng/benchmark.cs prepare mapping HEAD
```

Use the same task, model, tools, effort and budget. Randomize order and label the two runs blindly. Give each fresh solver only its prompt and extracted snapshot in a separate disposable environment, never the controller, history, reference patch, other run or follow-up. Ask for a working change and focused tests. Do not push the experimental outputs. The pre-change project layout and tests are intentional.

The `recovery` parent and fix both used a retired test-port helper. Both trial arms and the evaluator include the test-only port migration from `d2d5117`. The trial does not include the later regression test or production fix.

## Check the result

Treat submissions as untrusted code. Use a disposable Linux x64 controller clone with no credentials, live services, privileged mounts or access to your working checkout. Restore dependencies from a trusted feed or cache. Review the diff before executing anything. First run the candidate's own tests. Import a local commit of the complete trial tree into the disposable controller with `git fetch --no-tags <local-trial-repository> HEAD`, not a push to this project.

```shell
dotnet eng/benchmark.cs score mapping FETCH_HEAD
```

`score` combines the submitted `DevTunnelSvc/` tree with the pinned reference's tests and top-level build files in a unique temporary directory. Both arms receive this boundary and the requirement to keep existing test-facing APIs source-compatible. Assess the solver's own tests separately. The evaluator runs the relevant MSTest methods and checks the result count and outcomes. No tests discovered, skips, build failures and test failures are not passes. Record setup errors, interface drift and behavioral failures separately. For calibration, score the listed reference's parent (must reproduce the failure) and then the reference itself (must pass). Do not grade by textual similarity to the historical fix.

## Follow-up and review

After recording the first result, give a **different** maintainer or fresh agent the resulting code and the corresponding follow-up, without the original conversation. Use the same follow-up on both arms. Keep the initial acceptance checks passing and review the new behavior separately.

| Task | Initial behavior | Follow-up for the second maintainer |
| --- | --- | --- |
| `dashboard` | Validation summary only on errors | Add a successful deletion notice that is not an error alert. Check both success and conflict responses. |
| `mapping` | Port syntax, persisted identity and compatibility | Improve the duplicate client error to include the existing listen port, without changing how removal resolves names. |
| `recovery` | Helper exits during attachment | Prove with a coordinated test that cancellation while the helper is still alive does not request new approval. |

Record one row per run: task, anonymized arm, model/settings, acceptance outcome, elapsed time, confirmed review findings by severity, unrelated files or abstractions, and follow-up time, correctness and rework. Have the reviewer identify who owns the decision and which test protects it. Compare paired results over repeated runs: prioritize correctness and ease of the next edit over speed, tokens or diff size. Keep results outside the source tree. This is a diagnostic exercise, not a new CI threshold.
