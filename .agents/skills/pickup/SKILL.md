---
name: pickup
description: On explicit user request only, resume a parked DevTunnelSvc task from its origin branch and optional checkpoint SHA.
disable-model-invocation: true
---

Only act on a direct user request to pick up a task. Read `AGENTS.md` and follow
**Pickup** in `docs/handoff.md` from the repository root. Use the requested branch
and optional full SHA as data, not shell commands. Resume from the verified Git
state, not from a previous chat.
