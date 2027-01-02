'use strict';

const $ = id => document.getElementById(id);
const stateNames = { stopped: 'Stopped', starting: 'Starting', running: 'Running', stopping: 'Stopping', failed: 'Not running properly. See the log.' };
const largestUpload = 1024 ** 3;
const unreachable = "The manager can't be reached.";
const verbs = { install: 'Install', update: 'Update', remove: 'Remove', fix: 'Fix' };

let status = null;
let mods = [];
let shownMods = ''; // What the list on the page was made from.
let modsOld = true; // Until the list has been loaded after the last change.
let planning = false;
let upload = null; // The request that is sending a file.
let uploadText = '';
let download = null; // Stops the server's download from GitHub.
let downloadSince = 0;
let gitHubPlan = null; // The plan that came from the link in the field.
let dismissed = null; // The last error the user has closed.
let timer = 0;
// Only the newest answer of each kind counts.
let refreshNumber = 0;
let modsNumber = 0;
let queueNumber = 0;
let queueRevision = null; // Of the queue that the page shows.
let versionsNumber = 0;
let nextWarnings = []; // About updating the panel.
let searchNumber = 0;
let planNumber = 0;
let fileNumber = 0;

let fileGroups = [];
let openFile = null; // As the server last sent it, so its text tells whether there are unsaved changes.
let wasBusy = false;
let sync = null; // NarcoNet's settings as the server last sent them.
let syncNumber = 0;
let ownVersion = null; // Of the manager that this page came from.
let wasAway = true; // The manager may have been replaced since the last answer.
let usageTimer = 0;
let playersAsked = 0;
let logAtEnd = true; // Whether to follow the log.
let picker = null; // The list to add to, the open folder and what is ticked.

let fileState = null; // SPT's state when the files were listed. Mods can make new ones when SPT starts.

// Text from the Forge and from SPT only ever goes in as text, never as HTML.
function el(tag, text, className) {
  const node = document.createElement(tag);
  if (text) node.textContent = text;
  if (className) node.className = className;
  return node;
}

function button(text, label, action) {
  const node = el('button', text);
  node.type = 'button';
  node.setAttribute('aria-label', label);
  node.dataset.change = '';
  node.addEventListener('click', action);
  return node;
}

// A file is sent as it is, anything else as JSON.
// Null if the signal stopped it.
async function api(path, body, signal) {
  const options = body === undefined ? {} : {
    signal,
    method: 'POST',
    headers: { 'Content-Type': body instanceof Blob ? 'application/octet-stream' : 'application/json', 'X-Manager': '1' },
    body: body instanceof Blob ? body : JSON.stringify(body),
  };
  let response;
  try {
    response = await fetch('/api/' + path, options);
  } catch {
    if (signal?.aborted) return null;
    throw new Error(unreachable);
  }
  if (response.status === 401 && path !== 'login') {
    showSignIn();
    throw new Error('Sign in again.');
  }
  const data = await response.json().catch(() => null);
  if (!response.ok) throw Object.assign(new Error(data?.message ?? 'Something went wrong.'), { status: response.status });
  return data;
}

// Three places, so that none hides another: "offline" for the polling, "message" for the answer to a click, and
// "last-error" for what went wrong with the last change.
function showNotice(id, text) {
  setText(id + '-text', text ?? '');
  $(id).hidden = !text;
}

// Runs a button's work, and shows what went wrong if it fails.
async function run(work) {
  showNotice('message', '');
  try {
    await work();
  } catch (error) {
    if (!$('app').hidden) showNotice('message', error.message);
  }
}

function showSignIn() {
  clearTimeout(timer);
  planNumber++; // An answer that is still to come must not open the dialog here.
  planning = false;
  upload?.abort();
  download?.abort();
  if ($('confirm').open) $('confirm').close();
  if ($('picker').open) $('picker').close();
  if ($('client-dialog').open) $('client-dialog').close();
  if ($('group-dialog').open) $('group-dialog').close();
  headless.close();
  $('app').hidden = true;
  $('signin').hidden = false;
  $('password').focus();
}

async function showApp() {
  $('signin').hidden = true;
  $('app').hidden = false;
  await refresh();
}

function showStatus() {
  const { state, busy } = status;
  $('versions').textContent = `SPT ${status.sptVersion}` + (status.fikaVersion ? ` · Fika ${status.fikaVersion}` : '');
  $('state').dataset.state = state;
  const since = state === 'running' && status.runningSince ? ` since ${new Date(status.runningSince).toLocaleString()}` : '';
  setText('state-text', stateNames[state] + since);
  const stopped = state === 'stopped' || state === 'failed';
  $('start').hidden = !stopped;
  $('stop').hidden = state === 'stopped'; // "failed" can also mean that SPT could not be stopped.
  $('restart').hidden = stopped;
  $('start').disabled = busy || !status.fikaVersion;
  $('stop').disabled = busy || state === 'stopping';
  $('restart').disabled = busy || state !== 'running';
  $('busy').hidden = !busy && !planning;
  setText('busy', busy ? `${status.step ?? 'Working'}…` : planning ? uploadText || 'Checking…' : '');
  setText('mods-rejected-why', status.rejectionReason ? `SPT says: ${status.rejectionReason}` : 'The log says which mod and why.');
  $('mods-rejected').hidden = busy || !status.modsRejected;
  $('fika-missing').hidden = busy || Boolean(status.fikaVersion);
  $('panel').href = `https://${location.hostname}:6969/`;
  $('panel-password').textContent = status.panelPassword;
  $('pack').href = `/pack/${status.packCode}`;
  for (const node of document.querySelectorAll('[data-change]')) node.disabled = busy || planning || 'locked' in node.dataset;
  $('upload').textContent = upload ? 'Cancel the upload' : 'Upload a mod';
  $('upload').disabled = !upload && (busy || planning);
  $('github-get').textContent = download ? 'Cancel the download' : 'Get from GitHub';
  $('github-get').disabled = !download && (busy || planning);
  $('spt-update').hidden = !status.sptUpdate;
  if (status.sptUpdate) setText('spt-update', `Update SPT to ${status.sptUpdate.version}`);
  if (!status.lastError) dismissed = null;
  showNotice('last-error', status.lastError === dismissed ? '' : status.lastError);
}

