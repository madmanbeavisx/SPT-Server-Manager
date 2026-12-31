'use strict';

// The settings of client mods that players get. A file is shown as a list of settings or as text. Both show the same
// draft, which the server reads again whenever the view changes, so only the server knows the format of the files.
// Uses $, el, api, setText and status from app.js, which is loaded later.
const clientMods = (() => {
  const choiceNames = { own: "Player's own", start: 'Starting value', must: 'Must match' };
  const menuNames = { auto: 'Automatic', shown: 'Shown', greyed: 'Greyed out', hidden: 'Hidden' };
  const ruleNames = { own: "Player's own", once: 'First time only', always: 'Always match' };
  const same = 'Same as everyone';
  const largest = 32 * 1024 ** 2;

  let view = null; // The files, the folders for loose ones, and whether NarcoNet sends them.
  let file = null; // As the server last sent it.
  let settings = []; // Of the draft.
  let draft = ''; // The text without what is in "values".
  let values = new Map(); // By setting: what was typed since the draft was read.
  let choices = new Map(); // By setting: own, start or must, and for a group also same.
  let menus = new Map(); // By setting: how it looks in F12.
  let group = ''; // The one whose choices are shown. Empty for everyone.
  let asText = false;
  let mistakes = new Map(); // By setting.
  let number = 0; // Of the newest question about the open file, so that late answers are ignored.
  let uploads = 0; // The same for uploads.
  let loadError = ''; // Why the list could not be loaded.
  let waiting = []; // Files that were picked and need a folder first.
  let looked = null; // The upload that the dialog shows.

  const idOf = ({ section, key }) => JSON.stringify([section, key]);
  const plain = text => text.replace(/\r\n?/g, '\n'); // As browsers keep it.
  const nameOf = path => path.slice(path.lastIndexOf('/') + 1);
  const valueOf = setting => values.get(idOf(setting)) ?? setting.value;
  const noChoice = () => (group ? 'same' : 'own');
  const noMenu = () => (group ? 'same' : 'auto');
  const choiceOf = setting => choices.get(idOf(setting)) ?? noChoice();
  const menuOf = setting => menus.get(idOf(setting)) ?? noMenu();
  const hasValue = choice => choice === 'start' || choice === 'must';
  // Whether this NarcoNet knows groups, F12 and files that are sent once.
  const canMore = () => ['ready', 'ours', 'blocked'].includes(view?.narcoNetState);
  const namesFor = (names, blank) => (group ? [['same', same], ...Object.entries(names).filter(([name]) => name !== blank)] : Object.entries(names));
  const textNow = () => (asText ? $('client-text').value : draft);
  const chosen = () => [...new Set([...choices.keys(), ...menus.keys()])].map(id => {
    const [section, key] = JSON.parse(id);
    return { section, key, choice: choiceOf({ section, key }), menu: menuOf({ section, key }) };
  }).filter(isChosen);
  const isChosen = ({ choice, menu }) => choice !== noChoice() || menu !== noMenu();
  const picture = list => JSON.stringify(list.map(({ section, key, choice, menu }) => [section, key, choice, menu]).sort());
  // A group only has a value of its own for what it gets.
  const typed = () => [...values].filter(([id]) => !group || hasValue(choices.get(id))).map(([id, value]) => {
    const [section, key] = JSON.parse(id);
    return { section, key, value };
  });
  const sentBefore = () => [...file.settings.filter(isChosen), ...file.gone];
  const ruleNow = () => (canMore() ? $('client-rule').value : $('client-send').checked ? 'always' : 'own');

  const unsaved = () => file !== null && (typed().length > 0 || textNow() !== plain(file.text)
    || (file.whole ? (canMore() ? ruleNow() !== file.file : $('client-send').checked !== file.send)
      : picture(chosen()) !== picture(sentBefore()) || $('client-menu').value !== file.menu));
  const mayDiscard = () => !unsaved() || confirm('Your changes to this file are not saved. Discard them?');

  function say(note) {
    setText('client-note', note);
  }

  function showUnsaved() {
    setText('client-unsaved', unsaved() ? 'There are changes that are not saved.' : '');
  }

  // Runs a button's work, and shows what went wrong beside it.
  async function act(work, error = 'client-error') {
    setText(error, '');
    if (error === 'client-error') say('');
    try {
      await work();
    } catch (problem) {
      setText(error, problem.message);
    }
  }

  // ---- The list of files ----

  function showList() {
    setText('client-warning', view.warning ?? '');
    $('client-blocked').hidden = view.narcoNetState !== 'blocked';
    $('client-new-pack').hidden = view.narcoNetState !== 'ours';
    $('client-empty').hidden = view.files.length > 0;
    $('client-list').replaceChildren(...view.files.map(row => {
      const open = el('button', '', 'client-file');
      open.type = 'button';
      if (row.path === file?.path) open.setAttribute('aria-current', 'true');
      const sent = row.whole ? { always: 'the whole file is sent', once: 'sent the first time only' }[row.file] ?? (row.groups.length ? '' : 'not sent')
        : [row.must && `${row.must} must match`, row.start && `${row.start} starting`].filter(Boolean).join(' · ') || (row.groups.length ? '' : 'nothing chosen yet');
      const forGroups = row.groups.length ? `different for ${row.groups.join(', ')}` : '';
      open.append(el('span', row.mod, 'name'), el('span', nameOf(row.path), 'muted'), el('span', [sent, forGroups].filter(Boolean).join(' · ')));
      if (!row.installed) open.append(el('span', 'This panel has not installed its mod.', 'warn'));
      open.addEventListener('click', () => choose(row.path));
      const item = el('li');
      item.append(open);
      return item;
    }));
  }

  async function load() {
    try {
      view = await api('client-settings');
      if (loadError && $('client-files-error').textContent === loadError) setText('client-files-error', '');
      loadError = '';
    } catch (error) {
      setText('client-files-error', loadError = error.message);
      throw error;
    }
    if (!view.groups.includes(group) && !file) group = '';
    showList();
  }

  async function choose(path) {
    if (!mayDiscard()) return;
    await act(() => open(path));
  }

  async function open(path) {
    const mine = ++number;
    // A group that was deleted on the other tab is not asked for any more.
    if (!view?.groups.includes(group)) group = '';
    const answer = await api('client-settings/file?' + new URLSearchParams({ path, ...group && { group } }));
    if (mine !== number) return;
    show(answer);
    say('');
  }

  // ---- One file ----

  function show(answer) {
    const isSame = file?.path === answer?.path;
    file = answer;
    if (file) group = file.group ?? '';
    mistakes = new Map();
    values = new Map();
    $('client-none').hidden = Boolean(file);
    $('client-open').hidden = !file;
    if (view) showList();
    if (!file) return;
    draft = plain(file.text);
    settings = file.settings;
    const before = sentBefore();
    choices = new Map(before.map(setting => [idOf(setting), setting.choice]));
    menus = new Map(before.map(setting => [idOf(setting), setting.menu]));
    if (!isSame) {
      asText = false;
      $('client-search').value = '';
    }
    asText = file.whole || asText && !group;
    $('client-text').value = draft;
    $('client-send').checked = file.send;
    setText('client-name', nameOf(file.path));
    setText('client-place', file.path.slice(0, file.path.lastIndexOf('/')));
    $('client-views').hidden = file.whole || Boolean(group);
    $('client-text').readOnly = Boolean(group);
    showChoicesForAll();
    setText('client-send-text', file.path.startsWith('BepInEx/config/') ? 'Send this file to players. It replaces theirs at every game start.'
      : 'Send this file to players. It replaces theirs with each new player pack, or when NarcoNet sends it.');
    $('client-undo').hidden = !file.canUndo;
    $('client-download').href = '/api/client-settings/download?path=' + encodeURIComponent(file.path);
    draw();
  }

  // What is chosen for the whole file, and for whom.
  function showChoicesForAll() {
    $('client-group').hidden = !canMore() || !view.groups.length;
    options($('client-for'), [['', 'Everyone'], ...(view?.groups ?? []).map(name => [name, name])], group);
    $('client-group-help').hidden = !group;
    options($('client-all'), [['', 'Set all shown to…'], ...group ? [['same', same]] : [], ...Object.entries(choiceNames).reverse()], '');

    $('client-menu-row').hidden = !canMore() || file.whole;
    options($('client-menu'), namesFor(menuNames, 'auto'), file.menu);
    $('client-whole').hidden = !file.whole || canMore();
    $('client-rule-row').hidden = !file.whole || !canMore();
    options($('client-rule'), namesFor(ruleNames), file.file);
    showRuleHint();

    $('client-gone-groups').hidden = !canMore() || !file.goneGroups.length;
    $('client-gone-groups-list').replaceChildren(...file.goneGroups.map(name => {
      const item = el('li');
      const forget = el('button', 'Forget it');
      forget.type = 'button';
      forget.setAttribute('aria-label', `Forget what was chosen for ${name}`);
      forget.addEventListener('click', () => guarded(async () => {
        if (unsaved()) throw new Error('Save your changes first.');
        await change('save', { text: file.text, choices: [], group: name, menu: 'same', file: 'same' }, `What was chosen for ${name} is forgotten.`);
      }));
      item.append(el('span', name), forget);
      return item;
    }));
  }

  function showRuleHint() {
    const rule = $('client-rule').value;
    const everyone = file.everyone ? `Everyone: ${ruleNames[file.everyone.file]}. ` : '';
    setText('client-rule-hint', everyone + ({
      own: 'This file is not sent.', once: 'Players get the file one time. After that it is their own.', always: 'It replaces theirs at every game start.',
    }[rule] ?? ''));
    $('client-file-again').hidden = rule !== 'once' || file.file !== 'once';
  }

  function draw() {
    $('client-as-settings').setAttribute('aria-pressed', String(!asText));
    $('client-as-text').setAttribute('aria-pressed', String(asText));
    $('client-text-view').hidden = !asText;
    $('client-settings-view').hidden = asText;
    if (!asText) drawSettings();
    showUnsaved();
  }

  const shown = () => {
    const words = $('client-search').value.trim().toLowerCase().split(/\s+/);
    return settings.filter(setting => {
      const all = `${setting.section} ${setting.key} ${setting.description}`.toLowerCase();
      return words.every(word => all.includes(word));
    });
  };

  function drawSettings() {
    const list = shown();
    const parts = [];
    let section = null;
    for (const setting of list) {
      if (setting.section !== section) parts.push(el('h3', section = setting.section));
      parts.push(settingRow(setting, parts.length));
    }
    $('client-settings').replaceChildren(...parts);
    setText('client-found', list.length ? '' : 'No setting matches the search.');
    $('client-all').disabled = !list.length;

    const personal = group || !canMore() ? [] : settings.filter(setting => setting.personal && choiceOf(setting) !== 'own');
    $('client-personal-row').hidden = !personal.length;
    setText('client-personal', personal.length === 1 ? 'Leave the 1 personal setting to the players' : `Leave the ${personal.length} personal settings to the players`);

    const there = new Set(settings.map(idOf));
    const gone = chosen().filter(setting => !there.has(idOf(setting)));
    $('client-gone').hidden = !gone.length;
    $('client-gone-list').replaceChildren(...gone.map(setting => {
      const item = el('li');
      const forget = el('button', 'Forget it');
      forget.type = 'button';
      forget.setAttribute('aria-label', `Forget ${setting.key}`);
      forget.addEventListener('click', () => {
        choices.delete(idOf(setting));
        menus.delete(idOf(setting));
        draw();
        $('client-search').focus();
      });
      item.append(el('span', `${setting.section}: ${setting.key} (${choiceNames[setting.choice] ?? same})`), forget);
      return item;
    }));
  }

  function options(select, entries, value) {
    select.replaceChildren(...entries.map(([key, name]) => {
      const option = el('option', name);
      option.value = key;
      return option;
    }));
    select.value = value;
  }

  // What fits the setting's type. Everything the mod does not describe is a line of text.
  function field(setting) {
    const value = valueOf(setting);
    const fixed = setting.type === 'Boolean' ? [['true', 'on'], ['false', 'off']]
      : setting.choices.length && !setting.several ? setting.choices.map(choice => [choice, choice]) : null;
    if (!fixed) {
      const input = el('input');
      input.autocomplete = 'off';
      input.spellcheck = false;
      input.value = value;
      return input;
    }
    const select = el('select');
    const known = fixed.find(([key]) => key === value) ?? fixed.find(([key]) => key.toLowerCase() === value.toLowerCase());
    options(select, known ? fixed : [[value, value || '(empty)'], ...fixed], known ? known[0] : value);
    return select;
  }

  const nameOfValue = (setting, value) => (setting.type === 'Boolean' ? { true: 'on', false: 'off' }[value.toLowerCase()] : null) ?? (value || '(empty)');

  function hintOf(setting) {
    const limits = setting.min !== null && setting.max !== null ? `${setting.min} to ${setting.max}` : '';
    const several = setting.several && setting.choices.length ? `One or more of these, with commas: ${setting.choices.join(', ')}` : '';
    const normal = setting.type === 'Boolean' ? { true: 'on', false: 'off' }[setting.default?.toLowerCase()] : setting.default;
    return [limits, several, setting.default !== null && `The mod's own value: ${normal || '(empty)'}`].filter(Boolean).join(' · ');
  }

  function settingRow(setting, place) {
    const id = idOf(setting);
    const name = `client-setting-${place}`;
    const row = el('div', '', 'client-setting');

    const about = el('div', '', 'client-about');
    const label = el('label', setting.key, 'name');
    label.htmlFor = name;
    const text = el('p', [setting.description, hintOf(setting)].filter(Boolean).join('\n'), 'muted');
    text.id = name + '-about';
    about.append(label, text);
    if (canMore() && setting.personal) about.append(el('p', `Usually personal: ${setting.personal}`, 'client-personal'));

    const input = field(setting);
    input.id = name;
    const error = el('p', mistakes.get(id), 'error');
    error.id = name + '-error';
    error.setAttribute('role', 'alert');
    input.setAttribute('aria-describedby', `${text.id} ${error.id}`);
    if (mistakes.has(id)) input.setAttribute('aria-invalid', 'true');
    input.addEventListener('input', () => {
      if (input.value === setting.value) values.delete(id);
      else values.set(id, input.value);
      mistakes.delete(id);
      input.removeAttribute('aria-invalid');
      error.textContent = '';
      showUnsaved();
    });

    const choice = el('select');
    choice.setAttribute('aria-label', `What players get for ${setting.key}`);
    options(choice, namesFor(choiceNames), choiceOf(setting));
    const menu = el('select');
    menu.setAttribute('aria-label', `${setting.key} in F12`);
    options(menu, namesFor(menuNames, 'auto').map(([value, text]) => [value, 'In F12: ' + text.toLowerCase()]), menuOf(setting));
    menu.addEventListener('change', () => {
      menus.set(id, menu.value);
      showUnsaved();
    });
    const everyone = el('p', setting.everyone && `Everyone: ${choiceNames[setting.everyone.choice]}${hasValue(setting.everyone.choice) ? `, ${nameOfValue(setting, setting.everyone.value)}` : ''}`
      + (setting.everyone.menu === 'auto' ? '' : ` · In F12: ${menuNames[setting.everyone.menu].toLowerCase()}`), 'muted client-everyone');

    const whom = group || 'everyone';
    const again = el('button', `Give it to ${whom} again`, 'quiet');
    again.type = 'button';
    again.setAttribute('aria-label', `Give ${setting.key} to ${whom} again`);
    const showAgain = () => {
      again.hidden = choice.value !== 'start' || !file.settings.some(old => idOf(old) === id && old.choice === 'start');
      input.hidden = Boolean(group) && !hasValue(choice.value);
    };
    choice.addEventListener('change', () => {
      choices.set(id, choice.value);
      showAgain();
      showUnsaved();
    });
    again.addEventListener('click', () => guarded(async () => {
      if (unsaved()) throw new Error('Save your changes first.');
      await change('again', { section: setting.section, key: setting.key }, `It is set once more for ${whom}.`);
    }));
    showAgain();

    const fields = el('div', '', canMore() ? 'client-fields client-more' : 'client-fields');
    fields.append(input, choice);
    if (canMore()) fields.append(menu);
    if (group) fields.append(everyone);
    row.append(about, fields, error, again);
    return row;
  }

  // ---- The two views ----

  function read(answer) {
    draft = plain(answer.text);
    settings = answer.settings;
    values = new Map();
    draw(); // The fields compare with the values that were read last.
  }

  /** Puts what was typed into the text. False if a value does not fit, which is then shown beside it. */
  async function settle() {
    const mine = ++number;
    const answer = await api('client-settings/preview', { path: file.path, text: textNow(), values: typed() });
    if (mine !== number) return false;
    mistakes = new Map(answer.mistakes.map(mistake => [idOf(mistake), mistake.message]));
    if (!mistakes.size) {
      if (!group) read(answer); // The text stays the same for a group.
      return true;
    }
    $('client-search').value = '';
    drawSettings();
    throw new Error(mistakes.size === 1 ? 'One value does not fit. It is marked in the list.' : `${mistakes.size} values do not fit. They are marked in the list.`);
  }

  const turn = text => guarded(async () => {
    if (text === asText || !await settle()) return;
    asText = text;
    $('client-text').value = draft;
    draw();
  });

  // ---- Changes ----

  async function change(action, body, note) {
    const before = file;
    number++; // An older answer about this file does not count any more.
    const answer = await api('client-settings/' + action, { path: file.path, version: file.version, ...group && { group }, ...body });
    const isOpen = file === before; // Another one may have been opened meanwhile.
    if (isOpen) show(answer);
    await load();
    if (isOpen && file) showChoicesForAll(); // The first choice for NarcoNet may have been written now.
    if (isOpen) done(note, answer.trouble);
    else setText(answer.trouble ? 'client-files-error' : 'client-files-note', answer.trouble ?? `${nameOf(answer.path)}: ${note}`);
  }

  function done(note, trouble) {
    setText('client-error', trouble ?? '');
    const sends = group || (file.whole ? file.send : chosen().length > 0);
    say(trouble ? '' : !sends ? `${note} Nothing in this file is sent to players.` : view.warning ? `${note} NarcoNet does not send all of it. See the note beside the files.`
      : `${note} ${view.narcoNet ? "NarcoNet sends it at each player's next game start" + (file.whole && canMore() ? '. If you changed who gets it, restart SPT first.' : '.') : 'Players get it with the new player pack.'}`);
  }

  // Nothing can be typed while it is saved, so that nothing typed is lost.
  const guarded = work => act(async () => {
    const focused = document.activeElement;
    $('client-open').inert = true;
    try {
      await work();
    } finally {
      $('client-open').inert = false;
      // The browser takes the focus away only at its next redraw, so it may still be on the button.
      if ([document.body, focused].includes(document.activeElement)) ($('client-settings').querySelector('[aria-invalid]') ?? focused).focus();
    }
  });

  const save = () => guarded(async () => {
    if (!file.whole && !asText && !await settle()) return;
    await change('save', {
      text: textNow(), choices: chosen(), send: $('client-send').checked,
      ...group && { values: typed() },
      ...canMore() && (file.whole ? { file: ruleNow() } : { menu: $('client-menu').value }),
    }, 'Saved.');
  });

  const undo = () => guarded(async () => {
    if (mayDiscard()) await change('undo', {}, 'The last save is undone.');
  });

  const remove = () => guarded(async () => {
    if (!confirm(`Remove ${nameOf(file.path)}? Players then keep the values they have, and can change them again. This cannot be undone.`)) return;
    const { trouble } = await api('client-settings/remove', { path: file.path, version: file.version });
    number++;
    show(null);
    await load();
    setText('client-files-error', trouble ?? '');
    setText('client-files-note', trouble ? '' : 'Removed.');
  });

  const fileAgain = () => guarded(async () => {
    if (unsaved()) throw new Error('Save your changes first.');
    await change('again', {}, `${group || 'Everyone'} gets it one more time.`);
  });

  const replaceHandWritten = () => act(async () => {
    if (!confirm("Replace NarcoNet's settings.yaml with the choices here? The old file is kept beside the manager's own files.")) return;
    const { kept, trouble } = await api('client-settings/replace-handwritten', {});
    await load();
    if (file) showChoicesForAll();
    setText('client-files-error', trouble ?? '');
    setText('client-files-note', trouble || !kept ? '' : `Replaced. The old file is now client-settings/${kept} in the manager's data folder.`);
    $('client-upload').focus(); // The button is gone.
  }, 'client-files-error');

  function turnTo(name) {
    if (!mayDiscard()) {
      $('client-for').value = group;
      return;
    }
    const before = group;
    guarded(async () => {
      group = name;
      try {
        await open(file.path);
      } catch (error) {
        $('client-for').value = group = before;
        throw error;
      }
    });
  }

  // ---- Uploading ----

  const needsFolder = name => !/\.(cfg|zip|7z)$/i.test(name);

  function pick(files) {
    if (!files.length || status?.busy) return;
    setText('client-files-note', '');
    act(async () => {
      const large = files.find(one => one.size > largest);
      if (large) throw new Error(`${large.name} is over 32 MB.`);
      if (!files.some(one => needsFolder(one.name))) return look(files, []);
      waiting = files;
      looked = null;
      askFolders();
    }, 'client-files-error');
  }

  function openDialog(title, yes) {
    setText('client-dialog-title', title);
    setText('client-dialog-yes', yes);
    setText('client-dialog-error', '');
    if (!$('client-dialog').open) $('client-dialog').showModal();
  }

  function askFolders() {
    $('client-dialog-list').replaceChildren(...waiting.filter(one => needsFolder(one.name)).map((one, place) => {
      const item = el('li');
      const label = el('label', `${one.name} belongs in`);
      label.htmlFor = `client-folder-${place}`;
      const select = el('select');
      select.id = label.htmlFor;
      options(select, view.folders.map(folder => [folder, folder]), view.folders[0]);
      item.append(label, select);
      return item;
    }));
    setText('client-dialog-note', 'Choose the folder in which the mod has this file in the game.');
    openDialog('Where do these files go?', 'Continue');
  }

  async function look(files, folders) {
    let answer = null;
    const mine = ++uploads;
    let next = 0;
    setText('client-files-note', 'Uploading…');
    try {
      for (const one of files) {
        const query = new URLSearchParams({ name: one.name });
        if (needsFolder(one.name)) query.set('folder', folders[next++]);
        if (answer) query.set('id', answer.id);
        answer = await api(`client-settings/upload?${query}`, one);
      }
    } finally {
      setText('client-files-note', '');
    }
    if (mine === uploads && !$('app').hidden) showLooked(answer);
  }

  function showLooked(answer) {
    looked = answer;
    $('client-dialog-list').replaceChildren(...answer.files.map(one => {
      const item = el('li');
      item.append(el('span', nameOf(one.path), 'name'), el('p', one.isNew ? 'New' : 'Replaces the file that is here. Your choices stay.', 'muted'));
      if (one.added.length) item.append(el('p', `New settings: ${one.added.join(', ')}`));
      if (one.gone.length) item.append(el('p', `Not in it any more: ${one.gone.join(', ')}`, 'warn'));
      if (one.warning) item.append(el('p', one.warning, 'warn'));
      return item;
    }));
    setText('client-dialog-note', answer.files.every(one => one.isNew)
      ? 'Players get nothing from it until you choose what to send.' : 'Settings that you already send get the new values.');
    openDialog(answer.files.length === 1 ? 'Add this file?' : `Add these ${answer.files.length} files?`, 'Add');
  }

  const agree = () => act(async () => {
    $('client-dialog-yes').disabled = true;
    try {
      if (!looked) {
        const folders = [...$('client-dialog-list').querySelectorAll('select')].map(select => select.value);
        await look(waiting, folders);
        return;
      }
      const { files, id } = looked;
      if (files.some(one => one.path.toLowerCase() === file?.path.toLowerCase()) && !mayDiscard()) return;
      const { trouble } = await api('client-settings/upload/apply', { id });
      $('client-dialog').close();
      const isOpen = files.some(one => one.path.toLowerCase() === file?.path.toLowerCase());
      await load();
      setText('client-files-error', trouble ?? '');
      setText('client-files-note', files.length === 1 ? 'The file is here now.' : `${files.length} files are here now.`);
      if (isOpen || !unsaved()) await open(isOpen ? file.path : files[0].path);
    } finally {
      $('client-dialog-yes').disabled = false;
    }
  }, 'client-dialog-error');

  function listen() {
    $('client-upload').addEventListener('click', () => $('client-upload-file').click());
    $('client-upload-file').addEventListener('change', () => {
      const files = [...$('client-upload-file').files];
      $('client-upload-file').value = ''; // So that the same file can be chosen again.
      pick(files);
    });
    // On the whole tab, because a file that is dropped beside a small target would replace the page.
    const panel = $('panel-clientmods');
    const holdsFiles = event => event.dataTransfer?.types.includes('Files');
    panel.addEventListener('dragover', event => {
      if (!holdsFiles(event)) return;
      event.preventDefault();
      panel.classList.add('client-drop');
    });
    panel.addEventListener('dragleave', event => { if (!panel.contains(event.relatedTarget)) panel.classList.remove('client-drop'); });
    panel.addEventListener('drop', event => {
      if (!holdsFiles(event)) return;
      event.preventDefault();
      panel.classList.remove('client-drop');
      pick([...event.dataTransfer.files]);
    });
    $('client-dialog-yes').addEventListener('click', agree);
    $('client-dialog-no').addEventListener('click', () => $('client-dialog').close());

    $('client-as-settings').addEventListener('click', () => turn(false));
    $('client-as-text').addEventListener('click', () => turn(true));
    $('client-text').addEventListener('input', showUnsaved);
    $('client-send').addEventListener('change', showUnsaved);
    $('client-search').addEventListener('input', drawSettings);
    $('client-all').addEventListener('change', () => {
      const choice = $('client-all').value;
      $('client-all').value = '';
      if (!choice) return;
      for (const setting of shown()) choices.set(idOf(setting), choice);
      draw();
    });
    $('client-for').addEventListener('change', () => turnTo($('client-for').value));
    $('client-menu').addEventListener('change', showUnsaved);
    $('client-rule').addEventListener('change', () => {
      showRuleHint();
      showUnsaved();
    });
    $('client-personal').addEventListener('click', () => {
      for (const setting of settings) if (setting.personal) choices.set(idOf(setting), 'own');
      draw();
      $('client-search').focus(); // The button is gone.
    });
    $('client-file-again').addEventListener('click', fileAgain);
    $('client-replace').addEventListener('click', replaceHandWritten);
    $('client-save').addEventListener('click', save);
    $('client-undo').addEventListener('click', undo);
    $('client-remove').addEventListener('click', remove);
  }

  return { load, listen, unsaved };
})();
