import assert from 'node:assert/strict';
import test from 'node:test';
import { runWorkPageCommand } from '../work-page.js';

const originalConversation = 'a9999999-0000-4000-8000-000000000000';

function fixture({ work = true, switchWork = false, attachments = 0, renderParagraphs = false, existingPrompt = '',
  settleAfterInsert = false, posts = true, messages = [] } = {}) {
  const docUrl = new URL('https://chatgpt.com/');
  const editor = { innerText: existingPrompt, focus() {} };
  let modeClicks = 0;
  const toggle = {
    textContent: 'Work',
    getAttribute(name) { return name === 'aria-pressed' ? String(work) : null; },
    click() { modeClicks++; if (switchWork) work = true; }
  };
  let clicks = 0;
  let enteredText = existingPrompt;
  let insertions = 0;
  const send = { disabled: false, click() {
    clicks++;
    docUrl.pathname = '/c/' + originalConversation;
    if (posts) messages.push(enteredText);
  } };
  const stop = {};
  const chips = Array.from({ length: attachments }, () => ({}));
  const form = { querySelectorAll(selector) {
    if (selector.includes('Attach files')) return [{}];
    if (selector.includes('Send')) return [send];
    if (selector.includes('Stop')) return clicks ? [stop] : [];
    if (selector.includes('Remove')) return chips;
    return [];
  } };
  editor.closest = () => form;
  const doc = {
    querySelectorAll(selector) {
      if (selector.includes('aria-pressed')) return [toggle];
      if (selector.includes('Work with ChatGPT')) return work ? [editor] : [];
      if (selector.includes('Ask ChatGPT')) return work ? [] : [editor];
      if (selector.includes('data-user-message-bubble')) return messages.map(innerText => ({ innerText }));
      return [];
    },
    execCommand(command, _, text) {
      assert.equal(command, 'insertText');
      assert.equal(work, true, 'the Work mode must be active before entering the prompt');
      insertions++;
      enteredText = text;
      if (settleAfterInsert) {
        editor.innerText = text.replace('\n\n', '\n');
        return false;
      }
      editor.innerText = text;
      if (renderParagraphs) {
        const lines = text.split('\n');
        editor.innerText = lines.join('\n\n');
        editor.childNodes = lines.map(line => {
          const trailingBreak = { nodeName: 'BR', classList: { contains: value => value === 'ProseMirror-trailingBreak' } };
          return { tagName: 'P', innerText: line || '\n', childNodes: line ? [] : [trailingBreak], firstChild: line ? null : trailingBreak };
        });
      }
      return true;
    }
  };
  return { doc, url: docUrl, state: {}, visible: () => true,
    waitForUpdate: settleAfterInsert ? async () => { editor.innerText = enteredText; } : undefined,
    get clicks() { return clicks; }, get insertions() { return insertions; }, get modeClicks() { return modeClicks; } };
}

const identity = 'distinct-request/attempt';
const prompt = '一张白底青绿色圆形图片。';

function unified({ signedIn = true, draft = '', chinese = false } = {}) {
  const page = fixture({ existingPrompt: draft });
  const original = page.doc.querySelectorAll;
  const input = original('Work with ChatGPT')[0];
  const form = input.closest('form');
  const inForm = form.querySelectorAll;
  const model = { innerText: '6.2 Sol High', getAttribute: () => null,
    querySelectorAll: s => s.includes('data-model-selection-label') ? [{ innerText: '6.2 Sol' }] : [] };
  const attach = { getAttribute: () => null };
  form.querySelectorAll = s => s.includes('navigation-target="reasoning"') ? [model] :
    s.includes('Attach files') ? [attach] : inForm(s);
  page.doc.querySelectorAll = s => {
    if (s.includes('aria-pressed') || s.includes('Work with ChatGPT')) return [];
    if (s.includes('login-button')) return signedIn ? [] : [{}];
    if (s.includes('Open profile menu')) return signedIn ? [attach] : [];
    if (s.includes(chinese ? '与 ChatGPT 聊天' : 'Ask ChatGPT')) return [input];
    return original(s);
  };
  page.model = model;
  return page;
}

