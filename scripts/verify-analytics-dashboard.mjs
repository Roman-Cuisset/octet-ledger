/* Native Chromium capture against an already running, isolated fixture dashboard. Requires Node 22+. */
import { spawn } from 'node:child_process';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { dirname, join, resolve } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';

const [binary, baseUrl, directory, emptyUrl] = process.argv.slice(2);
const budgetAccess = process.env.OCTET_DASHBOARD_BUDGET_ACCESS;
const local = value => /^http:\/\/127\.0\.0\.1:\d+\/$/.test(value || '');
if (!binary || !local(baseUrl) || !directory || !/^[0-9A-F]{48}$/.test(budgetAccess || '') || (emptyUrl && !local(emptyUrl))) {
  throw new Error('Usage: node verify-analytics-dashboard.mjs <chromium> <loopback-url/> <capture-directory> [empty-loopback-url/]');
}
const output = resolve(directory);
await mkdir(output, { recursive: true });
const profile = await mkdtemp(join(output, 'chromium-profile-'));
const child = spawn(binary, ['--headless=new', '--disable-gpu', '--no-first-run', '--no-default-browser-check',
  '--disable-background-networking', '--disable-extensions', '--remote-debugging-port=0', '--user-data-dir=' + profile, 'about:blank'],
  { windowsHide: true, stdio: 'ignore' });
const exited = new Promise(resolve => child.once('exit', resolve));
let childError;
child.once('error', error => { childError = error; });
let socket;
const results = [];