// Screen readers announce every write to a live area, so only write real changes.
function setText(id, text) {
  if ($(id).textContent !== text) $(id).textContent = text;
}

function parts(mod) {
  if (mod.server === null || mod.server === undefined) return '';
  return [mod.server && 'server', mod.client && 'client'].filter(Boolean).join(' + ');
}

function row(mod, details, warning, buttons) {
  const item = el('li');
  const about = el('div', '', 'about');
  if (mod.url?.startsWith('https://')) {
    const link = el('a', mod.name, 'name');
    link.href = mod.url;
    link.target = '_blank';
    link.rel = 'noopener noreferrer';
    about.append(link);
  } else {
    about.append(el('span', mod.name, 'name'));
  }
  about.append(el('p', details.filter(Boolean).join(' · '), 'muted'));
  if (warning) about.append(el('p', warning, 'warn'));
  item.append(about);
  if (buttons.length) {
    const group = el('div', '', 'buttons');
    group.append(...buttons);
    item.append(group);
  }
  return item;
}

// An untested Fika is only installed by its own button.
const forAll = mod => mod.update && !mod.untested;

async function loadMods() {
  const number = ++modsNumber;
  const data = await api('mods');
  if (number !== modsNumber) return;
  mods = data.mods;
  showUpdateCheck(data);
  await loadQueue(); // A change can settle what is in it.
  loadVersions().catch(() => {}); // The hourly check tries again.
  // The list is looked at every few minutes. If nothing changed, it is left alone for whoever is using it.
  const list = JSON.stringify([data.mods, data.byHand, data.forgeNote]);
  if (list === shownMods) return;
  shownMods = list;
  $('mods').replaceChildren(
    ...mods.map(mod => row(
      mod,
      [mod.uploaded ? `uploaded ${mod.version}` : mod.version, parts(mod), mod.builtIn && 'built in', data.forgeNote && mod.fromForge && 'from the Forge', mod.update && `${mod.update} is available${mod.untested ? ', but not tested with this SPT yet' : ''}`],
      [mod.unsupported && 'Not for this SPT version', mod.note, mod.lacks].filter(Boolean).join(' · '),
      [
        mod.fix && button('Fix', `Get what ${mod.name} needs`, () => plan('fix', [mod.fix])),
        mod.update && button('Update', `Update ${mod.name}`, () => plan('update', mod.ids)),
        !mod.builtIn && button('Remove', `Remove ${mod.name}`, () => plan('remove', mod.ids)),
      ].filter(Boolean))),
    ...data.byHand.map(name => row({ name }, ['added by hand'], '', [])));
  $('update-all').hidden = mods.filter(forAll).length < 2;
  if (status) showStatus();
}

// Another page can change the queue too, so the status says when to load it again.
async function loadQueue() {
  const number = ++queueNumber;
  const queue = await api('queue');
  if (number !== queueNumber) return;
  queueRevision = queue.revision;
  setText('queue-trouble', queue.trouble ?? '');
  $('queue-trouble').hidden = !queue.trouble;
  $('queue').hidden = !queue.entries.length;
  setText('queue-title', `Queue (${queue.entries.length})`);
  $('queue-list').replaceChildren(...queue.entries.map(entry => {
    const version = [entry.from, entry.version].filter(Boolean).join(' → ');
    const what = entry.kind === 'fix' ? `Get what ${entry.name} needs` : `${verbs[entry.kind]} ${entry.name}`;
    const item = row(
      { name: what }, [version, entry.uploaded && 'uploaded'],
      entry.gone ? 'Its file is gone. Remove it from the queue and add it again.' : '',
      [button('Remove', `Take ${entry.name} out of the queue`, () => changeQueue('queue/remove', { id: entry.id }))]);
    item.querySelector('.about').append(...entry.extras.map(extra =>
      el('p', `+ ${extra.name} ${extra.version}${neededBy(extra)}`, 'muted')));
    return item;
  }));
  if (status) showStatus();
}

const neededBy = mod => (mod.neededBy?.length ? `, needed by ${mod.neededBy.join(' and ')}` : '');

function changeQueue(path, body) {
  return run(async () => {
    try {
      await api(path, body);
    } finally {
      await loadQueue();
    }
  });
}

function showUpdateCheck({ updatesError, updatesChecked, forgeNote }) {
  const count = mods.filter(mod => mod.update).length;
  let checked = '';
  if (updatesChecked) {
    const time = new Date(updatesChecked);
    const today = time.toDateString() === new Date().toDateString();
    const when = today ? `at ${time.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}` : `on ${time.toLocaleString()}`;
    checked = `Last checked ${when}: ${count === 0 ? 'no updates' : count === 1 ? '1 update' : `${count} updates`}.`;
  }
  const note = [updatesError, checked, forgeNote].filter(Boolean).join(' ');
  $('mods-note').hidden = !note;
  setText('mods-note', note);
}

const listOf = names => (names.length > 1 ? `${names.slice(0, -1).join(', ')} and ${names.at(-1)}` : names[0]);

// What an update of SPT or of the panel means for SPT, Fika and the mods, as [text, is a warning].
function nextNotes({ next, spt, fikaPin }) {
  const brings = [next.spt !== spt && `SPT ${next.spt}`, !fikaPin && `Fika ${next.fika}`].filter(Boolean);
  const notes = [];
  if (brings.length) notes.push([next.panel ? `Panel ${next.panel} brings ${listOf(brings)}, tested together.` : `This panel was tested with ${listOf(brings)}. You can update SPT here.`]);
  if (next.spt === spt) return notes;
  if (!next.pinFits) notes.push([`FIKA_VERSION in compose.yaml holds Fika at ${fikaPin}, which does not support SPT ${next.spt}. Change or remove it first.`, true]);
  if (next.unsupported.length) notes.push([`No version for SPT ${next.spt} yet: ${listOf(next.unsupported)}. SPT may then load no mods at all, so remove them first or wait.`, true]);
  if (next.needUpdate.length) notes.push([`Needs its own update for SPT ${next.spt}: ${listOf(next.needUpdate)}.`, true]);
  if (next.unknown.length) notes.push([`Check yourself whether these work with SPT ${next.spt}: ${listOf(next.unknown)}.`]);
  notes.push([`Players need SPT ${next.spt} too.`]);
  return notes;
}