test('unified composer uses the authenticated model picker, rechecks the choice and binds the new message', async () => {
  for (const chinese of [false, true]) {
    const page = unified({ chinese });
    const selection = { model: 'GPT-6.2 Sol', level: 'High' };
    assert.deepEqual(await runWorkPageCommand({ kind: 'stage', identity, prompt, selection }, page), { ok: true });
    const permit = { kind: 'submit', identity, permitId: 'permit-1', expiresAt: Date.now() + 5000 };
    page.model.innerText = '6.2 Sol Medium';
    assert.equal((await runWorkPageCommand(permit, page)).reason, 'WorkModelChanged');
    assert.equal(page.clicks, 0);
    page.model.innerText = '6.2 Sol High';
    assert.deepEqual(await runWorkPageCommand(permit, page), { ok: true, conversation: originalConversation, observed: selection });
    assert.equal(page.clicks, 1);
  }
});

test('merged page diagnostics and refusal never write or send, including a missing requested model', async () => {
  for (const [page, reason] of [[unified({ signedIn: false }), 'WorkLoginRequired'],
    [unified({ draft: 'mine' }), 'WorkComposerChanged'], [unified(), 'WorkModelUnavailable']]) {
    const check = await runWorkPageCommand({ kind: 'check', identity }, page);
    assert.equal(check.signedIn, reason !== 'WorkLoginRequired');
    const stage = await runWorkPageCommand({ kind: 'stage', identity, prompt,
      selection: { model: 'GPT-9 Example', level: 'High' } }, page);
    assert.equal(stage.reason, reason);
    assert.equal(page.insertions, 0);
    assert.equal(page.clicks, 0);
  }
});

test('missing, disabled or ambiguous file inputs block attachments before prompt insertion', async () => {
  for (const inputs of [[], [{ disabled: true }], [{}, {}]]) {
    const page = unified();
    const form = page.doc.querySelectorAll('Ask ChatGPT')[0].closest('form');
    const original = form.querySelectorAll;
    form.querySelectorAll = s => s.includes('Attach files') ? inputs : original(s);
    const result = await runWorkPageCommand({ kind: 'stage', identity, prompt,
      attachmentNames: ['attachment-01.png'] }, page);
    assert.equal(result.reason, 'WorkAttachmentsUnavailable');
    assert.equal(page.insertions, 0);
    assert.equal(page.clicks, 0);
    assert.equal((await runWorkPageCommand({ kind: 'stage', identity, prompt }, page)).ok, true);
  }
});

test('reuse refuses drafts, uploads, active generation, open dialogs and unconfirmed sends', async () => {
  for (const scenario of ['draft', 'attachment', 'generating', 'dialog', 'unconfirmed', 'redirect']) {
    const page = unified({ draft: scenario === 'draft' ? 'unfinished' : '' });
    const query = page.doc.querySelectorAll;
    const form = query('Ask ChatGPT')[0].closest('form');
    const formQuery = form.querySelectorAll;
    if (scenario === 'attachment') form.querySelectorAll = s => s.includes('Remove') ? [{}] : formQuery(s);
    if (scenario === 'generating') page.doc.querySelectorAll = s => s.includes('stop-button') ? [{}] : query(s);
    if (scenario === 'dialog') page.doc.querySelectorAll = s => s.includes('aria-modal') ? [{}] : query(s);
    if (scenario === 'unconfirmed') Object.assign(page.state, { identity, clicked: true });
    if (scenario === 'redirect') page.url.search = '?temporary-chat=true';
    const reuse = { kind: 'reuse', identity, from: '/', path: '/c/' + originalConversation };
    assert.equal((await runWorkPageCommand(reuse, page)).ok, false, scenario);
    assert.equal(page.insertions, 0);
    assert.equal(page.clicks, 0);
  }
});