try {
  const port = await until(async () => {
    if (childError) throw childError;
    try { return (await readFile(join(profile, 'DevToolsActivePort'), 'utf8')).split(/\r?\n/)[0]; }
    catch (error) { if (error.code !== 'ENOENT') throw error; }
  }, 'Chromium debugging port');
  const pages = await (await fetch('http://127.0.0.1:' + port + '/json/list')).json();
  socket = new WebSocket(pages.find(page => page.type === 'page').webSocketDebuggerUrl);
  await new Promise((resolve, reject) => {
    socket.addEventListener('open', resolve, { once: true });
    socket.addEventListener('error', reject, { once: true });
  });
  const pending = new Map();
  const errors = [];
  let counter = 0;
  socket.addEventListener('message', message => {
    const event = JSON.parse(message.data);
    if (event.method === 'Runtime.exceptionThrown') errors.push(event.params.exceptionDetails.text);
    if (!event.id || !pending.has(event.id)) return;
    const { resolve, reject } = pending.get(event.id);
    pending.delete(event.id);
    if (event.error) reject(new Error(event.error.message));
    else resolve(event.result);
  });

  async function send(method, params = {}) {
    const id = ++counter;
    const result = new Promise((resolve, reject) => pending.set(id, { resolve, reject }));
    socket.send(JSON.stringify({ id, method, params }));
    return result;
  }
  async function evaluate(expression) {
    const reply = await send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true });
    if (reply.exceptionDetails) throw new Error(reply.exceptionDetails.exception?.description || reply.exceptionDetails.text);
    return reply.result.value;
  }
  async function viewport(width) {
    await send('Emulation.setDeviceMetricsOverride', { width, height: 980, deviceScaleFactor: 1, mobile: false });
  }
  async function open(base, hash) {
    await send('Page.navigate', { url: base + 'analysis#' + hash });
    await until(() => evaluate('location.hash === "#' + hash + '" && document.readyState === "complete" && document.querySelector("#request-state")?.textContent === ""'), hash);
  }
  async function capture(name, width) {
    const geometry = await evaluate('({viewport: innerWidth, page: document.documentElement.scrollWidth, title: document.querySelector("h1")?.textContent})');
    if (geometry.viewport !== width || geometry.page > width) throw new Error(JSON.stringify(geometry));
    const { data } = await send('Page.captureScreenshot', { format: 'png', fromSurface: true });
    await writeFile(join(output, name + '.png'), Buffer.from(data, 'base64'));
    results.push({ name, ...geometry });
  }

  await send('Runtime.enable');
  await send('Page.enable');
  await viewport(1440);
  await send('Page.navigate', { url: baseUrl + 'analysis#access=' + budgetAccess });
  await until(() => evaluate('Boolean(document.querySelector("#traffic-chart svg"))'), 'real traffic bars');
  for (const theme of ['light', 'dark']) {
    await evaluate('document.querySelector("#theme").value = ' + JSON.stringify(theme) +
      '; document.querySelector("#theme").dispatchEvent(new Event("change"))');
    for (const width of [320, 390, 768, 1024, 1440]) {
      await viewport(width);
      await capture('overview-' + theme + '-' + width, width);
    }
  }

  await evaluate('document.querySelector("#period").value = "today";document.querySelector("#period-form").requestSubmit()');
  await until(() => evaluate('document.querySelector("#forecast").textContent.includes("Estimated end total")'), 'available daily forecast');
  await capture('daily-forecast-dark-1440', 1440);
  await evaluate('document.querySelector("#period").value = "month";document.querySelector("#period-form").requestSubmit()');
  for (const view of ['history', 'interfaces', 'applications', 'budgets', 'reports']) {
    await open(baseUrl, view);
    await capture(view + '-dark-1440', 1440);
  }
  await open(baseUrl, 'budgets');
  await evaluate('document.querySelector("#budget-add").click()');
  await capture('budget-editor-dark-1440', 1440);
  await evaluate('document.querySelector("#budget-form").elements.name.value="Chromium verification";' +
    'document.querySelector("#budget-form").elements.limit.value="1.25";' +
    'document.querySelector("#budget-form button[type=submit]").click()');
  await until(() => evaluate('document.querySelector("#budget-list").textContent.includes("Chromium verification") && document.querySelector("#editor").hidden'),
    'same-origin budget creation');
  await evaluate('Array.from(document.querySelectorAll("#budget-list article")).find(row => row.textContent.includes("Chromium verification"))' +
    '.querySelector("button").click();document.querySelector("#budget-form").elements.name.value="Chromium updated";' +
    'document.querySelector("#budget-form button[type=submit]").click()');
  await until(() => evaluate('document.querySelector("#budget-list").textContent.includes("Chromium updated") && document.querySelector("#editor").hidden'),
    'budget edit');
  await evaluate('document.querySelector("#budget-evaluate").click()');
  await until(() => evaluate('document.querySelector("#request-state").textContent.includes("Alerts checked")'), 'persisted alert evaluation');
  await capture('budget-alerts-dark-1440', 1440);
  await open(baseUrl, 'applications');
  await evaluate('document.querySelector("#application-search").value = "Conference";document.querySelector("#application-form").requestSubmit()');
  await until(() => evaluate('document.querySelector("#application-rows").rows.length === 1'), 'application search');
  await open(baseUrl, 'reports');
  await evaluate('document.querySelector("#report-form").requestSubmit()');
  await until(() => evaluate('document.querySelector("#report-preview").textContent.includes("Report preview")'), 'report preview');

  if (emptyUrl) {
    await viewport(390);
    await open(emptyUrl, 'overview');
    await until(() => evaluate('document.querySelector("#traffic-chart").textContent.includes("no measured intervals")'), 'empty chart');
    await capture('empty-overview-390', 390);
    await evaluate('document.querySelector("#zone").value = "invalid zone";document.querySelector("#period-form").requestSubmit()');
    await until(() => evaluate('document.querySelector("#request-state").classList.contains("error")'), 'explicit query error');
    await capture('query-error-390', 390);
  }
  if (errors.length) throw new Error('Page exceptions: ' + errors.join(', '));
  await writeFile(join(output, 'captures.json'), JSON.stringify({ browser: await send('Browser.getVersion'), results }, null, 2));
  console.log(results.length + ' native Chromium captures; no page overflow at the tested widths.');
} finally {
  socket?.close();
  if (child.exitCode === null) child.kill();
  await Promise.race([exited, delay(2500)]);
  try {
    if (dirname(resolve(profile)) !== output) throw new Error('Browser profile is outside the capture directory.');
    await rm(profile, { recursive: true, force: true, maxRetries: 8, retryDelay: 100 });
  }
  catch (error) { console.error('Temporary browser profile retained: ' + error.message); }
}

async function until(operation, label) {
  const deadline = Date.now() + 12_000;
  while (Date.now() < deadline) {
    const result = await operation();
    if (result) return result;
    await delay(45);
  }
  throw new Error('Timed out waiting for ' + label);
}