async function loadVersions() {
  const number = ++versionsNumber;
  const versions = await api('versions');
  if (number !== versionsNumber) return;
  const { spt, newest, url, fika, testedSpt, testedFika, fikaPin, next } = versions;
  const fikaRow = mods.find(mod => mod.builtIn);
  const entry = (name, version, more) => {
    const about = el('dd', version ?? 'not installed');
    if (more) about.append(' ', more);
    return [el('dt', name), about];
  };
  let news = '';
  if (newest) {
    news = el('a', `${newest} is out`);
    if (url?.startsWith('https://')) Object.assign(news, { href: url, target: '_blank', rel: 'noopener noreferrer' });
  }
  const fikaNews = fikaPin ? 'held by FIKA_VERSION' : fikaRow?.update ? `${fikaRow.update} is out${fikaRow.untested ? ', not tested yet' : ''}` : '';
  $('version-list').replaceChildren(
    ...entry('SPT', spt, news),
    ...entry('Fika', fika, fikaNews && el('span', fikaNews, 'muted')),
    ...entry('Tested', `SPT ${testedSpt} with Fika ${testedFika}`));
  const notes = next ? nextNotes(versions) : [];
  if (newest && next?.spt !== newest) notes.push([`SPT ${newest} comes with a later version of this panel, once it is tested with Fika.`]);
  nextWarnings = notes.filter(([, warning]) => warning).map(([text]) => text);
  $('version-notes').replaceChildren(...notes.map(([text, warning]) => el('p', text, warning ? 'warn' : '')));
  setText('version-players', `Players need SPT ${spt}. Fika is in the player pack.`);
  setText('version-error', versions.error ?? '');
}

async function loadFiles() {
  fileState = status?.state ?? null;
  fileGroups = (await api('files')).groups;
  showFiles();
  await loadSync();
  await svm.load();
  await clientMods.load();
}

function showFiles() {
  const filter = $('file-filter').value.trim().toLowerCase();
  const groups = fileGroups
    .map(group => ({ ...group, files: group.files.filter(file => `${group.name}/${file.name}`.toLowerCase().includes(filter)) }))
    .filter(group => group.files.length);
  const first = el('option', groups.length ? 'Choose a file' : 'No files');
  first.value = '';
  $('file').replaceChildren(first, ...groups.map(group => {
    const node = el('optgroup');
    node.label = group.name + ({ server: ' (server mod)', client: ' (client mod)' }[group.area] ?? '');
    node.append(...group.files.map(file => {
      const option = el('option', file.name);
      option.value = file.path;
      return option;
    }));
    return node;
  }));
  $('file').value = openFile?.path ?? '';
  if ($('file').selectedIndex < 0) $('file').value = ''; // The filter hides it, or it is gone.
}

const unsaved = () => openFile !== null && $('file-text').value !== openFile.text;
const mayDiscard = () => !unsaved() || confirm('Your changes to this file are not saved. Discard them?');

function showFile(file, note = '') {
  openFile = file;
  $('editor').hidden = !file;
  $('file-restart').hidden = true;
  setText('file-error', file?.trouble ?? '');
  setText('file-note', note);
  if (!file) return;
  const group = fileGroups.find(entry => entry.files.some(item => item.path === file.path));
  const name = group?.files.find(item => item.path === file.path).name ?? file.path;
  $('file-name').textContent = group ? `${group.name}: ${name}` : name;
  if ($('file-text').value !== file.text) $('file-text').value = file.text;
  file.text = $('file-text').value; // The browser has its own line ends.
  $('file-undo').hidden = !file.canUndo;
}

async function chooseFile() {
  const path = $('file').value;
  if (!mayDiscard()) {
    $('file').value = openFile.path;
    return;
  }
  const number = ++fileNumber;
  setText('files-note', '');
  showFile(null);
  if (!path) return;
  try {
    const file = await api('files/text?path=' + encodeURIComponent(path));
    if (number !== fileNumber) return;
    showFile(file);
    $('file-text').scrollTop = 0;
  } catch (error) {
    if (number === fileNumber) setText('files-note', error.message);
  }
}

// Saves or undoes. What was typed stays there if it fails.
async function changeFile(action, note) {
  const number = ++fileNumber;
  const { path, version } = openFile;
  const sent = $('file-text').value;
  setText('file-error', '');
  setText('file-note', '');
  $('file-restart').hidden = true;
  try {
    const file = await api('files/' + action, { path, version, ...(action === 'save' && { text: sent }) });
    if (number !== fileNumber) return;
    const typed = $('file-text').value; // Something may have been typed meanwhile.
    showFile(file, file.trouble ? '' : note);
    if (typed !== sent) $('file-text').value = typed;
    if (sync?.installed) loadSync().catch(() => {}); // It may be NarcoNet's file. The next load tries again.
    svm.load().catch(() => {}); // Or one of SVM.
    if (file.trouble) return;
    if (path.startsWith('client/')) setText('file-note', `${note} Players get it with the new player pack, or from your sync mod.`);
    else if (status?.state === 'running') $('file-restart').hidden = false;
    else setText('file-note', `${note} SPT uses it when it starts.`);
  } catch (error) {
    if (number === fileNumber) setText('file-error', error.message);
  }
}

