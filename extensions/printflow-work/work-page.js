// Chrome injects this function by value into the extension's isolated world.
export async function runWorkPageCommand(command, testPage) {
  const doc = testPage?.doc ?? globalThis.document;
  const url = testPage?.url ?? globalThis.location;
  const state = testPage?.state ?? (globalThis.__printflowWorkPage ??= {});
  const visible = testPage?.visible ?? (element => element.getClientRects().length > 0 &&
    getComputedStyle(element).visibility === 'visible');
  const find = (parent, selector, match = () => true) => {
    const matches = Array.from(parent.querySelectorAll(selector)).filter(e => visible(e) && match(e));
    return matches.length === 1 ? matches[0] : null;
  };
  const fail = reason => ({ ok: false, reason });
  const enabled = e => !e.disabled && e.getAttribute?.('aria-disabled') !== 'true';
  const any = (parent, selector) => Array.from(parent.querySelectorAll(selector)).some(visible);
  const workToggle = () => find(doc, 'button[aria-pressed]', e => /^(Work|工作)$/.test(e.textContent.trim()));
  const chatEditor = () => find(doc, '[role="textbox"][contenteditable="true"]:is([aria-label="Ask ChatGPT"], [aria-label="与 ChatGPT 聊天"], [aria-label="询问 ChatGPT"], [aria-label="向 ChatGPT 提问"])');
  const workEditor = () => find(doc, '[role="textbox"][contenteditable="true"]:is([aria-label="Work with ChatGPT"], [aria-label="与 ChatGPT 一起工作"], [aria-label="与 ChatGPT 协作"])');
  const loggedOut = () => any(doc, '[data-testid="login-button"], button[aria-label="Log in"], button[aria-label="登录"]');
  const pickerSelector = 'button[data-composer-navigation-target="reasoning"], button[aria-label="Select ChatGPT model"], button[aria-label="选择 ChatGPT 模型"]';
  const picker = form => form && find(form, pickerSelector, enabled);
  const attachedInputs = form => form.querySelectorAll('input[type="file"]:is([aria-label="Attach files"],[aria-label="附加文件"],[aria-label="添加文件"],[aria-label="上传文件"])');
  const sendButton = form => find(form, 'button[type="submit"]:is([aria-label="Send"], [aria-label="发送"], [aria-label="发送提示"]), button[data-testid="send-button"]', enabled);
  const authenticated = form => !loggedOut() && picker(form) && Array.from(doc.querySelectorAll(
    'button[aria-label="Open profile menu"], button[aria-label="打开个人资料菜单"], button[aria-label="打开个人档案菜单"], [data-testid="accounts-profile-button"]')).some(enabled);
  const unifiedEditor = () => {
    // Existing conversations can still say "Work with ChatGPT" in the merged product.
    const input = chatEditor() || workEditor();
    return input && !workToggle() && authenticated(input.closest('form')) ? input : null;
  };
  const editor = () => state.unified ? unifiedEditor() : workEditor();
  // Some old /c/ pages lack the root mode switch. A loading or disabled picker
  // still identifies a modern page and must never bypass model verification.
  const legacySource = () => {
    const input = workEditor();
    const form = input?.closest('form');
    return form && !loggedOut() && !chatEditor() && !form.querySelectorAll(pickerSelector).length && input;
  };
  const modeValid = () => state.unified ? !!unifiedEditor() :
    (!!state.followUp && !!legacySource()) || workToggle()?.getAttribute('aria-pressed') === 'true';
  const editableText = input => input.innerText.replace(/\r\n/g, '\n');
  const composerText = input => {
    const paragraphs = Array.from(input.childNodes ?? []);
    if (!paragraphs.length || !paragraphs.every(node => node.tagName === 'P')) return editableText(input);
    // The completed conversation can show a Tab suggestion inside the empty
    // paragraph. Its innerText includes the suggestion even before acceptance.
    // Require the entire inert widget shape so a draft alongside it still wins.
    const paragraph = paragraphs[0];
    if (paragraphs.length === 1 && paragraph.getAttribute?.('data-empty-paragraph') === 'true' &&
        paragraph.childNodes.length === 3) {
      const [suggestion, separator, br] = paragraph.childNodes;
      if (suggestion.matches?.('span.ProseMirror-widget[data-cumberbatch][inert][aria-hidden="true"][contenteditable="false"]') &&
          separator.matches?.('img.ProseMirror-separator') && br.matches?.('br.ProseMirror-trailingBreak')) return '';
    }
    // The editor uses one paragraph per line. Root innerText adds display spacing between paragraphs.
    return paragraphs.map(paragraph => {
      const child = paragraph.firstChild;
      if (paragraph.childNodes.length === 1 && child.nodeName === 'BR' &&
          child.classList.contains('ProseMirror-trailingBreak')) return '';
      return editableText(paragraph);
    }).join('\n');
  };
  const uploadName = /^attachment-\d+(?:-[0-9a-f]{32})?\.(png|jpe?g|webp|pdf|txt|md|csv|docx|xlsx|pptx)$/;
  const removes = form => Array.from(form.querySelectorAll('button[aria-label^="Remove "],button[aria-label^="移除"],button[aria-label^="删除"]')).filter(visible);
  const readyFile = (form, name) => find(form, 'button[aria-label], [role="button"][aria-label]',
    e => e.getAttribute('aria-label') === name && !e.disabled && e.getAttribute('aria-disabled') !== 'true') &&
    removes(form).some(e => e.getAttribute('aria-label').replace(/^(Remove |移除\s*|删除\s*)/, '') === name);
  const matchesPath = path => url.pathname.toLowerCase() === path;
  const isGenerating = () => Array.from(doc.querySelectorAll(
    'button[data-testid="stop-button"], button[aria-label="Stop"], button[aria-label="停止"], button[aria-label="Stop generating"], button[aria-label="停止生成"]')).some(visible);
  const poll = async (read, milliseconds) => {
    const deadline = Date.now() + milliseconds;
    do {
      const value = read();
      if (value) return value;
      if (testPage) {
        if (!testPage.waitForUpdate) return null;
        await testPage.waitForUpdate();
      } else {
        await new Promise(resolve => setTimeout(resolve, 100));
      }
    } while (Date.now() < deadline);
    return null;
  };
  if (url.origin !== 'https://chatgpt.com' || typeof command.identity !== 'string' || !command.identity)
    return fail('WorkPageUnknown');

  // The compact button shows "6.2 Sol High", while its menu names the same model "GPT-6.2 Sol".
  const canonical = text => text.trim().replace(/[‑–]/g, '-').replace(/^(?:GPT-?)?(\d+(?:\.\d+)?\s+)/i, 'GPT-$1');
  const readChoice = form => {
    const button = picker(form);
    if (!button || button.getAttribute('aria-expanded') === 'true') return null;
    const name = find(button, '[data-model-selection-label]')?.innerText.trim();
    const text = button.innerText.trim();
    if (!name || !text.startsWith(name)) return null;
    const level = text.slice(name.length).trim();
    return level ? { model: canonical(name), level } : null;
  };
  const same = (a, b) => a?.model === b?.model && a?.level === b?.level;
  const modelFailure = (reason, form) => ({ ...fail(reason), observed: readChoice(form) });
  const modelChanged = () => (state.unified || state.observed) && !same(state.observed, readChoice(editor()?.closest('form')));
  const key = (target, key) => target.dispatchEvent(new KeyboardEvent('keydown',
    { key, code: key, bubbles: true, cancelable: true }));
  const expanded = button => button.getAttribute('aria-expanded') === 'true';
  // Some menu triggers handle pointer-down and keyboard actions only.
  async function openMenu(button) {
    button.click();
    if (!await poll(() => expanded(button), 350)) key(button, 'ArrowDown');
    return poll(() => expanded(button), 900);
  }
  async function closeMenu(button) {
    if (!expanded(button)) return;
    button.click();
    if (!await poll(() => !expanded(button), 350)) {
      key(doc.activeElement ?? button, 'Escape');
      await poll(() => !expanded(button), 500);
    }
  }
  const menuChoice = menu => {
    const header = find(menu, '[role="menuitem"]:is([aria-label="Select model"], [aria-label="选择模型"])');
    const control = find(menu, '[data-reasoning-slider="true"]', enabled);
    const slider = control && find(control, '[role="slider"]');
    const [name, level] = header?.innerText.trim().split(/\r?\n/) ?? [];
    if (!name || !level || !slider) return null;
    const index = Number(slider.getAttribute('aria-valuenow'));
    const max = Number(slider.getAttribute('aria-valuemax'));
    if (!Number.isInteger(max) || !Number.isInteger(index) || index < 0 || index > max || max > 12) return null;
    return { header, control, index, max, model: canonical(name), level: level.trim() };
  };

  // Read the names at each actual slider stop. Never infer a level from an index or a subscription.
  async function usePicker(form, requested) {
    const button = picker(form);
    if (!button?.click || button.getAttribute('aria-expanded') === 'true') return [];
    if (!await openMenu(button)) return [];
    const menu = await poll(() => {
      const id = button.getAttribute('aria-controls');
      return id && doc.getElementById(id);
    }, 1500);
    if (!menu) { await closeMenu(button); return []; }
    const options = [];
    const radios = () => Array.from(menu.querySelectorAll('[role="menuitemradio"]')).filter(visible);
    const selected = () => radios().find(e => e.getAttribute('aria-checked') === 'true');
    const original = await poll(() => menuChoice(menu), 1500);
    const originalRadio = selected()?.innerText.trim();
    const switchModel = async name => {
      const before = menuChoice(menu);
      if (!before) return null;
      if (selected()?.innerText.trim() === name) return before;
      before.header.click();
      const item = await poll(() => find(menu, '[role="menuitemradio"]', e =>
        enabled(e) && e.innerText.trim() === name && !menuChoice(menu)), 800);
      if (!item) return null;
      item.click();
      return poll(() => selected()?.innerText.trim() === name && menuChoice(menu), 1200);
    };
    const move = async (choice, delta) => {
      key(choice.control, delta > 0 ? 'ArrowRight' : 'ArrowLeft');
      return poll(() => {
        const next = menuChoice(menu);
        return next && next.index === choice.index + delta && next;
      }, 650);
    };
    const seek = async (choice, index) => {
      for (let i = 0; choice && choice.index !== index && i < 12; i++)
        choice = await move(choice, Math.sign(index - choice.index));
      return choice;
    };
    let applied = false;
    try {
      if (!original || !originalRadio) return [];
      const models = radios().filter(enabled).map(e => e.innerText.trim()).filter(name => /^GPT[-‑]\d/.test(name));
      for (const name of models) {
        if (requested && canonical(name) !== requested.model) continue;
        let current = await switchModel(name);
        if (!current) break;
        const initial = current;
        if (!same(requested, current)) current = await seek(current, 0);
        while (current && options.length < 64) {
          if (current.model !== canonical(name)) break;
          const pair = { model: current.model, level: current.level };
          if (!options.some(option => same(option, pair))) options.push(pair);
          if (same(requested, pair)) { applied = true; return options; }
          if (current.index === current.max) break;
          current = await move(current, 1);
        }
        if (!same(await seek(current ?? menuChoice(menu), initial.index), initial)) {
          options.length = 0;
          break;
        }
      }
      return options;
    } finally {
      if (!applied && original && originalRadio) {
        const restored = await seek(await switchModel(originalRadio), original.index);
        if (!same(restored, original)) options.length = 0;
      }
      await closeMenu(button);
    }
  }

  async function checkPlugin(form) {
    const add = find(form, 'button[data-composer-navigation-target="add-context"], button[aria-label="Add files and more"], button[aria-label="添加文件等"]', enabled);
    if (!add || add.getAttribute('aria-expanded') === 'true') return null;
    if (!await openMenu(add)) return null;
    try {
      const plugin = await poll(() => find(doc, 'button[data-list-navigation-item]', e => {
        const title = 'PrintFlow Studio';
        const text = e.innerText.trim();
        if (text.split('\n')[0] === title) return true;
        // Compact menus render the name and description as separate inline text nodes.
        if (!e.hasAttribute?.('data-plugin-impression-id') || !text.startsWith(title + ' ')) return false;
        const label = find(e, 'span', span => Array.from(span.childNodes)
          .find(node => node.nodeType === 3 && node.textContent.trim())?.textContent.trim() === title);
        return !!label;
      }), 1600);
      return plugin ? enabled(plugin) : null;
    } finally {
      await closeMenu(add);
    }
  }

  const loadedEditor = () => {
    const input = unifiedEditor();
    return input && readChoice(input.closest('form')) && input;
  };
  if (command.kind === 'reuse') {
    const validPath = path => path === '/' || /^\/c\/[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(path);
    if (!validPath(command.from) || !validPath(command.path) || url.pathname !== command.from ||
        url.search || url.hash || loggedOut() || (state.identity && !state.completed) ||
        (command.path !== '/' && command.from !== '/' && command.path !== command.from))
      return fail('WorkPageUnknown');
    const input = loadedEditor() || (workToggle() && (workEditor() || chatEditor())) ||
      (command.from !== '/' && legacySource());
    const form = input?.closest('form');
    if (!form || composerText(input).trim() || removes(form).length || isGenerating() ||
        any(form, '[role="progressbar"], [aria-busy="true"], [aria-expanded="true"]') ||
        any(doc, '[role="dialog"], [aria-modal="true"]') ||
        Array.from(attachedInputs(form)).some(file => file.files?.length))
      return fail('WorkComposerChanged');
    // Check and navigate in one page task. A new generation must start at the
    // root, never as a reply in the conversation we found.
    if (command.path !== command.from) url.assign('https://chatgpt.com' + command.path);
    else if (state.completed) for (const key of Object.keys(state)) delete state[key];
    return { ok: true };
  }
  if (command.kind === 'check') {
    const path = command.followUpConversationId ? '/c/' + command.followUpConversationId : '/';
    const ready = await poll(() => matchesPath(path) &&
      (loadedEditor() || (workToggle() && (workEditor() || chatEditor())) || loggedOut()), 7000);
    const input = ready || (matchesPath(path) && (unifiedEditor() || (command.followUpConversationId && legacySource())));
    const form = input?.closest?.('form');
    const legacy = !!workToggle() || !!(command.followUpConversationId && legacySource());
    const signedIn = !!form && !loggedOut();
    const idle = signedIn && !composerText(input).trim() && !removes(form).length && !isGenerating();
    const current = readChoice(form);
    const plugin = idle ? await checkPlugin(form) : null;
    const options = idle && current ? await usePicker(form) : [];
    if (!same(current, readChoice(form))) return { page: 'Unknown', signedIn, composer: false,
      attachments: false, plugin, current: readChoice(form), options: [] };
    const files = form && attachedInputs(form);
    return { page: legacy ? 'Legacy' : input ? 'Unified' : 'Unknown', signedIn, composer: signedIn,
      attachments: files?.length === 1 && enabled(files[0]), plugin, current, options };
  }

  if (command.kind === 'stage') {
    const names = command.attachmentNames ?? [];
    const followUp = command.followUpConversationId;
    const path = followUp ? '/c/' + followUp : '/';
    if ((followUp && (!/^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/.test(followUp) || names.length)) ||
        !matchesPath(path) || state.identity || typeof command.prompt !== 'string' ||
        !command.prompt.trim() || command.prompt.length > 100000 || !Array.isArray(names) || names.length > 8 ||
        names.some(name => typeof name !== 'string' || !uploadName.test(name)) || new Set(names).size !== names.length)
      return fail('WorkPageUnknown');
    await poll(() => loggedOut() || workToggle() || loadedEditor(), 7000);
    if (loggedOut()) return fail('WorkLoginRequired');
    const toggle = followUp ? null : workToggle();
    state.unified = !!unifiedEditor();
    if (!matchesPath(path) || (!workToggle() && !state.unified && !(followUp && legacySource())))
      return fail('WorkPageUnknown');
    if (toggle?.getAttribute('aria-pressed') === 'false') {
      if (state.modeSwitchRequested || toggle.disabled || toggle.getAttribute('aria-disabled') === 'true')
        return fail('WorkModeUnavailable');
      const chat = await poll(chatEditor, 5000);
      const chatForm = chat?.closest('form');
      const currentToggle = workToggle();
      if (!chatForm || url.pathname !== '/' || !currentToggle || currentToggle.disabled ||
          currentToggle.getAttribute('aria-disabled') === 'true')
        return fail('WorkModeUnavailable');
      if (composerText(chat).trim() || removes(chatForm).length ||
          Array.from(chatForm.querySelectorAll('[role="progressbar"]')).some(visible))
        return fail('WorkComposerChanged');
      if (currentToggle.getAttribute('aria-pressed') === 'false') {
        state.modeSwitchRequested = true;
        currentToggle.click();
      }
    }
    let input = await poll(() => matchesPath(path) &&
      (state.unified || followUp || workToggle()?.getAttribute('aria-pressed') === 'true') && editor(), 5000);
    if (!input) return fail('WorkModeUnavailable');
    const form = input?.closest('form');
    const prompt = command.prompt.replace(/\r\n/g, '\n');
    const existing = input ? composerText(input) : '';
    if (!form || (existing.trim() && existing !== prompt) || isGenerating() ||
        any(form, '[role="progressbar"]') || removes(form).length)
      return fail('WorkComposerChanged');
    if (state.unified && !readChoice(form)) return fail('WorkModelUnavailable');
    if (command.selection && !same(command.selection, readChoice(form))) {
      const choices = await usePicker(form, command.selection);
      if (!choices.some(choice => same(command.selection, choice)) ||
          !await poll(() => same(command.selection, readChoice(editor()?.closest('form'))), 1600))
        return modelFailure('WorkModelUnavailable', form);
    }
    if (state.unified && command.requiresPlugin && await checkPlugin(form) !== true)
      return fail('WorkPluginUnavailable');
    input = editor();
    if (!input || input.closest('form') !== form || !matchesPath(path) ||
        composerText(input) !== existing || isGenerating() || removes(form).length || any(form, '[role="progressbar"]'))
      return fail('WorkComposerChanged');
    state.observed = readChoice(form);
    if ((state.unified && !state.observed) || (command.selection && !same(command.selection, state.observed)))
      return modelFailure('WorkModelChanged', form);
    if (names.length) {
      const files = attachedInputs(form);
      if (files.length !== 1 || !enabled(files[0])) return fail('WorkAttachmentsUnavailable');
    }
    state.identity = command.identity;
    state.path = path;
    state.followUp = followUp;
    state.attachmentNames = names;
    state.uploaded = [];
    state.prompt = prompt;
    if (existing !== prompt) {
      input.focus();
      doc.execCommand('insertText', false, prompt);
    }
    // Work can rebuild the editor after insertion. Verify its live content before enabling uploads.
    const stagedForm = await poll(() => {
      const current = editor();
      return matchesPath(path) && current && composerText(current) === prompt && current.closest('form');
    }, 2500);
    if (!stagedForm) return fail('WorkPromptRejected');
    if (!await poll(() => sendButton(stagedForm), 2500))
      return fail('WorkSendUnavailable');
    return { ok: true };
  }

  if (command.kind === 'file-chunk' || command.kind === 'upload') {
    const name = state.attachmentNames?.[state.uploaded?.length];
    if (state.identity !== command.identity || state.clicked || url.pathname !== '/' ||
        !name || name !== command.name || !modeValid())
      return fail('WorkComposerChanged');
    if (modelChanged()) return modelFailure('WorkModelChanged', editor()?.closest('form'));
    if (command.kind === 'file-chunk') {
      if (typeof command.data !== 'string' || !/^[A-Za-z0-9+/]+={0,2}$/.test(command.data) ||
          command.data.length > 349528) return fail('WorkUploadFailed');
      const bytes = Uint8Array.from(atob(command.data), c => c.charCodeAt(0));
      const pending = state.pending ??= { size: 0, parts: [] };
      pending.size += bytes.length;
      if (pending.size > 40 * 1024 * 1024) return fail('WorkUploadFailed');
      pending.parts.push(bytes);
      return { ok: true };
    }
    const pending = state.pending;
    state.pending = undefined;
    const input = editor();
    const form = input?.closest('form');
    const pickers = form && attachedInputs(form);
    if (!pending || pending.size !== command.size || typeof command.mediaType !== 'string' ||
        !pickers || pickers.length !== 1 || !enabled(pickers[0]) || composerText(input) !== state.prompt ||
        removes(form).length !== state.uploaded.length || !state.uploaded.every(file => readyFile(form, file)))
      return fail('WorkComposerChanged');
    const transfer = new DataTransfer();
    transfer.items.add(new File(pending.parts, name, { type: command.mediaType }));
    pickers[0].files = transfer.files;
    pickers[0].dispatchEvent(new Event('change', { bubbles: true }));
    if (!await poll(() => readyFile(form, name) && removes(form).length === state.uploaded.length + 1 &&
        !Array.from(form.querySelectorAll('[role="progressbar"]')).some(visible) &&
        sendButton(form), 45000))
      return fail('WorkUploadFailed');
    state.uploaded.push(name);
    return { ok: true };
  }

  if (command.kind !== 'submit' || state.identity !== command.identity || state.clicked ||
      typeof command.permitId !== 'string' || !command.permitId ||
      !Number.isSafeInteger(command.expiresAt) || Date.now() >= command.expiresAt || !matchesPath(state.path))
    return fail('WorkPermitMismatch');
  if (!modeValid()) return fail('WorkModeUnavailable');
  if (modelChanged()) return modelFailure('WorkModelChanged', editor()?.closest('form'));

  const input = editor();
  const form = input?.closest('form');
  const send = form && sendButton(form);
  if (!send || composerText(input) !== state.prompt || isGenerating() ||
      state.uploaded.length !== state.attachmentNames.length || removes(form).length !== state.attachmentNames.length ||
      !state.attachmentNames.every(name => readyFile(form, name)) ||
      Array.from(form.querySelectorAll('[role="progressbar"]')).some(visible))
    return fail('WorkComposerChanged');

  const matchingUserMessages = () => Array.from(doc.querySelectorAll('[data-user-message-bubble] .whitespace-pre-wrap'))
    .filter(bubble => editableText(bubble) === state.prompt).length;
  const before = matchingUserMessages();
  // Reserve the page-side click before interacting with the site, including uncertain outcomes.
  state.clicked = true;
  send.click();
  const conversation = await poll(() => {
    const match = /^\/c\/([0-9a-f-]{36})$/i.exec(url.pathname);
    return match && (!state.followUp || matchesPath(state.path)) && matchingUserMessages() > before && match[1];
  }, 7000);
  state.completed = !!conversation;
  return conversation ? { ok: true, conversation, ...(state.observed && { observed: state.observed }) } :
    fail('WorkSubmitUnconfirmed');
}
