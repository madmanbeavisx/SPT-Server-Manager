// Tries the container image with the real SPT and Fika. Nothing but the scenario "forge" needs the Forge, and that one
// only runs if it is named.
//
//   docker compose -f compose.yaml -f compose.build.yaml build
//                                                      builds the image that is tested
//   node tests/container/smoke.mjs [--only <scenario>]
//
// With NARCONET_ZIP=<NarcoNet 2.2.0 or newer> it also tries the settings that NarcoNet sends itself.
//
// Every scenario has its own container and its own named volumes. Folders of this computer are not used, because
// folders mounted from Windows do not keep Linux owners and modes, which is most of what is tested here.
// Everything it makes has this run's random name in it, and only that is removed at the end.
import { spawn } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { mkdtemp, readFile, rm } from 'node:fs/promises';
import https from 'node:https';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const image = process.env.SMOKE_IMAGE ?? 'spt-server-manager:local';
const { spt: sptVersion, fika: fikaVersion } = JSON.parse(await readFile(join(import.meta.dirname, '../../versions.json'), 'utf8'));
const prefix = `spt-manager-smoke-${randomBytes(4).toString('hex')}`;
const password = randomBytes(18).toString('base64url');
const seed = 'first-start'; // Its finished volumes are what the other scenarios start from.
const sptUser = '1000:1000';
const managerUid = 900;
const signalUid = 901; // Only used to send signals to SPT.
const seconds = 1000;

// A zip with the one file BepInEx/plugins/SmokeClient/smoke.txt.
const clientZip = 'UEsDBBQAAAAAAAWpll166UZJBQAAAAUAAAAlAAAAQmVwSW5FeC9wbHVnaW5zL1Ntb2tlQ2xpZW50L3Ntb2tlLnR4dHNtb2tlUEsBAhQAFAAAAAAABamWXXrpRkkFAAAABQAAACUAAAAAAAAAAAAAAIABAAAAAEJlcEluRXgvcGx1Z2lucy9TbW9rZUNsaWVudC9zbW9rZS50eHRQSwUGAAAAAAEAAQBTAAAASAAAAAAA';
const mods = {
  server: {
    link: 'https://github.com/madmanbeavisx/Commando-Guard/releases/tag/1.0.0',
    guid: 'com.madmanbeavis.commandoguard', folder: 'madmanbeavis-commandoguard',
  },
  small: { id: 2523, guid: 'com.acidphantasm.bosseshavegpcoins' },
  needy: { id: 3147, name: 'Under Fire - Adrenaline', needs: 'Effects Manager Framework' },
};

// ---- Programs ------------------------------------------------------------------------------------------------

const running = new Set();
let closing = false;

/** Runs docker. Gives { code, out, all }, and throws if it fails, unless `mayFail` is set. */
function docker(args, { input, mayFail = false, limit = 60 * seconds, cleaning = false } = {}) {
  if (closing && !cleaning) throw new Error('The run was ended.');
  const child = spawn('docker', args, {
    // The password goes through the environment, so that it is in no command line and no message.
    env: { ...process.env, MANAGER_PASSWORD: password },
    timeout: limit,
    windowsHide: true,
  });
  const done = new Promise((resolve, reject) => {
    let out = '';
    let all = '';
    child.stdout.on('data', text => { out += text; all += text; });
    child.stderr.on('data', text => { all += text; });
    child.on('error', reject);
    child.on('close', code => code === 0 || mayFail
      ? resolve({ code, out, all })
      : reject(new Error(`docker ${args.slice(0, 6).join(' ')} ... failed (${code}): ${all.trim().slice(-600)}`)));
  });
  running.add(done);
  done.catch(() => { }).finally(() => running.delete(done));
  child.stdin.on('error', () => { }); // It may end before it has read everything.
  child.stdin.end(input ?? '');
  return done;
}

const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));

/** Asks again until the answer is not false, null or an error. */
async function waitFor(what, limit, ask) {
  const end = Date.now() + limit;
  let last = '';
  while (Date.now() < end) {
    if (closing) throw new Error('The run was ended.');
    try {
      const answer = await ask();
      if (answer) return answer;
    } catch (e) {
      if (e instanceof GiveUp) throw e;
      last = ` Last error: ${e.message}`;
    }
    await sleep(250);
  }
  throw new Error(`${what}: not within ${limit / seconds} s.${last}`);
}

class GiveUp extends Error { }

/** A request to SPT, whose certificate is made by itself. */
function askSpt(port, path, { method = 'GET', headers = {}, body } = {}) {
  return new Promise((resolve, reject) => {
    const request = https.request(
      { host: '127.0.0.1', port, path, method, headers, rejectUnauthorized: false, agent: false, timeout: 10 * seconds },
      response => {
        const parts = [];
        response.on('data', part => parts.push(part));
        response.on('error', reject);
        response.on('end', () => resolve({
          status: response.statusCode, headers: response.headers, text: Buffer.concat(parts).toString(),
        }));
      });
    request.on('timeout', () => request.destroy(new Error('SPT did not answer.')));
    request.on('error', reject);
    request.end(body);
  });
}

// ---- One container ----------------------------------------------------------------------------------------------

class Server {
  constructor(scenario) {
    this.name = `${prefix}-${scenario}`;
    this.volumes = { spt: `${this.name}-spt`, data: `${this.name}-data` };
  }

  /** Starts a new container on this scenario's volumes. */
  async create(env = {}) {
    await docker([
      'run', '-d', '--name', this.name, '-p', '127.0.0.1::8080', '-p', '127.0.0.1::6969',
      '-v', `${this.volumes.spt}:/opt/spt/user`, '-v', `${this.volumes.data}:/data`,
      '-e', 'MANAGER_PASSWORD', ...Object.entries(env).flatMap(([key, value]) => ['-e', `${key}=${value}`]), image]);
    await this.connect();
  }

