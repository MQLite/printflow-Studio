# chatgpt-unified · routing 2.6

Local Windows, printflow-Studio, master based on 53be381. [Plan and acceptance criteria](PLAN.md). RouteOffset 0. The scope covers unified ChatGPT compatibility, model selection, connection checks and real Chrome acceptance with synthetic inputs. No deployment or production data changes.

## Outcome

- P0. The missing Work toggle previously produced `WorkModeUnavailable`. The extension now recognizes the signed-in unified composer, waits for the loaded picker and retains the legacy switch. Source revisions stay in their original conversation. A send requires a verified prompt, verified attachments and an unused native permit.
- P1. The workbench reads available choices, supports presets, a workspace default and per-task overrides. History distinguishes requested from observed model and effort at submission. An unavailable or changed explicit selection blocks the send.
- P2. A separate nonce-bound connection checks the bridge and page. The workbench reports sign-in, composer, attachments, plugin, model and receiver pipe separately. A pipe check cannot guarantee a future PDF receipt. The result card explains delivery-only recovery after a confirmed failure.

## Browser evidence

On 2026-12-18, an isolated Studio workspace exercised the real submission service, registered native host, unpacked Chrome extension, signed-in ChatGPT page and PrintFlow PDF receiver. The account exposed four models with 23 model/level pairs. The original conversation reported the same choices. Each row used a new request with a single submission. Explicit delivery-only messages for two rows did not regenerate images.

|Synthetic sample|Observed picker|Result|
|---|---|---|
|QA18, one reference|Sol Medium|Generated and returned automatically. The older trial database lacked a session column. Backed it up, ran the existing migrations and resumed import of the same receipt.|
|QA19, source revision|Astra High|Generated the revised image. After a web tool error, an explicit Sol High follow-up delivered the existing PDF.|
|QA20, two references|Astra High|Both uploads verified. After tool errors, Sol High delivered a verified copy of the PDF from the same conversation.|
|QA20, landscape A4|Sol High|Automatic revision, delivery and import, 841.89 × 595.276 pt.|
|QA20, portrait A4|Astra High|Automatic revision, delivery and import, 595.276 × 841.89 pt.|
|QA21, new single reference after the delivery prompt update|Astra High|Generated the green triangle, returned the PDF and imported it automatically. SHA-256 `62442187E4B40357B5C3FAD35DB7C65DEE7914A293379ABF71EB7FEB9C421DDC`.|

All six PDFs were single-page and unencrypted according to `pdfinfo`. Their imported session IDs matched the requests. Each produced a thumbnail, reached original confirmation and allowed continued processing. The browser's new conversation selection was restored to Sol High. The bridge files and unpacked extension on disk were restored and compared to the pre-trial backups by hash.

The web tool reported `INVALID_ARGUMENT` on both Astra and Sol. The exact cause is unconfirmed. The revised delivery prompt requests a fresh readable PDF in the current working directory and the absolute path for the runtime file parameter. Only an actual receipt and successful import count as a returned result. The extension never retries on an uncertain send or silently switches models.

## Validation and continuation

The final filtered runs passed 28 extension tests and 208 .NET tests with zero failures or skips. The .NET run disabled parallel test collections because a native transfer had timed out under parallel load. No full suite was run.

Browser evidence covers the unified page. Legacy-only source handling and the final guard for missing, ambiguous or disabled file inputs were checked with page fixtures. The Chrome trial used the Studio service layer. WPF rendering and bindings were tested separately. The trial samples and local configuration are excluded from source control.

The parent integrated and ran the trial. Native agent contexts handled backend, WPF and independent read-only review, with GPT-6.2 Sol xhigh requested. Review findings included missing plugin evidence, menu restoration and legacy source compatibility. Fixes include regression tests. After planning and integration the parent route remained MODEL_SWITCH_UNAVAILABLE, actual development runtime and effort UNVERIFIED. The model names in the table are the observed browser selections.

For future validation on a matching Windows installation, follow [the cold-start trial](../../../build/ai-design/README.md). Use the filtered tests below. A release or deployment needs separate authorization.

```powershell
node --test extensions/printflow-work/tests/work-page.test.mjs extensions/printflow-work/tests/work-submission.test.mjs extensions/printflow-work/tests/bridge-client.test.mjs extensions/printflow-work/tests/protocol.test.mjs
$filter = 'FullyQualifiedName~AiDesignBridgeLifecycleTests|FullyQualifiedName~NativeWorkSubmissionTests|FullyQualifiedName~AiDesignRequestStoreTests|FullyQualifiedName~ChromeWorkLaunchTests|FullyQualifiedName~AiDesignTransitionsTests|FullyQualifiedName~NativeHostBoundaryTests|FullyQualifiedName~NativeHostProcessTransferTests|FullyQualifiedName~AiDesignCoordinatorTests|FullyQualifiedName~LoopbackWorkResultImportTests|FullyQualifiedName~AuthoringReferenceTests|FullyQualifiedName~AiQuickPromptTests|FullyQualifiedName~AiWorkTasksViewTests|FullyQualifiedName~ChatGptWorkbenchTests|FullyQualifiedName~WorkResultNavigationTests|FullyQualifiedName~WorkResultCardTests|FullyQualifiedName~LocalisationResourceTests|FullyQualifiedName~Work_connection_notice_keeps_all_local_routes_reachable'
dotnet test tests/PrintFlow.Tests/PrintFlow.Tests.csproj --no-restore --filter $filter -- xUnit.ParallelizeTestCollections=false
```
