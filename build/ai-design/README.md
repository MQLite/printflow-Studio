# Prepared local native-host trial tools

These tools target one current-user browser binding at a time: `HKCU\Software\Google\Chrome\NativeMessagingHosts\com.printflow.ai_design` for the Chrome trial, or `HKCU\Software\Microsoft\Edge\NativeMessagingHosts\com.printflow.ai_design` for Edge. They also own three registration files in `%LOCALAPPDATA%\PrintFlowStudio\AiDesignBridge`. They do not install services, startup entries or scheduled tasks. They leave requests, attachments and downloaded files intact.

Ordinary registration leaves Work generation unavailable. See the opt-in Chrome trial below for the isolated handshake and Studio submission flow.

Build the Release native host first. When Chrome control is available, load `extensions/printflow-work` as an unpacked extension and obtain its actual 32-character ID from Chrome. Use that ID, the absolute path to the built `PrintFlow.NativeHost.exe`, the intended Workspace Root and an existing managed download directory. Do not use the synthetic ID in tests for a real trial.

Preview the exact manifest/configuration without writes:

```powershell
./build/ai-design/Register-NativeHost.ps1 -Browser Chrome -ExtensionId '<actual ID>' -HostPath '<absolute exe path>' -WorkspaceRoot '<absolute workspace>' -DownloadRoot '<absolute download directory>' -ValidateOnly
```

Registration uses the same arguments without `-ValidateOnly`; `-WhatIf` is also supported. The preview includes the manifest, local configuration and ownership record with its selected browser and registry key. Omit `-Browser` to target Edge for existing callers. Click the extension action to connect the persistent native port. Stop active requests and disconnect the extension before changing roots or rolling back. Existing registration or bindings are refused; explicitly roll back the matching owned registration before another registration.

Preview ownership checks with `./build/ai-design/Unregister-NativeHost.ps1 -ValidateOnly`. Explicit rollback uses the same command without `-ValidateOnly`. Rollback selects the registry key from the saved ownership record; no browser argument is needed. It refuses modified manifest/configuration, inconsistent browser identity or a changed binding, and deletes only the matching key and its three registration files. Idle lock/status files may remain; they establish no channel readiness.

Record the real trial separately: actual extension ID/origin, pinned version/root, Hello status, unavailable Work reason, matching rollback, absence of the exact registry binding, and absence of new startup/service entries. Current local protocol and preview tests do not substitute for this browser evidence.

## Studio cold-start ChatGPT submission trial

Deploy the Studio and native host builds with the complete unpacked extension at its registered path. Bump the extension manifest, version.js and AiDesignBridgeConfiguration.WorkExtensionVersion together whenever worker or page code changes. The first cold connection or check compares the worker build to Studio through the live native heartbeat. A mismatch opens the private refresh page once under the workstation lease, then reconnects with a fresh nonce. A second mismatch blocks sending. An unrelated connection, missing host or timeout cannot trigger reload. No browser management permission is required.

For regional Work file delivery, an existing regional HTTPS source rule with workRawFile set to true and pathPrefix set to /files/ can opt in with allowWorkRegions set to true. Restart the local receiver while idle after updating its private configuration. Only regional sdmntpr storage hosts under oaiusercontent.com and /files/{uuid}/raw paths qualify. Exact origin matching remains the default. Do not store credentials or signed download URLs in logs.

In the AI design workbench choose **ChatGPT**, expand its settings and run the connection check. The check uses an idle ChatGPT page in the configured profile when available. It reports local bridge availability, sign-in and composer evidence, attachment input availability, a visible PrintFlow Studio plugin entry, the local receiver pipe and the current model. A reachable pipe alone cannot establish successful PDF return. Check the task for an imported PDF before relying on delivery.

The model list comes from the conversation's picker. With an empty composer the check visits available model and reasoning controls and restores the initial selections. Choose an available pair for this task or save it as the workspace default. A revision follows the source conversation unless overridden. The history records requested and observed picker values. The website may route individual tools internally.

**自动生图 / Generate image** reuses the last successful native connection while its profile, launch nonce, connection ID and liveness checks still match. Cold connections and manual diagnostics use a temporary extension tab that closes after handoff. Studio no longer forces a new Chrome window.

In the last focused Chrome window, generation first looks for an idle ChatGPT home page, then tries to navigate the most recent ordinary conversation to a fresh chat in the same tab. A revision prefers its original conversation. A busy source blocks the revision. Drafts, attachments, active generation and pinned tabs prevent reuse. If no eligible page is available the bridge can open one ChatGPT tab.

Unified pages require a signed-in composer and a readable model. A separate Chat/Work page must switch to Work before staging. For PDF delivery the unified composer also requires the PrintFlow Studio plugin. The bridge verifies each attachment and rechecks the model and exact prompt before consuming a single send permit. A changed model, occupied composer or ambiguous page blocks submission.

If a completed conversation reports a delivery error, check whether Studio already accepted the task. Only for an outstanding request with a confirmed tool failure and no receipt, ask ChatGPT in that conversation to copy the existing PDF into its current working directory, verify the copy is readable and has one page, then deliver the copy once using that revision's original request, attempt and ticket. Keep the ticket private. Avoid repeating generation or resending a request of uncertain status.

During the December 2026 Chrome trial, the web tool occasionally reported `INVALID_ARGUMENT`. An explicit delivery-only follow-up succeeded with Sol High. Subsequent layout revisions returned automatically with both Sol High and Astra High. Studio never changes models to recover from a failed tool call.

For the opted-in trial only, use the actual unpacked extension ID and the profile-directory basename shown by Chrome (for example, `Default` or `Profile 2`). Use the same isolated Workspace Root as the running Studio build:

```powershell
./build/ai-design/Register-NativeHost.ps1 -Browser Chrome -ExtensionId '<actual ID>' -HostPath '<absolute trial native host exe>' -WorkspaceRoot '<absolute trial workspace>' -DownloadRoot '<existing isolated directory>' -EnableTextSubmissionTrial -ChromeProfileDirectory '<actual profile directory>' -ValidateOnly
```

After successful preview, use the same command without `-ValidateOnly` to register. Load or reload the corresponding unpacked extension before exiting Chrome. For an attachment trial, open a saved Studio draft with a synthetic reference image. Verify that Chrome has exited and click **自动生图** once. Observe the ready file chip, one exact prompt in a new Work conversation, and the submitted status in Studio. Automatic final PDF return requires the receiver setup below and a matching native host build.

The ordinary registration keeps the Work contract unverified. Trial mode uses a distinct contract hash and fixed extension launch page. Remove the trial's matching registration with the documented rollback after Chrome has exited.

See the [Studio final PDF return trial](../../docs/codex/printflow-ai-design-backlog/WORK_RESULT_TRIAL.md) for local setup and acceptance.