  /** Finds the ports, which are new after every start, and signs in. */
  async connect() {
    this.web = await this.port(8080);
    this.game = await this.port(6969);
    await waitFor('The manager answers', 60 * seconds, async () => {
      if (!await this.isUp()) throw new GiveUp('The container ended.');
      return (await fetch(`http://127.0.0.1:${this.web}/healthz`)).ok;
    });
    const response = await this.send('POST', '/api/login', { password });
    if (!response.ok) throw new Error(`Sign-in failed: ${response.status}`);
    this.cookie = response.headers.get('set-cookie').split(';')[0];
  }

  async copySeed() {
    const from = new Server(seed).volumes;
    for (const which of ['spt', 'data'])
      await docker(['run', '--rm', '--name', `${this.name}-copy`, '-v', `${from[which]}:/from:ro`, '-v', `${this.volumes[which]}:/to`,
        '--entrypoint', 'cp', image, '-a', '/from/.', '/to/']);
  }

  async port(inside) {
    const { out } = await docker(['port', this.name, String(inside)]);
    return Number(out.trim().split('\n')[0].split(':').pop());
  }

  async inspect(format) {
    return (await docker(['inspect', '-f', format, this.name])).out.trim();
  }

  async isUp() {
    return await this.inspect('{{.State.Running}}') === 'true';
  }

  /** A shell command inside, as root unless a user is given. */
  sh(command, { user = '0:0', ...options } = {}) {
    return docker(['exec', '-i', '-u', user, this.name, 'bash', '-c', command], options);
  }

  async read(command, options) {
    return (await this.sh(command, options)).out.trim();
  }

  send(method, path, body) {
    return fetch(`http://127.0.0.1:${this.web}${path}`, {
      method,
      headers: {
        ...(this.cookie && { cookie: this.cookie }),
        ...(method === 'POST' && { 'X-Manager': '1', 'Content-Type': 'application/json' }),
      },
      body: method === 'POST' ? JSON.stringify(body ?? {}) : undefined,
      signal: AbortSignal.timeout(120 * seconds),
    });
  }

  async api(method, path, body) {
    const response = await this.send(method, path, body);
    const answer = await response.json();
    if (!response.ok) throw new Error(`${path}: ${response.status} ${answer.message}`);
    return answer;
  }

  status() {
    return this.api('GET', '/api/status');
  }

  /** Waits until nothing is being changed and SPT is in this state. */
  waitUntil(state, limit = 120 * seconds) {
    return waitFor(`SPT is ${state}`, limit, async () => {
      const status = await this.status();
      if (!status.busy && status.state === 'failed' && state !== 'failed')
        throw new GiveUp(`SPT failed. ${status.lastError ?? ''}\n${await this.log()}`);
      return !status.busy && status.state === state && status;
    });
  }

  async log() {
    return (await this.api('GET', '/api/log')).lines.join('\n');
  }

  /** Whether SPT's log has this text. SPT breaks long lines anywhere, so spaces do not count. */
  async logHas(text) {
    return (await this.log()).replace(/\s/g, '').includes(text.replace(/\s/g, ''));
  }

  plan(kind, ...modIds) {
    return this.api('POST', '/api/plan', { kind, modIds });
  }

  /** Sends an archive as the page does, and returns the plan. */
  async upload(file, name, path = '/api/upload') {
    const response = await fetch(`http://127.0.0.1:${this.web}${path}?name=${encodeURIComponent(name)}`, {
      method: 'POST',
      headers: { cookie: this.cookie, 'X-Manager': '1', 'Content-Type': 'application/octet-stream' },
      body: file,
      signal: AbortSignal.timeout(120 * seconds),
    });
    const answer = await response.json();
    if (!response.ok) throw new Error(`upload: ${response.status} ${answer.message}`);
    return answer;
  }

  /** Makes a change and returns the status after it. */
  async change(kind, id) {
    return this.apply(await this.plan(kind, id));
  }

  async apply(plan) {
    await this.api('POST', '/api/apply', { planId: plan.id });
    return waitFor('The change is done', 240 * seconds, async () => {
      const status = await this.status();
      return !status.busy && status;
    });
  }

  /** The running programs as { uid, stat, pid, args }. */
  async processes() {
    return (await this.read('ps -eo uid=,stat=,pid=,args=')).split('\n').map(line => {
      const [, uid, stat, pid, args] = line.trim().match(/^(\d+)\s+(\S+)\s+(\d+)\s+(.*)$/);
      return { uid: Number(uid), stat, pid: Number(pid), args };
    });
  }

  async sptPid() {
    return (await this.processes()).find(p => p.uid === 1000 && p.args.includes('SPT.Server.Linux'))?.pid;
  }

  /** Names and hashes of all mod files. */
  modFiles() {
    return this.read('cd /opt/spt/user/mods && find . -type f -print0 | sort -z | xargs -0r sha256sum');
  }

  /** Names and hashes of the profiles in a folder. SPT's own copies in profiles/backups change at every start. */
  profiles(folder = '/opt/spt/user/profiles') {
    return this.read(`cd ${folder} && sha256sum *.json`);
  }

  /** Makes a real profile through SPT's own launcher address. Leaves SPT running. */
  async makeProfile() {
    const answer = await askSpt(this.game, '/launcher/v2/register', {
      method: 'POST',
      headers: { requestcompressed: '0', responsecompressed: '0', 'Content-Type': 'application/json' },
      body: JSON.stringify({ username: 'smoke', edition: 'Standard' }),
    });
    await waitFor('SPT saves the new profile', 60 * seconds, async () => {
      if (answer.status !== 200) throw new GiveUp(`No profile: ${answer.status} ${answer.text}`);
      return await this.read('ls /opt/spt/user/profiles');
    });
    // SPT completes a new profile when it first loads it. From then on only playing changes it.
    await this.api('POST', '/api/server/restart');
    await this.waitUntil('running');
  }

  /** Ends the container as the user would. Returns the seconds it took. */
  async stop() {
    const begin = Date.now();
    await docker(['stop', '-t', '90', this.name], { limit: 100 * seconds });
    return (Date.now() - begin) / seconds;
  }

