// Tries a finished download for Windows or Linux, with the real SPT and Fika, on this computer.
//
//   docker build -f docker/Dockerfile --target standalone -o artifacts/standalone .
//   docker build --build-arg SPT_IMAGE=<SPT's image in docker/Dockerfile> -o artifacts/smoke-mods tests/container/crash-mod
//   node tests/standalone/smoke.mjs <download for this system> artifacts/smoke-mods/late.dll
//
// With NARCONET_ZIP=<NarcoNet 2.2.0 or newer> it also tries the settings that NarcoNet sends itself.
//
// It downloads SPT (0.7 GB) and needs 4 GB of space and the port 6969. Everything is in a new folder in the system's
// folder for temporary files, and only that is deleted at the end.
import { spawn, spawnSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { access, copyFile, mkdir, mkdtemp, readdir, readFile, rm, writeFile } from 'node:fs/promises';
import https from 'node:https';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';

const [download, lateDll] = process.argv.slice(2).map(file => resolve(file));
if (!lateDll) throw new Error('Name the download and late.dll. See the top of this file.');
const tested = JSON.parse(await readFile(join(import.meta.dirname, '../../versions.json'), 'utf8'));
const windows = process.platform === 'win32';
const seconds = 1000;
const password = randomBytes(18).toString('base64url');
// A small real server mod. Not from the Forge, so that a release does not wait for it.
const someMod = { link: 'https://github.com/madmanbeavisx/Commando-Guard/releases/tag/1.0.0', name: 'Commando-Guard', folder: 'madmanbeavis-commandoguard' };

const temp = await mkdtemp(join(tmpdir(), 'spt manager smoke ')); // With spaces, as people have them.
const home = join(temp, 'SPT-Server-Manager');
const program = join(home, windows ? 'SPT-Server-Manager.exe' : 'SPT-Server-Manager');
const user = join(home, 'spt', 'user');
let running, web, cookie, failed = 0, passed = 0;

function check(text, good, detail = '') {
  good ? passed++ : failed++;
  console.log(`${good ? 'ok  ' : 'FAIL'}  ${good || !detail ? text : `${text}: ${String(detail).slice(-800)}`}`);
}

const sleep = ms => new Promise(done => setTimeout(done, ms));

async function waitFor(what, limit, ask) {
  const end = Date.now() + limit;
  let last = '';
  while (Date.now() < end) {
    if (running?.exitCode !== null && running?.exitCode !== undefined) throw new Error(`${what}: the program ended with ${running.exitCode}.\n${running.text}`);
    try {
      const answer = await ask();
      if (answer) return answer;
    } catch (e) {
      last = ` Last error: ${e.message}`;
    }
    await sleep(250);
  }
  throw new Error(`${what}: not within ${limit / seconds} s.${last}\n${running?.text.slice(0, 1500)}`);
}

function start() {
  // Not from its own folder, because services do not do that either. On Windows it gets a hidden console of its own.
  running = spawn(program, [], { cwd: tmpdir(), windowsHide: true, stdio: ['ignore', 'pipe', 'pipe'] });
  const child = running;
  child.text = '';
  for (const stream of [child.stdout, child.stderr]) stream.on('data', part => { child.text += part; });
  child.ended = new Promise((done, broken) => { child.on('close', done); child.on('error', broken); });
}

// Sends Ctrl+Break to everything on the program's console, as the key does. SPT has a console of its own.
const pressBreak = `
$console = Add-Type -Name Console -Namespace Smoke -PassThru -MemberDefinition @'
[DllImport("kernel32.dll")] public static extern bool FreeConsole();
[DllImport("kernel32.dll", SetLastError = true)] public static extern bool AttachConsole(uint id);
[DllImport("kernel32.dll", SetLastError = true)] public static extern bool GenerateConsoleCtrlEvent(uint signal, uint group);
'@
[void]$console::FreeConsole()
if (-not $console::AttachConsole(ID)) { exit 87 }
[void]$console::GenerateConsoleCtrlEvent(1, 0)
Start-Sleep 5`; // The key ends this too.

/** Ends the program as Ctrl+Break or the system would. False if that did not work and it had to be killed. */
async function close() {
  const child = running;
  running = undefined;
  if (windows) {
    const sent = spawnSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', pressBreak.replace('ID', child.pid)],
      { windowsHide: true, encoding: 'utf8' });
    if (sent.status === 87) console.log(`      Ctrl+Break was not sent. ${sent.stderr}`);
  } else child.kill('SIGTERM');
  const ended = await Promise.race([child.ended.then(() => true), sleep(90 * seconds)]);
  // With all that it started, or SPT would stay and keep the folder in use.
  if (!ended && windows) spawnSync('taskkill', ['/PID', String(child.pid), '/T', '/F'], { windowsHide: true });
  else if (!ended) child.kill('SIGKILL');
  return Boolean(ended);
}

