// SPDX-License-Identifier: MIT
// Hauptwege von Übersicht, Updates und Verteilung in der Demo: eine angehaltene Verteilung fortsetzen, freigeben, ablehnen und zurücknehmen,
// Assistent, Tafel mit Tastatur und Maus, Regel mit Vorschau, erster Start ohne Daten, nur ansehen.
import { test, before, beforeEach, after } from 'node:test';
import assert from 'node:assert/strict';
import { missing, openBrowser, startServer } from './support.mjs';

const skip = await missing();
let server, browser, page, password;

before(async () => {
  if (skip) return;
  server = await startServer({ demo: true });
  password = server.password();
  browser = await openBrowser(server.url);
  page = await browser.page({ path: '#/uebersicht' });
  await browser.signIn(page, 'admin', password);
  await page.locator('.app').waitFor();
});
beforeEach(async () => { if (!skip) { await page.goto('about:blank'); await page.goto(server.url + '/#/uebersicht'); await page.settled(); } });
after(async () => { await browser?.close(); await server?.stop(); });

const go = async (route, p = page) => { await p.evaluate(r => { location.hash = '#/' + r; }, route); await p.settled(); };
const dialog = () => page.locator('dialog[open]').last();
const button = (name, root = page) => root.getByRole('button', { name, exact: true });
const get = (path) => page.evaluate(async (x) => (await fetch('/api/v1' + x)).json(), path);
const updateId = async (kb) => (await get('/updates?filter.kb=' + kb)).items[0].id;

test('Übersicht beantwortet die Frage und führt zur angehaltenen Verteilung; Fortsetzen zeigt die Restzeit', { skip, timeout: 90_000 }, async () => {
  await page.getByRole('heading', { name: /^\d+ von \d+ Rechnern sind aktuell\.$/ }).waitFor();
  assert.match(await page.locator('.hero .share-ring').getAttribute('aria-label'), /^\d+ von \d+ aktuell$/);
  const tasks = page.locator('.task');
  assert.match(await tasks.first().textContent(), /„Monatsupdates [^“]+“ ist angehalten.*3 Rechner der Welle „Pilot“ melden Fehler, erlaubt sind 2\./);
  await tasks.first().getByRole('link', { name: 'Entscheiden' }).click();
  await page.getByRole('heading', { name: 'Diese Verteilung hat von selbst angehalten' }).waitFor();
  await page.getByText('nicht genug Platz frei').waitFor();
  assert.equal(await page.locator('.computer-chip').count(), 3, 'jeder betroffene Rechner steht da');
  await button('Fortsetzen').click();
  await dialog().getByText('die Wartezeit beginnt von vorn').waitFor();
  await button('Fortsetzen', dialog()).click();
  assert.match(await page.locator('.path-wave.is-active .path-count-rest').textContent(), /^\d+ Tage/);
  await page.getByText('Fortgesetzt, die Wartezeit beginnt neu').waitFor();
  assert.equal(await page.locator('.stop').count(), 0);
  page.assertClean([401]);
});

test('Freigeben: sofort für eine Gruppe mit Frist und Bemerkung; Ablehnen; Zurücknehmen', { skip, timeout: 90_000 }, async () => {
  const id = await updateId('5990205');
  await go('updates/' + id);
  await button('Freigeben').click();
  await dialog().getByText('Sofort für Gruppen').click();
  await button('Freigeben', dialog()).click();
  assert.equal(await dialog().count(), 1, 'ohne Gruppe geht es nicht weiter');
  await dialog().getByRole('checkbox', { name: /^Prüfstand/ }).check();
  await dialog().getByText('Das betrifft 6 Rechner: Prüfstand.').waitFor();
  await dialog().getByText('Vorrat lädt dafür zuerst').waitFor();
  const day = new Date(Date.now() + 10 * 86_400_000).toLocaleDateString('sv');
  await dialog().locator('[name=deadline]').fill(day);
  await dialog().locator('[name=comment]').fill('Erst am Prüfstand');
  await button('Freigeben', dialog()).click();
  await page.getByText('Für eine Gruppe frei').waitFor();
  await page.locator('.timeline').getByText('Erst am Prüfstand').waitFor();
  const given = (await get('/updates/' + id)).approvals.groups.filter(g => g.action);
  assert.deepEqual(given.map(g => [g.groupName, new Date(g.deadline).toLocaleDateString('sv')]), [['Prüfstand', day]], 'die Frist reicht bis zum Ende des Tages');

  await button('Ablehnen').click();
  await dialog().getByText('Bestehende Freigaben enden').waitFor();
  await button('Ablehnen', dialog()).click();
  await page.locator('.upd-verdict').getByText('Abgelehnt').waitFor();
  assert.equal(await button('Freigeben').count(), 0);
  await button('Entscheidung zurücknehmen').click();
  await button('Entscheidung zurücknehmen', dialog()).click();
  await page.locator('.upd-verdict').getByText('Noch offen').waitFor();
  assert.deepEqual((await get('/approvals/history/' + id)).items.map(x => x.action), ['withdrawn', 'declined', 'install']);
  page.assertClean([401]);
});