  async startAgain() {
    await docker(['start', this.name]);
    this.cookie = undefined;
    await this.connect();
  }
}

// ---- Scenarios --------------------------------------------------------------------------------------------------

const results = [];

function reporter(scenario) {
  const print = (mark, text) => console.log(`${mark.padEnd(4)}  ${scenario.padEnd(11)}  ${text}`);
  return {
    check(text, good, detail = '') {
      results.push({ scenario, good: Boolean(good) });
      print(good ? 'ok' : 'FAIL', good || !detail ? text : `${text}: ${String(detail).slice(-800)}`);
    },
    note: text => print('note', text),
  };
}

const scenarios = {
  async 'first-start'({ check, note }) {
    await badSettings(check);

    const server = new Server(seed);
    const begin = Date.now();
    await server.create();
    note(`the page answers after ${((Date.now() - begin) / seconds).toFixed(1)} s`);
    const status = await server.waitUntil('running', 300 * seconds);
    note(`SPT runs with Fika after ${((Date.now() - begin) / seconds).toFixed(1)} s`);

    const health = await askSpt(server.game, '/health');
    check(`/health gives version ${sptVersion}`, JSON.parse(health.text).version === sptVersion, health.text);
    check(`Fika ${fikaVersion} is installed`, status.fikaVersion === fikaVersion && status.lastError === null, JSON.stringify([status.fikaVersion, status.lastError]));
    check('SPT loaded Fika', await server.logHas('(GUID: Fika |'));
    const pack = Buffer.from(await (await server.send('GET', `/pack/${status.packCode}`)).arrayBuffer());
    check('the pack holds BepInEx/plugins/Fika/Fika.Core.dll', pack.includes('BepInEx/plugins/Fika/Fika.Core.dll'));
    await waitFor('The health check passes', 60 * seconds, async () => await server.inspect('{{.State.Health.Status}}') === 'healthy');
    check('the container is healthy', true);

    const programs = await server.processes();
    const manager = programs.find(p => p.args.includes('Manager.Web.dll'));
    const spt = programs.find(p => p.args.endsWith('SPT.Server.Linux'));
    const asRoot = programs.filter(p => p.uid === 0).map(p => p.args);
    check('the manager and SPT have their own users', manager?.uid === managerUid && spt?.uid === 1000, JSON.stringify(programs));
    check('only the init and the helper run as root',
      asRoot.every(args => /^(\S*tini |sudo \S*spt-ctl start|\/bin\/bash -p \S*spt-ctl start|ps -eo)/.test(args)), asRoot.join(' | '));

    const asSpt = { user: sptUser, mayFail: true };
    check("SPT's user cannot read /data", (await server.sh('ls /data || cat /data/mods.json', asSpt)).code !== 0);
    check("SPT's user can write /opt/spt", (await server.sh('touch /opt/spt/smoke && rm /opt/spt/smoke', asSpt)).code === 0);
    check("SPT's user cannot signal the manager", (await server.sh(`kill -0 ${manager.pid}`, asSpt)).code !== 0);
    const sptEnvironment = await server.sh(`tr '\\0' '\\n' </proc/${spt.pid}/environ`, { user: sptUser });
    check('SPT does not get the password', sptEnvironment.out.includes('HOME=/opt/spt/user')
      && !sptEnvironment.out.includes('MANAGER_PASSWORD') && !sptEnvironment.out.includes(password));

    const asManager = { user: 'manager', mayFail: true };
    const refused = await Promise.all(['sudo -n id', 'sudo -n /usr/local/bin/spt-ctl', 'sudo -n /usr/local/bin/spt-ctl stop now']
      .map(command => server.sh(command, asManager)));
    // In sudo's own words, because spt-ctl would refuse some of these too.
    check('sudo lets the manager run nothing else as root',
      refused.every(r => r.code !== 0 && r.all.includes('sudo: a password is required')), refused.map(r => r.all.trim()).join(' | '));
    const second = await server.sh('sudo -n /usr/local/bin/spt-ctl start', asManager);
    check('a second start is refused', second.code !== 0 && second.all.includes('already running')
      && await server.sptPid() === spt.pid, second.all.trim());

    check("spt/spt fails on SPT's panel", !await opensPanel(server, 'spt'));
    check("the password on the manager's page works there", await opensPanel(server, status.panelPassword));

    note(`the manager sees this computer as ${await seenAddress(server)}`);
    note(`memory: ${(await docker(['stats', '--no-stream', '--format', '{{.MemUsage}}', server.name])).out.trim()}`);
    note(`image: ${((await docker(['image', 'inspect', '-f', '{{.Size}}', image])).out / 1e9).toFixed(2)} GB`);
    const output = (await docker(['logs', server.name])).all;
    check('the password is not in the output', !output.includes(password) && !(await server.log()).includes(password));
    await server.stop(); // So that its volumes can be copied.
  },

  // First, because it mostly waits, so the others can run next to it.
  async 'slow-stop'({ check, note }) {
    const server = new Server('slow-stop');
    await server.copySeed();
    await server.create();
    await server.waitUntil('running');

    const pid = await server.sptPid();
    await server.sh(`kill -STOP ${pid}`);
    const frozen = (await server.processes()).find(p => p.pid === pid);
    const took = await server.stop();
    note(`docker stop with a frozen SPT took ${took.toFixed(1)} s`);
    check('SPT was frozen and had to be killed', frozen?.stat.startsWith('T') && took >= 60, `${frozen?.stat} ${took}`);
    check('the whole stop still ends within 90 s', took < 90);
    check('the manager closed by itself', await server.inspect('{{.State.ExitCode}}') === '0');
  },

  async mods({ check, note }) {
    const server = new Server('mods');
    await server.copySeed();
    await server.create();
    await server.waitUntil('running');

    let status = await server.apply(await server.api('POST', '/api/github', { link: mods.server.link }));
    check('a real server mod is installed from GitHub', status.state === 'running' && !status.lastError, status.lastError);
    check("SPT's log names it", await server.logHas(mods.server.guid));
    const folder = `/opt/spt/user/mods/${mods.server.folder}`;
    check("SPT's user can change its files",
      (await server.sh(`f=${folder}/README.md; cp $f /tmp/c && cat /tmp/c >$f`, { user: sptUser, mayFail: true })).code === 0);

    // As if it had come from the Forge, with an older version.
    const forgeId = 99999999;
    const list = JSON.parse(await server.read('cat /data/mods.json'));
    Object.assign(list.find(mod => mod.ModId < 0), { ModId: forgeId, Version: '0.9.0', Source: null });
    await server.sh('cat >/data/mods.json', { user: `${managerUid}`, input: JSON.stringify(list) });
    await server.sh(`echo '// mine' >>${folder}/config.jsonc`, { user: sptUser });
    const plan = await server.api('POST', '/api/github', { link: mods.server.link });
    check('a link takes over a mod from the Forge', plan.changes.length === 1 && plan.changes[0].kind === 'update'
      && /from the Forge/.test(plan.warnings.join(' ')), JSON.stringify(plan));
    status = await server.apply(plan);
    const after = JSON.parse(await server.read('cat /data/mods.json')).find(mod => mod.ModId === forgeId);
    check('it keeps its number and its settings', status.state === 'running' && !status.lastError && after?.Source?.Repo === 'Commando-Guard'
      && (await server.read(`tail -1 ${folder}/config.jsonc`)) === '// mine', `${status.lastError} ${JSON.stringify(after?.Source)}`);

    status = await server.change('remove', forgeId);
    const left = await server.read('ls /opt/spt/user/mods');
    check('it is removed', status.state === 'running' && !status.lastError && !left.includes(mods.server.folder), `${status.lastError} ${left}`);

    await server.sh('mkdir /opt/spt/user/mods/by-hand && echo hello >/opt/spt/user/mods/by-hand/readme.txt');
    const { byHand } = await server.api('GET', '/api/mods');
    check('a copied-in folder is "added by hand"', byHand.includes('by-hand'), JSON.stringify(byHand));
  },

  async forge({ check, note }) {
    const server = new Server('forge');
    await server.copySeed();
    await server.create();
    await server.waitUntil('running');

    const { results: found } = await server.api('GET', '/api/search?q=fire');
    check('the search finds mods', found.length > 0);
    const status = await server.change('install', mods.small.id);
    check('a mod is installed', status.state === 'running' && !status.lastError && await server.logHas(mods.small.guid), status.lastError);

    const plan = await server.plan('install', mods.needy.id);
    note(`plan: ${plan.changes.map(c => `${c.kind} ${c.name} ${c.version}`).join(', ')}`);
    check('a mod brings what it needs, in the right order',
      plan.changes.length === 2 && plan.changes.every(c => c.kind === 'install' && c.version)
      && plan.changes[0].name === mods.needy.needs && plan.changes[1].name === mods.needy.name, JSON.stringify(plan.changes));
  },

  async rollback({ check }) {
    const server = new Server('rollback');
    const [{ crashMod }] = await Promise.all([buildBadMods(), server.copySeed()]);
    await server.create();
    await server.waitUntil('running');
    await server.makeProfile();
    // SPT writes profiles while it runs, so they are compared while it is stopped.
    await server.api('POST', '/api/server/stop');
    const profiles = await server.profiles();
    const before = await server.modFiles();
    await server.api('POST', '/api/server/start');
    await server.waitUntil('running');

    const status = await server.apply(await server.upload(crashMod, 'crash.zip'));
    check('a mod that crashes SPT is reported', /did not start/.test(status.lastError), status.lastError);
    check('the previous mods are back and SPT runs', /previous mods are back/.test(status.lastError) && status.state === 'running', status.lastError);
    check('the mod really ran', await server.logHas("The smoke test's mod ends SPT now."));
    check('a process it left behind was ended', !(await server.processes()).some(p => p.args.includes('98765')));
    const aside = await server.read("ls /opt/spt/user | grep '^mods.old-' || true");
    const kept = await server.sh(`rm -r /opt/spt/user/${aside}/smoke-crash/locked`, { user: 'manager:1000', mayFail: true });
    check('the undo worked next to a folder the manager cannot change', aside !== '' && kept.code !== 0, aside);

    const fixed = await server.read('find /opt/spt/user/mods ! -writable', { user: sptUser });
    check("SPT's user can still change the mods that were put back", fixed === '', fixed);

    await server.api('POST', '/api/server/stop');
    const after = await server.modFiles();
    check('the mod files are as before', after === before, changedLines(before, after));
    check('the profiles are byte for byte as before', profiles !== '' && await server.profiles() === profiles);
    const newest = await server.read('ls -d /data/backups/2* | tail -1');
    const backup = await server.profiles(`${newest}/profiles`);
    check('so are the profiles in the backup', backup === profiles, backup);

    await server.stop();
    await server.startAgain();
    await server.waitUntil('running');
    check('the next start clears what the undo left', await server.read('ls /opt/spt/user | grep -c "^mods\\." || true') === '0');
  },

  async 'new-spt'({ check, note }) {
    const server = new Server('new-spt');
    await server.copySeed();
    // As if the volumes came from an older version of the manager, with an older Fika.
    const age = more => docker(['run', '--rm', '--name', `${server.name}-age`, '-v', `${server.volumes.data}:/data`,
      '-v', `${server.volumes.spt}:/spt`, '--entrypoint', 'bash', image, '-c', `echo 4.9.9 >/data/last-spt.txt; ${more}`]);
    await age(`sed -i 's/"${fikaVersion}"/"2.0.0"/g' /data/mods.json; rm /spt/mods/fika-server/*.dll`);
    const begin = Date.now();
    await server.create();
    note(`the new SPT is accepted after ${((Date.now() - begin) / seconds).toFixed(1)} s`);
    let status = await server.waitUntil('running', 300 * seconds);
    check('Fika is updated before SPT starts', status.fikaVersion === fikaVersion && status.lastError === null, JSON.stringify(status));
    check('SPT was started once', (await server.log()).split('[manager] Starting SPT.').length === 2);
    check('and loaded the new Fika', !status.modsRejected && await server.logHas('(GUID: Fika |'));
    check('there is a backup', await server.read('ls /data/backups/*/mods.json') !== '');
    check('the version is written down', await server.read('cat /data/last-spt.txt') === sptVersion);

    // With a mod for an older SPT, SPT loads none.
    const { oldDll } = await buildBadMods();
    await server.sh('mkdir /opt/spt/user/mods/smoke-old && cat >/opt/spt/user/mods/smoke-old/smoke-crash.dll', { input: oldDll });
    await server.stop();
    await age('true');
    await docker(['start', server.name]);
    server.cookie = undefined;
    server.web = await server.port(8080);
    const health = async () => (await fetch(`http://127.0.0.1:${server.web}/healthz`)).status;
    await waitFor('The page answers', 60 * seconds, () => health().catch(() => 0));
    const response = await server.send('POST', '/api/login', { password });
    server.cookie = response.headers.get('set-cookie').split(';')[0];
    status = await waitFor('The start is over', 240 * seconds, async () => {
      const now = await server.status();
      return !now.busy && now;
    });
    check('a new SPT that loads no mods is not healthy', await health() === 503 && status.modsRejected, `${await health()} ${JSON.stringify(status)}`);
    check('the page says so', /does not run properly/.test(status.lastError), status.lastError);
    await server.sh('rm -r /opt/spt/user/mods/smoke-old');
    await server.api('POST', '/api/server/restart');
    await server.waitUntil('running');
    check('it is healthy once that is put right', await health() === 200);
  },

  async upload({ check }) {
    const server = new Server('upload');
    await server.copySeed();
    await server.create();
    await server.waitUntil('running');
    const [before, { crashMod, oldMod }] = [await server.modFiles(), await buildBadMods()];

    const plan = await server.upload(crashMod, 'crash.zip');
    check('an upload is planned', plan.changes[0].kind === 'install' && plan.changes[0].name === 'crash', JSON.stringify(plan));
    let status = await server.apply(plan);
    check('an uploaded mod that crashes SPT is undone',
      /previous mods are back/.test(status.lastError) && status.state === 'running', status.lastError);
    status = await server.apply(await server.upload(oldMod, 'old.zip'));
    check('the page has the reason SPT gave', /SPT says: .*smoke.*not compatible/i.test(status.lastError), status.lastError);
    check('an uploaded mod for an older SPT is undone too', /does not accept/.test(status.lastError)
      && /previous mods are back/.test(status.lastError) && !status.modsRejected, status.lastError);
    const lastStart = (await server.log()).split('[manager] Starting SPT.').pop();
    check('and SPT loads Fika again', !lastStart.includes('NO MODS WILL BE LOADED') && lastStart.includes('[Fika Server]'), lastStart);
    const after = await server.modFiles();
    check('the mod files are as before the upload', after === before, changedLines(before, after));
    check('no upload is left', await server.read('ls -A /data/uploads') === '');

    const zip = Buffer.from(clientZip, 'base64');
    status = await server.apply(await server.upload(zip, 'Smoke-Client.zip'));
    check('an uploaded client mod installs', status.lastError === null && status.state === 'running', status.lastError);
    const pack = Buffer.from(await (await server.send('GET', `/pack/${status.packCode}`)).arrayBuffer());
    check('it is in the player pack', pack.includes('BepInEx/plugins/SmokeClient/smoke.txt'));

    const sptBefore = await server.sptPid();
    const cfg = '[General]\n\n# Setting type: Boolean\n# Default value: true\nShared = true\n\nPrivate = mine\n';
    const seen = await server.upload(Buffer.from(cfg), 'com.smoke.client.cfg', '/api/client-settings/upload');
    await server.api('POST', '/api/client-settings/upload/apply', { id: seen.id });
    const file = await server.api('GET', `/api/client-settings/file?path=${encodeURIComponent(seen.files[0].path)}`);
    const saved = await server.api('POST', '/api/client-settings/save', { path: file.path, version: file.version, text: file.text,
      send: false, values: [{ section: 'General', key: 'Shared', value: 'false' }], choices: [{ section: 'General', key: 'Shared', choice: 'must' }] });
    check('client settings are saved without trouble', saved.trouble === null, saved.trouble);
    const own = ['plugins/ServerSettings/rules.json', 'plugins/ServerSettings/ServerSettings.dll', 'patchers/ServerSettings/ServerSettings.Patcher.dll'];
    const rules = await server.read('cat /opt/BepInEx/plugins/ServerSettings/rules.json');
    check('sync mods find the plugin and the chosen setting only',
      (await server.sh(own.map(path => `test -s /opt/BepInEx/${path}`).join(' && '), { mayFail: true })).code === 0
      && rules.includes('Shared') && !rules.includes('Private'), rules);
    const settingsPack = Buffer.from(await (await server.send('GET', `/pack/${status.packCode}`)).arrayBuffer());
    check('the player pack has them too', own.every(path => settingsPack.includes(`BepInEx/${path}`)));
    check('SPT was not restarted for it', await server.sptPid() === sptBefore);

    await server.stop();
    await server.startAgain();
    await server.waitUntil('running');
    const row = (await server.api('GET', '/api/mods')).mods.find(mod => mod.uploaded);
    check('it is still listed after a restart', row?.name === 'Smoke-Client', JSON.stringify(row));

    if (!process.env.NARCONET_ZIP) {
      console.log('      Skipped: settings through NarcoNet. Set NARCONET_ZIP to the zip of NarcoNet 2.2.0.');
      return;
    }
    status = await server.apply(await server.upload(await readFile(process.env.NARCONET_ZIP), 'NarcoNet.zip'));
    check('NarcoNet installs', status.lastError === null && status.state === 'running', status.lastError);
    const settings = await server.read('cat /opt/spt/user/mods/NarcoNet-Server/settings.yaml');
    check('NarcoNet has the chosen setting only', settings.includes('"Shared"') && !settings.includes('Private'), settings);
    const narcoPack = Buffer.from(await (await server.send('GET', `/pack/${status.packCode}`)).arrayBuffer());
    check('the player pack has NarcoNet in place of Server Settings',
      narcoPack.includes('BepInEx/plugins/MadManBeavis-NarcoNet/') && !narcoPack.includes('/ServerSettings/'));
  },

  async replace({ check }) {
    const server = new Server('replace');
    await server.copySeed();
    await server.create();
    const before = await server.waitUntil('running');
    await server.makeProfile();
    const setting = '/opt/spt/SPT_Data/configs/ragfair.json';
    // In place, as SPT's panel does it.
    const saved = await server.sh(`n=$(jq '.runIntervalSeconds = 4321' ${setting}) && printf %s "$n" >${setting}`, { user: sptUser, mayFail: true });
    check("SPT's user can save a setting", saved.code === 0, saved.all);
    await server.sh('echo mine >/opt/spt/user/mods/fika-server/smoke.txt');
    await server.api('POST', '/api/server/stop');
    const [profiles, files] = [await server.profiles(), await server.modFiles()];
    const list = await server.api('GET', '/api/mods');

    await server.stop();
    await docker(['rm', server.name]);
    server.cookie = undefined;
    await server.create();
    const after = await server.waitUntil('running');
    check('a new container still has the setting', await server.read(`jq .runIntervalSeconds ${setting}`) === '4321');
    check('the pack code and the panel password too',
      after.packCode === before.packCode && after.panelPassword === before.panelPassword);
    await server.api('POST', '/api/server/stop');
    check('the profile too', profiles !== '' && await server.profiles() === profiles);
    const now = await server.modFiles();
    check('the mods too', now === files && JSON.stringify((await server.api('GET', '/api/mods')).mods) === JSON.stringify(list.mods),
      changedLines(files, now));
  },

  async 'late-change'({ check }) {
    const server = new Server('late-change');
    const [{ lateDll }] = await Promise.all([buildBadMods(), server.copySeed()]);
    await server.create();
    await server.waitUntil('running');
    await server.makeProfile();
    const folder = '/opt/spt/user/mods/smoke-late';
    await server.sh(`mkdir ${folder} && cat >${folder}/late.dll`, { input: lateDll });
    const saved = () => server.read("cat /opt/spt/user/profiles/*.json | grep -c 'changed late' || true");
    for (const [how, stop] of [
      ['Stop', () => server.api('POST', '/api/server/stop')],
      ['docker stop', async () => { await server.stop(); await server.startAgain(); }],
    ]) {
      await server.sh(`rm -f ${folder}/now; sed -i 's/changed late/Standard/' /opt/spt/user/profiles/*.json`);
      await server.api('POST', '/api/server/restart');
      await server.waitUntil('running');
      check(`before ${how} the change is not on disk`, await saved() === '0');
      const before = (await server.log()).split('changed the profiles').length;
      await server.sh(`touch ${folder}/now`);
      await waitFor('The profiles are changed', 10 * seconds, async () => (await server.log()).split('changed the profiles').length > before);
      await stop();
      check(`a change just before ${how} is saved`, await saved() !== '0');
    }
    const { byHand } = await server.api('GET', '/api/mods');
    check("the manager's own mod is not listed", !byHand.includes('spt-server-manager'), JSON.stringify(byHand));
  },

  async stop({ check, note }) {
    const server = new Server('stop');
    await server.copySeed();
    await server.create();
    await server.waitUntil('running');

    // Something a mod left running, and a program of a user who has nothing to do with SPT.
    await server.sh('setsid sleep 11111 >/dev/null 2>&1 &', { user: sptUser });
    await server.sh('setsid sleep 22222 >/dev/null 2>&1 &', { user: '1234:1000' });
    await server.api('POST', '/api/server/stop');
    let programs = await server.processes();
    const other = programs.find(p => p.uid === 1234);
    check("nothing of SPT's user is left after a stop", !programs.some(p => p.uid === 1000), JSON.stringify(programs));
    check('ended programs are cleared away', !programs.some(p => p.stat.startsWith('Z')), JSON.stringify(programs));
    const again = await server.sh('spt-ctl stop && spt-ctl kill', { mayFail: true });
    check('stop and kill with nothing to do are fine', again.code === 0, again.all);
    // The lock makes stop believe that SPT runs, under an old number that now belongs to somebody else.
    await server.sh(`echo ${other?.pid} >/run/spt.pid; flock -o /run/spt.lock sleep 2 & sleep 0.3; spt-ctl stop; spt-ctl kill; wait`, { mayFail: true });
    programs = await server.processes();
    check("a wrong number does not end another user's program", other && programs.some(p => p.pid === other.pid));

    await fightingMod(server, check);
    await server.api('POST', '/api/server/start');
    await server.waitUntil('running');
    await plantRights(server);
    const took = await server.stop();
    note(`docker stop took ${took.toFixed(1)} s`);
    check('docker stop ends within 90 s', took < 90);
    check('the manager closed by itself', await server.inspect('{{.State.ExitCode}}') === '0');

    const begin = Date.now();
    await server.startAgain();
    note(`with 5000 files to repair, the page answers after ${((Date.now() - begin) / seconds).toFixed(1)} s`);
    const sptLog = await server.read('cat /opt/spt/user/logs/spt/*.log');
    check('SPT closed cleanly', sptLog.split('Stopping server').length - 1 >= 3, 'its log does not say so');
    await server.waitUntil('running');
    await checkRights(server, check);

    await server.stop();
    await docker(['cp', '-', `${server.name}:/data`], { input: tarOf('change.json', '{') });
    await server.startAgain();
    check('an unfinished undo keeps its folders', await server.read('ls -d /opt/spt/user/mods.old-*') !== '');
  },
};

