# 0001: Run the update from a private executable copy

**Status:** Accepted

The .NET single-file loader may reopen the original executable to load framework assemblies lazily. Replacing that file under the running installer can break even a process-exit callback. Waiting until the service exits is not enough: the launcher and tray can still be using that bundle.

Run installation and restart from a private copy of the current executable. Keep the tray's install confirmation and final result in that copy, not the replaced launcher. The invoking CLI waits synchronously for its worker. Start the service from the installed path, never the temporary copy.

This preserves the [update handoff](../releases.md#update-lifetime) at the cost of a separate process and temporary copy. `eng/test-update.cs` exercises two published bundle layouts; an in-process installer mock cannot demonstrate this property.
