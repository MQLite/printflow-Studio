import { closeLaunchTab } from './work-tabs.js';

const status = document.querySelector('p');
try {
  const match = /^#([A-F0-9]{32})(?:\?check=(1|[0-9a-f-]{36}))?$/.exec(location.hash);
  if (!match) throw new Error("Invalid PrintFlow launch");
  const [, launchNonce, check] = match;
  const accepted = await chrome.runtime.sendMessage({ kind: 'OpenPrintFlowBridge', launchNonce, check });
  status.textContent = accepted ? (check ? 'ChatGPT connection check completed.' :
    'PrintFlow Studio is waiting for the local bridge.') : 'PrintFlow bridge unavailable.';
  if (accepted) await closeLaunchTab(chrome.tabs);
} catch {
  status.textContent = 'PrintFlow bridge unavailable.';
}
