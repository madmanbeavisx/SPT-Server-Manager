'use strict';

// The Discord bot: its token, and which channels and roles it uses.
// Uses $, el, api and setText from app.js, which is loaded later.
const discord = (() => {
  const states = {
    off: 'Not connected', connecting: 'Connecting…', connected: 'Connected', tokenRefused: 'Discord does not accept the token. Paste a new one.',
  };
  const kinds = { server: 'Server up or down', raids: 'Raids', mods: 'Changed mods', updates: 'New mod updates', restarts: 'Coming restarts' };

  let view = null; // As the server last sent it.
  let number = 0; // Only the newest answer counts.
  let typed = false;
  let drawn = '';

  async function load() {
    const now = ++number;
    const answer = await api('discord');
    if (now === number) show(answer);
  }

  async function change(path, body, error) {
    setText(error, '');
    try {
      const answer = await api('discord/' + path, body);
      number++; // An older answer that is still to come is out of date.
      if (path === 'save') typed = false;
      show(answer);
      return true;
    } catch (problem) {
      setText(error, problem.message);
      return false;
    }
  }

  function show(answer) {
    view = answer;
    $('discord-state').dataset.state = answer.state;
    setText('discord-state-text', answer.hasToken ? states[answer.state] : 'Not set up');
    const troubles = JSON.stringify(answer.troubles);
    if ($('discord-troubles').dataset.list !== troubles) {
      $('discord-troubles').dataset.list = troubles;
      $('discord-troubles').replaceChildren(...answer.troubles.map(line => el('li', line)));
    }
    $('discord-invite').hidden = !answer.invite;
    $('discord-invite-later').hidden = Boolean(answer.invite);
    if (answer.invite) $('discord-invite').href = answer.invite;
    $('discord-remove').hidden = !answer.hasToken;
    $('discord-form').hidden = answer.servers.length === 0;
    $('discord-later').hidden = answer.servers.length > 0;
    if (!typed) fill(answer.settings);
  }

  const server = () => view.servers.find(one => one.id === $('discord-server').value) ?? view.servers[0];

  function fill(settings) {
    const made = JSON.stringify([view.servers, view.players, settings]);
    if (made === drawn || !view.servers.length) return; // Left alone for whoever is using it.
    drawn = made;
    options('discord-server', view.servers, settings.server, null);
    fillServer(settings);
    boxes('discord-kinds', Object.entries(kinds).map(([id, name]) => ({ id, name })), Object.keys(kinds).filter(kind => !settings.muted.includes(kind)));
    boxes('discord-hidden', view.players, settings.hidden, 'No player has a profile yet.');
    const local = /^(localhost|127(\.\d+){3}|\[::1\])$/.test(location.hostname);
    // Nothing was saved yet, so the address of this page is a good guess.
    $('discord-address').value = settings.address ?? (settings.server || local ? '' : location.origin);
  }

  // What belongs to one Discord server.
  function fillServer(settings) {
    const { channels, roles } = server();
    options('discord-status', channels, settings.statusChannel, 'None');
    options('discord-news', channels, settings.newsChannel, 'None');
    boxes('discord-control', roles, settings.controlRoles);
    boxes('discord-players', roles, settings.playerRoles);
  }

  function options(id, items, chosen, none) {
    const all = none ? [{ id: '', name: none }, ...items] : items;
    $(id).replaceChildren(...all.map(item => {
      const option = el('option', item.name);
      option.value = item.id;
      return option;
    }));
    $(id).value = all.some(item => item.id === chosen) ? chosen : all[0].id;
  }

  function boxes(id, items, chosen, none = 'This Discord server has no roles yet.') {
    $(id).replaceChildren($(id).querySelector('legend'), ...(items.length ? items.map(item => {
      const label = el('label', '', 'tick');
      const box = el('input');
      box.type = 'checkbox';
      box.value = item.id;
      box.checked = chosen.includes(item.id);
      label.append(box, el('span', item.name));
      return label;
    }) : [el('span', none, 'muted')]));
  }

  const ticked = (id, wanted = true) => [...$(id).querySelectorAll('input')].filter(box => box.checked === wanted).map(box => box.value);

  async function save(event) {
    event.preventDefault();
    setText('discord-note', '');
    if (await change('save', {
      server: $('discord-server').value, statusChannel: $('discord-status').value, newsChannel: $('discord-news').value,
      playerRoles: ticked('discord-players'), controlRoles: ticked('discord-control'), muted: ticked('discord-kinds', false), address: $('discord-address').value, hidden: ticked('discord-hidden'),
    }, 'discord-form-error')) setText('discord-note', 'Saved.');
  }

  async function connect(event) {
    event.preventDefault();
    const token = $('discord-token').value;
    if (await change('token', { token }, 'discord-error')) $('discord-token').value = '';
  }

  function remove() {
    if (confirm('Remove the token? The bot goes offline. Your choices stay.')) change('remove', {}, 'discord-error');
  }

  function listen() {
    $('discord-token-form').addEventListener('submit', connect);
    $('discord-remove').addEventListener('click', remove);
    $('discord-form').addEventListener('input', () => { typed = true; setText('discord-note', ''); });
    $('discord-server').addEventListener('change', () => fillServer({ statusChannel: null, newsChannel: null, controlRoles: [], playerRoles: [] }));
    $('discord-form').addEventListener('submit', save);
  }

  return { load, listen };
})();