// ---- Parts of scenarios ------------------------------------------------------------------------------------------

/** Settings that must be refused with one line. */
async function badSettings(check) {
  const cases = [
    ['no password', [], /MANAGER_PASSWORD/],
    ['the example password', ['-e', 'MANAGER_PASSWORD=change-me'], /MANAGER_PASSWORD/],
    ['PUID=0', ['-e', 'MANAGER_PASSWORD', '-e', 'PUID=0'], /PUID/],
    ['PGID=0', ['-e', 'MANAGER_PASSWORD', '-e', 'PGID=0'], /PGID/],
    ['PUID=me', ['-e', 'MANAGER_PASSWORD', '-e', 'PUID=me'], /PUID/],
    ["the manager's own PUID", ['-e', 'MANAGER_PASSWORD', '-e', `PUID=${managerUid}`], /PUID/],
    ["the signal sender's PUID", ['-e', 'MANAGER_PASSWORD', '-e', `PUID=${signalUid}`], /PUID/],
    ["the signal sender's PGID", ['-e', 'MANAGER_PASSWORD', '-e', `PGID=${signalUid}`], /PGID/],
  ];
  await Promise.all(cases.map(async ([what, args, expected], i) => {
    const { code, all } = await docker(['run', '--rm', '--name', `${prefix}-bad-${i}`, ...args, image], { mayFail: true });
    check(`${what} is refused with one line`, code === 1 && all.trim().split('\n').length === 1 && expected.test(all), `${code} ${all}`);
  }));
}

