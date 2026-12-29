'use strict';

const $ = id => document.getElementById(id);
const parts = ['code-form', 'form', 'working'];
let code = decodeURIComponent(location.hash.slice(1));
let checked = null; // What the server said about the folder that is typed in now.

const show = part => parts.forEach(id => { $(id).hidden = id !== part; });
function say(text) {
  $('message').textContent = text;
  if (text) $('message').scrollIntoView({ block: 'center' });
}
const gb = bytes => `${(bytes / 1024 ** 3).toLocaleString(undefined, { maximumFractionDigits: 1 })} GB`;
const wait = ms => new Promise(done => { setTimeout(done, ms); });

function el(name, text) {
  const node = document.createElement(name);
  node.textContent = text;
  return node;
}

async function api(path, body) {
  const headers = { 'X-Setup-Code': encodeURIComponent(code) };
  if (body) Object.assign(headers, { 'Content-Type': 'application/json', 'X-Manager': '1' });
  const response = await fetch('/api/setup' + path, { method: body ? 'POST' : 'GET', headers, body: body && JSON.stringify(body) });
  // The panel itself answers here now, because the setup is done.
  if (response.status === 401 || response.status === 404) {
    location.replace('/');
    return new Promise(() => { });
  }
  const data = await response.json().catch(() => null);
  if (!response.ok) throw Object.assign(new Error(data?.message ?? 'Something went wrong. See the program\'s window.'), { status: response.status });
  return data;
}

function askForCode(why) {
  show('code-form');
  say(why);
  $('code').value = '';
  $('code').focus();
}

async function open() {
  if (!code) {
    askForCode('');
    return;
  }
  let about;
  try {
    about = await api('');
  } catch (error) {
    askForCode(error.status ? error.message : 'The program does not answer. Is its window still open?');
    return;
  }
  say('');
  $('addresses').replaceChildren(...about.addresses.map(address => Object.assign(document.createElement('option'), { value: address })));
  $('address').value ||= about.addresses[0] ?? '';
  $('new-text').textContent = about.alreadyThere
    ? `There is an SPT server in ${about.folder} already. It is used with its profiles and mods.`
    : `This downloads SPT ${about.sptVersion} (${gb(about.downloadBytes)}) from its GitHub page to ${about.folder}. It needs ${gb(about.neededBytes)} of free space, and ${gb(about.freeBytes)} is free.`;
  const progress = await api('/progress');
  if (progress.state === 'waiting') {
    show('form');
    $('password').focus();
  } else follow();
}

const way = () => document.querySelector('[name=way]:checked').value;

function chooseWay() {
  $('new').hidden = way() !== 'new';
  $('existing').hidden = way() !== 'existing';
  $('folder').required = way() === 'existing';
}

function forgetFolder() {
  checked = null;
  $('report').replaceChildren();
  $('take-fika-line').hidden = true;
  $('take-fika').checked = false;
}

async function checkFolder() {
  say('');
  forgetFolder();
  const folder = $('folder').value;
  const found = await api('/check-folder', { folder });
  if (folder !== $('folder').value) return;
  if (found.refusal) {
    $('report').replaceChildren(Object.assign(el('p', found.refusal), { className: 'error' }));
    return;
  }
  checked = found;
  const changes = [
    'SPT\'s address and port, and the password of SPT\'s own web page, are set by the panel.',
    'The panel adds a small mod that saves profiles when SPT closes.',
    found.fikaFolder
      ? `Fika${found.fikaVersion ? ' ' + found.fikaVersion : ''} is managed by the panel from now on, and updated if it is older than the panel's. Its settings are kept.`
      : 'Fika is installed, because the panel needs it.',
    'Your other mods and your profiles stay as they are. The panel shows these mods as added by hand.',
    'SPT itself is not updated by the panel. You do that yourself.',
  ];
  if (found.gameIsThere) changes.push('The game in this folder is left alone. To play here, use the player pack like everybody else.');
  const list = document.createElement('ul');
  list.append(...changes.map(text => el('li', text)));
  const mods = found.mods.filter(mod => mod !== found.fikaFolder);
  $('report').replaceChildren(
    el('p', `SPT ${found.version} in ${found.sptDir}`),
    el('p', mods.length ? `Mods: ${mods.join(', ')}` : 'It has no other mods.'),
    el('p', 'What changes:'), list,
    el('p', 'SPT\'s settings and Fika\'s folder are copied to the panel\'s backups first.'));
  $('take-fika-line').hidden = !found.fikaFolder;
}

async function begin() {
  say('');
  if ($('password').value !== $('again').value) {
    say('The two passwords are not the same.');
    $('again').focus();
    return;
  }
  if (way() === 'existing' && !checked) {
    await checkFolder(); // Shown first, and only done after a second click.
    if (checked) say('Read what changes, then click "Set up" again.');
    return;
  }
  await api('/start', {
    password: $('password').value, address: $('address').value, way: way(), folder: $('folder').value, takeFika: $('take-fika').checked,
  });
  follow();
}

async function follow() {
  show('working');
  while (true) {
    let now = null;
    try {
      now = await api('/progress');
    } catch (error) {
      if (error.status) { // The program was started again, with a new code. Asking on would count as guessing.
        askForCode(error.message);
        return;
      }
      // Between the setup and the panel, nothing answers for a moment.
      $('step').textContent = 'Opening the panel';
      $('bar').removeAttribute('value');
      $('amount').textContent = '';
    }
    if (now?.state === 'waiting') {
      show('form');
      say(now.error ?? '');
      $('begin').focus({ preventScroll: true });
      return;
    }
    if (now) {
      $('step').textContent = now.step ?? 'Opening the panel';
      if (now.total) {
        $('bar').max = now.total;
        $('bar').value = now.done;
        $('amount').textContent = `${gb(now.done)} of ${gb(now.total)}`;
      } else {
        $('bar').removeAttribute('value');
        $('amount').textContent = '';
      }
    }
    await wait(700);
  }
}

/** Runs what a button does, with the button off meanwhile. */
async function run(button, work) {
  button.disabled = true;
  try {
    await work();
  } catch (error) {
    say(error.status ? error.message : 'The program does not answer. Is its window still open?');
  } finally {
    button.disabled = false;
  }
}

$('code-form').addEventListener('submit', event => {
  event.preventDefault();
  code = $('code').value;
  run(event.submitter, open);
});
$('form').addEventListener('submit', event => {
  event.preventDefault();
  run($('begin'), begin);
});
$('check').addEventListener('click', () => run($('check'), checkFolder));
$('folder').addEventListener('input', forgetFolder);
$('folder').addEventListener('keydown', event => {
  if (event.key !== 'Enter') return;
  event.preventDefault();
  $('check').click();
});
document.querySelectorAll('[name=way]').forEach(radio => radio.addEventListener('change', chooseWay));
chooseWay();
open();
