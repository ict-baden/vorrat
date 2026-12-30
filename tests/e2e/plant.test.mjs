// SPDX-License-Identifier: MIT
// Rechner, Gruppen mit Wartungsfenstern, Rechner anbinden und Nachweis in der Demo.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { missing, openBrowser, startServer } from './support.mjs';

const skip = await missing();
let server, browser, page;

before(async () => {
  if (skip) return;
  server = await startServer({ demo: true, clients: true });
  browser = await openBrowser(server.url);
  page = await browser.page({ path: '#/uebersicht' });
  await browser.signIn(page, 'admin', server.password());
  await page.locator('.app').waitFor();
});
after(async () => { await browser?.close(); await server?.stop(); });

const go = async (route, p = page) => { await p.evaluate(r => { location.hash = '#/' + r; }, route); await p.settled(); };
const dialog = () => page.locator('dialog[open]').last();
const button = (name) => page.getByRole('button', { name, exact: true });
const call = (path) => page.evaluate(async (p) => (await fetch('/api/v1' + p)).json(), path);
const groupId = async (name) => (await call('/computer-groups')).items.find(g => g.name === name).id;
/** Ein Rechner stellt sich am Windows-Zugang vor, wie Windows es beim ersten Kontakt tut. */
async function report(name, n) {
  const ns = 'http://www.microsoft.com/SoftwareDistribution/Server/SimpleAuthWebService';
  const r = await fetch(server.clientUrl + '/SimpleAuthWebService/SimpleAuth.asmx', {
    method: 'POST', headers: { 'Content-Type': 'text/xml; charset=utf-8', SOAPAction: `"${ns}/GetAuthorizationCookie"` },
    body: `<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><GetAuthorizationCookie xmlns="${ns}"><clientId>a0000000-0000-4000-8000-00000000000${n}</clientId><dnsName>${name}</dnsName></GetAuthorizationCookie></s:Body></s:Envelope>`,
  });
  assert.equal(r.status, 200);
}

test('Rechner: nach Stand filtern, Fehler mit Erklärung lesen, zurück mit demselben Filter', { skip, timeout: 60_000 }, async () => {
  await go('rechner');
  await page.getByRole('heading', { name: /von 120 Rechnern sind aktuell/ }).waitFor();
  await page.locator('.cmp-hero').getByRole('button', { name: /Mit Fehlern/ }).click();
  await page.waitForURL(/stand=failed/);
  await page.getByRole('row', { name: /ABF1-HMI01/ }).waitFor({ state: 'detached' });
  const total = (await call('/reports/status')).total;
  assert.equal(await page.locator('.list tbody tr').count(), total.failed);
  await page.getByRole('row', { name: /LABOR-PC04/ }).click();
  await page.getByRole('heading', { name: 'Auf diesem Rechner ist ein Update gescheitert.' }).waitFor();
  await page.getByText('nicht genug Platz frei').waitFor();
  await page.getByText('0x80070070').first().waitFor();
  await page.getByRole('tab', { name: 'Verlauf' }).click();
  await page.locator('.timeline').getByText('Installation gescheitert').first().waitFor();
  await page.getByRole('navigation', { name: 'Sie sind hier' }).getByRole('link', { name: 'Rechner' }).click();
  await page.waitForURL(/stand=failed/);
});

test('Zwei Rechner in eine Gruppe verschieben; der Dialog sagt vorher, was sich ändert', { skip, timeout: 60_000 }, async () => {
  await go('rechner?gruppe=' + await groupId('Leitstand'));
  const rows = page.locator('.list tbody tr');
  await rows.nth(1).waitFor();
  const before = await rows.count();
  for (const i of [0, 1]) await rows.nth(i).getByRole('checkbox').check();
  await page.locator('.list-bulk').getByRole('button', { name: 'In eine Gruppe verschieben' }).click();
  await dialog().getByText('gelten die Freigaben und Wartungsfenster der neuen Gruppe').waitFor();
  await dialog().getByRole('combobox').selectOption({ label: 'Lager' });
  await dialog().getByRole('button', { name: 'In eine Gruppe verschieben' }).click();
  await page.getByText('2 Rechner gehören jetzt zu Lager.').first().waitFor();
  for (let i = 0; i < 50 && await rows.count() !== before - 2; i++) await page.waitForTimeout(100);
  assert.equal(await rows.count(), before - 2);
});