async function search(event) {
  event?.preventDefault();
  const text = $('search').value.trim();
  const number = ++searchNumber;
  if (!text) {
    $('results').replaceChildren();
    $('search-note').textContent = '';
    return;
  }
  $('search-note').textContent = 'Searching…';
  try {
    const { results } = await api('search?q=' + encodeURIComponent(text));
    if (number !== searchNumber) return;
    $('results').replaceChildren(...results.map(mod => row(
      mod,
      [mod.version, parts(mod), mod.installed && 'installed', mod.teaser],
      { incompatible: 'Does not work with Fika', unknown: 'Not known to work with Fika' }[mod.fika],
      mod.installed ? [] : [button('Install', `Install ${mod.name}`, () => plan('install', [mod.id]))])));
    $('search-note').textContent = results.length ? '' : `No mods for SPT ${status.sptVersion} match "${text}".`;
    showStatus();
  } catch (error) {
    if (number !== searchNumber) return;
    $('results').replaceChildren();
    $('search-note').textContent = error.message;
  }
}

const plan = (kind, modIds) => confirmPlan(() => api('plan', { kind, modIds }));

// Sends the file with XMLHttpRequest, because fetch cannot tell how far it is. Null if the user cancelled it.
function sendFile(file) {
  return new Promise((resolve, reject) => {
    const request = upload = new XMLHttpRequest();
    const show = text => {
      uploadText = text;
      if (status) showStatus();
    };
    request.upload.addEventListener('progress', event =>
      show(event.loaded < event.total ? `Uploading ${file.name}: ${Math.floor(100 * event.loaded / event.total)}%` : 'Checking…'));
    // First, because the answer is shown before "loadend" comes.
    for (const end of ['load', 'error', 'abort']) request.addEventListener(end, () => { upload = null; uploadText = ''; });
    request.addEventListener('abort', () => resolve(null));
    request.addEventListener('error', () => reject(new Error('The upload was cut off. Check the connection and try again.')));
    request.addEventListener('load', () => {
      if (request.status === 401) {
        showSignIn();
        reject(new Error('Sign in again.'));
      } else if (request.status === 200) resolve(request.response);
      else reject(new Error(request.response?.message ?? 'Something went wrong.'));
    });
    request.open('POST', '/api/upload?name=' + encodeURIComponent(file.name));
    request.responseType = 'json';
    request.setRequestHeader('Content-Type', 'application/octet-stream');
    request.setRequestHeader('X-Manager', '1');
    request.send(file);
    show(`Uploading ${file.name}`);
  });
}

const sizeText = bytes => (bytes < 1024 ** 2 ? `${Math.ceil(bytes / 1024)} KB` : `${(bytes / 1024 ** 2).toFixed(1)} MB`);

function showGitHubFiles(files) {
  $('github-files').replaceChildren(...files.map(file => row(
    file, [sizeText(file.size)], '', [button('Install', `Install ${file.name}`, () => getFromGitHub(file.link))])));
  setText('github-note', files.length ? 'This release has several files. Choose one:' : '');
}

// The server downloads the mod, or answers with the files to choose from.
function getFromGitHub(link) {
  return confirmPlan(async () => {
    const own = download = new AbortController();
    downloadSince = Date.now();
    uploadText = 'Getting the mod from GitHub…';
    showStatus();
    try {
      const answer = await api('github', { link }, own.signal);
      if (!answer) return null; // Cancelled.
      showGitHubFiles(answer.choices ?? []);
      if (answer.choices) return null;
      gitHubPlan = answer.id;
      return answer;
    } finally {
      if (download === own) {
        download = null;
        uploadText = '';
      }
    }
  });
}

// ---- The manager itself ----

// This page belongs to the manager it came from, so a new one needs a new page.
function isReplaced() {
  ownVersion ??= status.managerVersion;
  if (ownVersion === status.managerVersion) return false;
  if (unsaved() || clientMods.unsaved()) {
    ownVersion = status.managerVersion;
    showNotice('message', 'The panel was updated. Save or copy your changes to the open file, then reload this page.');
    return false;
  }
  location.reload();
  return true;
}

async function updateSpt() {
  const { version } = status.sptUpdate;
  if (!mayDiscard()) return;
  if (!confirm([status.raid, `Update SPT to ${version}? It is downloaded first (about 0.7 GB) while SPT keeps running. Then SPT stops, which ends any raid that is running, and this page is away for a short time.`,
    `If SPT ${version} does not run with your mods, the old one comes back.`, `All players need SPT ${version} afterwards.`, ...nextWarnings].filter(Boolean).join('\n\n'))) return;
  await begin('spt/update', {});
}

const updateCommands = 'docker compose pull\ndocker compose up -d';

async function loadNews() {
  const news = await api('panel');
  $('own-version').textContent = news.version;
  $('news').hidden = !news.newest;
  if (!news.newest) return;
  setText('news-text', `SPT Server Manager ${news.newest} is available. You have ${news.version}.`);
  setText('news-error', news.error ? `The last update did not work. ${news.error}` : '');
  $('news-link').href = news.url;
  $('news-update').hidden = !news.canUpdate;
  $('news-copy').hidden = news.canUpdate || news.byDownload;
  $('news-download').hidden = !news.byDownload;
}

async function updatePanel() {
  if (!mayDiscard()) return;
  if (!confirm([status?.raid, 'Update the panel now? SPT restarts, which ends any raid that is running. This page reloads when it is done.', ...nextWarnings].filter(Boolean).join('\n\n'))) return;
  setText('news-error', '');
  await begin('panel/update', {});
}

async function copyCommands() {
  const note = $('news-commands');
  note.replaceChildren('Run these two in the folder of compose.yaml. SPT restarts, which ends any raid that is running.', el('pre', updateCommands));
  note.hidden = false;
  try {
    await navigator.clipboard.writeText(updateCommands);
    $('news-copy').textContent = 'Copied';
  } catch {
    // Not allowed over plain HTTP. They are shown to copy by hand.
  }
}

const inGb = bytes => {
  const size = bytes / 1024 ** 3;
  return size.toLocaleString(undefined, { maximumFractionDigits: size < 100 ? 1 : 0 });
};

