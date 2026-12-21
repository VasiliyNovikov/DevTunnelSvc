# DevTunnelSvc

Use the DevTunnelSvc WebSocket relay and shared relay protocol. The service owns tunnel connections and forwards. The CLI controls it; exiting a command must never tear down a tunnel.

## Find the right guide

Read the relevant sections before changing an area. These guides are part of the contributor requirements; keep each rule in one place.

| Task | Guide |
| --- | --- |
| Pause a task with `/park` or continue it with `/pickup <branch> [<sha>]` from any client | [Task handoffs](docs/handoff.md) |
| Identify owners, dependency direction, mapping lifetime, relay protocols or identity boundaries | [Architecture and test map](ARCHITECTURE.md) |
| Build, select fixtures or test Windows, Linux, viewers and installers | [Testing](docs/testing.md) |
| Change a gate, interpret diagnostics or justify an exception | [Quality](docs/quality.md) |
| Evaluate whether coding conventions improve the next change | [Maintenance benchmark](docs/benchmark.md) |
| Change startup, completions, packaging, updates or publishing | [Releases and updates](docs/releases.md), [private updater decision](docs/decisions/0001-private-update-worker.md) |
| Check public commands, deployment or operations | [User guide](README.md) |

## Parallel agent workflow

Keep work and fixes on a task branch. `main` gets **one commit per task, already green in branch CI**. Do not open pull requests or force-push, even with a lease.

**Pausing is not submitting.** Only on the user's explicit request, [park unfinished work](docs/handoff.md#park) on the **same task branch** on public `origin` and stop. After checking that everything is safe to publish, this draft push alone may precede review and quality checks. Neither the checkpoint nor its CI counts toward landing. [Pick up](docs/handoff.md#pickup) that branch instead of starting a new task, then follow steps 2-6 for submission.

