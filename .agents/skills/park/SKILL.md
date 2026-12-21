---
name: park
description: On explicit user request only, save unfinished work and a public handoff on the current DevTunnelSvc task branch, then stop.
disable-model-invocation: true
---

Only act on a direct user request to park this task. Read `AGENTS.md` and follow
**Park** in `docs/handoff.md` from the repository root. Return the verified pickup
command or report the blocker. Do not continue the task or start submission.
