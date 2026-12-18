const origin = 'https://chatgpt.com';
const conversationPath = /^\/c\/[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;

// The extension has host access only to ChatGPT. Never navigate a project, a
// custom GPT, a pinned tab, or a conversation in another window.
export async function acquireChatTab(tabs, run, conversationId, check = false) {
  const target = conversationId ? '/c/' + conversationId.toLowerCase() : '/';
  if (target !== '/' && !conversationPath.test(target)) throw new Error('Invalid conversation');
  const windowTabs = await tabs.query({ lastFocusedWindow: true });
  const hasSource = conversationId && windowTabs.some(t => t.url?.toLowerCase() === origin + target);
  const candidates = windowTabs
    .filter(t => t.status === 'complete' && !t.pendingUrl && !t.pinned && !t.incognito &&
      !t.discarded && !t.audible && t.url?.startsWith(origin + '/'))
    .map(t => ({ ...t, path: t.url.slice(origin.length) }))
    .filter(t => t.path === '/' || conversationPath.test(t.path))
    .sort((a, b) => Number(!!b.active) - Number(!!a.active) || b.lastAccessed - a.lastAccessed);
  const exact = candidates.filter(t => t.path.toLowerCase() === target);
  // Only the most recent plain conversation can be replaced by a new chat.
  // Prefer an already blank tab. Revisions can also start from a blank tab.
  const other = conversationId
    ? candidates.filter(t => !hasSource && t.path === '/')
    : candidates.filter(t => t.path !== '/').slice(0, 1);
  for (const tab of [...exact, ...other]) {
    const path = (check && !conversationId) || tab.path.toLowerCase() === target ? tab.path : target;
    let result;
    try {
      result = await run(tab.id, { kind: 'reuse', identity: crypto.randomUUID(), from: tab.path, path });
    } catch {
      // Closed or replaced between enumeration and inspection. No prompt has been staged.
      continue;
    }
    if (!result?.ok) continue;
    // ChatGPT's menus rely on foreground animation frames. Background checks
    // can read the button label but miss the plugin list and reasoning slider.
    if (!tab.active) await tabs.update(tab.id, { active: true });
    if (path !== tab.path) await waitForPage(tabs, tab.id, path, tab.path);
    return { id: tab.id, path };
  }
  // Opening a second copy of a busy source risks two replies to the same conversation.
  if (hasSource) throw new Error('Source conversation is busy');
  const created = await tabs.create({ url: origin + target });
  await waitForPage(tabs, created.id, target);
  return { id: created.id, path: target };
}

// A cold Chrome launch may initially have just the bridge tab. Wait for a
// destination before closing it, so we don't terminate the browser and port.
export async function closeLaunchTab(tabs) {
  const self = await tabs.getCurrent();
  if (!self || self.pinned || !self.url?.startsWith('chrome-extension://')) return;
  let closing = false;
  async function close() {
    if (closing) return;
    closing = true;
    tabs.onCreated.removeListener(onCreated);
    const current = await tabs.get(self.id);
    if (current.url === self.url && !current.pinned && !current.pendingUrl) await tabs.remove(self.id);
  }
  function onCreated(tab) {
    if (tab.windowId === self.windowId) void close().catch(() => {});
  }
  tabs.onCreated.addListener(onCreated);
  if ((await tabs.query({ windowId: self.windowId })).some(t => t.id !== self.id)) await close();
}

async function waitForPage(tabs, id, path, previous) {
  const deadline = Date.now() + 15000;
  while (Date.now() < deadline) {
    const tab = await tabs.get(id);
    if (tab.status === 'complete' && !tab.pendingUrl) {
      if (tab.url === origin + path) return;
      if (!previous || tab.url !== origin + previous) throw new Error('Unexpected ChatGPT page');
    }
    await new Promise(resolve => setTimeout(resolve, 100));
  }
  throw new Error('ChatGPT tab load timed out');
}