/** The lines that only one of two texts has. */
function changedLines(before, after) {
  const [one, other] = [before.split('\n'), after.split('\n')];
  return [...one.filter(l => !other.includes(l)).map(l => `- ${l}`), ...other.filter(l => !one.includes(l)).map(l => `+ ${l}`)].join('\n');
}

/** Whether the panel's user can sign in with this password. */
async function opensPanel(server, attempt) {
  const page = await askSpt(server.game, '/login');
  const token = page.text.match(/name="__RequestVerificationToken"[^>]*value="([^"]+)"/)?.[1];
  if (!token) throw new Error(`SPT's sign-in page looks different: ${page.status}`);
  const answer = await askSpt(server.game, '/spt-web-auth/login', {
    method: 'POST',
    headers: {
      cookie: page.headers['set-cookie'].map(c => c.split(';')[0]).join('; '),
      'Content-Type': 'application/x-www-form-urlencoded',
    },
    body: new URLSearchParams({
      __RequestVerificationToken: token, username: 'spt', password: attempt, returnUrl: '/', failureUrl: '/login',
    }).toString(),
  });
  if (answer.status !== 302) throw new Error(`SPT's sign-in answered ${answer.status}`);
  return !answer.headers.location.includes('authError');
}

/** The other end of our own connection to the manager, from Linux's list of connections. */
async function seenAddress(server) {
  await server.status(); // fetch keeps the connection open for a while.
  const list = await server.read("cat /proc/net/tcp /proc/net/tcp6 | awk '$2 ~ /:1F90$/ && $4 == \"01\" { print $3 }'");
  const addresses = list.split('\n').filter(Boolean).map(entry => {
    const last = entry.split(':')[0].slice(-8); // The IPv4 part, with its bytes turned around.
    return last.match(/../g).reverse().map(part => parseInt(part, 16)).join('.');
  });
  return [...new Set(addresses)].filter(a => a !== '127.0.0.1').join(', ') || 'unknown';
}