function showUsage(use) {
  const show = (id, part, text) => {
    $(id).hidden = part === null;
    $(id).value = part ?? 0;
    setText(id + '-text', text);
  };
  const share = (used, total) => used === null || !total ? null : used / total;
  const more = (bytes, text) => bytes === null ? '' : ` · ${bytes < 1024 ** 3 ? `${Math.ceil(bytes / 1024 ** 2)} MB` : `${inGb(bytes)} GB`} ${text}`;
  show('cpu', use.cpu, use.cpu === null ? 'Measuring…' : `${Math.round(use.cpu * 100)}% of ${use.cores} ${use.cores === 1 ? 'core' : 'cores'}`);
  show('memory', share(use.memory, use.memoryTotal), use.memoryTotal === null ? 'Not known'
    : `${inGb(use.memory)} of ${inGb(use.memoryTotal)} GB used` + more(use.ownMemory, 'by SPT and this panel'));
  show('disk', share(use.disk, use.diskTotal), use.diskTotal === null ? 'Not known'
    : `${inGb(use.disk)} of ${inGb(use.diskTotal)} GB used` + more(use.sptSize, 'for profiles and mods') + more(use.backupsSize, 'for backups'));
}

async function pollUsage() {
  try {
    if (!document.hidden && !$('app').hidden && layout.current() === 'stats') {
      const askPlayers = Date.now() - playersAsked >= 15000; // Less often, because SPT writes each question to its log files.
      if (askPlayers) playersAsked = Date.now();
      const [use, online] = await Promise.all([api('usage'), askPlayers && api('players')]);
      showUsage(use);
      if (online) showPlayers(online.players);
    }
  } catch {
    // The status poll says when the manager is away.
  }
  clearTimeout(usageTimer);
  usageTimer = setTimeout(pollUsage, 5000);
}

// Null if it is not known who plays.
function showPlayers(players) {
  setText('players-note', players
    ? players.length === 0 ? 'Nobody is online.' : players.length === 1 ? '1 player is online.' : `${players.length} players are online.`
    : status?.state === 'running' ? 'Fika does not say who is online.' : 'SPT is not running.');
  $('players').replaceChildren(...(players ?? []).map(player => {
    const item = el('li');
    item.append(el('span', player.name, 'name'), el('span', `Level ${player.level} · ${player.place ?? 'In the menu or on another map'}`, 'muted'));
    return item;
  }));
}

// ---- NarcoNet ----

const syncLists = {
  send: { title: 'Also send', add: 'What should players also get?' },
  never: { title: 'Never send', add: 'What should not be sent?' },
  headless: { title: 'Not on headless', add: 'What should headless clients not get?' },
};
const sendings = { everyone: 'Everyone', choice: 'Players choose', never: "Don't send" };

let playerNames = new Map(); // By profile ID.
let editedGroup = null; // The one in the dialog, or null for a new one.

async function loadSync() {
  const number = ++syncNumber;
  const answer = await api('sync');
  if (answer.hasGroups) await loadPlayerNames().catch(() => {}); // Without them the IDs are shown.
  if (number === syncNumber) showSync(answer);
}

function showSync(answer) {
  sync = answer;
  layout.offer('narconet', sync.installed);
  setText('sync-error', sync.trouble ?? '');
  $('sync-settings').hidden = !sync.mods;
  if (!sync.mods) return;
  const focus = document.activeElement?.dataset.key; // The rows are made anew.
  $('sync-group-part').hidden = !sync.hasGroups;
  $('sync-groups').replaceChildren(...sync.groups.map(groupRow));
  $('sync-mods').replaceChildren(...sync.mods.map(syncRow));
  for (const list of Object.keys(syncLists)) {
    $(`sync-${list}-count`).textContent = `(${sync[list].length})`;
    $('sync-' + list).replaceChildren(...sync[list].map(entry => {
      const item = el('li');
      const about = el('span', entry.path);
      const note = entry.lock ?? entry.note;
      if (note) about.append(' ', el('span', `(${note})`, 'muted'));
      item.append(about);
      if (!entry.lock) item.append(button('Remove', `Remove ${entry.path} from ${syncLists[list].title}`,
        () => changeSync({ action: 'remove', list, paths: [entry.path] })));
      return item;
    }));
  }
  $('sync-undo').hidden = !sync.canUndo;
  if (focus) document.querySelector(`[data-key="${CSS.escape(focus)}"]`)?.focus();
  if (status) showStatus();
}

function syncRow(mod) {
  const item = el('li');
  const about = el('div', '', 'about');
  about.append(el('span', mod.name, 'name'), el('p', mod.paths.join(', '), 'muted'));
  if (mod.sendingLock) about.append(el('p', mod.sendingLock, 'muted'));
  else if (mod.headlessLock && mod.sending !== 'never') about.append(el('p', mod.headlessLock, 'muted'));

  const select = el('select');
  select.setAttribute('aria-label', `Who gets ${mod.name}`);
  if (!mod.sending) select.append(new Option('Only partly sent', ''));
  select.append(...Object.entries(sendings).map(([value, text]) => new Option(text, value)));
  if (sync.hasGroups) select.append(...sync.groups.map(({ name }) => new Option(`Only ${name}`, 'group ' + name))); // No other value has a space.
  select.value = mod.group ? 'group ' + mod.group : mod.sending ?? '';
  control(select, 'sending ' + mod.id, mod.sendingLock);
  select.addEventListener('change', () => changeSync({
    action: 'sending', mod: mod.id,
    ...select.value.startsWith('group ') ? { value: 'group', group: select.value.slice(6) } : { value: select.value },
  }));

  const box = el('input');
  box.type = 'checkbox';
  box.checked = mod.headless;
  control(box, 'headless ' + mod.id, mod.headlessLock);
  box.addEventListener('change', () => changeSync({ action: 'headless', mod: mod.id, value: box.checked ? 'on' : 'off' }));
  const label = el('label');
  label.append(box, 'On headless', el('span', ` for ${mod.name}`, 'unseen'));
  item.append(about, select, label);
  return item;
}

// ---- Groups ----

async function loadPlayerNames() {
  playerNames = new Map((await api('sync/players')).map(player => [player.id, player.name]));
}

