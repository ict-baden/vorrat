// SPDX-License-Identifier: MIT
// Frische Einrichtung im Browser: falscher und richtiger Code, Installation, Verwalterkonto, Verwendung, Produkte, Zugang für Rechner.
// Kein Test verbindet sich mit Microsoft: Entweder steht der Server im abgeschotteten Netz, oder die Aufrufe zum Abgleich sind nachgestellt.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { missing, openBrowser, startServer } from './support.mjs';

const CODE = 'ABCD-EFGH-JKLM';
const skip = await missing();
let server, browser;

before(async () => { if (!skip) { server = await startServer({ setupCode: CODE }); browser = await openBrowser(server.url); } });
after(async () => { await browser?.close(); await server?.stop(); });

test('Einrichtung, Abmelden, Anmelden', { skip, timeout: 90_000 }, async () => {
  const page = await browser.page({ locale: 'en-US' });
  const next = () => page.getByRole('button', { name: 'Next' }).click();

  await page.getByRole('heading', { name: 'Set up Vorrat' }).waitFor();
  await page.fill('[name=code]', 'AAAA-BBBB-CCCC');
  await next();
  await page.getByText('The setup code is wrong.').first().waitFor();
  await page.fill('[name=code]', CODE);
  await next();

  await page.fill('[name=instanceName]', 'Plant South');
  await next();

  await page.fill('[name=userName]', 'chief');
  await page.fill('[name=displayName]', 'Chris Chief');
  await page.fill('[name=password]', 'short');
  await page.fill('[name=repeat]', 'short');
  await page.getByRole('button', { name: 'Set up the server' }).click();
  await page.locator('[name=password][aria-invalid=true]').waitFor();
  await page.fill('[name=password]', 'orange-tractor-41');
  await page.fill('[name=repeat]', 'orange-tractor-41');

  // Sprachwechsel und „Zurück“ behalten Schritt und Eingaben, auch das Kennwort und eine unfertige Adresse
  const values = () => page.evaluate(() => Object.fromEntries([...document.querySelectorAll('.wiz input')].map(e => [e.name, e.value])));
  await page.fill('[name=email]', 'chief@');
  const typed = await values();
  await page.getByRole('combobox', { name: 'Language' }).selectOption('de');
  await page.getByRole('button', { name: 'Zurück' }).waitFor();
  assert.deepEqual(await values(), typed);
  await page.getByRole('combobox', { name: 'Sprache' }).selectOption('en');
  await page.getByRole('button', { name: 'Back' }).click();
  assert.equal(await page.locator('[name=instanceName]').inputValue(), 'Plant South');
  await next();
  await page.locator('[name=password]').waitFor();
  assert.deepEqual(await values(), typed);
  await page.fill('[name=email]', '');
  await page.getByRole('button', { name: 'Set up the server' }).click();

  // zweiter Teil: abgeschottetes Netz, also ohne Produkte; der Name dieses Rechners ist schon eingetragen
  await page.getByRole('heading', { name: /^Welcome, Chris Chief/ }).waitFor();
  await page.locator('.wiz-steps li').first().waitFor();
  assert.equal(await page.locator('.wiz-steps li').count(), 4);
  await page.getByRole('radio', { name: /In an isolated network/ }).check();
  await next();
  await page.getByRole('heading', { name: 'Access for computers' }).waitFor();
  assert.equal(await page.locator('.wiz-steps li').count(), 3, 'ohne Internet gibt es keine Produktauswahl');
  await page.getByRole('combobox', { name: 'Language' }).selectOption('de');
  await page.getByRole('heading', { name: 'Zugang für Rechner' }).waitFor();
  await page.getByRole('combobox', { name: 'Sprache' }).selectOption('en');
  await page.getByRole('heading', { name: 'Access for computers' }).waitFor();
  // wer hier aufhört, findet den Rest auf der Übersicht und macht im selben Schritt weiter
  await page.reload();
  await page.getByText('The setup is not finished yet.').waitFor();
  await page.getByRole('link', { name: 'Continue the setup' }).click();
  await page.getByRole('heading', { name: 'Access for computers' }).waitFor();
  const names = page.locator('.chips-field');
  await names.fill('updates.plant.example');
  await names.press('Enter');
  while (await page.locator('.chips-input .chip').count() > 1) await page.locator('.chips-input .chip-x').first().click();
  await page.getByText('https://updates.plant.example:8531').waitFor();
  await next();
  await page.getByRole('heading', { name: 'Done' }).waitFor();
  await page.getByText('Restart the service on this server once').waitFor();
  await page.getByText('Import the first package').waitFor();
  const api = (path) => page.evaluate(async (x) => (await fetch('/api/v1' + x)).json(), path);
  assert.equal((await api('/sync')).mode, 'offline');
  assert.deepEqual((await api('/operations/client-access')).certificate.names, ['updates.plant.example']);
  await page.getByRole('button', { name: 'To the overview' }).click();

  await page.getByRole('heading', { name: 'Overview' }).waitFor();
  assert.equal(await page.getByText('The setup is not finished yet.').count(), 0);
  await page.getByText('Plant South').first().waitFor();
  await browser.signOut(page);
  await browser.signIn(page, 'chief', 'orange-tractor-41');
  await page.getByRole('heading', { name: 'Overview' }).waitFor();
  page.assertClean([403, 401, 422]);
});

