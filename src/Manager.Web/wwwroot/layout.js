'use strict';

// The tabs, and the cards in them. On a wide window the cards can be moved and resized, and this browser remembers how.
// On a narrow one they are a plain list.
const layout = (() => {
  const columns = 12;
  const wide = matchMedia('(min-width: 60rem)');
  const tabs = [...document.querySelectorAll('[role=tab]')];
  const nameOf = tab => tab.id.slice('tab-'.length);
  const panelOf = name => document.getElementById('panel-' + name);
  const cardsOf = name => [...panelOf(name).querySelectorAll('.grid-stack-item')];
  const sides = ['x', 'y', 'w', 'h'];
  const placeOf = card => Object.fromEntries(sides.map(side => [side, Number(card.getAttribute('gs-' + side))]));
  const setPlace = (card, place) => sides.forEach(side => card.setAttribute('gs-' + side, place[side]));
  const idOf = card => card.getAttribute('gs-id');

  const grids = {}; // Of the tabs that have been opened in a wide window.
  const starts = {}; // Where each card is unless it was moved.
  let open = '';
  let chosen = null; // The card whose menu is open.

  // ---- What this browser remembers ----

  const key = name => 'cards-' + name;

  // Also after an update of the panel, so a card may be new or gone, and anything odd is ignored.
  function remembered(name) {
    try {
      const saved = JSON.parse(localStorage.getItem(key(name))) ?? {};
      const fits = place => place && sides.every(side => Number.isInteger(place[side]) && place[side] >= 0 && place[side] < 1000)
        && place.w > 0 && place.h > 0 && place.x + place.w <= columns;
      const all = cardsOf(name).map(idOf);
      return all.every(id => fits(saved[id])) ? saved : null;
    } catch {
      return null; // Damaged, or this browser does not remember anything.
    }
  }

  function remember(name) {
    const places = Object.fromEntries(grids[name].engine.nodes.map(({ id, x, y, w, h }) => [id, { x, y, w, h }]));
    try {
      localStorage.setItem(key(name), JSON.stringify(places));
    } catch {
      // The cards stay where they are until the page is left.
    }
  }

  // ---- Cards ----

  function arrange(name) {
    const panel = panelOf(name);
    if (wide.matches === Boolean(grids[name])) return;
    if (!wide.matches) {
      grids[name].destroy(false);
      delete grids[name];
      panel.classList.remove('grid-stack');
      panel.removeAttribute('style');
      for (const card of cardsOf(name)) card.removeAttribute('style');
      return;
    }
    const places = remembered(name) ?? starts;
    for (const card of cardsOf(name)) setPlace(card, places[idOf(card)]);
    panel.classList.add('grid-stack');
    grids[name] = GridStack.init({
      column: columns, cellHeight: 40, margin: 6, handle: '.bar', resizable: { handles: 'se' }, alwaysShowResizeHandle: true,
      animate: !matchMedia('(prefers-reduced-motion: reduce)').matches,
    }, panel);
    grids[name].on('change', () => remember(name));
  }

  function reset() {
    const grid = grids[open];
    if (!grid) return;
    grid.load(cardsOf(open).map(card => ({ id: idOf(card), ...starts[idOf(card)] })), false);
    localStorage.removeItem(key(open));
  }

  // The same as with the mouse, for the keyboard. Up and down change places with the next card.
  function move(way) {
    const grid = grids[open];
    const node = chosen?.gridstackNode;
    if (!grid || !node) return;
    const beside = grid.engine.nodes.filter(other => other !== node && other.x < node.x + node.w && node.x < other.x + other.w);
    const above = beside.filter(other => other.y < node.y).sort((a, b) => b.y - a.y)[0];
    const below = beside.filter(other => other.y > node.y).sort((a, b) => a.y - b.y)[0];
    const change = {
      left: () => node.x > 0 && grid.update(chosen, { x: node.x - 1 }),
      right: () => node.x + node.w < columns && grid.update(chosen, { x: node.x + 1 }),
      up: () => above && grid.update(chosen, { y: above.y }),
      down: () => below && grid.update(below.el, { y: node.y }),
      wider: () => (node.x + node.w < columns ? grid.update(chosen, { w: node.w + 1 })
        : node.x > 0 && grid.update(chosen, { x: node.x - 1, w: node.w + 1 })),
      narrower: () => grid.update(chosen, { w: node.w - 1 }),
      taller: () => grid.update(chosen, { h: node.h + 2 }),
      shorter: () => grid.update(chosen, { h: node.h - 2 }),
    };
    change[way]();
    describe();
  }

  function describe() {
    const { x, y, w, h } = chosen.gridstackNode;
    document.getElementById('card-menu-note').textContent = `Column ${x + 1}, row ${y + 1}. ${w} of ${columns} columns wide, ${h} rows high.`;
  }

  function openMenu(card, title, from) {
    chosen = card;
    const menu = document.getElementById('card-menu');
    document.getElementById('card-menu-name').textContent = title;
    describe();
    menu.showPopover({ source: from });
    const at = from.getBoundingClientRect();
    menu.style.left = `${Math.max(8, Math.min(at.right, innerWidth - 8) - menu.offsetWidth)}px`;
    menu.style.top = `${Math.max(8, Math.min(at.bottom + 4, innerHeight - menu.offsetHeight - 8))}px`;
    menu.querySelector('button').focus();
  }

  // Splits a card into its title, which it is moved by, and the rest.
  function prepare(card) {
    starts[idOf(card)] = placeOf(card);
    const section = card.querySelector('section');
    const [title, ...rest] = section.children;
    const name = card.querySelector('h2').textContent;
    const bar = document.createElement('div');
    const body = document.createElement('div');
    const menu = document.createElement('button');
    bar.className = 'bar';
    body.className = 'body';
    menu.className = 'menu quiet';
    menu.type = 'button';
    menu.textContent = '⋯';
    menu.setAttribute('aria-label', `Move or resize ${name}`);
    menu.addEventListener('click', () => openMenu(card, name, menu));
    bar.append(title, menu);
    body.append(...rest);
    section.append(bar, body);
  }

  // ---- Tabs ----

  // The address keeps the open tab, so that reloading the page stays there.
  function show(name, focus = false) {
    let tab = tabs.find(entry => nameOf(entry) === name && !entry.hidden);
    tab ??= tabs[0];
    name = nameOf(tab);
    for (const entry of tabs) {
      const isOpen = entry === tab;
      entry.setAttribute('aria-selected', isOpen);
      entry.tabIndex = isOpen ? 0 : -1;
      panelOf(nameOf(entry)).hidden = !isOpen;
    }
    if (focus) tab.focus();
    if (name === open) return;
    open = name;
    arrange(name);
    document.dispatchEvent(new Event('tabchange'));
  }

  const wanted = () => location.hash.slice(1);

  function go(name, focus) {
    history.replaceState(null, '', '#' + name);
    show(name, focus);
  }

  function byKey(event) {
    const shown = tabs.filter(tab => !tab.hidden);
    const at = shown.indexOf(event.target);
    const next = { ArrowLeft: at - 1, ArrowRight: at + 1, Home: 0, End: shown.length - 1 }[event.key];
    if (next === undefined || at < 0) return;
    event.preventDefault();
    go(nameOf(shown[(next + shown.length) % shown.length]), true);
  }

  // Shows or hides a tab that is only there with its mod.
  function offer(name, available) {
    const tab = document.getElementById('tab-' + name);
    if (tab.hidden === !available) return;
    tab.hidden = !available;
    if (available ? wanted() === name : open === name) show(name);
  }

  for (const card of document.querySelectorAll('.grid-stack-item')) prepare(card);
  for (const tab of tabs) {
    tab.addEventListener('click', () => go(nameOf(tab)));
    tab.addEventListener('keydown', byKey);
  }
  for (const node of document.querySelectorAll('[data-move]')) node.addEventListener('click', () => move(node.dataset.move));
  document.getElementById('layout-reset').addEventListener('click', reset);
  addEventListener('hashchange', () => show(wanted()));
  wide.addEventListener('change', () => {
    document.getElementById('card-menu').hidePopover();
    for (const name of Object.keys(grids)) arrange(name);
    arrange(open);
  });

  return { current: () => open, offer, start: () => show(wanted()) };
})();
