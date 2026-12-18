import test from "node:test";
import assert from "node:assert/strict";
import { NativeBridgeClient } from "../bridge-client.js";
test("a diagnostics port advertises its report without claiming submission support", async () => {
  const sent = [], reports = [];
  const port = { postMessage: message => sent.push(message), onMessage: { addListener() {} }, onDisconnect: { addListener() {} } };
  const client = new NativeBridgeClient({ connectNative: () => port }, status => reports.push(status), null, 'verified');
  const diagnostics = { page: 'Unified', signedIn: true, composer: true, attachments: true,
    plugin: null, current: null, options: [] };
  client.connect('F'.repeat(32), diagnostics);
  const hello = sent[0];
  assert.deepEqual(hello.payload.diagnostics, diagnostics);
  assert.equal(hello.payload.supportsChatGptSelection, false);
  await client.receive({ ...hello, kind: 'Ready', payload: { protocolVersion: 1, hostVersion: '1.0.0', available: true } });
  assert.equal(reports.at(-1).available, true);
  await client.receive({ ...hello, kind: 'Request', payload: { promptText: 'No submission allowed', attachments: [] } });
  assert.equal(sent.at(-1).kind, 'Failure');
});
test("unverified extension reports unavailable even if native Ready claims available", async () => {
  const sent = [], reports = []; let receive, disconnect;
  const port = { postMessage: m => sent.push(m), onMessage: { addListener: f => receive = f }, onDisconnect: { addListener: f => disconnect = f } };
  const runtime = { connectNative: name => { assert.equal(name, "com.printflow.ai_design"); return port; } };
  const client = new NativeBridgeClient(runtime, status => reports.push(status)); client.connect();
  assert.equal(sent[0].kind, "Hello"); assert.equal(sent[0].payload.workContractHash, "");
  const base = { protocolVersion: 1, messageId: crypto.randomUUID(), requestId: crypto.randomUUID(), attemptId: crypto.randomUUID(), stateVersion: 1, token: "synthetic" };
  receive({ ...base, kind: "Ready", payload: { available: true, protocolVersion: 1, hostVersion: "1.0.0" } });
  receive({ ...base, kind: "Request", payload: { promptText: "manual prompt", attachments: [] } });
  await client.serial;
  assert.equal(reports.at(-1).available, false); assert.equal(sent.at(-1).kind, "Failure");
  assert.equal(sent.at(-1).payload.code, "WorkContractUnverified");
  disconnect(); assert.equal(reports.at(-1).reason, "BridgeDisconnected");
});
test("missing native host is a structured unavailable status", () => {
  const reports = []; new NativeBridgeClient({ connectNative() { throw new Error("unregistered"); } }, status => reports.push(status)).connect();
  assert.deepEqual(reports.at(-1), { available: false, reason: "BridgeNotConfigured" });
});