test('Updates: Schnellfilter bleiben in der Adresse, mehrere auf einmal ablehnen, Ersetztes erklärt sich', { skip, timeout: 90_000 }, async () => {
  await go('updates');
  const row = page.locator('[data-list=updates] tbody tr');
  const all = await row.count();
  await page.locator('[data-quick=critical]').click();
  await page.waitForURL(/zeige=critical/);
  await page.settled();
  assert.ok(await row.count() < all);
  assert.equal(await row.filter({ hasText: 'Kritisch' }).count(), await row.count());
  await page.reload();
  await page.settled();
  assert.equal(await page.locator('[data-quick=critical]').getAttribute('aria-pressed'), 'true');

  await page.locator('[data-quick=undecided]').click();
  await page.settled();
  await page.getByRole('checkbox', { name: 'Alle auswählen' }).check();
  const n = await row.count();
  await page.locator('.list-bulk').getByRole('button', { name: 'Ablehnen' }).click();
  await button('Abbrechen', dialog()).click();
  assert.equal(await page.locator('tr.is-selected').count(), n, 'Abbrechen behält die Auswahl');
  await page.keyboard.press('Escape');

  await go('updates/' + await updateId('5990180'));
  await page.getByText('Es genügt, das neuere freizugeben.').waitFor();
  await page.getByRole('link', { name: 'Zu KB5990200' }).click();
  await page.getByRole('heading', { name: /^2026-12 Kumulatives Update für Windows 11/ }).waitFor();
  page.assertClean([401]);
});

test('Assistent beginnt eine Verteilung in drei Schritten', { skip, timeout: 90_000 }, async () => {
  await go('verteilung');
  await button('Neue Verteilung').click();
  await page.getByRole('heading', { name: 'Updates wählen' }).waitFor();
  const boxes = page.locator('.start-list input');
  for (const b of await boxes.all()) await b.uncheck();
  await button('Weiter').click();
  await page.getByText('Bitte mindestens ein Update wählen.').waitFor();
  await page.locator('.start-item', { hasText: 'KB5990206' }).click();
  await button('Weiter').click();
  await page.getByLabel('Wartezeit nach der Welle Test').fill('2');
  await button('Weiter').click();
  await page.locator('[name=name]').fill('Servicestapel');
  assert.match(await page.locator('.plan-line').textContent(), /Test\s*2 Tage\s*Pilot\s*3 Tage\s*Produktion/);
  await button('Zurück').click();
  assert.equal(await page.getByLabel('Wartezeit nach der Welle Test').inputValue(), '2');
  await button('Weiter').click();
  assert.equal(await page.locator('[name=name]').inputValue(), 'Servicestapel');
  await button('Verteilung beginnen').click();
  await page.getByRole('heading', { name: 'Servicestapel' }).waitFor();
  await page.settled();
  assert.deepEqual(await page.locator('.path-wave').evaluateAll(x => x.map(w => w.className)), ['path-wave is-active', 'path-wave is-upcoming', 'path-wave is-upcoming']);
  await button('Verteilung abbrechen').click();
  await dialog().getByText('Eine abgebrochene Verteilung lässt sich nicht fortsetzen.').waitFor();
  await button('Verteilung abbrechen', dialog()).click();
  await page.getByText('Abgebrochen am').waitFor();
  page.assertClean([401]);
});

