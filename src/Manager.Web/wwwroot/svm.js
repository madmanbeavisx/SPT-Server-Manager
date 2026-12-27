'use strict';

// The settings of SVM (Server Value Modifier), as SVM's own program for Windows shows them. The server sends the list of
// settings with their limits and names, so this only draws them and keeps what was changed until it is saved.
// Uses $, el, api, setText and status from app.js, which is loaded later.
const svm = (() => {
  const words = 'svm-words'; // Where this browser remembers the language.
  const largest = 1024 ** 2;

  let view = null; // Which presets there are, and the one in use.
  let screen = null; // The sections with their settings and names.
  let screenOf = ''; // The language of that.
  let known = new Map(); // By path: the setting, where it is and its full name.
  let above = new Map(); // By path: the setting that must not be below this one.
  let preset = null; // As the server last sent it. Without a name if it is new.
  let edits = new Map();
  let fields = new Map(); // By path: what draws the field again, if it is on the screen.
  let section = ''; // The open one.
  let number = 0; // Of the newest question, so that late answers are ignored.

  const text = key => screen.texts[key] ?? key;
  const valueOf = path => (edits.has(path) ? edits.get(path) : preset.values[path]);
  const isChanged = path => valueOf(path) !== known.get(path).setting.default;
  const unsaved = () => preset !== null && (edits.size > 0 || $('svm-notes').value !== preset.notes);
  const mayDiscard = () => !unsaved() || confirm('Your changes to this preset are not saved. Discard them?');

  function language() {
    try {
      return localStorage.getItem(words) ?? 'English';
    } catch {
      return 'English';
    }
  }

  // ---- The list of settings ----

  function index() {
    known = new Map();
    above = new Map();
    for (const part of screen.sections) {
      known.set(part.switch, { setting: { path: part.switch, type: 'bool', default: false }, name: text(part.label) });
      for (const group of part.groups) {
        if (group.switch) known.set(group.switch, { setting: { path: group.switch, type: 'bool', default: false }, name: text(group.label) });
        for (const row of group.rows) {
          for (const setting of row.settings) {
            const name = [row.label, setting.label ?? setting.quiet].filter(Boolean).map(text).join(', ');
            known.set(setting.path, { setting, name });
            if (setting.atLeast) above.set(setting.atLeast, setting.path);
          }
        }
      }
    }
  }

  async function loadScreen() {
    const wanted = language();
    if (screen && screenOf === wanted) return;
    const answer = await api('svm/screen?language=' + encodeURIComponent(wanted));
    screen = answer;
    screenOf = wanted;
    setText('svm-words-note', answer.note ?? '');
    if (answer.note) screenOf = ''; // Tries again when the tab is opened the next time.
    index();
  }

  const empty = () => ({
    name: null, version: null, canUndo: false, notes: '',
    values: Object.fromEntries([...known].map(([path, { setting }]) => [path, setting.default])),
  });

  // ---- Changing values ----

  function put(path, value) {
    if (value === preset.values[path]) edits.delete(path);
    else edits.set(path, value);
    fields.get(path)?.();
  }

  // Some settings belong together, such as Min and Max. The other one follows as far as it can.
  function change(path, value) {
    const { setting } = known.get(path);
    put(path, value);
    if (setting.excludes && value) put(setting.excludes, false);
    for (let low = path, high; (high = above.get(low)) && valueOf(high) < valueOf(low); low = high)
      put(high, Math.min(valueOf(low), known.get(high).setting.max));
    for (let high = path, low; (low = known.get(high).setting.atLeast) && valueOf(low) > valueOf(high); high = low)
      put(low, Math.max(valueOf(high), known.get(low).setting.min));
    // One of them may have been at its limit.
    const [low, high] = [setting.atLeast, above.get(path)];
    if (low && valueOf(low) > value) put(path, valueOf(low));
    if (high && valueOf(high) < value) put(path, valueOf(high));
    showUnsaved();
  }

  function clean(setting, typed) {
    const value = Number(typed);
    if (typed.trim() === '' || !Number.isFinite(value)) return null;
    const near = setting.type === 'int' ? Math.round(value) : Math.round(value * 1e6) / 1e6;
    return Math.min(setting.max, Math.max(setting.min, near));
  }

  // ---- Drawing ----

  function control(setting) {
    if (setting.type === 'choice') {
      const node = el('select');
      node.append(...setting.choices.map((choice, at) => {
        const option = el('option', text(choice));
        option.value = at;
        return option;
      }));
      node.addEventListener('change', () => change(setting.path, Number(node.value)));
      return node;
    }
    if (setting.type === 'text') {
      const node = el('textarea');
      node.rows = 4;
      node.spellcheck = false;
      node.addEventListener('input', () => { edits.set(setting.path, node.value); showUnsaved(); });
      node.addEventListener('change', () => change(setting.path, node.value));
      return node;
    }
    const node = el('input');
    if (setting.type === 'bool') {
      node.type = 'checkbox';
      node.addEventListener('change', () => change(setting.path, node.checked));
    } else if (setting.type === 'numbers') {
      node.autocomplete = 'off';
      node.addEventListener('change', () => change(setting.path, node.value.replace(/\s/g, '')));
    } else {
      node.type = 'number';
      node.min = setting.min;
      node.max = setting.max;
      node.step = 'any';
      node.addEventListener('change', () => change(setting.path, clean(setting, node.value) ?? valueOf(setting.path)));
      node.addEventListener('keydown', event => { // The arrows go in SVM's steps, and not to odd numbers.
        const way = { ArrowUp: 1, ArrowDown: -1 }[event.key];
        if (!way) return;
        event.preventDefault();
        change(setting.path, clean(setting, String((clean(setting, node.value) ?? valueOf(setting.path)) + way * (setting.step ?? 1))));
      });
    }
    return node;
  }

  function field(setting, { caption, named }) {
    const { path } = setting;
    const node = control(setting);
    const box = el('div', '', 'svm-field svm-' + setting.type);
    const { name } = known.get(path);
    const reset = el('button', '↺', 'quiet');
    reset.type = 'button';
    reset.title = 'Back to the default';
    reset.addEventListener('click', () => { change(path, setting.default); node.focus(); });
    if (named) node.setAttribute('aria-label', name);
    if (caption) {
      const label = el('label', caption);
      node.id = 'svm-' + path;
      label.htmlFor = node.id;
      box.append(...(setting.type === 'bool' ? [node, label] : [label, node]), reset);
    } else {
      box.append(node, reset);
    }
    fields.set(path, () => {
      const value = valueOf(path);
      if (setting.type === 'bool') node.checked = value;
      else if (node.value !== String(value)) node.value = value;
      const usual = setting.type === 'choice' ? text(setting.choices[setting.default]) : setting.type === 'bool' ? (setting.default ? 'on' : 'off')
        : String(setting.default) || 'empty';
      reset.setAttribute('aria-label', `Set ${name} back to ${usual.slice(0, 60)}`);
      reset.classList.toggle('svm-same', !isChanged(path));
      reset.disabled = !isChanged(path);
    });
    fields.get(path)();
    return box;
  }

  function help(key, name) {
    if (!key || !screen.texts[key]) return [];
    const tip = el('p', screen.texts[key], 'muted svm-tip');
    const open = el('button', '?', 'svm-help');
    tip.hidden = true;
    open.type = 'button';
    open.setAttribute('aria-label', `About ${name}`);
    open.setAttribute('aria-expanded', 'false');
    open.addEventListener('click', () => {
      tip.hidden = !tip.hidden;
      open.setAttribute('aria-expanded', String(!tip.hidden));
    });
    return [open, tip];
  }

  function row(entry) {
    if (entry.heading) {
      const [open, tip] = help(entry.tip, text(entry.label));
      const node = el('div', '', 'svm-row');
      node.append(el('h4', text(entry.label)), ...(open ? [open, tip] : []));
      return node;
    }
    const node = el('div', '', 'svm-row');
    const [first] = entry.settings;
    const tips = new Map([[entry.tip, entry.label], ...entry.settings.map(setting => [setting.tip, setting.label])].filter(([tip]) => tip));
    const list = el('div', '', 'svm-fields');
    if (entry.label) node.append(el('span', text(entry.label), 'svm-label'));
    list.append(...entry.settings.map(setting => field(setting, {
      caption: setting.label && text(setting.label), named: Boolean(entry.label) || !setting.label,
    })));
    node.append(list);
    const opened = [...tips].map(([tip, label]) => help(tip, text(label ?? first.label ?? ''))).filter(both => both.length);
    node.append(...opened.map(([open]) => open), ...opened.map(([, tip]) => tip));
    return node;
  }

  function toggle(path, name) {
    const label = el('label', '', 'svm-switch');
    const box = el('input');
    box.type = 'checkbox';
    box.setAttribute('aria-label', `Use ${name}`);
    box.addEventListener('change', () => change(path, box.checked));
    label.append(box, 'On');
    fields.set(path, () => { box.checked = valueOf(path); showSwitches(); });
    box.checked = valueOf(path);
    return label;
  }

  // What is switched off is greyed, but can be changed.
  function showSwitches() {
    for (const node of document.querySelectorAll('#svm-list [data-switch]')) {
      node.classList.toggle('svm-off', !node.dataset.switch.split(' ').every(valueOf));
    }
    for (const node of document.querySelectorAll('#svm-sections button')) {
      const { switch: path } = screen.sections.find(part => part.id === node.dataset.section);
      node.classList.toggle('svm-on', valueOf(path));
      node.setAttribute('aria-label', `${node.textContent}, ${valueOf(path) ? 'on' : 'off'}`);
    }
  }

  function drawGroup(part, group, rows, title) {
    const node = el('div', '', 'svm-group');
    const head = el('div', '', 'svm-head');
    const [open, tip] = help(group.tip, text(group.label));
    head.append(el('h3', title));
    if (open) head.append(open);
    if (group.switch) head.append(toggle(group.switch, text(group.label)));
    if (tip) head.append(tip);
    const body = el('div');
    body.dataset.switch = [part.switch, group.switch].filter(Boolean).join(' ');
    body.append(...rows.map(row));
    node.append(head, body);
    return node;
  }

  function draw() {
    if (!screen || !preset) return;
    fields = new Map();
    const words = $('svm-search').value.trim().toLowerCase().split(/\s+/).filter(Boolean);
    const only = $('svm-only').checked;
    const filtered = words.length > 0 || only;
    section = screen.sections.some(part => part.id === section) ? section : screen.sections[0].id;

    $('svm-sections').hidden = filtered;
    $('svm-sections').replaceChildren(...screen.sections.map(part => {
      const node = el('button', text(part.label));
      node.type = 'button';
      node.dataset.section = part.id;
      if (part.id === section) node.setAttribute('aria-current', 'true');
      node.addEventListener('click', () => {
        section = part.id;
        draw();
        $('svm-list').scrollTop = 0;
        document.querySelector(`#svm-sections [data-section=${part.id}]`).focus();
      });
      return node;
    }));

    const nodes = [];
    let found = 0;
    for (const part of screen.sections) {
      if (!filtered && part.id !== section) continue;
      if (!filtered) {
        const head = el('div', '', 'svm-head svm-section');
        head.append(el('h3', text(part.label)), toggle(part.switch, text(part.label)));
        nodes.push(head);
      }
      for (const group of part.groups) {
        const place = `${text(part.label)} ${text(group.label)}`.toLowerCase();
        const rows = !filtered ? group.rows : group.rows.filter(entry => {
          if (entry.heading) return false;
          const names = place + ' ' + entry.settings.map(setting => known.get(setting.path).name.toLowerCase()).join(' ');
          return words.every(word => names.includes(word)) && (!only || entry.settings.some(setting => isChanged(setting.path)));
        });
        if (filtered && !rows.length && !(only && !words.length && group.switch && isChanged(group.switch))) continue;
        found += rows.length;
        nodes.push(drawGroup(part, group, rows, filtered ? `${text(part.label)}: ${text(group.label)}` : text(group.label)));
      }
    }
    setText('svm-found', !filtered ? '' : found ? `${found} found. Greyed ones are switched off.` : 'Nothing found.');
    $('svm-list').replaceChildren(...nodes);
    showSwitches();
  }

  function showUnsaved() {
    setText('svm-unsaved', unsaved() ? 'There are unsaved changes.' : '');
  }

  // ---- Presets ----

  function showPresets() {
    const active = view.active;
    const missing = active && !view.presets.includes(active);
    setText('svm-active', missing ? `SPT is set to use the preset ${active}, but it is missing.`
      : active ? `SPT uses the preset ${active}.` : 'SPT uses no preset, so SVM changes nothing.');
    setText('svm-version', view.version && view.version !== view.madeFor
      ? `This page was made for SVM ${view.madeFor}, and ${view.version} is installed. New settings may be missing here. They stay as they are in the preset.` : '');
    const fresh = el('option', 'New preset');
    fresh.value = '';
    $('svm-preset').replaceChildren(fresh, ...view.presets.map(name => {
      const option = el('option', name === active ? `${name} (in use)` : name);
      option.value = name;
      return option;
    }));
    $('svm-preset').value = preset?.name ?? '';
    const { name } = preset ?? {};
    $('svm-save').hidden = $('svm-download').hidden = !name;
    $('svm-undo').hidden = !preset?.canUndo;
    $('svm-use').hidden = !name || name === active;
    $('svm-none').hidden = !active;
    $('svm-delete').hidden = !name || name === active;
    if (name) $('svm-download').href = '/api/svm/file?name=' + encodeURIComponent(name);

    const languages = [['English', 'English (SVM)'], ['simple', 'English (short)'], ...view.languages.filter(entry => entry !== 'English').map(entry => [entry, entry])];
    $('svm-language').replaceChildren(...languages.map(([value, label]) => {
      const option = el('option', label);
      option.value = value;
      return option;
    }));
    $('svm-language').value = language();
    if ($('svm-language').selectedIndex < 0) $('svm-language').value = 'English';
  }

  function showPreset(answer) {
    preset = answer;
    edits = new Map();
    $('svm-notes').value = preset.notes;
    preset.notes = $('svm-notes').value; // The browser has its own line ends.
    showPresets();
    showUnsaved();
    draw();
  }

  function say(note, restart = false) {
    setText('svm-note', note);
    $('svm-restart').hidden = !restart;
  }

  // Errors name settings by their path.
  const explain = error => setText('svm-error', error.message.replace(/\w+(\.\w+)+/g, path => known.get(path)?.name ?? path));

  async function open(name) {
    const mine = ++number;
    const answer = name ? await api('svm/preset?name=' + encodeURIComponent(name)) : empty();
    if (mine === number) showPreset(answer);
  }

  async function choose(name) {
    setText('svm-error', '');
    say('');
    try {
      await open(name);
    } catch (error) {
      $('svm-preset').value = preset?.name ?? '';
      explain(error);
    }
  }

  // Asks the server again. What was changed here and not saved stays.
  async function load() {
    const mine = ++number;
    const answer = await api('svm');
    if (mine !== number) return;
    view = answer;
    layout.offer('svm', view.installed);
    if (!view.installed) {
      preset = null;
      edits = new Map();
    } else if (layout.current() === 'svm') await fill();
  }

  async function fill() {
    if (!view?.installed) return;
    try {
      const wanted = language();
      await loadScreen();
      if (wanted !== language()) return;
      if (unsaved()) {
        showPresets();
        draw();
        return;
      }
      const name = [preset?.name, view.active].find(entry => entry && view.presets.includes(entry)) ?? (preset ? null : view.presets[0]);
      await open(name);
    } catch (error) {
      explain(error);
      if (!preset && known.size) showPreset(empty()); // The file cannot be read, but others can be chosen.
    }
  }

  const running = () => status?.state === 'running';

  // Runs a change. What was typed stays there if it fails.
  async function act(work) {
    setText('svm-error', '');
    say('');
    try {
      await work();
    } catch (error) {
      explain(error);
    }
  }

  async function reloadView() {
    view = await api('svm');
    showPresets();
  }

  // Puts what was changed here on top of what the preset has now. False if it is still the same.
  async function rebase(name, version) {
    const newest = await api('svm/preset?name=' + encodeURIComponent(name));
    if (newest.version === version) return false;
    const mine = [...edits];
    const notes = $('svm-notes').value;
    const typed = notes !== preset.notes;
    showPreset(newest);
    for (const [path, value] of mine) change(path, value);
    if (typed) $('svm-notes').value = notes;
    showSwitches();
    showUnsaved();
    return true;
  }

  async function save(name, version) {
    const mine = ++number;
    const sent = new Map(edits);
    const notes = $('svm-notes').value;
    let answer;
    try {
      answer = await api('svm/save', { name, version, from: version ? null : preset.name, values: Object.fromEntries(sent), notes });
    } catch (error) {
      if (!version || error.status !== 409 || !await rebase(name, version)) throw error;
      throw new Error('This preset was changed somewhere else since you opened it. Your changes are now on top of that. Check them and save again.');
    }
    if (mine !== number) return;
    const later = [...edits].filter(([path, value]) => !sent.has(path) || sent.get(path) !== value); // Changed meanwhile.
    const typed = $('svm-notes').value;
    preset = { ...answer };
    if (!view.presets.includes(answer.name)) await reloadView();
    showPreset(answer);
    for (const [path, value] of later) put(path, value);
    if (typed !== notes) $('svm-notes').value = typed;
    showUnsaved();
    const used = answer.name === view.active;
    if (used) say(running() ? 'Saved.' : 'Saved. SPT uses it when it starts.', running());
    else say('Saved. SPT does not use this preset yet.');
  }

  const saveAs = () => act(async () => {
    const name = $('svm-name').value.trim();
    if (!name) {
      $('svm-name').focus();
      throw new Error('Type a name for the new preset.');
    }
    await save(name, null);
    $('svm-name').value = '';
  });

  const use = name => act(async () => {
    if (name && unsaved()) throw new Error('Save your changes first.');
    await api('svm/use', { name });
    await reloadView();
    const what = name ? `${name} is chosen.` : 'No preset is chosen.';
    say(running() ? what : `${what} SPT uses this when it starts.`, running());
  });

  const undo = () => act(async () => {
    if (!mayDiscard()) return;
    const answer = await api('svm/undo', { name: preset.name, version: preset.version });
    number++;
    showPreset(answer);
    const used = answer.name === view.active;
    say('The last save is undone.', used && running());
  });

  const remove = () => act(async () => {
    const { name } = preset;
    if (!confirm(`Delete the preset ${name}? This cannot be undone.`)) return;
    await api('svm/delete', { name });
    number++;
    showPreset(empty());
    await reloadView();
    say(`${name} is deleted.`);
  });

  const bring = file => act(async () => {
    if (!mayDiscard()) return;
    if (file.size > largest) throw new Error('This file is too large for a preset.');
    const wanted = file.name.replace(/\.json$/i, '').replace(/[^\p{L}\p{Nd}_ -]+/gu, ' ').replace(/^[ -]+/, '').slice(0, 55).trim() || 'Imported';
    const taken = new Set(view.presets.map(name => name.toLowerCase()));
    let name = wanted;
    for (let count = 2; taken.has(name.toLowerCase()); count++) name = `${wanted} ${count}`;
    const answer = await api('svm/import', { name, text: await file.text() });
    number++;
    showPreset(answer);
    await reloadView();
    say(`Imported as ${name}. SPT does not use this preset yet.`);
  });

  function listen() {
    $('svm-preset').addEventListener('change', () => {
      if (mayDiscard()) choose($('svm-preset').value);
      else $('svm-preset').value = preset.name ?? '';
    });
    $('svm-save').addEventListener('click', () => act(() => save(preset.name, preset.version)));
    $('svm-as').addEventListener('submit', event => { event.preventDefault(); saveAs(); });
    $('svm-use').addEventListener('click', () => use(preset.name));
    $('svm-none').addEventListener('click', () => use(null));
    $('svm-undo').addEventListener('click', undo);
    $('svm-delete').addEventListener('click', remove);
    $('svm-import').addEventListener('click', () => $('svm-file').click());
    $('svm-file').addEventListener('change', () => {
      const [file] = $('svm-file').files;
      $('svm-file').value = ''; // So that the same file can be chosen again.
      if (file) bring(file);
    });
    $('svm-notes').addEventListener('input', showUnsaved);
    $('svm-search').addEventListener('input', draw);
    $('svm-only').addEventListener('change', draw);
    $('svm-language').addEventListener('change', () => act(async () => {
      try {
        localStorage.setItem(words, $('svm-language').value);
      } catch {
        throw new Error('This browser does not remember anything, so the language cannot be changed.');
      }
      await loadScreen();
      draw();
    }));
    $('svm-restart-now').addEventListener('click', () => $('restart').click());
    $('restart').addEventListener('click', () => say(''));
    document.addEventListener('tabchange', () => { if (layout.current() === 'svm') fill(); });
  }

  return { load, listen, unsaved };
})();