test('reuse recognizes an unaccepted Tab suggestion without discarding real composer content', async () => {
  for (const scenario of ['suggestion', 'typed', 'accepted', 'another paragraph', 'other widget', 'not empty']) {
    const page = unified();
    const path = '/c/' + originalConversation;
    page.url.pathname = path;
    const visits = [];
    page.url.assign = url => visits.push(url);
    const input = page.doc.querySelectorAll('Ask ChatGPT')[0];
    const widget = { matches: selector => scenario !== 'other widget' &&
      selector === 'span.ProseMirror-widget[data-cumberbatch][inert][aria-hidden="true"][contenteditable="false"]' };
    const separator = { matches: selector => selector === 'img.ProseMirror-separator' };
    const br = { matches: selector => selector === 'br.ProseMirror-trailingBreak' };
    const text = { nodeName: '#text', textContent: 'mine' };
    const children = [widget, separator, br];
    if (scenario === 'typed') children.unshift(text);
    if (scenario === 'accepted') children[0] = text;
    const paragraph = { tagName: 'P', innerText: 'Suggested question\nPress Tab to accept',
      getAttribute: name => name === 'data-empty-paragraph' && scenario !== 'not empty' ? 'true' : null,
      childNodes: children, firstChild: children[0] };
    input.childNodes = [paragraph];
    if (scenario === 'another paragraph')
      input.childNodes.push({ tagName: 'P', innerText: 'mine', childNodes: [text], firstChild: text });
    const result = await runWorkPageCommand({ kind: 'reuse', identity, from: path, path: '/' }, page);
    assert.equal(result.ok, scenario === 'suggestion', scenario);
    assert.deepEqual(visits, scenario === 'suggestion' ? ['https://chatgpt.com/'] : [], scenario);
    assert.equal(page.insertions, 0);
    assert.equal(page.clicks, 0);
  }
});

test('a completed page can accept a new revision but rejects the previous permit', async () => {
  const page = unified();
  const path = '/c/' + originalConversation;
  page.url.pathname = path;
  Object.assign(page.state, { identity, clicked: true, completed: true, prompt: 'old' });
  assert.equal((await runWorkPageCommand({ kind: 'reuse', identity, from: path, path }, page)).ok, true);
  assert.deepEqual(page.state, {});
  const stage = { kind: 'stage', identity: 'next', prompt, followUpConversationId: originalConversation };
  assert.equal((await runWorkPageCommand(stage, page)).ok, true);
  const permit = { kind: 'submit', identity, permitId: 'old', expiresAt: Date.now() + 5000 };
  assert.equal((await runWorkPageCommand(permit, page)).ok, false);
  assert.equal(page.clicks, 0);
});

test('idle chat navigation is bound to the inspected path and a same-origin destination', async () => {
  const page = unified();
  const path = '/c/' + originalConversation;
  page.url.pathname = path;
  const visits = [];
  page.url.assign = url => visits.push(url);
  const reuse = { kind: 'reuse', identity, from: path, path: '/' };
  for (const change of [{ from: '/' }, { path: '//example.com' }, { path: '/c/' + crypto.randomUUID() }])
    assert.equal((await runWorkPageCommand({ ...reuse, ...change }, page)).ok, false);
  assert.equal((await runWorkPageCommand(reuse, page)).ok, true);
  assert.deepEqual(visits, ['https://chatgpt.com/']);
  assert.equal(page.insertions, 0);
  assert.equal(page.clicks, 0);
});

test('merged original conversation accepts a follow-up without clicking a Work toggle', async () => {
  const page = unified();
  page.url.pathname = '/c/' + originalConversation;
  assert.equal((await runWorkPageCommand({ kind: 'stage', identity, prompt, followUpConversationId: originalConversation }, page)).ok, true);
  assert.equal(page.modeClicks, 0);
});

test('inline plugin descriptions keep an exact, distinct plugin name for diagnostics and PDF staging', async () => {
  for (const name of ['PrintFlow Studio', 'PrintFlow Studio Plus', 'Other']) {
    const page = unified();
    const docQuery = page.doc.querySelectorAll;
    const form = docQuery('Ask ChatGPT')[0].closest('form');
    const query = form.querySelectorAll;
    let expanded = false;
    const add = { click() { expanded = !expanded; }, getAttribute: () => String(expanded) };
    const description = 'Returns generated test images to PrintFlow Studio';
    const plugin = {
      innerText: name + ' ' + description,
      hasAttribute: attr => attr === 'data-plugin-impression-id',
      querySelectorAll: selector => selector === 'span' ?
        [{ childNodes: [name, ' ', description].map(textContent => ({ nodeType: 3, textContent })) }] : []
    };
    form.querySelectorAll = s => s.includes('add-context') ? [add] : query(s);
    page.doc.querySelectorAll = s => s.includes('data-list-navigation-item') && expanded ? [plugin] : docQuery(s);
    const valid = name === 'PrintFlow Studio';
    const check = await runWorkPageCommand({ kind: 'check', identity }, page);
    assert.equal(check.plugin, valid ? true : null);
    assert.equal(page.insertions, 0);
    const stage = await runWorkPageCommand({ kind: 'stage', identity, prompt, requiresPlugin: true }, page);
    assert.equal(stage.ok, valid);
    assert.equal(page.insertions, valid ? 1 : 0);
    assert.equal(expanded, false);
    assert.equal(page.clicks, 0);
  }
});