async function buildBadMods() {
  const folder = await mkdtemp(join(tmpdir(), 'spt-manager-smoke-'));
  try {
    await docker(['build', '-q', '--build-arg', `SPT_IMAGE=${image}`, '--output', `type=local,dest=${folder}`,
      join(import.meta.dirname, 'crash-mod')], { limit: 180 * seconds });
    return {
      crashMod: await readFile(join(folder, 'crash-mod.zip')),
      oldMod: await readFile(join(folder, 'old-mod.zip')),
      oldDll: await readFile(join(folder, 'smoke-crash.dll')), // What is in old-mod.zip.
      lateDll: await readFile(join(folder, 'late.dll')),
    };
  } finally {
    await rm(folder, { recursive: true, force: true });
  }
}

/**
 * SPT's place is taken by a program that ignores being asked to stop and kills all it can, over and over. It is one
 * process, because two of these would only end each other.
 */
async function fightingMod(server, check) {
  const spt = '/opt/spt/SPT.Server.Linux';
  await server.sh(`mv ${spt} ${spt}.real && cat >${spt} && chmod 755 ${spt}`, {
    input: "#!/usr/bin/perl\n$SIG{TERM} = 'IGNORE'; while (1) { kill 9, -1 }\n",
  });
  await server.api('POST', '/api/server/start');
  await waitFor('The fighting mod runs', 10 * seconds, async () => (await server.processes()).some(p => p.uid === 1000));

  const asManager = { user: 'manager', mayFail: true };
  const asked = await server.sh('sudo -n /usr/local/bin/spt-ctl stop', asManager);
  const killed = await server.sh('sudo -n /usr/local/bin/spt-ctl kill', asManager);
  check('a mod that kills all it can does not stop "stop"', asked.code === 0, asked.all);
  check('nor "kill"', killed.code === 0 && !(await server.processes()).some(p => p.uid === 1000), killed.all);
  const ended = await waitFor('"start" returns', 10 * seconds, async () => (await server.status()).state === 'failed').catch(() => false);
  check('and "start" returns, so the manager can go on', ended);
  const log = (await server.log()).split('[manager] Starting SPT.').pop();
  check('without noise in the log', !/Killed|spt-ctl: line/.test(log), log);
  await server.sh(`mv -f ${spt}.real ${spt}`);
}

