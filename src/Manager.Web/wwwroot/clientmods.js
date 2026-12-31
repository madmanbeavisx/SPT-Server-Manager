'use strict';

// The settings of client mods that players get. A file is shown as a list of settings or as text. Both show the same
// draft, which the server reads again whenever the view changes, so only the server knows the format of the files.
// Uses $, el, api, setText and status from app.js, which is loaded later.
const clientMods = (() => {
  const choiceNames = { own: "Player's own", start: 'Starting value', must: 'Must match' };
  const largest = 32 * 1024 ** 2;

  let view = null; // The files, the folders for loose ones, and whether NarcoNet sends them.
  let file = null; // As the server last sent it.
  let settings = []; // Of the draft.
  let draft = ''; // The text without what is in "values".
  let values = new Map(); // By setting: what was typed since the draft was read.
  let choices = new Map(); // By setting: own, start or must.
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
  const choiceOf = setting => choices.get(idOf(setting)) ?? 'own';
  const textNow = () => (asText ? $('client-text').value : draft);
  const chosen = () => [...choices].filter(([, choice]) => choice !== 'own').map(([id, choice]) => {
    const [section, key] = JSON.parse(id);
    return { section, key, choice };
  });
  const picture = list => JSON.stringify(list.map(({ section, key, choice }) => [section, key, choice]).sort());
  const typed = () => [...values].map(([id, value]) => {
    const [section, key] = JSON.parse(id);
    return { section, key, value };
  });
  const sentBefore = () => [...file.settings.filter(setting => setting.choice !== 'own'), ...file.gone];

  const unsaved = () => file !== null && (values.size > 0 || textNow() !== plain(file.text)
    || (file.whole ? $('client-send').checked !== file.send : picture(chosen()) !== picture(sentBefore())));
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
    $('client-empty').hidden = view.files.length > 0;
    $('client-list').replaceChildren(...view.files.map(row => {
      const open = el('button', '', 'client-file');
      open.type = 'button';
      if (row.path === file?.path) open.setAttribute('aria-current', 'true');
      const sent = row.whole ? (row.send ? 'the whole file is sent' : 'not sent')
        : [row.must && `${row.must} must match`, row.start && `${row.start} starting`].filter(Boolean).join(' · ') || 'nothing chosen yet';
      open.append(el('span', row.mod, 'name'), el('span', nameOf(row.path), 'muted'), el('span', sent));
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
    showList();
  }

  async function choose(path) {
    if (!mayDiscard()) return;
    await act(() => open(path));
  }

  async function open(path) {
    const mine = ++number;
    const answer = await api('client-settings/file?path=' + encodeURIComponent(path));
    if (mine !== number) return;
    show(answer);
    say('');
  }

  // ---- One file ----

  function show(answer) {
    const same = file?.path === answer?.path;
    file = answer;
    mistakes = new Map();
    values = new Map();
    $('client-none').hidden = Boolean(file);
    $('client-open').hidden = !file;
    if (view) showList();
    if (!file) return;
    draft = plain(file.text);
    settings = file.settings;
    choices = new Map(sentBefore().map(setting => [idOf(setting), setting.choice]));
    if (!same) {
      asText = false;
      $('client-search').value = '';
    }
    asText ||= file.whole;
    $('client-text').value = draft;
    $('client-send').checked = file.send;
    setText('client-name', nameOf(file.path));
    setText('client-place', file.path.slice(0, file.path.lastIndexOf('/')));
    $('client-views').hidden = file.whole;
    $('client-whole').hidden = !file.whole;
    setText('client-send-text', file.path.startsWith('BepInEx/config/') ? 'Send this file to players. It replaces theirs at every game start.'
      : 'Send this file to players. It replaces theirs with each new player pack, or when NarcoNet sends it.');
    $('client-undo').hidden = !file.canUndo;
    $('client-download').href = '/api/client-settings/download?path=' + encodeURIComponent(file.path);
    draw();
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
        draw();
        $('client-search').focus();
      });
      item.append(el('span', `${setting.section}: ${setting.key} (${choiceNames[setting.choice]})`), forget);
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
    options(choice, Object.entries(choiceNames), choiceOf(setting));
    const again = el('button', 'Give it to everyone again', 'quiet');
    again.type = 'button';
    again.setAttribute('aria-label', `Give ${setting.key} to everyone again`);
    const showAgain = () => { again.hidden = choice.value !== 'start' || !file.settings.some(old => idOf(old) === id && old.choice === 'start'); };
    choice.addEventListener('change', () => {
      choices.set(id, choice.value);
      showAgain();
      showUnsaved();
    });
    again.addEventListener('click', () => guarded(async () => {
      if (unsaved()) throw new Error('Save your changes first.');
      await change('again', { section: setting.section, key: setting.key }, 'It is set once more for everyone.');
    }));
    showAgain();

    const fields = el('div', '', 'client-fields');
    fields.append(input, choice);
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
      read(answer);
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
    const answer = await api('client-settings/' + action, { path: file.path, version: file.version, ...body });
    const isOpen = file === before; // Another one may have been opened meanwhile.
    if (isOpen) show(answer);
    await load();
    if (isOpen) done(note, answer.trouble);
    else setText(answer.trouble ? 'client-files-error' : 'client-files-note', answer.trouble ?? `${nameOf(answer.path)}: ${note}`);
  }

  function done(note, trouble) {
    setText('client-error', trouble ?? '');
    const sends = file.whole ? file.send : chosen().length > 0;
    say(trouble ? '' : !sends ? `${note} Nothing in this file is sent to players.` : view.warning ? `${note} NarcoNet does not send all of it. See the note beside the files.`
      : `${note} ${view.narcoNet ? "NarcoNet sends it at each player's next game start." : 'Players get it with the new player pack.'}`);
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
    await change('save', { text: textNow(), choices: chosen(), send: $('client-send').checked }, 'Saved.');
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
    $('client-save').addEventListener('click', save);
    $('client-undo').addEventListener('click', undo);
    $('client-remove').addEventListener('click', remove);
  }

  return { load, listen, unsaved };
})();