test('merged PDF requests require a unique available plugin and a readable model before staging', async () => {
  for (const scenario of ['unknown', 'duplicate', 'disabled', 'no-model']) {
    const page = unified();
    if (scenario === 'no-model') page.model.innerText = '';
    const docQuery = page.doc.querySelectorAll;
    const form = docQuery('Ask ChatGPT')[0].closest('form');
    const query = form.querySelectorAll;
    let expanded = false;
    const add = { click() { expanded = !expanded; }, getAttribute: () => String(expanded) };
    const plugin = { innerText: 'PrintFlow Studio\nDescription', disabled: scenario === 'disabled' };
    form.querySelectorAll = s => s.includes('add-context') ? [add] : query(s);
    page.doc.querySelectorAll = s => s.includes('data-list-navigation-item') ?
      (scenario === 'unknown' ? [] : scenario === 'duplicate' ? [plugin, plugin] : [plugin]) : docQuery(s);
    const result = await runWorkPageCommand({ kind: 'stage', identity, prompt, requiresPlugin: true }, page);
    assert.equal(result.reason, scenario === 'no-model' ? 'WorkModelUnavailable' : 'WorkPluginUnavailable');
    assert.equal(expanded, false);
    assert.equal(page.insertions, 0);
  }
});

test('a merged follow-up waits for its model, enumerates real stops, restores each model, then applies an override', async t => {
  const page = unified();
  page.url.pathname = '/c/' + originalConversation;
  const query = page.doc.querySelectorAll;
  const input = query('Ask ChatGPT')[0];
  page.doc.querySelectorAll = s => s.includes('Ask ChatGPT') ? [] :
    s.includes('Work with ChatGPT') ? [input] : query(s);
  const levels = [['Instant', 'Medium', 'High'], ['Light', 'High', 'Pro']];
  const names = ['6.2 Sol', '6.3 Astra'];
  let active = 0, expanded = false, choosing = false;
  const positions = [1, 0];
  const level = () => levels[active][positions[active]];
  const button = page.model;
  button.innerText = '';
  const update = () => { button.innerText = names[active] + ' ' + level(); };
  page.waitForUpdate = async () => { update(); page.waitForUpdate = undefined; };
  button.querySelectorAll = () => [{ innerText: names[active] }];
  button.click = () => { expanded = !expanded; update(); };
  button.getAttribute = k => k === 'aria-expanded' ? String(expanded) : k === 'aria-controls' ? 'menu' : null;
  const radios = names.map((name, index) => ({
    innerText: 'GPT-' + name,
    getAttribute: k => k === 'aria-checked' ? String(active === index) : null,
    click() { assert.equal(choosing, true); active = index; choosing = false; }
  }));
  const slider = { getAttribute: k => String(k === 'aria-valuemax' ? levels[active].length - 1 : positions[active]) };
  const power = { querySelectorAll: () => [slider], getAttribute: () => null,
    dispatchEvent(e) { positions[active] += e.key === 'ArrowRight' ? 1 : -1; } };
  const header = { get innerText() { return names[active] + '\n' + level(); }, click() { choosing = true; } };
  page.doc.getElementById = id => id === 'menu' && { querySelectorAll(s) {
    if (s.includes('menuitemradio')) return radios;
    if (s.includes('reasoning-slider')) return choosing ? [] : [power];
    return [header];
  } };
  const old = globalThis.KeyboardEvent;
  globalThis.KeyboardEvent = class { constructor(type, init) { this.key = init.key; } };
  t.after(() => { if (old) globalThis.KeyboardEvent = old; else delete globalThis.KeyboardEvent; });
  const common = { identity, followUpConversationId: originalConversation };
  const report = await runWorkPageCommand({ ...common, kind: 'check' }, page);
  assert.equal(report.page, 'Unified');
  assert.equal(report.options.length, 6);
  assert.deepEqual(report.current, { model: 'GPT-6.2 Sol', level: 'Medium' });
  assert.deepEqual(positions, [1, 0]);
  assert.equal(expanded, false);
  assert.equal(page.insertions, 0);
  const selection = { model: 'GPT-6.3 Astra', level: 'High' };
  assert.deepEqual(await runWorkPageCommand({ ...common, kind: 'stage', prompt, selection }, page), { ok: true });
  assert.equal(button.innerText, '6.3 Astra High');
  assert.equal(page.clicks, 0);
});