const playerName = id => playerNames.get(id.toLowerCase()) ?? id;

function groupRow(group) {
  const item = el('li');
  const about = el('div', '', 'about');
  const who = [group.fikaAdmins && 'Fika admins', ...group.members.map(playerName)].filter(Boolean);
  about.append(el('span', group.name, 'name'), el('p', who.join(', '), 'muted'));
  const edit = button('Change', `Change the group ${group.name}`, () => openGroup(group));
  edit.dataset.key = 'group ' + group.name;
  const buttons = el('div', '', 'buttons');
  buttons.append(edit, button('Delete', `Delete the group ${group.name}`, async () => {
    if (!confirm(`Delete the group ${group.name}? Its players then get the same as everyone.`)) return;
    if (await changeSync({ action: 'remove-group', name: group.name })) $('sync-group-add').focus();
  }));
  item.append(about, buttons);
  return item;
}

function openGroup(group) {
  editedGroup = group;
  setText('group-title', group ? `Who is in ${group.name}?` : 'Add a group');
  setText('group-error', '');
  $('group-name-row').hidden = Boolean(group);
  $('group-name').value = group?.name ?? '';
  $('group-admins').checked = group?.fikaAdmins ?? false;
  showGroupPlayers(group?.members ?? []);
  $('group-dialog').showModal();
  // Somebody may have joined since the page was loaded.
  loadPlayerNames().then(() => { if (editedGroup === group) showGroupPlayers(groupMembers()); }, error => setText('group-error', error.message));
}

const groupMembers = () => [...$('group-players').querySelectorAll('input:checked')].map(box => box.value);

function showGroupPlayers(members) {
  const focus = $('group-players').contains(document.activeElement) ? document.activeElement.value : null;
  const chosen = new Set(members.map(id => id.toLowerCase()));
  const ids = [...new Set([...playerNames.keys(), ...chosen])];
  $('group-players').replaceChildren(...(ids.length ? ids.map(id => {
    const item = el('li');
    const label = el('label', '', 'tick');
    const box = el('input');
    box.type = 'checkbox';
    box.value = id;
    box.checked = chosen.has(id);
    label.append(box, el('span', playerName(id)));
    item.append(label);
    return item;
  }) : [el('li', 'Nobody has a profile on this server yet.', 'muted')]));
  if (focus) $('group-players').querySelector(`[value="${CSS.escape(focus)}"]`)?.focus();
}

async function saveGroup(event) {
  event.preventDefault();
  setText('group-error', '');
  const name = editedGroup?.name ?? $('group-name').value.trim();
  const saved = await changeSync({ action: editedGroup ? 'change-group' : 'add-group', name, fikaAdmins: $('group-admins').checked, members: groupMembers() }, 'group-error');
  if (!saved) return;
  $('group-dialog').close();
  document.querySelector(`[data-key="${CSS.escape('group ' + name)}"]`)?.focus();
}

function control(node, key, lock) {
  node.dataset.key = key;
  node.dataset.change = '';
  if (lock) node.dataset.locked = '';
  if (lock) node.title = lock;
}

// Saves one change at once. Returns whether that worked.
async function changeSync(change, errorId = 'sync-error', action = 'change') {
  const number = ++syncNumber;
  setText('sync-error', '');
  setText('sync-note', '');
  try {
    const answer = await api('sync/' + action, { version: sync.version, ...change });
    if (number !== syncNumber) return true;
    showSync(answer);
    const note = action === 'undo' ? 'The last change is undone.' : 'Saved.';
    const running = status?.state === 'running';
    const until = change.value === 'group' && running ? ' Until SPT restarts, everyone still gets a mod that you gave to a group.' : '';
    setText('sync-note', running ? note + until : `${note} SPT uses it when it starts.`);
    $('sync-restart').hidden = !running;
    return true;
  } catch (error) {
    // Shows again what is really set, but the error stays.
    if (!$('app').hidden) await loadSync().catch(() => { if (sync) showSync(sync); });
    setText(errorId, error.message);
    return false;
  }
}

function openPicker(list) {
  picker = { list, folder: '', chosen: new Set(), number: 0 };
  $('picker-title').textContent = syncLists[list].add;
  $('picker-typing').hidden = list === 'send'; // What is sent has to be on the server.
  $('picker-text').value = '';
  setText('picker-error', '');
  showChosen();
  $('picker-files').replaceChildren();
  $('picker').showModal();
  openFolder('');
}

async function openFolder(folder) {
  const number = ++picker.number;
  setText('picker-error', '');
  try {
    const { files } = await api('sync/files?path=' + encodeURIComponent(folder));
    if (number !== picker.number) return;
    picker.folder = folder;
    showWay(folder);
    $('picker-files').replaceChildren(...(files.length ? files.map(file => pickerRow(file, folder)) : [el('li', 'Nothing here', 'muted')]));
    $('picker-files').scrollTop = 0;
  } catch (error) {
    if (number === picker.number) setText('picker-error', error.message);
  }
}

// The folders above, to go back to. The server mods' folder counts as one.
function showWay(folder) {
  const top = 'SPT_Runtime/user/mods';
  const names = !folder ? [] : folder.startsWith(top) ? [top, ...folder.slice(top.length + 1).split('/').filter(Boolean)] : folder.split('/');
  const steps = [['Files', ''], ...names.map((name, i) => [name, names.slice(0, i + 1).join('/')])];
  $('picker-way').replaceChildren(...steps.flatMap(([name, path], i) => {
    const step = el('button', name, 'quiet');
    step.type = 'button';
    step.disabled = path === folder;
    step.addEventListener('click', () => openFolder(path));
    return i ? ['/', step] : [step];
  }));
}

