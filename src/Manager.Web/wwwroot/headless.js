'use strict';

// Headless clients: what they do now, making and changing them, and the copy of the game that they share.
// Uses $, el, button, api, setText, inGb and status from app.js, which is loaded later.
const headless = (() => {
  const enoughMemory = 8 * 1024 ** 3; // What a raid takes.
  const states = {
    stopped: 'Stopped', queued: 'Starts after the others', starting: 'Starting', ready: 'Waiting for players', stuck: 'Does not connect to SPT. It was stopped.',
    givenUp: 'Does not run',
  };

  let view = null; // As the server last sent it.
  let drawn = ''; // What the list on the page was made from.
  let drawnMods = '';
  let edited = null; // The client in the dialog, or null for a new one.
  let number = 0; // Only the newest answer counts.
  let typedFolders = false;
  let typedWide = false;
  let logOf = null;

  const stateOf = client => (client.state !== 'inRaid' ? states[client.state]
    : `In a raid with ${client.players} ${client.players === 1 ? 'player' : 'players'}`);
  const runs = client => ['queued', 'starting', 'ready', 'inRaid'].includes(client.state);

  async function load() {
    const now = ++number;
    const answer = await api('headless');
    if (now === number) show(answer);
    if (logOf) await showLog();
  }

  async function change(path, body, error = 'headless-error') {
    setText(error, '');
    try {
      const answer = await api('headless/' + path, body);
      number++; // An older answer that is still to come is out of date.
      show(answer);
      return true;
    } catch (problem) {
      setText(error, problem.message);
      return false;
    }
  }

  // ---- What there is ----

  function show(answer) {
    view = answer;
    const { copy, clients, whyNot } = answer;
    setText('headless-why-not', whyNot ?? '');
    $('headless-why-not').hidden = !whyNot;
    lock($('headless-new'), Boolean(whyNot) || copy.copying || !copy.current);
    setText('headless-note', whyNot || copy.copying ? '' : !copy.version ? 'Copy the game first, then you can make a client.'
      : copy.current ? '' : 'SPT has a new version. Update your game, then copy it again.');
    $('headless-none').hidden = clients.length > 0;
    showClients(clients);
    showCopy(copy, clients);
    showWide();
    showMods();
  }

  // A node that is locked stays off, whatever showStatus does.
  function lock(node, locked) {
    if (locked) node.dataset.locked = '';
    else delete node.dataset.locked;
    node.disabled = locked || Boolean(status?.busy);
  }

  function showClients(clients) {
    const list = JSON.stringify(clients);
    if (list === drawn) return; // Left alone for whoever is using it.
    drawn = list;
    const focus = $('headless-list').contains(document.activeElement) ? document.activeElement.dataset.key : null;
    $('headless-list').replaceChildren(...clients.map(client => {
      const item = el('li');
      const about = el('div', '', 'about');
      const state = el('p', '', 'headless-state');
      state.dataset.state = client.state;
      state.append(el('span', '', 'dot'), stateOf(client));
      about.append(el('span', client.name, 'name'), state,
        el('p', [`${client.address}, UDP port ${client.port}`, client.startWithSpt && 'starts with SPT'].filter(Boolean).join(' · '), 'muted'));
      if (client.reason) about.append(el('p', client.reason, 'warn headless-reason'));
      const key = (name, label, action, changes = true) => {
        const node = button(name, label, action);
        node.dataset.key = `${name} ${client.id}`;
        if (!changes) delete node.dataset.change;
        else node.disabled = Boolean(status?.busy);
        return node;
      };
      const buttons = el('div', '', 'buttons');
      buttons.append(
        runs(client) ? key('Stop', `Stop ${client.name}`, () => stop(client), false) : key('Start', `Start ${client.name}`, () => change('start', { id: client.id })),
        key('Settings', `Settings of ${client.name}`, () => openForm(client)),
        key('Log', `Log of ${client.name}`, () => openLog(client), false),
        key('Remove', `Remove ${client.name}`, () => remove(client)));
      item.append(about, buttons);
      return item;
    }));
    if (focus) [...$('headless-list').querySelectorAll('button')].find(node => node.dataset.key === focus)?.focus();
  }

  const asked = (client, question) => confirm([client.raid, question].filter(Boolean).join('\n\n'));

  function stop(client) {
    if (client.raid && !asked(client, `Stop ${client.name} anyway?`)) return;
    change('stop', { id: client.id });
  }

  function remove(client) {
    if (asked(client, `Remove ${client.name}? Its folder is deleted. The shared copy of the game stays.`)) change('remove', { id: client.id });
  }

  // ---- The game ----

  function showCopy(copy, clients) {
    const percent = copy.total ? Math.floor(100 * copy.done / copy.total) : 0;
    // Announced every ten percent, not every three seconds.
    setText('headless-copy', copy.copying ? (copy.total ? `Copying the game: ${percent - percent % 10} % of ${inGb(copy.total)} GB. SPT keeps running.` : 'Comparing the files…')
      : copy.version ? `The copy has SPT ${copy.version}${copy.current ? '.' : `, but this server has SPT ${status?.sptVersion ?? 'another version'}.`}`
        : 'The headless clients need a copy of the game on this computer.');
    $('headless-progress').hidden = !copy.copying;
    $('headless-progress').value = copy.total ? copy.done / copy.total : 0;
    setText('headless-copy-error', copy.error ?? '');
    setText('headless-copy-start', copy.version ? 'Copy the game again' : 'Copy the game');
    lock($('headless-copy-start'), Boolean(view.whyNot) || copy.copying);
    if (!typedFolders) {
      $('headless-game-folder').value = view.gameFolder ?? '';
      $('headless-folder').value = view.folder ?? '';
    }
    $('headless-folder').readOnly = clients.length > 0; // They are in it.
  }

  async function copyGame(event) {
    event.preventDefault();
    if (await change('game', { gameFolder: $('headless-game-folder').value, folder: $('headless-folder').value }, 'headless-copy-error')) typedFolders = false;
  }

  // ---- For all of them ----

  function showWide() {
    $('headless-wide').hidden = !view.wide;
    if (!view.wide || typedWide) return;
    $('headless-raids').value = view.wide.raids;
    $('headless-level').checked = view.wide.level;
  }

  async function saveWide(event) {
    event.preventDefault();
    setText('headless-wide-note', '');
    if (!await change('wide', { raids: Number($('headless-raids').value), level: $('headless-level').checked })) return;
    typedWide = false;
    setText('headless-wide-note', 'Saved. It counts after the next restart of SPT.');
  }

  function showMods() {
    $('headless-narconet').hidden = Boolean(view.mods);
    $('headless-mods').hidden = !view.mods?.length;
    const list = JSON.stringify(view.mods);
    if (list === drawnMods) return;
    drawnMods = list;
    $('headless-mod-list').replaceChildren(...(view.mods ?? []).map(mod => {
      const item = el('li');
      const label = el('label', '', 'tick');
      const box = el('input');
      box.type = 'checkbox';
      box.checked = !mod.skipped;
      box.dataset.mod = mod.id;
      label.append(box, el('span', mod.name));
      item.append(label);
      return item;
    }));
  }

  async function saveMods(event) {
    event.preventDefault();
    setText('headless-mods-note', '');
    const ids = [...$('headless-mod-list').querySelectorAll('input:not(:checked)')].map(box => Number(box.dataset.mod));
    if (await change('skip', { ids })) setText('headless-mods-note', 'Saved. Clients that run get it as soon as they have no raid.');
  }

  // ---- One client ----

  function openForm(client) {
    edited = client;
    const from = client ?? {
      name: nextName(), place: 'windows', address: view.address ?? '', port: view.nextPort, startWithSpt: true, updateRate: 60, cleanMinutes: 15, botSleeping: false,
    };
    setText('headless-title', client ? `Settings of ${client.name}` : 'New headless client');
    setText('headless-save', client ? 'Save' : status?.state === 'running' ? 'Create and start' : 'Create');
    setText('headless-form-error', '');
    setText('headless-memory', !client && view.freeMemory !== null && view.freeMemory < enoughMemory
      ? `Only ${inGb(view.freeMemory)} GB of memory are free. A raid takes up to 8 GB for each client.` : '');
    $('headless-name').value = from.name;
    $('headless-place').value = from.place;
    $('headless-address').value = from.address;
    $('headless-port').value = from.port;
    $('headless-with-spt').checked = from.startWithSpt;
    $('headless-rate').value = from.updateRate;
    $('headless-clean').value = from.cleanMinutes;
    $('headless-sleeping').checked = from.botSleeping;
    $('headless-dialog').showModal();
  }

  function nextName() {
    for (let at = 1; ; at++) if (!view.clients.some(client => client.name === `Headless ${at}`)) return `Headless ${at}`;
  }

  async function save(event) {
    event.preventDefault();
    const was = edited;
    $('headless-save').disabled = true;
    const done = await change(was ? 'change' : 'create', {
      id: was?.id, name: $('headless-name').value, place: $('headless-place').value, address: $('headless-address').value.trim(),
      port: Number($('headless-port').value), startWithSpt: $('headless-with-spt').checked, updateRate: Number($('headless-rate').value),
      cleanMinutes: Number($('headless-clean').value), botSleeping: $('headless-sleeping').checked,
    }, 'headless-form-error');
    $('headless-save').disabled = false;
    if (!done) return;
    $('headless-dialog').close();
    setText('headless-note', was && runs(was) ? 'Saved. The client starts again with it as soon as it has no raid.'
      : was ? 'Saved.' : status?.state === 'running' ? 'The client is starting. That takes about a minute.' : 'The client is there. It starts together with SPT.');
  }

  // ---- Its log ----

  async function openLog(client) {
    logOf = client;
    setText('headless-log-title', `Log of ${client.name}`);
    $('headless-log').textContent = 'Loading…';
    $('headless-log-dialog').showModal();
    try {
      await showLog();
      $('headless-log').scrollTop = $('headless-log').scrollHeight;
    } catch (error) {
      $('headless-log').textContent = error.message;
    }
  }

  async function showLog() {
    const client = logOf;
    const { lines } = await api('headless/log?id=' + client.id);
    if (client !== logOf) return;
    const log = $('headless-log');
    const atEnd = log.scrollHeight - log.scrollTop - log.clientHeight < 40;
    const text = lines.join('\n') || 'There is no log yet.';
    if (log.textContent === text) return;
    log.textContent = text;
    if (atEnd) log.scrollTop = log.scrollHeight;
  }

  function close() {
    for (const id of ['headless-dialog', 'headless-log-dialog']) if ($(id).open) $(id).close();
  }

  function listen() {
    $('headless-new').addEventListener('click', () => openForm(null));
    $('headless-form').addEventListener('submit', save);
    $('headless-cancel').addEventListener('click', () => $('headless-dialog').close());
    $('headless-game-form').addEventListener('submit', copyGame);
    $('headless-game-form').addEventListener('input', () => { typedFolders = true; });
    $('headless-wide').addEventListener('submit', saveWide);
    $('headless-wide').addEventListener('input', () => { typedWide = true; });
    $('headless-mods').addEventListener('submit', saveMods);
    $('headless-log-close').addEventListener('click', () => $('headless-log-dialog').close());
    $('headless-log-dialog').addEventListener('close', () => { logOf = null; });
    // A closed section would hide what the browser complains about.
    $('headless-form').addEventListener('invalid', event => { const part = event.target.closest('details'); if (part) part.open = true; }, true);
  }

  return { load, listen, close };
})();