test('Doppelte Kennung: Hinweis über der Liste führt zum Rechner mit Rat', { skip, timeout: 60_000 }, async () => {
  await go('rechner');
  await button('Zeigen, was hilft').click();
  await page.getByRole('row', { name: /BUERO-PC17/ }).click();
  await page.getByRole('heading', { name: 'Zwei Rechner, eine Kennung' }).waitFor();
  await page.getByText('SusClientIdValidation').waitFor();
});

test('Wartungsfenster: aufziehen, verschieben, mit der Tastatur ändern, speichern, verwerfen', { skip, timeout: 90_000 }, async () => {
  const id = await groupId('Büro');
  const windows = async () => (await call('/maintenance')).groups.find(g => g.group.id === id).windows.map(w => [w.days.join(), w.start, w.end]);
  await go('rechner/gruppen/' + id);
  const says = page.locator('.win-says');
  assert.equal(await says.textContent(), 'Installationen werden jederzeit angeboten.');
  const at = async (day, hour) => { const b = await page.locator(`.wk-day[data-day="${day}"]`).boundingBox(); return [b.x + b.width / 2, b.y + b.height * hour / 24]; };
  const drag = async (from, to) => { await page.mouse.move(...from); await page.mouse.down(); await page.mouse.move(...to, { steps: 6 }); await page.mouse.up(); };
  await page.locator('.wk-body').scrollIntoViewIfNeeded();
  await drag(await at(6, 2.1), await at(6, 4.9));
  assert.equal(await says.textContent(), 'Installationen werden sonntags von 02:00 bis 05:00 Uhr angeboten.');
  await drag(await at(6, 3.5), await at(2, 5.5));
  assert.equal(await says.textContent(), 'Installationen werden mittwochs von 04:00 bis 07:00 Uhr angeboten.');
  const block = page.locator('button.wk-win');
  await block.focus();
  await page.keyboard.press('ArrowRight');
  await page.keyboard.press('ArrowUp');
  await page.keyboard.press('Shift+ArrowDown');
  assert.equal(await says.textContent(), 'Installationen werden donnerstags von 03:30 bis 07:00 Uhr angeboten.');
  assert.equal(await page.evaluate(() => document.activeElement.classList.contains('wk-win')), true, 'der Fokus folgt dem Fenster');
  assert.deepEqual(await windows(), [], 'vor dem Speichern gilt nichts davon');
  await button('Speichern').click();
  await page.locator('.savebar').waitFor({ state: 'hidden' });
  assert.deepEqual(await windows(), [['thursday', '03:30', '07:00']]);

  // dasselbe nur mit Feldern: über Mitternacht springt das Ende von selbst auf den nächsten Tag
  await page.locator('[name=start]').fill('22:00');
  await page.locator('[name=start]').blur();
  await page.getByRole('button', { name: 'Freitag', exact: true }).click();
  assert.equal(await says.textContent(), 'Installationen werden donnerstags und freitags von 22:00 bis 07:00 Uhr am nächsten Tag angeboten.');
  await page.keyboard.press('Control+s');
  await page.locator('.savebar').waitFor({ state: 'hidden' });
  assert.deepEqual(await windows(), [['thursday,friday', '22:00', '07:00']]);
  await page.locator('.next-list li').first().waitFor();

  await button('Dieses Fenster entfernen').click();
  assert.equal(await says.textContent(), 'Installationen werden jederzeit angeboten.');
  await button('Verwerfen').click();
  assert.match(await says.textContent(), /donnerstags und freitags/);
});

test('Gruppe anlegen, Sperrzeit planen, Gruppe wieder löschen', { skip, timeout: 60_000 }, async () => {
  await go('rechner/gruppen');
  await button('Neue Gruppe').click();
  await dialog().locator('[name=name]').fill('Tor 4');
  await dialog().locator('[name=copyFrom]').selectOption({ label: 'Büro' });
  await dialog().getByRole('button', { name: 'Anlegen' }).click();
  await page.getByRole('heading', { name: 'Tor 4' }).waitFor();
  assert.ok((await call('/approvals/groups/' + await groupId('Tor 4'))).items.length > 5, 'die Freigaben vom Büro gelten auch hier');
  await button('Sperrzeit planen').click();
  await dialog().getByText('auch nicht in einem Wartungsfenster').waitFor();
  await dialog().locator('[name=reason]').fill('Jahresabschluss');
  await dialog().getByRole('button', { name: 'Speichern' }).click();
  await page.locator('.blackouts').getByText('Jahresabschluss').waitFor();
  await button('Löschen').click();
  await dialog().getByText('verschwinden ihre Freigaben und Wartungsfenster').waitFor();
  await dialog().getByRole('button', { name: 'Löschen', exact: true }).click();
  await page.getByRole('heading', { name: 'Gruppen und Wartung' }).waitFor();
  assert.equal(await page.getByRole('heading', { name: 'Tor 4' }).count(), 0);
});