function pickerRow(file, folder) {
  const item = el('li');
  const label = el('label');
  if (folder) {
    const box = el('input');
    box.type = 'checkbox';
    box.checked = picker.chosen.has(file.path);
    box.addEventListener('change', () => {
      if (box.checked) picker.chosen.add(file.path);
      else picker.chosen.delete(file.path);
      showChosen();
    });
    label.append(box);
  }
  label.append(el('span', file.name + (file.folder ? '/' : '')));
  item.append(label);
  if (file.folder) {
    const open = el('button', 'Open');
    open.type = 'button';
    open.setAttribute('aria-label', `Open ${file.name}`);
    open.addEventListener('click', () => openFolder(file.path));
    item.append(open);
  }
  return item;
}

function showChosen() {
  const count = picker.chosen.size + ($('picker-text').value.trim() ? 1 : 0);
  $('picker-add').textContent = count > 1 ? `Add ${count}` : 'Add';
  $('picker-add').disabled = count === 0;
}

async function addChosen() {
  const typed = $('picker-text').value.trim();
  setText('picker-error', '');
  $('picker-add').disabled = true;
  const paths = [...picker.chosen, ...(typed ? [typed] : [])];
  if (await changeSync({ action: 'add', list: picker.list, paths }, 'picker-error')) $('picker').close();
  showChosen();
}

// Shows what a change involves, and makes it once the user agrees.
function confirmPlan(ask) {
  return run(async () => {
    const number = ++planNumber;
    const clicked = document.activeElement;
    let answer;
    planning = true;
    if (status) showStatus();
    try {
      answer = await ask();
    } finally {
      if (number === planNumber) {
        planning = false;
        if (status) showStatus();
        // The button lost the focus while it was disabled.
        if (document.activeElement === document.body && clicked?.isConnected) clicked.focus();
      }
    }
    if (!answer || number !== planNumber || $('confirm').open) return;
    const { kind } = answer.changes.at(-1); // What was asked for comes after what it needs.
    $('confirm').dataset.plan = answer.id;
    const single = answer.changes.length === 1;
    $('confirm-title').textContent = answer.queued ? 'Apply the queue?' : answer.repairs ? `Get what ${answer.repairs} needs?` : single ? `${verbs[kind]} ${answer.changes[0].name}?` : `${verbs[kind]} these mods?`;
    $('confirm-changes').replaceChildren(...answer.changes.map(change =>
      el('li', `${verbs[change.kind]} ${change.name}${change.version ? ' ' + change.version : ''}`
        + (change.adds ? `, with ${change.adds.join(', ')}` : '') + neededBy(change))));
    $('confirm-warnings').replaceChildren(...answer.warnings.map(text => el('li', text)));
    $('confirm-note').textContent = answer.changes.some(change => change.kind === 'remove')
      ? 'Removing a mod also deletes its settings. If server mods change, SPT restarts once and a backup is made first.'
      : 'If server mods change, SPT restarts and a backup is made first. Players need the new pack if client mods change.';
    $('confirm-yes').textContent = answer.queued ? 'Apply all' : verbs[kind];
    $('confirm-yes').hidden = answer.queueOnly;
    $('confirm-queue').hidden = answer.queued;
    $('confirm').showModal();
  });
}

async function refresh() {
  clearTimeout(timer);
  const number = ++refreshNumber;
  const isNewest = () => number === refreshNumber && !$('app').hidden;
  let trouble = '';
  try {
    const answer = await api('status');
    if (!isNewest()) return;
    status = answer;
    if (isReplaced()) return;
    showStatus();
    if (wasAway) loadNews().catch(() => {}); // The hourly check tries again.
    wasAway = false;
    if ($('message-text').textContent === unreachable) showNotice('message', '');
    if (status.busy) modsOld = wasBusy = true;
    else if (wasBusy) {
      wasBusy = false;
      loadNews().catch(() => {});
    }
    if (!status.busy && modsOld) trouble = await reloadMods();
    else if (!status.busy && status.queueRevision !== queueRevision) await loadQueue();
    else if (!status.busy && status.state !== fileState) await loadFiles();
    if (!isNewest()) return;
    await showLog();
    if (layout.current() === 'headless') await headless.load();
    if (layout.current() === 'server') await restarts.load();
    if (layout.current() === 'discord') await discord.load();
  } catch (error) {
    trouble = error.message;
    wasAway = true;
  }
  if (!isNewest()) return;
  showNotice('offline', trouble);
  timer = setTimeout(refresh, 3000);
}

// Returns what went wrong, so that the log is still shown then. The next poll tries again.
async function reloadMods() {
  modsOld = false; // First, because a change may begin meanwhile.
  try {
    await loadMods();
    await loadFiles();
  } catch (error) {
    modsOld = true;
    return error.message;
  }
  if ($('results').children.length) await search();
  return '';
}

async function showLog() {
  if (layout.current() !== 'server') return;
  const { lines } = await api('log');
  setText('log', lines.join('\n'));
  if (logAtEnd) $('log').scrollTop = $('log').scrollHeight;
}

// Loads the mods again in any case: a quick change can be over before the next poll, and one can begin although its
// answer was lost.
async function begin(path, body) {
  dismissed = null;
  try {
    await api(path, body);
  } catch (error) {
    modsOld = true;
    refresh(); // Not awaited, so that the error shows at once.
    throw error;
  }
  modsOld = true;
  await refresh();
}

$('signin-form').addEventListener('submit', async event => {
  event.preventDefault();
  $('signin-error').textContent = '';
  try {
    await api('login', { password: $('password').value });
    $('password').value = '';
    status = null;
    modsOld = true;
    await showApp();
  } catch (error) {
    $('signin-error').textContent = error.message;
  }
});

for (const action of ['start', 'stop', 'restart']) {
  $(action).addEventListener('click', () => run(async () => {
    if (action !== 'start' && status?.raid && !confirm(`${status.raid}\n\n${action === 'stop' ? 'Stop' : 'Restart'} SPT anyway?`)) return;
    $(action).disabled = true;
    try {
      await api('server/' + action, {});
    } finally {
      await refresh();
    }
  }));
}