test('a legacy source with no root toggle allows only the original conversation and an unmodified model', async () => {
  for (const explicit of [false, true]) {
    const page = fixture();
    const query = page.doc.querySelectorAll;
    page.doc.querySelectorAll = s => s.includes('aria-pressed') ? [] : query(s);
    page.url.pathname = '/c/' + originalConversation;
    const staged = await runWorkPageCommand({ kind: 'stage', identity, prompt, followUpConversationId: originalConversation,
      selection: explicit ? { model: 'GPT-6.2 Sol', level: 'High' } : null }, page);
    if (explicit) {
      assert.equal(staged.reason, 'WorkModelUnavailable');
      assert.equal(page.insertions, 0);
    } else {
      assert.equal(staged.ok, true);
      assert.equal((await runWorkPageCommand({ kind: 'submit', identity, permitId: 'permit-1',
        expiresAt: Date.now() + 5000 }, page)).conversation, originalConversation);
    }
  }
});

test('a follow-up is staged and sent in the original conversation and requires a new message', async () => {
  for (const posts of [true, false]) {
    const page = fixture({ posts, messages: [prompt] });
    page.url.pathname = '/c/' + originalConversation;
    const stage = { kind: 'stage', identity, prompt, followUpConversationId: originalConversation };
    assert.equal((await runWorkPageCommand(stage, page)).ok, true);
    assert.equal(page.clicks, 0);
    const permit = { kind: 'submit', identity, permitId: 'permit-1', expiresAt: Date.now() + 5000 };
    const receipt = await runWorkPageCommand(permit, page);
    assert.deepEqual(receipt, posts ? { ok: true, conversation: originalConversation } :
      { ok: false, reason: 'WorkSubmitUnconfirmed' });
    assert.equal(page.clicks, 1);
    assert.equal(page.modeClicks, 0);
  }
});

test('a follow-up refuses a different conversation before staging and before the permitted click', async () => {
  const page = fixture();
  const stage = { kind: 'stage', identity, prompt, followUpConversationId: originalConversation };
  assert.equal((await runWorkPageCommand(stage, page)).ok, false);
  assert.equal(page.insertions, 0);
  page.url.pathname = '/c/' + originalConversation;
  assert.equal((await runWorkPageCommand(stage, page)).ok, true);
  page.url.pathname = '/c/c9999999-0000-4000-8000-000000000000';
  const permit = { kind: 'submit', identity, permitId: 'permit-1', expiresAt: Date.now() + 5000 };
  assert.equal((await runWorkPageCommand(permit, page)).ok, false);
  assert.equal(page.clicks, 0);
});

test('a staged Work prompt is clicked once and a replay cannot click again', async () => {
  const page = fixture();
  assert.equal((await runWorkPageCommand({ kind: 'stage', identity, prompt }, page)).ok, true);
  assert.equal(page.clicks, 0);
  const command = { kind: 'submit', identity, permitId: 'permit-1', expiresAt: Date.now() + 5000 };
  assert.equal((await runWorkPageCommand({ ...command, identity: 'old-attempt' }, page)).ok, false);
  assert.equal(page.clicks, 0);
  assert.equal((await runWorkPageCommand(command, page)).ok, true);
  assert.equal((await runWorkPageCommand(command, page)).ok, false);
  assert.equal(page.clicks, 1);
  assert.equal(page.modeClicks, 0);
});

