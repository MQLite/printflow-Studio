import { NativeBridgeClient } from './bridge-client.js';
import { workTextTrialContract } from './work-contract.js';
import { runWorkPageCommand } from './work-page.js';
import { WorkSubmission } from './work-submission.js';
import { MAX_RAW_CHUNK } from './protocol.js';

const page = {
  async create(followUpConversationId) {
    const path = followUpConversationId ? '/c/' + followUpConversationId : '/';
    const created = await chrome.tabs.create({ url: 'https://chatgpt.com' + path });
    const deadline = Date.now() + 15000;
    while (Date.now() < deadline) {
      const tab = await chrome.tabs.get(created.id);
      if (tab.status === 'complete') {
        const url = new URL(tab.url);
        if (url.origin !== 'https://chatgpt.com' || url.pathname.toLowerCase() !== path)
          throw new Error('Unexpected Work page');
        return created.id;
      }
      await new Promise(resolve => setTimeout(resolve, 100));
    }
    throw new Error('Work tab load timed out');
  },
  async run(tabId, command) {
    const [frame] = await chrome.scripting.executeScript({
      target: { tabId }, func: runWorkPageCommand, args: [command]
    });
    return frame?.result;
  },
  async upload(tab, identity, file) {
    for (let offset = 0; offset < file.size; offset += MAX_RAW_CHUNK) {
      const bytes = new Uint8Array(await file.slice(offset, offset + MAX_RAW_CHUNK).arrayBuffer());
      const data = btoa(Array.from(bytes, byte => String.fromCharCode(byte)).join(''));
      const staged = await this.run(tab, { kind: 'file-chunk', identity, name: file.name, data });
      if (!staged?.ok) return staged;
    }
    return this.run(tab, { kind: 'upload', identity, name: file.name, size: file.size, mediaType: file.type });
  }
};
const work = new WorkSubmission(page);

async function checkPage(launchNonce, check) {
  const followUpConversationId = check === '1' ? undefined : check;
  let diagnostics;
  try {
    const tab = await page.create(followUpConversationId);
    diagnostics = await page.run(tab, { kind: 'check', identity: launchNonce, followUpConversationId });
  } catch {
    // Redirects and unavailable pages do not invalidate the local native connection.
  }
  if (!diagnostics?.page) diagnostics = { page: 'Unknown', signedIn: false, composer: false,
    attachments: false, plugin: null, current: null, options: [] };
  // A second port never displaces a generation in progress.
  return new Promise(resolve => {
    const probe = new NativeBridgeClient(chrome.runtime, status => {
      if (status.reason === 'BridgeConnecting') return;
      resolve(status.available);
      setTimeout(() => probe.port?.disconnect(), 4000);
    }, null, workTextTrialContract);
    probe.connect(launchNonce, diagnostics);
    setTimeout(() => { probe.port?.disconnect(); resolve(false); }, 12000);
  });
}

const bridge = new NativeBridgeClient(chrome.runtime, status => {
  void chrome.action.setBadgeText({ text: status.available ? 'ON' : 'OFF' });
  void chrome.action.setTitle({ title: 'PrintFlow bridge: ' + (status.reason ?? 'available') });
}, work, workTextTrialContract);

chrome.action.onClicked.addListener(() => bridge.connect());
chrome.runtime.onMessage.addListener((message, sender, respond) => {
  if (message?.kind !== 'OpenPrintFlowBridge' || sender.id !== chrome.runtime.id ||
      sender.url?.split('#')[0] !== chrome.runtime.getURL('connect.html') || !/^[A-F0-9]{32}$/.test(message.launchNonce)) return;
  if (message.check != null) {
    if (!/^(1|[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})$/.test(message.check)) return;
    checkPage(message.launchNonce, message.check).then(respond, () => respond(false));
    return true;
  }
  bridge.connect(message.launchNonce);
  respond(true);
});