async function send(method, path, body, headers = {}) {
  const response = await fetch(`http://127.0.0.1:${web}${path}`, {
    method,
    headers: { ...(cookie && { cookie }), ...(method === 'POST' && { 'X-Manager': '1', 'Content-Type': 'application/json' }), ...headers },
    body: method === 'POST' ? JSON.stringify(body ?? {}) : undefined,
    signal: AbortSignal.timeout(120 * seconds),
  });
  return response;
}

async function api(method, path, body, headers) {
  const response = await send(method, path, body, headers);
  const answer = await response.json();
  if (!response.ok) throw new Error(`${path}: ${response.status} ${answer.message}`);
  return answer;
}

async function signIn() {
  cookie = undefined;
  const response = await waitFor('The panel answers', 60 * seconds, async () => {
    if (!(await send('GET', '/healthz')).headers.get('content-type')?.startsWith('text/plain')) return false;
    const answer = await send('POST', '/api/login', { password });
    return answer.ok && answer;
  });
  cookie = response.headers.get('set-cookie').split(';')[0];
}

const waitUntil = (state, limit = 180 * seconds) => waitFor(`SPT is ${state}`, limit, async () => {
  const status = await api('GET', '/api/status');
  return !status.busy && status.state === state && status;
});

async function restart() {
  await api('POST', '/api/server/restart');
  await waitUntil('running');
}

function registerProfile() {
  return new Promise((done, broken) => {
    const request = https.request({
      host: '127.0.0.1', port: 6969, path: '/launcher/v2/register', method: 'POST', rejectUnauthorized: false, timeout: 10 * seconds,
      headers: { requestcompressed: '0', responsecompressed: '0', 'Content-Type': 'application/json' },
    }, response => { response.resume(); response.on('end', () => done(response.statusCode)); });
    request.on('error', broken);
    request.end(JSON.stringify({ username: 'smoke', edition: 'Standard' }));
  });
}

async function profiles() {
  const folder = join(user, 'profiles');
  const files = (await readdir(folder)).filter(name => name.endsWith('.json'));
  return (await Promise.all(files.map(name => readFile(join(folder, name), 'utf8')))).join('\n');
}

const portIsFree = port => new Promise(done => {
  const test = createServer();
  test.once('error', () => done(false));
  test.listen({ port, host: '0.0.0.0', exclusive: true }, () => test.close(() => done(true)));
});

const log = async () => (await api('GET', '/api/log')).lines.join('\n');

/** Has the test's mod change the profiles in SPT's memory only. */
async function changeProfiles() {
  const now = join(user, 'mods', 'smoke-late', 'now');
  await rm(now, { force: true });
  for (const name of (await readdir(join(user, 'profiles'))).filter(n => n.endsWith('.json'))) {
    const file = join(user, 'profiles', name);
    await writeFile(file, (await readFile(file, 'utf8')).replaceAll('changed late', 'Standard'));
  }
  await restart();
  const before = (await log()).split('changed the profiles').length;
  await writeFile(now, '');
  await waitFor('The profiles are changed', 10 * seconds, async () => (await log()).split('changed the profiles').length > before);
  return !(await profiles()).includes('changed late');
}