test('Rechner anbinden: Warnung ohne Verschlüsselung, Dateien, und der erste Rechner erscheint von selbst', { skip, timeout: 90_000 }, async () => {
  await go('anbinden');
  await page.getByText('Ohne Verschlüsselung kann jeder im Netz mitlesen').waitFor();
  await page.getByText('Eine andere Adresse').click();
  await button('Weiter').click();
  await page.getByText('Das ist keine gültige Adresse').waitFor();
  await page.locator('[name=address]').fill('updates.werk-sued.example');
  await page.getByText('Die Verbindung ist verschlüsselt.').waitFor();
  await button('Weiter').click();
  await page.locator('[name=groupId]').selectOption({ label: 'Abfüllung 1' });
  // die Uhrzeit, die der Server zum Fenster empfiehlt, steht gleich drin
  const best = (await call('/maintenance')).groups.find(g => g.group.name === 'Abfüllung 1').install;
  const clock = String(best.hour).padStart(2, '0') + ':00';
  await page.getByText('Die gewählte Zeit liegt darin.').waitFor();
  assert.equal(await page.locator('[name=hour]').inputValue(), String(best.hour));
  await page.locator('[name=hour]').selectOption({ label: '12:00' });
  await page.getByText('Windows installiert dann nichts oder etwas früher Angebotenes').waitFor();
  await button('An das Fenster anpassen').click();
  await page.getByText(`Windows installiert sonntags um ${clock} Uhr`).waitFor();
  await button('Weiter').click();
  await page.getByRole('heading', { name: 'Warten auf den ersten Rechner' }).waitFor();
  await page.getByText('auch wenn jemand angemeldet ist').waitFor();
  const [script] = await Promise.all([page.waitForEvent('download'), page.locator('#con-panel').getByRole('button', { name: 'Herunterladen' }).first().click()]);
  assert.equal(script.suggestedFilename(), 'vorrat-connect.ps1');
  const text = readFileSync(await script.path());
  assert.deepEqual([...text.subarray(0, 3)], [0xEF, 0xBB, 0xBF], 'mit Kennzeichen, sonst verliert Windows PowerShell die Umlaute');
  assert.match(text.toString('utf8'), /'WUServer' -PropertyType String -Value 'https:\/\/updates\.werk-sued\.example:8531'[\s\S]*'TargetGroup' -PropertyType String -Value 'Abfüllung 1'/);
  await page.getByRole('tab', { name: 'Registrierungsdatei' }).click();
  const [reg] = await Promise.all([page.waitForEvent('download'), page.locator('#con-panel').getByRole('button', { name: 'Herunterladen' }).first().click()]);
  assert.deepEqual([...readFileSync(await reg.path()).subarray(0, 2)], [0xFF, 0xFE]);
  await page.getByRole('tab', { name: 'Gruppenrichtlinie' }).click();
  for (const name of ['Internen Pfad für den Microsoft Updatedienst angeben', 'Specify intranet Microsoft update service location', 'Clientseitige Zielzuordnung aktivieren', `Aktiviert, Intervall in Stunden: ${best.searchHours}.`]) await page.getByText(name, { exact: true }).waitFor();

  await report('NEU-PC77', 1);
  await page.getByRole('heading', { name: 'Es hat geklappt: 1 neuer Rechner' }).waitFor();
  await page.locator('.con-new').getByRole('link', { name: 'NEU-PC77' }).waitFor();
  await page.getByText('Später rückgängig machen').click();
  await page.getByText('Installierte Updates bleiben').waitFor();
});