const planted = '/opt/spt/user/mods/planted';
const oldMods = `/opt/spt/user/mods.old-${'a'.repeat(32)}`;

/** Files with wrong rights, and traps for a repair that is careless with links. */
async function plantRights(server) {
  await server.sh(`
    mkdir -p ${planted}/deep /etc/smoke && cd ${planted}
    for i in {1..5000}; do echo $i >deep/$i.txt; done
    chmod 700 deep && chmod 600 deep/*
    touch /etc/smoke/file /etc/smoke/twin && chmod 600 /etc/smoke/* && chmod 700 /etc/smoke
    ln -s /etc/smoke/file file-link && ln -s /etc/smoke folder-link
    ln /etc/smoke/twin /opt/spt/SPT_Data/configs/twin.txt
    mkfifo -m 600 pipe
    mkdir -p ${oldMods}/locked && chmod 700 ${oldMods}/locked && touch ${oldMods}/locked/file
    mkdir -p /opt/spt/user/mods.old-mine
    # Too deep to be repaired by its full name. That must not keep others from it.
    cd /opt/spt/user && touch zfile && chmod 600 zfile
    perl -e 'for (1..30) { mkdir "d" x 200; chdir "d" x 200 or die } open F, ">", "file"; chmod 0600, "file"'`);
}