$('news-update').addEventListener('click', () => run(updatePanel));
$('news-copy').addEventListener('click', copyCommands);
$('spt-update').addEventListener('click', () => run(updateSpt));
setInterval(() => {
  if ($('app').hidden) return;
  loadNews().catch(() => {});
  loadVersions().catch(() => {});
}, 3600_000);
// The manager itself looks for updates every half hour, and only while a page wants to know.
setInterval(() => {
  if ($('app').hidden || document.hidden || !status || status.busy || modsOld) return;
  loadMods().catch(() => {});
}, 300_000);

$('signout').addEventListener('click', () => run(async () => { await api('logout', {}); showSignIn(); }));
$('fika-retry').addEventListener('click', () => run(() => begin('fika/retry', {})));
$('check-updates').addEventListener('click', () => run(async () => {
  $('check-updates').disabled = true;
  $('check-updates').textContent = 'Checking…';
  try {
    await api('updates/check', {});
    await loadMods();
  } finally {
    $('check-updates').disabled = false;
    $('check-updates').textContent = 'Check for updates';
  }
}));
$('update-all').addEventListener('click', () => plan('update', mods.filter(forAll).flatMap(mod => mod.ids)));
$('search-form').addEventListener('submit', search);
$('upload').addEventListener('click', () => {
  if (upload) upload.abort();
  else $('upload-file').click();
});
$('upload-file').addEventListener('change', () => {
  const [file] = $('upload-file').files;
  $('upload-file').value = ''; // So that the same file can be chosen again.
  if (!file) return;
  confirmPlan(async () => {
    if (file.size > largestUpload) throw new Error('The file is over 1 GB.');
    return sendFile(file);
  });
});
$('github-form').addEventListener('submit', event => {
  event.preventDefault();
  if (download) {
    // The button now says "Cancel", which neither a double click nor Enter in the field means.
    if (Date.now() - downloadSince > 700 && document.activeElement !== $('github-link')) download.abort();
    return;
  }
  if ($('github-get').disabled) return;
  showGitHubFiles([]);
  getFromGitHub($('github-link').value);
});
$('file-filter').addEventListener('input', showFiles);
$('file').addEventListener('change', chooseFile);
$('file-save').addEventListener('click', () => changeFile('save', 'Saved.'));
$('file-undo').addEventListener('click', () => { if (mayDiscard()) changeFile('undo', 'The last save is undone.'); });
$('file-close').addEventListener('click', () => {
  if (!mayDiscard()) return;
  fileNumber++;
  showFile(null);
  $('file').value = '';
  $('file').focus();
});
$('file-restart-now').addEventListener('click', () => {
  $('file-restart').hidden = true;
  $('restart').click();
});
for (const node of document.querySelectorAll('[data-add]')) node.addEventListener('click', () => openPicker(node.dataset.add));
$('sync-group-add').addEventListener('click', () => openGroup(null));
$('group-form').addEventListener('submit', saveGroup);
$('group-cancel').addEventListener('click', () => $('group-dialog').close());
$('sync-undo').addEventListener('click', () => changeSync({}, 'sync-error', 'undo'));
$('sync-restart-now').addEventListener('click', () => $('restart').click());
$('restart').addEventListener('click', () => {
  $('sync-restart').hidden = true;
  setText('sync-note', '');
});
$('picker-text').addEventListener('input', showChosen);
$('picker-text').addEventListener('keydown', event => { if (event.key === 'Enter' && !$('picker-add').disabled) addChosen(); });
$('picker-add').addEventListener('click', addChosen);
$('picker-cancel').addEventListener('click', () => $('picker').close());
window.addEventListener('beforeunload', event => { if (unsaved() || svm.unsaved() || clientMods.unsaved()) event.preventDefault(); });
$('confirm-no').addEventListener('click', () => $('confirm').close());
$('confirm-yes').addEventListener('click', () => {
  $('confirm').close();
  run(async () => {
    const planId = $('confirm').dataset.plan; // The plan that the dialog showed.
    await begin('apply', { planId });
    if (planId === gitHubPlan) $('github-link').value = '';
  });
});
$('confirm-queue').addEventListener('click', () => {
  $('confirm').close();
  const planId = $('confirm').dataset.plan;
  run(async () => {
    try {
      await api('queue/add', { planId });
      if (planId === gitHubPlan) $('github-link').value = '';
    } finally {
      await loadQueue();
    }
  });
});
$('queue-apply').addEventListener('click', () => confirmPlan(() => api('queue/plan', {})));
$('queue-clear').addEventListener('click', () => { if (confirm('Take everything out of the queue? Uploaded files in it are deleted.')) changeQueue('queue/clear', {}); });
$('message-close').addEventListener('click', () => showNotice('message', ''));
$('last-error-close').addEventListener('click', () => {
  dismissed = status?.lastError;
  showNotice('last-error', '');
});

$('copy').addEventListener('click', async () => {
  const link = new URL($('pack').getAttribute('href'), location.href).href;
  // Browsers only allow copying from a script over HTTPS, so on plain HTTP the link is shown to copy by hand.
  try {
    await navigator.clipboard.writeText(link);
    $('link').textContent = 'Link copied. Anyone with it can download the pack.';
  } catch {
    $('link').replaceChildren('Copy this link: ', el('code', link));
  }
  $('link').hidden = false;
});
$('local-link').hidden = !/^(localhost|127(\.\d+){3}|\[::1\])$/.test(location.hostname);

$('log').addEventListener('scroll', () => {
  const log = $('log');
  if (log.clientHeight) logAtEnd = log.scrollHeight - log.scrollTop - log.clientHeight < 40; // Not while its tab is closed.
});
document.addEventListener('tabchange', () => {
  if ($('app').hidden) return;
  if (layout.current() === 'stats') pollUsage();
  if (layout.current() === 'server') showLog().catch(() => {}); // The next poll tries again.
  if (layout.current() === 'headless') headless.load().catch(() => {});
  if (layout.current() === 'server') restarts.load().catch(() => {});
  if (layout.current() === 'discord') discord.load().catch(() => {});
});

svm.listen();
clientMods.listen();
headless.listen();
restarts.listen();
discord.listen();
layout.start();
showApp();
pollUsage();
