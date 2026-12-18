# work-reload · local Windows · 2026-12-18

Started at master e8b9867. Deployed executable revision 98c446d to the requested
local Studio, native host and unpacked extension, with the existing receiver and
the existing Chrome profile. The change included 25 backed-up files and three
new extension files. The receiver configuration was backed up separately.

## Verification

The two old requests had no accepted PDF. A scoped probe of the existing synthetic
QA24 PDF observed a different region from the configured source, then reproduced
the receiver error `source URL denied`. A second endpoint used a numbered shard.
With the regional rule enabled, the same 509329 bytes passed the upload stage
and matched the original SHA-256. The isolated probe was cancelled. Its provisional
receipt does not count as a Studio import. There is no retrospective proof of the
specific error behind every historical INVALID_ARGUMENT.

The native handshake saw an older worker with no version and then a fresh
connection running 1.0.1 after automatic reload. The new nonce matched. No manual
extension management or browser permission change was needed. A local check of
the published payloads found no differences after installation.

Targeted tests passed on the deployed source. The extension tests covered
bridge-client, work-page, work-tabs and work-submission (37). Receiver tests
covered boundaries, server and store (25). The serial .NET filter covered
ChromeWorkLaunchTests, AiDesignBridgeLifecycleTests, NativeWorkSubmissionTests,
NativeHostBoundaryTests and LoopbackWorkResultImportTests (31). A blocking test
callback was replaced with an awaited callback before the passing run.
No full suite. Local logs are under artifacts/local-deploy/work-reload-20261218.

## Chrome acceptance

The production Studio process sent QA25 and QA26 sequentially through the normal
Generate action. Chrome showed GPT-6.2 Sol High, the generated image and one user
message in each conversation. The second submission followed completion of the
first response. Both used the same existing tab and native connection. The three
ChatGPT tab IDs stayed unchanged. Each task created a distinct conversation.

|Sample|PDF bytes|SHA-256|
|---|---:|---|
|QA25|526906|3f347a59b2e60e8d4e79409278fdb1a087d73cada098d8f67338ecb1a7b81916|
|QA26|535459|d6e91bbfdcf6b4f3d9373d6aaa53d19fd3809e2a7ab2975a1e10a58694924dfd|

Both PDFs arrived automatically, with Ready and workReturnAccepted set. This
automatic path leaves the separate sourceVerified flag false. Matched the request,
attempt, conversation, file digest and size, and the Studio session ID. The Studio
cards reached import. Rendered both unencrypted single-page files and checked the
labels. No manual downloads, resend or delivery follow-up. Local acceptance data
and copies of the imported files are in the production subfolder of the log folder.

## Execution

Routing 2.6, CONTINUE, offset 0. Sol Max requested for diagnosis and Sol xhigh
for implementation and risk checks. The current channel has no selector,
MODEL_SWITCH_UNAVAILABLE. Runtime development model and effort UNVERIFIED.
Self-review only. No independent release audit or public release. The browser
picker reports the model used for artwork, independent of the development model.