test('Nachweis: Gruppe wählen, Grund eintragen, Datei speichern, druckt ohne Rahmen', { skip, timeout: 90_000 }, async () => {
  await go('nachweis');
  await page.locator('.ev-choose select').selectOption({ label: 'Labor' });
  await page.getByRole('heading', { name: 'Windows-Updates für Labor' }).waitFor();
  await button('Dieses Quartal').click();
  await page.waitForURL(/von=/);
  await page.settled();
  await button('Grund eintragen').first().click();
  await dialog().locator('[name=text]').fill('Festplatte wird im Januar getauscht');
  await dialog().getByRole('button', { name: 'Speichern' }).click();
  await page.locator('.ev-reason').getByText('Festplatte wird im Januar getauscht').waitFor();
  await page.locator('.ev-reason').getByText('Anna Berger').waitFor();
  await button('Als Datei speichern').click();
  const [file] = await Promise.all([page.waitForEvent('download'), page.getByRole('menuitem', { name: /CSV/ }).click()]);
  assert.match(readFileSync(await file.path(), 'utf8'), /Festplatte wird im Januar getauscht/);
  await page.emulateMedia({ media: 'print' });
  const shown = await page.evaluate(() => ['.side', '.top', '.ev-bar', '.page-head', '.ev-reason .btn', '.ev-paper', '.ev-sign'].map(s => !!document.querySelector(s)?.getClientRects().length));
  assert.deepEqual(shown, [false, false, false, false, false, true, true]);
  await page.emulateMedia({ media: null });
  page.assertClean([422]);
});

test('Gruppe: Wird am Sonntag installiert? Sperrzeit, nächster Termin und angehaltene Verteilung stehen in ganzen Sätzen da', { skip, timeout: 60_000 }, async () => {
  const id = await groupId('Abfüllung 2');
  await go('uebersicht');
  await page.locator('.group-bar').filter({ hasText: 'Abfüllung 2' }).click();
  const box = page.locator('.grp-outlook');
  await box.getByText('Monatsupdates').waitFor();
  const { blocked, openings } = (await call('/maintenance?to=' + new Date(Date.now() + 30 * 86_400_000).toISOString())).groups.find(g => g.group.id === id);
  // die Sperrzeiten der Demo wandern mit dem Datum: Je nach Wochentag fällt der nächste Termin hinein oder nicht
  const skipped = blocked.length && !openings.some(o => o.start < blocked[0].end) ? blocked[0] : null;
  assert.match(await box.locator('h2').textContent(), skipped ? /^Am Sonntag, .* wird hier nichts installiert\.$/ : /^Das nächste Wartungsfenster beginnt|^Das Wartungsfenster ist offen/);
  if (skipped) await page.locator('.next-list .is-skipped').first().waitFor();
  assert.match(await box.textContent(), /„Monatsupdates .*“ kommt hier noch nicht an: Die Verteilung ist bei der Welle „Pilot“ angehalten/);
  await page.getByRole('link', { name: 'Rechner neu einstellen' }).click();
  await button('Weiter').click();
  assert.equal(await page.locator('[name=groupId] option:checked').textContent(), 'Abfüllung 2');
  await page.getByText('Die gewählte Zeit liegt darin.').waitFor();
});

test('Nachweis: alle Gruppen nacheinander; ein Zeitraum ohne Aufzeichnung sagt das deutlich', { skip, timeout: 60_000 }, async () => {
  await go('nachweis');
  await page.locator('.ev-choose select').selectOption({ label: 'Alle Gruppen, nacheinander' });
  await page.getByRole('heading', { name: 'Windows-Updates für Lager' }).waitFor();
  assert.ok(await page.locator('.ev-paper').count() >= 7);
  assert.equal(await page.locator('.ev-gap').count(), 0);
  await go('nachweis?gruppe=alle&von=2020-01-01&bis=2020-03-31');
  await page.locator('.ev-gap').first().getByText('gibt es keine Aufzeichnungen').waitFor();
  assert.equal(await page.locator('.ev-gap').count(), await page.locator('.ev-paper').count());
});

test('Nur Ansehen: Der Betrachter findet keine Knöpfe zum Ändern', { skip, timeout: 60_000 }, async () => {
  const viewer = await browser.page({ path: '#/rechner' });
  await browser.signIn(viewer, 'viktor', server.password());
  await viewer.locator('.cmp-hero').waitFor();
  assert.equal(await viewer.getByRole('button', { name: 'Rechner anbinden' }).count(), 0);
  assert.equal(await viewer.locator('.list tbody input[type=checkbox]').count(), 0);
  await go('rechner/gruppen/' + await groupId('Abfüllung 1'), viewer);
  await viewer.getByText('Installationen werden samstags von 22:00 bis 06:00 Uhr am nächsten Tag angeboten.').waitFor();
  assert.equal(await viewer.locator('button.wk-win').count(), 0);
  assert.equal(await viewer.getByRole('button', { name: 'Fenster hinzufügen' }).count(), 0);
  viewer.assertClean();
});
