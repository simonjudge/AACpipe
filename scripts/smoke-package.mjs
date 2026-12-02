import assert from 'node:assert/strict';
import { execFileSync, spawn } from 'node:child_process';
import { once } from 'node:events';
import { access, mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { _electron as electron } from 'playwright-core';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
assert.equal(process.platform, 'win32', 'Packaged smoke test requires Windows');
const running = execFileSync(
  'powershell.exe',
  ['-NoProfile', '-Command', '@(Get-Process -Name AACpipe -ErrorAction SilentlyContinue).Count'],
  { encoding: 'utf8' },
).trim();
assert.equal(running, '0', 'Quit AACpipe before running the isolated packaged smoke test');
const listener = net.createServer();
listener.listen(0, '127.0.0.1');
await once(listener, 'listening');
const address = listener.address();
assert(address !== null && typeof address !== 'string');
const port = address.port;
await new Promise((resolve, reject) =>
  listener.close((error) => (error ? reject(error) : resolve())),
);
const directory = await mkdtemp(path.join(os.tmpdir(), 'aacpipe-package-'));
const env = { ...process.env, AACPIPE_PORT: String(port), AACPIPE_DATA_DIR: directory };
delete env.ELECTRON_RUN_AS_NODE;
const executablePath = path.join(root, 'release', 'win-unpacked', 'AACpipe.exe');
const base = `http://127.0.0.1:${String(port)}`;
let app;
let receiver;

async function bridge(...args) {
  const child = spawn(path.join(root, 'release', 'win-unpacked', 'aacpipe-bridge.exe'), args, {
    env,
    stdio: ['ignore', 'pipe', 'pipe'],
  });
  // Never print stdout/stderr: future error text could include private input.
  child.stdout.resume();
  child.stderr.resume();
  const [code] = await once(child, 'exit');
  return code;
}

async function launch() {
  app = await electron.launch({ executablePath, args: ['--host'], env, timeout: 30000 });
  const page = await app.firstWindow();
  page.setDefaultTimeout(15000);
  await page.getByRole('heading', { name: 'AACpipe partner pairing', exact: true }).waitFor();
  return page;
}

async function checkOcrSource() {
  for (const file of ['aacpipe-ocr.exe', 'aacpipe-bridge.exe', 'tessdata/eng.traineddata']) {
    await access(path.join(root, 'release', 'win-unpacked', 'ocr', file));
  }
  // Keep OCR setup from guessing or capturing any real AAC application on the build machine.
  await mkdir(path.join(directory, 'ocr'), { recursive: true });
  await writeFile(
    path.join(directory, 'ocr', 'profile.json'),
    JSON.stringify({
      ProcessName: 'aacpipe-smoke-nonexistent-source',
      WindowTitle: 'Synthetic source',
      Width: 800,
      Height: 500,
      Bands: [{ X: 10, Y: 10, Width: 780, Height: 100 }],
      Language: 'eng',
      BackgroundColours: [-1],
      AutoShare: false,
      SoleSource: false,
    }),
  );
  await app.evaluate(({ Menu }) => {
    const menu = Menu.getApplicationMenu()?.items.find((item) => item.label === 'OCR source');
    const configure = menu?.submenu?.items.find((item) => item.label === 'Configure OCR...');
    if (!configure) throw new Error('Packaged OCR setup menu is missing');
    configure.click();
  });
  const ocrSettings = path.join(directory, 'ocr-source.json');
  for (let attempt = 0; ; attempt++) {
    try {
      assert.equal(JSON.parse(await readFile(ocrSettings, 'utf8')).enabled, true);
      break;
    } catch (error) {
      if (attempt === 99) throw error;
      await new Promise((resolve) => setTimeout(resolve, 100));
    }
  }
  assert.equal(
    await bridge(
      '--sentence',
      '--text',
      'Synthetic OCR message',
      '--source',
      'ocr',
      '--preserve-window',
    ),
    0,
  );
  assert.equal(
    await bridge('--sentence', '--text', 'Refused direct message', '--preserve-window'),
    6,
  );
  assert.equal(await bridge('--clear', '--preserve-window'), 6);
  assert.equal(await bridge('--status', '--preserve-window'), 0);
  await app.evaluate(({ Menu }) => {
    const menu = Menu.getApplicationMenu()?.items.find((item) => item.label === 'OCR source');
    const enable = menu?.submenu?.items.find((item) => item.label === 'Enable OCR source');
    if (!enable?.checked) throw new Error('Packaged OCR opt-in was not reflected in the menu');
    enable.click();
  });
  for (let attempt = 0; ; attempt++) {
    if (JSON.parse(await readFile(ocrSettings, 'utf8')).enabled === false) break;
    assert(attempt < 99, 'Disabling the packaged OCR source did not complete');
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
  assert.equal(await bridge('--clear', '--source', 'ocr', '--preserve-window'), 6);
  assert.equal(await bridge('--clear', '--preserve-window'), 0);
  await app.evaluate(({ BrowserWindow }) => {
    BrowserWindow.getAllWindows()[0]?.focus();
  });
  console.log(
    'Packaged OCR: bundled component, configuration menu, source exclusion, enable and disable PASS',
  );
}

async function checkPublisherFlow(page) {
  const version = JSON.parse(await readFile(path.join(root, 'package.json'), 'utf8')).version;
  assert((await page.textContent('body')).includes(version));
  assert.equal(
    (await fetch(`${base}/manage`)).status,
    403,
    'Other local accounts must not get management access',
  );
  await page
    .getByRole('heading', { name: 'Recommended: stable .local address', exact: true })
    .waitFor({ timeout: 15000 });
  const stable = await readFile(path.join(directory, 'discovery.json'), 'utf8');
  const fallback = page.locator('details.fallbacks').first();
  assert.equal(await fallback.getAttribute('open'), null);
  await fallback.locator('summary').click();
  assert((await fallback.textContent()).includes('IP-address fallback'));
  await page.locator('.pairing-option').first().getByRole('button', { name: 'Copy link' }).click();
  await page.getByRole('status').filter({ hasText: 'Pairing link copied' }).waitFor();
  const link = await app.evaluate(({ clipboard }) => clipboard.readText());
  assert(link.includes('.local:') && link.includes('#p:'));
  await app.evaluate(({ clipboard }) => clipboard.clear());
  await page.getByText('Diagnostics (safe to review and share)', { exact: true }).click();
  await page.getByRole('button', { name: 'Copy diagnostics' }).click();
  await page
    .getByRole('status')
    .filter({ hasText: 'Diagnostics copied. Review before sharing.' })
    .waitFor();
  const diagnostics = await app.evaluate(({ clipboard }) => clipboard.readText());
  assert(diagnostics.includes('Version:'));
  assert(!diagnostics.includes('#p:') && !diagnostics.includes('aacpipe_management='));
  await app.evaluate(({ clipboard }) => clipboard.clear());
  const localLink = link.replace(/^http:\/\/[^:]+:/u, 'http://127.0.0.1:');
  const receiverCreated = app.waitForEvent('window');
  await app.evaluate(({ BrowserWindow }) => {
    const partner = new BrowserWindow({
      show: false,
      webPreferences: {
        partition: 'aacpipe-smoke-receiver',
        sandbox: true,
        nodeIntegration: false,
      },
    });
    void partner.loadURL('about:blank');
  });
  receiver = await receiverCreated;
  await receiver.goto(localLink);
  await receiver.getByText('Connected', { exact: true }).waitFor();
  const example = "I'd like a cup of tea, please.";
  assert.equal(await bridge('--sentence', '--text', example), 0);
  await receiver.getByLabel('AAC message', { exact: true }).filter({ hasText: example }).waitFor();
  const managementWindow = await app.browserWindow(page);
  assert.equal(
    await managementWindow.evaluate((window) => window.isVisible()),
    false,
    'Content commands must hide the management window',
  );
  if (process.argv.includes('--screenshots')) {
    await mkdir(path.join(root, 'docs', 'images'), { recursive: true });
    await receiver.setViewportSize({ width: 900, height: 600 });
    await receiver.screenshot({ path: path.join(root, 'docs', 'images', 'partner-screen.png') });
  }
  assert.equal(await bridge('--clear'), 0);
  await receiver.waitForFunction(
    () => document.querySelector('[aria-label="AAC message"]')?.textContent === '',
  );
  assert.equal(await bridge('--show'), 0);
  const windowState = await managementWindow.evaluate((window) => window.isVisible());
  assert.equal(windowState, true);
  assert.equal(await bridge('--pair', '--persistent', '--label', 'Smoke partner', '--show'), 0);
  await page.getByRole('heading', { name: 'Smoke partner Permanent' }).waitFor();
  const section = page
    .locator('section')
    .filter({ has: page.getByRole('heading', { name: 'Smoke partner Permanent' }) });
  await section.getByRole('button', { name: 'Revoke', exact: true }).click();
  await page.getByRole('heading', { name: 'Revoke “Smoke partner”?' }).waitFor();
  await page.getByRole('button', { name: 'Revoke “Smoke partner”' }).click();
  await page.getByRole('heading', { name: 'AACpipe partner pairing', exact: true }).waitFor();
  assert.equal(await page.getByRole('heading', { name: 'Smoke partner Permanent' }).count(), 0);
  await receiver.close();
  await app.close();
  app = undefined;
  page = await launch();
  await page
    .getByRole('heading', { name: 'Recommended: stable .local address', exact: true })
    .waitFor({ timeout: 15000 });
  assert.equal(await readFile(path.join(directory, 'discovery.json'), 'utf8'), stable);
  const cookies = await page.context().cookies(`${base}/manage`);
  const auth = cookies.find((cookie) => cookie.name === 'aacpipe_management');
  assert(auth?.httpOnly);
  const token = await page.locator('input[name="token"]').first().inputValue();
  const denied = await fetch(`${base}/manage/one-time`, {
    method: 'POST',
    headers: {
      Cookie: `aacpipe_management=${auth.value}`,
      Origin: 'http://foreign.invalid',
      'Content-Type': 'application/x-www-form-urlencoded',
    },
    body: new URLSearchParams({ token }),
  });
  assert.equal(denied.status, 403);
  console.log(
    'Packaged preview smoke: management isolation, QR fallbacks, clipboard, message/clear, show, revoke and restart PASS',
  );
}

try {
  const page = await launch();
  if (!process.argv.includes('--skip-ocr')) await checkOcrSource();
  if (!process.argv.includes('--ocr-only')) await checkPublisherFlow(page);
} finally {
  await receiver?.close();
  await app?.close();
  await rm(directory, { recursive: true, force: true });
}