test('Wellen und Gruppen: Pfeiltasten, Maus und Menü; der Fokus bleibt an der Gruppe', { skip, timeout: 90_000 }, async () => {
  await go('verteilung/wellen');
  const lane = (name) => page.locator('.lane', { has: page.getByRole('heading', { name, exact: true }) });
  const card = (name) => page.locator('button.group-card', { hasText: name });
  await card('Lager').focus();
  await page.keyboard.press('ArrowRight');
  assert.equal(await lane('Produktion').locator('button.group-card').count(), 5, 'am Rand geschieht nichts');
  await page.keyboard.press('ArrowLeft'); // dort läuft oder steht die Verteilung vom Dezember
  await dialog().getByText('hat diese Welle schon begonnen').waitFor();
  await page.keyboard.press('Escape');
  assert.equal(await lane('Produktion').locator('button.group-card').count(), 5);

  await card('Lager').dragTo(lane('Ohne Welle'));
  await lane('Ohne Welle').getByText('Lager').waitFor();
  assert.equal(await page.evaluate(() => document.activeElement.textContent.includes('Lager')), true);
  assert.equal((await get('/computer-groups')).items.find(g => g.name === 'Lager').wave, null);
  await card('Lager').click();
  await page.getByRole('menuitemradio', { name: 'Produktion' }).click();
  await lane('Produktion').getByText('Lager').waitFor();
  page.assertClean([401]);
});

test('Regel: Vorschau folgt den Bedingungen, Speichern, Ausschalten, Löschen', { skip, timeout: 90_000 }, async () => {
  await go('verteilung/regeln');
  await button('Neue Regel').click();
  await page.locator('[name=name]').fill('Edge am Prüfstand');
  await button('Speichern').click();
  await page.getByText('Bitte mindestens eine Klassifikation oder ein Produkt wählen.').waitFor();
  await page.getByRole('checkbox', { name: 'Microsoft Edge' }).check();
  await page.locator('.rule-hits a', { hasText: 'Edge' }).first().waitFor();
  await page.getByText('Sofort für bestimmte Gruppen').click();
  await page.getByRole('checkbox', { name: 'Prüfstand' }).check();
  await button('Speichern').click();
  await page.getByRole('heading', { name: 'Edge am Prüfstand' }).waitFor();
  await go('verteilung/regeln');
  const rule = page.locator('.rule', { hasText: 'Edge am Prüfstand' });
  assert.match(await rule.textContent(), /Alle Updates für Microsoft Edge.*Sofort freigeben für Prüfstand/);
  await rule.getByRole('switch').uncheck();
  await rule.getByText('Aus', { exact: true }).waitFor();
  await rule.getByRole('link').click();
  await button('Löschen').click();
  await button('Löschen', dialog()).click();
  await page.getByText('Regel gelöscht').first().waitFor();
  await page.settled();
  assert.equal(await rule.count(), 0);
  page.assertClean([401]);
});

test('Ohne Rechner und Freigaben zeigt die Übersicht die ersten Schritte', { skip, timeout: 60_000 }, async () => {
  await page.route('**/api/v1/reports/status', async (route) => {
    const none = { computers: 0, current: 0, behind: 0, failed: 0, silent: 0, percent: null };
    await route.fulfill({ json: { generatedAt: new Date().toISOString(), total: none, groups: [], attention: { updatesToDecide: 0, rolloutsPaused: 0, computersUnassigned: 0 } } });
  });
  await page.reload();
  await page.settled();
  await page.getByRole('heading', { name: 'In drei Schritten zum ersten Update' }).waitFor();
  assert.equal(await page.locator('.first-step.is-now').getByRole('link').textContent(), 'Rechner anbinden');
  assert.equal(await page.locator('.hero').count(), 0);
  await page.unroute('**/api/v1/reports/status');
});

test('Wer nur zusehen darf, sieht alles und keinen Knopf zum Ändern', { skip, timeout: 60_000 }, async () => {
  const viewer = await browser.page({ path: '#/uebersicht' });
  await browser.signIn(viewer, 'viktor', password);
  await viewer.locator('.app').waitFor();
  await viewer.settled();
  await viewer.locator('.hero').waitFor();
  const id = await updateId('5990200');
  for (const [route, names] of [['updates/' + id, ['Freigeben', 'Ablehnen']], ['verteilung', ['Neue Verteilung']], ['verteilung/regeln', ['Neue Regel']], ['verteilung/wellen', []]]) {
    await go(route, viewer);
    for (const name of names) assert.equal(await button(name, viewer).count(), 0, `${route}: ${name}`);
  }
  assert.equal(await viewer.locator('button.group-card').count(), 0);
  viewer.assertClean([401]);
});