async function checkRights(server, check) {
  const wrong = await server.read(
    `find /opt/spt/user/mods /opt/spt/user/profiles /opt/spt/SPT_Data/configs ! -name twin.txt \\( -type d ! -perm -2070 -o -type f ! -perm -060 -o \\( -type d -o -type f \\) ! -gid 1000 \\) | head -5`);
  check('the next start repairs rights', wrong === '', wrong);
  const beside = await server.read('stat -c "%a %g" /opt/spt/user/zfile');
  const output = (await docker(['logs', server.name])).all;
  check('one that cannot be repaired is reported and does not stop the others',
    beside === '660 1000' && output.includes('could not be repaired'), beside);
  const outside = await server.read(`stat -c '%a %u:%g' /etc/smoke /etc/smoke/file /etc/smoke/twin; stat -c %a ${planted}/pipe`);
  check('but not through links, or of special files', outside === '700 0:0\n600 0:0\n600 0:0\n600', outside);
  const left = await server.read('ls /opt/spt/user');
  check('it deletes what an undo left, and nothing else', !left.includes('mods.old-aaaa') && left.includes('mods.old-mine'), left);
  await server.sh(`mkdir ${oldMods}`);
}

/** A tar archive with one file, for docker cp into a stopped container. */
function tarOf(name, text) {
  const header = Buffer.alloc(512);
  const write = (value, at) => header.write(value, at, 'latin1');
  write(name, 0);
  write('0000644\0', 100);
  write('0000000\0', 108);
  write('0000000\0', 116);
  write(`${text.length.toString(8).padStart(11, '0')}\0`, 124);
  write('00000000000\0', 136);
  write('        0', 148);
  write('ustar\x0000', 257);
  const sum = header.reduce((total, byte) => total + byte, 0);
  write(`${sum.toString(8).padStart(6, '0')}\0 `, 148);
  return Buffer.concat([header, Buffer.from(text.padEnd(512, '\0')), Buffer.alloc(1024)]);
}

// ---- The run ----------------------------------------------------------------------------------------------------

/** Removes what this run made. Its random name is in all of it. */
async function clean() {
  closing = true;
  await Promise.allSettled([...running]);
  const own = { cleaning: true, mayFail: true };
  const list = async (...args) => (await docker([...args, '--filter', `name=${prefix}`, '-q'], own)).out.split('\n').filter(Boolean);
  const containers = await list('ps', '-a');
  if (containers.length > 0) await docker(['rm', '-f', '-v', ...containers], own);
  const volumes = await list('volume', 'ls');
  if (volumes.length > 0) await docker(['volume', 'rm', ...volumes], own);
}

async function play(name) {
  const report = reporter(name);
  const begin = Date.now();
  try {
    await scenarios[name](report);
  } catch (e) {
    if (closing) return;
    report.check('ran to its end', false, e.message);
    const logs = await docker(['logs', '--tail', '30', `${prefix}-${name}`], { mayFail: true }).catch(() => undefined);
    if (logs?.all) console.log(logs.all.trimEnd().replaceAll(password, '***').replace(/^/gm, '      | '));
  }
  report.note(`took ${Math.round((Date.now() - begin) / seconds)} s`);
}

/** The volumes the other scenarios need, without the checks of the first one. */
async function makeSeed() {
  const server = new Server(seed);
  await server.create();
  await server.waitUntil('running', 300 * seconds);
  await server.stop();
}

async function main() {
  const at = process.argv.indexOf('--only');
  const only = at < 0 ? undefined : process.argv[at + 1];
  if (at >= 0 && !Object.hasOwn(scenarios, only ?? '')) {
    console.error(`Choose one of: ${Object.keys(scenarios).join(', ')}`);
    return 2;
  }
  if ((await docker(['image', 'inspect', image], { mayFail: true })).code !== 0) {
    console.error(`FAIL  There is no image ${image}. Build it first: docker compose -f compose.yaml -f compose.build.yaml build`);
    return 1;
  }

  const begin = Date.now();
  if (!only || only === seed) await play(seed);
  else await makeSeed();
  // Each runs a full SPT, so at most two at once.
  const waiting = only ? [only].filter(name => name !== seed) : Object.keys(scenarios).filter(name => name !== seed && name !== 'forge');
  await Promise.all([1, 2].map(async () => {
    while (waiting.length > 0) await play(waiting.shift());
  }));

  if (closing) return 130; // An ended run says nothing about the image.
  const failed = results.filter(r => !r.good).length;
  console.log(`\n${results.length - failed} checks passed, ${failed} failed, in ${Math.round((Date.now() - begin) / seconds)} s.`);
  return failed === 0 ? 0 : 1;
}

for (const signal of ['SIGINT', 'SIGTERM', 'SIGHUP'])
  process.on(signal, async () => {
    if (closing) return;
    console.log('\nEnding. Removing what this run made ...');
    await clean();
    process.exit(130);
  });

let code = 1;
try {
  code = await main();
} catch (e) {
  if (!closing) console.error(`FAIL  ${e.message}`);
} finally {
  if (!closing) await clean();
}
// After Ctrl+C the handler above cleans up and ends the program.
if (!process.exitCode) process.exitCode = code;