1. **Isolate the task.** Run `git fetch --no-write-fetch-head origin main`, record the `origin/main` SHA as `<base>`, then `git worktree add --no-track -b <task> <unique-sibling-path> <base>`. Give each reviewer a separate detached worktree at the proposed commit. Work, build, test and commit only in your worktree. Never switch, stash, clean or reset someone else's checkout.
2. **Push a candidate.** Complete [independent review](#mandatory-agent-review) and [quality gates](#quality-gates) on the exact commit, including clean Linux x64 coverage. Push with `git push --no-follow-tags origin HEAD:refs/heads/<branch>`. Use a fresh, task-specific remote branch name for each attempt, distinct from `<task>` even on the first push. Reserve `refs/heads/<task>` for handoffs. On a new branch [CI](.github/workflows/ci.yml) compares the whole task [against the merge base](eng/GitChanges.cs), not just the last fix.
3. **Require successful branch CI.** Find the exact run with `gh run list --workflow ci.yml --branch <branch> --event push --commit <sha>` and follow it with `gh run watch <run-id> --exit-status`. Inspect failures and [mutation reports](docs/quality.md#changed-line-mutation-feedback), fix on the task branch and repeat from step 2. A missing, cancelled or different run is not success. Report genuine blockers with the run link when available.
4. **Fetch `main` again after green.** If it advanced, `git rebase origin/main` on the task branch, preserving concurrent changes. For a [previously parked task](docs/handoff.md#during-submission), instead prepare step 5's single commit on the recorded `<base>` **before** rebasing and rebase only that local candidate. Resolve conflicts or stop for guidance if ambiguous. Record the new base and repeat from step 2, including branch CI, every time the base changes.
5. **Squash only after green.** If `<base>` is already the green commit's only parent, keep that SHA. Otherwise [record the original task branch and tip](docs/handoff.md#during-submission), then run `git switch -c <candidate> <base>`, `git merge --squash <green-sha>` and `git commit` in your worktree. Preserve required trailers, verify `git diff --exit-code <green-sha> HEAD` and repeat from step 2 for the new commit.
6. **Fast-forward `main`** only when the exact green SHA has the latest `origin/main` as its sole parent: `git push --no-follow-tags origin <green-sha>:refs/heads/main`. If another push wins the race, return to step 4. Never bypass branch CI. Follow the same exact-SHA CI check on `main` before reporting completion. Any repair starts on a branch, not `main`.

After successful main CI, fetch and verify `git merge-base --is-ancestor <green-sha> origin/main`. Only then remove your worktrees and local and remote task branches. Keep unlanded work and leave other agents' refs and checkouts untouched.

## Build and test

Use the .NET 11 SDK at the repository root. Put shared build settings in `Directory.Build.props`; recommended analyzer rules follow the target framework, not the newest installed SDK. Pin NuGet versions in `Directory.Packages.props`, leaving individual `PackageReference` entries versionless. Write engineering tools and test drivers as .NET 11 C# file-based apps in `eng/`, not extra projects or PowerShell/sh drivers. Public bootstrap installers must remain SDK-independent.

```shell
dotnet build DevTunnelSvc.slnx
dotnet test DevTunnelSvc.slnx --configuration Release
```

Keep tests isolated and safe to run concurrently. Use temporary state, unique pipes, synthetic tokens, substitute clipboard and loopback fixtures. Never use developer credentials, keys, clipboard or live service. Never fall back from injected test resources to real defaults, even under mutation. Follow [fixture isolation](docs/testing.md#isolation) and run changed test infrastructure concurrently in two worktrees.

## Non-negotiable boundaries

- Expose hosting, connecting and port forwarding through the CLI on both platforms. Keep the three port roles independent. Restore saved mappings independently; `stop` preserves them and the grant, while `logout` forgets both. Keep `install`, `start`, `run` and `stop` at the root.
- Keep platform integration in the native hosts. Windows Service mode is opt-in. Authenticate the service SID before sending data. Separate each identity's grant, state and executable. Never run an image supplied by the other identity. Exercise real SCM and cross-identity updates only on a disposable hosted Windows runner.
- Serialize grant refresh, replacement and logout. Persist the rotated pair atomically before use. Copy only GitHub's `user_code`. Never log raw requests, replies, credentials, mapping data or exception messages.
- Keep self-update verified, single-writer and [isolated from the replaced bundle](docs/decisions/0001-private-update-worker.md). Automatic updates require explicit consent. Preserve `install --refresh` across releases.

## Coding conventions

- **Define the change first.** Identify the observable behavior to change, what must stay true, the existing owner and how to demonstrate both outcomes. Keep the implementation, tests and necessary documentation together. Separate unrelated renaming, formatting and refactoring.
- **Keep DevTunnelSvc evergreen.** Support the current behavior, not old spellings or formats. Carry users forward with [individually removable updater migrations](docs/releases.md#upgrade-migrations), not compatibility branches in commands or normal service logic. Preserve the update handoff and test the upgrade from released state.
- **Give each decision one owner.** The CLI translates arguments, the service owns connections and Windows/Linux adapters own process lifetime. Pass dependencies at these boundaries. Reuse existing policy instead of reconstructing it in callers. Introduce an interface for a real second implementation or test seam, not for a hypothetical extension.
- **Make calls readable without the declaration.** Name boolean literals and arguments whose order could silently change behavior. Distinguish `clientListenPort`, `tunnelPort` and `hostTargetPort`. When combinations are invalid, validate at the boundary and prefer a constrained type, enum or factory over additional flags. Keep wire and persistence contracts stable.
- **Extract decisions, not fragments.** Keep the main path and its failure and cancellation behavior easy to follow. Name helpers for the operation or question they own. Do not add forwarding layers, compress statements, move complexity around or weaken assertions to pass a gate.
- **Make lifetime explicit.** Identify who owns each resource, observes faults and releases subscriptions. The service cancels and awaits forwarding tasks on shutdown or reconnect. Transfer ownership deliberately; undo partial acquisition on failure. Report readiness only after relay confirmation and failures through the CLI exit code and stderr.
- **Test behavior, not implementation.** For a bug fix, first reproduce the failure with a focused test and confirm it passes with the fix. If reproduction is unsafe or impractical, explain why and give the closest safe evidence. Assert observable effects and what must not change, not the sequence of private calls. A pure refactoring should normally leave these tests untouched.
- **Control time and ordering.** Use [fake clocks and explicit signals](docs/testing.md#time-and-concurrency) for retries and races. Timeouts bound hangs; elapsed wall time does not prove success.
- **Write for someone without the chat.** Put non-obvious constraints next to the decision they explain and preserve them in a test when possible. Record durable cross-component decisions in the repository. A fresh reader should be able to find where the next change belongs and what would catch a mistake.
- Prefer the BCL over new runtime dependencies. Use `System.CommandLine` for subcommands; keep forwarding and service logic out of command handlers.
- Keep protocol and settings types compatible with Native AOT. Use a source-generated `System.Text.Json` context for wire types and version incompatible changes so that an older CLI cannot misinterpret a service response.
- Prefer a few focused MSTest cases at the behavior boundary: CLI output and exit status, port mappings, and connection lifetime. Extend existing test classes when the behavior belongs there. Keep the default suite independent of live tunnels, GitHub credentials, and fixed local ports.
- Use LF for text files. Split methods by responsibility rather than removing whitespace or comments to pass a gate.

## Mandatory agent review

For automated Self-improvement, follow the [role and model upgrade policy](docs/quality.md#model-profiles). Never use a proposed profile to review its own promotion.

After implementing any change, including documentation or configuration, the root agent must automatically start an independent review. Do not wait for a user request.

1. Select the most capable available model from a different vendor than the root agent's (for example, Anthropic for an OpenAI root agent or vice versa). Choose reasoning effort and context length based on the complexity of the changes, favoring higher effort and longer context.
2. Launch a fresh, read-only review subagent with a clean context. Give it the task requirements and the full current change set, including new files, without passing along the implementation conversation or previous reviews.
3. Evaluate every finding, fix all actionable issues, and validate the fixes. If anything changes, repeat from step 1 for the entire updated change set, not just the fixes.

There is no round limit. Only submit, land or report completion when a review of the final changes leaves no actionable findings. If genuinely blocked, including when no eligible cross-vendor reviewer is available, stop and report the blocker and any unresolved findings rather than bypassing review.

## Quality gates

Run the [pre-push checks](docs/quality.md) from the repository root. **Run mutation tests only on affected files and [estimate the full score](docs/quality.md#scoped-mutation-checks). Leave the full mutation suite to CI.** Never weaken a gate to pass. Review changes to [numeric thresholds](code-metrics-baseline.props) explicitly. Run `dotnet eng/guard.cs origin/main` before each candidate or main push and after every rebase or squash. Refresh [quality justifications](docs/quality.md#change-review) for the resulting commits.

**Run `dotnet eng/quality.cs coverage` on the exact commit being pushed in a clean Linux x64 checkout. Do not push a candidate or `main` unless it passes, even for Windows-only or documentation changes.** On Windows use [disposable WSLC](docs/testing.md#disposable-linux). CRAP scores WinUI methods against Linux coverage; Windows tests or Roslyn metrics alone are insufficient.

**Releases:** land the release through the [branch workflow](#parallel-agent-workflow) without tags. Wait for `CI` on `main` to succeed on the exact release SHA. Only then create an annotated tag there and push only that tag. Never push the branch and release tag together. Follow the [release procedure](docs/releases.md#release-order).
