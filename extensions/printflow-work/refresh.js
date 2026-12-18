import { refreshExtension } from './version.js';
import { closeLaunchTab } from './work-tabs.js';

// This extension-only page is loaded from the installed files even when the
// previous worker predates refresh support. Consume the fragment before reload.
if (!refreshExtension(chrome.runtime, location.hash, () => history.replaceState(null, '', location.pathname)))
  await closeLaunchTab(chrome.tabs);
