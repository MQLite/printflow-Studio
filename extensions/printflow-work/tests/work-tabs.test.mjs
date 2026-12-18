import assert from 'node:assert/strict';
import test from 'node:test';
import { acquireChatTab, closeLaunchTab } from '../work-tabs.js';

const root = 'https://chatgpt.com/';
const source = 'a9999999-0000-4000-8000-000000000000';
const thread = root + 'c/' + source;
const tab = (id, url, extra) => ({ id, url, status: 'complete', lastAccessed: id, ...extra });

function browser(items, busy = []) {
  const actions = [];
  const tabs = {
    async query(query) { assert.equal(query.lastFocusedWindow, true); return items; },
    async get(id) { return items.find(t => t.id === id); },
    async update(id, patch) {
      actions.push(['activate', id]);
      assert.deepEqual(patch, { active: true });
      for (const t of items) t.active = t.id === id;
    },
    async create({ url }) {
      const created = tab(90, url);
      items.push(created);
      actions.push(['create', url]);
      return created;
    }
  };
  async function run(id, command) {
    const t = await tabs.get(id);
    assert.equal(command.kind, 'reuse');
    assert.equal(new URL(t.url).pathname, command.from);
    if (busy.includes(id)) return { ok: false };
    if (command.path !== command.from) {
      t.url = new URL(command.path, root).href;
      actions.push(['navigate', id, t.url]);
    }
    return { ok: true };
  }
  return { actions, tabs, run, acquire: (id, check) => acquireChatTab(tabs, run, id, check) };
}

test('checks foreground a background conversation once without navigating or multiplying tabs', async () => {
  const b = browser([tab(3, thread)]);
  for (let i = 0; i < 3; i++)
    assert.deepEqual(await b.acquire(undefined, true), { id: 3, path: '/c/' + source });
  assert.deepEqual(b.actions, [['activate', 3]]);
});

test('new requests keep one tab and start at root, never reply in the previous thread', async () => {
  const current = tab(1, thread, { active: true });
  const b = browser([current, tab(2, thread)]);
  for (let i = 0; i < 2; i++) {
    assert.deepEqual(await b.acquire(), { id: 1, path: '/' });
    current.url = thread;
  }
  assert.deepEqual(b.actions, [['navigate', 1, root], ['navigate', 1, root]]);
});

test('reuse a blank tab ahead of replacing any existing conversation', async () => {
  const b = browser([tab(1, thread), tab(2, root), tab(3, root)], [3]);
  assert.equal((await b.acquire()).id, 2);
  assert.deepEqual(b.actions, [['activate', 2]]);
});

test('busy, pinned, loading, special and unrelated tabs are not repurposed', async () => {
  const b = browser([tab(1, root + '?temporary-chat=true'), tab(2, root + 'g/custom'),
    tab(3, root, { pinned: true }), tab(4, root, { status: 'loading' }), tab(5, root, { incognito: true }),
    tab(6, root, { pendingUrl: thread }), tab(7, 'https://chatgpt.com.example/'), tab(8, thread)], [8]);
  await b.acquire();
  await b.acquire(undefined, true);
  assert.deepEqual(b.actions, [['create', root], ['activate', 90]]);
});

test('revisions prefer the exact source and never open a duplicate of a busy source', async () => {
  const items = [tab(1, thread), tab(2, root)];
  const b = browser(items);
  assert.equal((await b.acquire(source)).id, 1);
  const busy = browser(items, [1]);
  await assert.rejects(busy.acquire(source), /busy/);
  assert.deepEqual(busy.actions, []);
  const loading = browser([tab(1, thread, { status: 'loading' }), tab(2, root)]);
  await assert.rejects(loading.acquire(source), /busy/);
  assert.deepEqual(loading.actions, []);
  const blank = browser([tab(2, root)]);
  assert.equal((await blank.acquire(source)).id, 2);
  assert.deepEqual(blank.actions, [['navigate', 2, thread], ['activate', 2]]);
  await assert.rejects(blank.acquire('../other'), /Invalid/);
});

test('a redirect after navigation aborts without opening a second destination', async () => {
  const b = browser([tab(1, thread)]);
  const run = async () => ({ ok: true });
  b.tabs.get = async () => tab(1, root + 'auth/login');
  await assert.rejects(acquireChatTab(b.tabs, run), /Unexpected/);
  assert.deepEqual(b.actions, [['activate', 1]]);
});

test('only close the temporary connection page and never the last Chrome tab', async () => {
  const self = tab(2, 'chrome-extension://example/connect.html#nonce', { windowId: 1 });
  const removed = [];
  let created;
  const tabs = {
    getCurrent: async () => self, get: async () => self, query: async () => [self],
    remove: async id => removed.push(id),
    onCreated: { addListener: f => { created = f; }, removeListener: () => { created = undefined; } }
  };
  await closeLaunchTab(tabs);
  created({ windowId: 2 });
  assert.deepEqual(removed, []);
  created({ windowId: 1 });
  await new Promise(resolve => setImmediate(resolve));
  assert.deepEqual(removed, [2]);
  tabs.query = async () => [self, tab(1, root)];
  tabs.get = async () => tab(2, root);
  await closeLaunchTab(tabs);
  assert.deepEqual(removed, [2]);
});