test('Erste Schritte mit Internet: Produktliste laden, Vorschlag anpassen, abgleichen; der Fehlschlag sagt, was zu tun ist', { skip, timeout: 60_000 }, async () => {
  const page = await browser.page({ locale: 'en-US' });
  await browser.signIn(page, 'chief', 'orange-tractor-41');
  await page.locator('.app').waitFor();
  // Nachbau von Microsofts Seite im Browser; den Server erreicht keiner dieser Aufrufe
  const started = [];
  let asked = 0, saved = null;
  const json = (r, body, status = 200) => r.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });
  const failed = { state: 'failed', error: { code: 'VOR-2510', key: 'sync.unreachable', args: {} } };
  const item = (id, name, kind, suggested) => ({ id, name, kind, parentId: null, updates: 0, suggested, synced: false, selected: !!saved && [...saved.products, ...saved.classifications].includes(id) });
  await page.route('**/api/v1/settings/sync.connection', r => (r.request().method() === 'PUT' ? json(r, { version: 9, value: { mode: 'online' } }) : r.fallback()));
  await page.route('**/api/v1/sync/runs', r => { started.push(r.request().postDataJSON().scope); asked = 0; return json(r, { id: 'x' }, 202); });
  await page.route('**/api/v1/sync', r => json(r, { mode: 'online', configured: !!saved, current: started.length && asked++ < 1 ? { id: 'x', scope: 'categories', state: 'running', done: 3, total: 6, receivedBytes: 1000 } : null, last: started.length === 1 ? failed : null, lastSuccessAt: null, nextAt: null }));
  await page.route('**/api/v1/sync/selection', r => {
    if (r.request().method() === 'PUT') saved = r.request().postDataJSON();
    const there = started.length > 1;
    return json(r, { version: 1, configured: !!saved, products: there ? [item('72e7624a-5b00-45d2-b92f-e561c0a6a160', 'Windows 11', 'product', true), item('71718f13-7324-4b0f-8f9e-2ca9dc978e53', 'Microsoft Server operating system-21H2', 'product', true)] : [], classifications: there ? [item('0fa1201d-4330-4fa8-8ae9-b877473b6441', 'Security Updates', 'classification', true), item('3689bdc8-b205-4af4-8d4a-a63924c5e9d5', 'Upgrades', 'classification', false)] : [] });
  });
  const next = () => page.getByRole('button', { name: 'Next' }).click();
  await page.evaluate(() => { location.hash = '#/erste-schritte'; });
  await page.getByRole('radio', { name: /With internet/ }).check();
  await next();
  await page.getByText('3 of 6 descriptions are here').waitFor();
  await page.getByText('Microsoft cannot be reached').waitFor();
  await page.getByRole('button', { name: 'Try again' }).click();
  await page.getByRole('checkbox', { name: /Windows Server 2022/ }).uncheck();
  assert.ok(await page.getByRole('checkbox', { name: /Windows 11/ }).isChecked(), 'der Vorschlag ist angekreuzt');
  await next();
  await page.getByRole('heading', { name: 'Access for computers' }).waitFor();
  assert.deepEqual(saved, { products: ['72e7624a-5b00-45d2-b92f-e561c0a6a160'], classifications: ['0fa1201d-4330-4fa8-8ae9-b877473b6441'] });
  assert.deepEqual(started, ['categories', 'categories', 'full']);
  page.assertClean([401]);
});