async function run() {
  if (!await portIsFree(6969)) throw new Error('Port 6969 is in use. Stop the SPT server on this computer first.');
  await mkdir(home);
  // Windows' own tar reads zips. The one of Git does not.
  const tar = windows ? join(process.env.SystemRoot, 'System32', 'tar.exe') : 'tar';
  const extracted = spawnSync(tar, ['-xf', download, '-C', home], { encoding: 'utf8' });
  if (extracted.status !== 0) throw new Error(`The download could not be extracted. ${extracted.stderr}`);

  start();
  const [, port, code] = await waitFor('The address is shown', 30 * seconds, () => running.text.match(/http:\/\/localhost:(\d+)\/#([A-Z0-9]{8})/));
  web = Number(port);
  check('without the code nobody can set it up', (await send('GET', '/api/setup')).status === 403);
  const own = { 'X-Setup-Code': code };
  const facts = await api('GET', '/api/setup', undefined, own);
  check('it sets up the tested SPT', facts.sptVersion === tested.spt, facts.sptVersion);
  await api('POST', '/api/setup/start', { password, address: '127.0.0.1', way: 'new' }, own);
  let shown = '';
  await waitFor('SPT is set up', 900 * seconds, async () => {
    const answer = await send('GET', '/api/setup/progress', undefined, own).catch(() => null);
    const step = answer?.ok && await answer.json();
    if (step?.error) { running.exitCode ??= step.error; throw new Error(step.error); }
    if (step?.step && step.step !== shown) console.log(`      ${shown = step.step}`);
    return !step || step.state === 'done';
  });

  await signIn();
  const status = await waitUntil('running');
  check('the tested pair runs', status.sptVersion === tested.spt && status.fikaVersion === tested.fika && !status.modsRejected, JSON.stringify(status));
  await sleep(1100); // How busy the computer is comes from two looks.
  await api('GET', '/api/usage');
  await sleep(1100);
  const usage = await api('GET', '/api/usage');
  check('it shows what the server uses', usage.cpu !== null && usage.memory > 0 && usage.ownMemory > 100e6 && usage.disk > 0, JSON.stringify(usage));

  const plan = await api('POST', '/api/github', { link: someMod.link });
  await api('POST', '/api/apply', { planId: plan.id });
  const after = await waitUntil('running', 300 * seconds);
  check('a mod from GitHub is installed', !after.lastError && await access(join(user, 'mods', someMod.folder)).then(() => true, () => false), after.lastError);

  check('the Discord bot is off until it is set up', (await api('GET', '/api/discord')).state === 'off');
  const since = (await api('GET', '/api/status')).runningSince;
  const counting = await api('POST', '/api/restarts/begin', { minutes: 1 });
  check('a restart counts down', counting.next?.counting === true, JSON.stringify(counting));
  await sleep(40 * seconds);
  check('SPT still runs before it', (await api('GET', '/api/status')).runningSince === since);
  check('SPT restarts after it', await waitFor('SPT restarts', 180 * seconds, async () => {
    const now = await api('GET', '/api/status');
    return !now.busy && now.state === 'running' && now.runningSince !== since;
  }) && (await api('GET', '/api/restarts')).next === null);

  const cfg = 'BepInEx/config/com.smoke.cfg';
  const looked = await (await fetch(`http://127.0.0.1:${web}/api/client-settings/upload?name=com.smoke.cfg`, {
    method: 'POST', body: '[General]\nShared = 1\n', headers: { cookie, 'X-Manager': '1', 'Content-Type': 'application/octet-stream' },
  })).json();
  await api('POST', '/api/client-settings/upload/apply', { id: looked.id });
  const { version, text } = await api('GET', `/api/client-settings/file?path=${cfg}`);
  const sent = await api('POST', '/api/client-settings/save',
    { path: cfg, version, text, choices: [{ section: 'General', key: 'Shared', choice: 'must' }] });
  const pack = Buffer.from(await (await send('GET', `/pack/${after.packCode}`)).arrayBuffer());
  check('the player pack has the client settings', sent.trouble === null && ['plugins/ServerSettings/rules.json',
    'plugins/ServerSettings/ServerSettings.dll', 'patchers/ServerSettings/ServerSettings.Patcher.dll'].every(path => pack.includes(`BepInEx/${path}`)), sent.trouble);

  if (process.env.NARCONET_ZIP) {
    const planned = await (await fetch(`http://127.0.0.1:${web}/api/upload?name=NarcoNet.zip`, {
      method: 'POST', body: await readFile(process.env.NARCONET_ZIP), headers: { cookie, 'X-Manager': '1', 'Content-Type': 'application/octet-stream' },
    })).json();
    await api('POST', '/api/apply', { planId: planned.id });
    const withNarcoNet = await waitUntil('running', 300 * seconds);
    const settings = await readFile(join(user, 'mods', 'NarcoNet-Server', 'settings.yaml'), 'utf8').catch(e => e.message);
    check('NarcoNet has the chosen setting', !withNarcoNet.lastError && settings.includes('"Shared"'), withNarcoNet.lastError ?? settings);
    const newPack = Buffer.from(await (await send('GET', `/pack/${withNarcoNet.packCode}`)).arrayBuffer());
    check('the player pack has NarcoNet in place of Server Settings',
      newPack.includes('BepInEx/plugins/MadManBeavis-NarcoNet/') && !newPack.includes('/ServerSettings/'));
  } else console.log('      Skipped: settings through NarcoNet. Set NARCONET_ZIP to the zip of NarcoNet 2.2.0.');

  check('SPT makes a profile', await registerProfile() === 200);
  await waitFor('SPT saves the new profile', 60 * seconds, async () => (await profiles()).length > 0);
  await restart(); // SPT completes a new profile when it first loads it.
  await mkdir(join(user, 'mods', 'smoke-late'));
  await copyFile(lateDll, join(user, 'mods', 'smoke-late', 'late.dll'));

  check('before Stop the change is not on disk', await changeProfiles());
  await api('POST', '/api/server/stop');
  await waitUntil('stopped');
  check('a change just before Stop is saved', (await profiles()).includes('changed late'));

  check('before closing the change is not on disk', await changeProfiles());
  check('the program closes when it is asked to', await close());
  check('a change just before closing is saved', (await profiles()).includes('changed late'));
  check('SPT is closed too', await waitFor('Port 6969 is free', 10 * seconds, () => portIsFree(6969)).catch(() => false));

  start();
  await signIn();
  await waitUntil('running');
  check('the next start needs no setup and has the change', (await profiles()).includes('changed late') && !running.text.includes('/#'), running.text);
  const { mods } = await api('GET', '/api/mods');
  check('and the mod', mods.some(mod => mod.name === someMod.name), JSON.stringify(mods));
  await close();
}

try {
  await run();
} catch (e) {
  check(e.message, false);
} finally {
  if (running) await close().catch(e => console.log(e.message));
  await rm(temp, { recursive: true, force: true, maxRetries: 20, retryDelay: 500 });
}
console.log(`\n${passed} checks passed, ${failed} failed.`);
process.exit(failed ? 1 : 0);