test('a fresh empty Chat tab switches to Work before accepting the prompt or attachments', async () => {
  const page = fixture({ work: false, switchWork: true });
  assert.deepEqual(await runWorkPageCommand({ kind: 'stage', identity, prompt,
    attachmentNames: ['attachment-01.png'] }, page), { ok: true });
  assert.equal(page.modeClicks, 1);
  assert.equal(page.insertions, 1);
  assert.equal(page.clicks, 0);
});

test('unconfirmed Work mode refuses input and upload; existing Chat drafts are left alone', async () => {
  const unavailable = fixture({ work: false });
  const occupied = fixture({ work: false, switchWork: true, existingPrompt: 'Unsent draft' });
  for (const page of [unavailable, occupied]) {
    assert.equal((await runWorkPageCommand({ kind: 'stage', identity, prompt,
      attachmentNames: ['attachment-01.png'] }, page)).ok, false);
    assert.equal((await runWorkPageCommand({ kind: 'file-chunk', identity,
      name: 'attachment-01.png', data: 'AA==' }, page)).ok, false);
    assert.equal(page.insertions, 0);
    assert.equal(page.clicks, 0);
  }
  assert.equal(unavailable.modeClicks, 1);
  assert.equal(occupied.modeClicks, 0);
});

test('non-Work composer and an unexpected attachment cannot stage a pure-text submission', async () => {
  for (const page of [fixture({ work: false }), fixture({ attachments: 1 })]) {
    assert.equal((await runWorkPageCommand({ kind: 'stage', identity, prompt }, page)).ok, false);
    assert.equal((await runWorkPageCommand({ kind: 'submit', identity, permitId: 'permit-1', expiresAt: Date.now() + 5000 }, page)).ok, false);
    assert.equal(page.clicks, 0);
  }
});

test('paragraph display spacing does not change a multiline prompt or its intentional blank line', async () => {
  const page = fixture({ renderParagraphs: true });
  const multiline = '参考图片：attachment-01.png\r\n\r\n生成一张白底蓝色三角形图片。';
  assert.equal((await runWorkPageCommand({ kind: 'stage', identity, prompt: multiline }, page)).ok, true);
  const permit = { kind: 'submit', identity, permitId: 'permit-1', expiresAt: Date.now() + 5000 };
  const paragraphs = page.doc.querySelectorAll('[aria-label="Work with ChatGPT"]')[0].childNodes;
  paragraphs[0].innerText = '参考图片：attachment-02.png';
  assert.equal((await runWorkPageCommand(permit, page)).ok, false);
  assert.equal(page.clicks, 0);
  paragraphs[0].innerText = '参考图片：attachment-01.png';
  assert.equal((await runWorkPageCommand(permit, page)).ok, true);
  assert.equal(page.clicks, 1);
});

test('a retry accepts its exact restored prompt without overwriting another draft', async () => {
  const matching = fixture({ existingPrompt: prompt });
  assert.equal((await runWorkPageCommand({ kind: 'stage', identity, prompt }, matching)).ok, true);
  assert.equal(matching.insertions, 0);
  const different = fixture({ existingPrompt: 'Other draft' });
  const result = await runWorkPageCommand({ kind: 'stage', identity, prompt }, different);
  assert.deepEqual(result, { ok: false, reason: 'WorkComposerChanged' });
  assert.equal(different.insertions, 0);
});

test('staging waits for the exact multiline editor content after one insert attempt', async () => {
  const page = fixture({ settleAfterInsert: true });
  const multiline = '使用附件中的参考图。\n\n请生成红色三角形。';
  const result = await runWorkPageCommand({ kind: 'stage', identity, prompt: multiline,
    attachmentNames: ['attachment-01.png'] }, page);
  assert.deepEqual(result, { ok: true });
  assert.equal(page.insertions, 1);
  assert.equal(page.clicks, 0);
});

test('staging accepts two request-specific upload names', async () => {
  const page = fixture();
  const names = ['attachment-01-0123456789abcdef0123456789abcdef.png',
    'attachment-02-0123456789abcdef0123456789abcdef.png'];
  const result = await runWorkPageCommand({ kind: 'stage', identity, prompt: names.join('\n'),
    attachmentNames: names }, page);
  assert.deepEqual(result, { ok: true });
  assert.equal(page.clicks, 0);
});
