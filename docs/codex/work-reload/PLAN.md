# work-reload

Windows, master e8b9867, clean at start. Routing 2.6 with default offset 0.
Scope covers the local production install, its existing Chrome profile and receiver,
and two synthetic generations. Keep credentials, permissions and unrelated work intact.

1. Reproduce rejection with a synthetic PDF and disposable enrollment. Test the MCP
   source boundary, identity checks and transfer before changing receiver behavior.
2. Refresh the unpacked extension through its own runtime on an idle Studio launch.
   Check the worker version through the native heartbeat and reject stale connections.
   Exercise matching, missing and wrong versions, launch limits and existing tab guards.
3. Review changes, run filtered tests, back up and install the local artifacts.
   Verify a fresh handshake and compare installed files. No full suite or public release.
4. Start two independent Studio requests sequentially. Require identical tab IDs,
   different conversation IDs, two generated images and two automatic PDF imports.
   Match attempt, receipt, file length, hash, page count, labels and session IDs.
   Manual downloads and delivery follow-ups do not pass.

CONTINUE for diagnosis and the related implementation (Sol Max requested for diagnosis,
Sol xhigh for implementation and validation). Reassess at review and deployment.
The current thread lacks a live selector, MODEL_SWITCH_UNAVAILABLE. Actual development
model and effort UNVERIFIED. No claimed model switch. Keep the safety checks in scope.
