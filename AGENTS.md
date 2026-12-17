# DevTunnelSvc

Use the DevTunnelSvc WebSocket relay and shared relay protocol. The service owns tunnel connections and forwards. The CLI controls it; exiting a command must never tear down a tunnel.

## Find the right guide

Read the relevant sections before changing an area. These guides are part of the contributor requirements; keep each rule in one place.

| Task | Guide |
| --- | --- |
| Identify owners, dependency direction, mapping lifetime, relay protocols or identity boundaries | [Architecture and test map](ARCHITECTURE.md) |
| Build, select fixtures or test Windows, Linux, viewers and installers | [Testing](docs/testing.md) |
| Change a gate, interpret diagnostics or justify an exception | [Quality](docs/quality.md) |
| Evaluate whether coding conventions improve the next change | [Maintenance benchmark](docs/benchmark.md) |
| Change startup, completions, packaging, updates or publishing | [Releases and updates](docs/releases.md), [private updater decision](docs/decisions/0001-private-update-worker.md) |
| Check public commands, deployment or operations | [User guide](README.md) |

## Parallel agent workflow

Everyone pushes directly to `main`. Do not create topic branches or pull requests.

1. **Use a separate detached worktree for every agent.** Fetch with `git fetch --no-write-fetch-head origin main`, then `git worktree add --detach <unique-sibling-path> origin/main`. Give a reviewer its own worktree at the proposed commit instead. Work, build, test, and commit only in your worktree. Never switch, stash, clean, or reset someone else's checkout.
2. After [independent review](#mandatory-agent-review) and [quality gates](#quality-gates), fetch again before pushing. If `origin/main` advanced, run `git rebase origin/main` in your detached worktree to replay only your unpublished commits. Preserve concurrent changes and stop for guidance if a conflict is ambiguous. Repeat review and checks on the new SHA, including clean Linux x64 coverage.
3. Push with `git push --no-follow-tags origin HEAD:refs/heads/main`. If another push wins the race, repeat step 2 and retry. Never force-push, even with a lease.
4. **Follow `CI` on the exact SHA you pushed** before reporting completion. Find the run with `gh run list --workflow ci.yml --branch main --event push --commit <sha>` and use `gh run watch <run-id> --exit-status`. If mutation fails, inspect the failed jobs and [reports](docs/quality.md#changed-line-mutation-feedback), fix the cause on current `main` and repeat steps 2-4 for the fix. Continue until green or genuinely blocked. Report blockers with the run link; a missing, cancelled or different run is not success.

Fetch and verify `git merge-base --is-ancestor HEAD origin/main` before removing your worktree. Remove only worktrees you created; keep unpushed work.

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

There is no round limit. Only push or report completion when a review of the final changes leaves no actionable findings. If genuinely blocked, including when no eligible cross-vendor reviewer is available, stop and report the blocker and any unresolved findings rather than bypassing review.

## Quality gates

Run the [pre-push checks](docs/quality.md) from the repository root. **Run mutation tests only on affected files and [estimate the full score](docs/quality.md#scoped-mutation-checks). Leave the full mutation suite to CI.** Never weaken a gate to pass. Review changes to [numeric thresholds](code-metrics-baseline.props) explicitly. Run `dotnet eng/guard.cs origin/main` before pushing and after every rebase. Refresh any SHA-keyed justifications whose commits changed.

**Run `dotnet eng/quality.cs coverage` on the exact commit being pushed in a clean Linux x64 checkout. Do not push unless it passes, even for Windows-only or documentation changes.** On Windows use [disposable WSLC](docs/testing.md#disposable-linux). CRAP scores WinUI methods against Linux coverage; Windows tests or Roslyn metrics alone are insufficient.

**Releases:** push `main` without tags. Wait for its `CI` workflow to succeed on the exact release SHA. Only then create an annotated tag there and push only that tag. Never push the branch and release tag together. Follow the [release procedure](docs/releases.md#release-order).
