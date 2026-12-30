// SPDX-License-Identifier: MIT
// Hauptwege von Abgleich, Update-Dateien und Übergabe in der Demo: Sie zeigt ihre fehlende Verbindung nicht als Fehler; Zeitplan und Auswahl
// speichern; ohne Internet arbeiten; Paket ausgeben samt Begleitschein; Paket eines fremden Servers hochladen, vergleichen und abweisen.
// Den fremden Server stellt dieser Test selbst nach, mit eigenem Schlüssel und nach docs/transfer-format.md.
import { test, before, beforeEach, after } from 'node:test';
import assert from 'node:assert/strict';
import { createHash, generateKeyPairSync, randomUUID, sign } from 'node:crypto';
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
beforeEach(async () => { if (!skip) { await page.unrouteAll({ behavior: 'ignoreErrors' }); await page.goto('about:blank'); await page.goto(server.url + '/#/info'); await page.settled(); } });
after(async () => { await browser?.close(); await server?.stop(); });

const go = async (route) => { await page.evaluate(r => { location.hash = '#/' + r; }, route); await page.settled(); };
const dialog = () => page.locator('dialog[open]').last();
const button = (name, root = page) => root.getByRole('button', { name, exact: true });
const get = (path) => page.evaluate(async (x) => (await fetch('/api/v1' + x)).json(), path);

// ----- Ein fremder Server -----

const sha = (bytes) => createHash('sha256').update(bytes).digest('hex');
function header(name, size, time) {
  const b = Buffer.alloc(512);
  const octal = (value, at, length) => b.write(value.toString(8).padStart(length - 1, '0'), at, 'ascii');
  b.write(name, 0, 'ascii');
  octal(0o644, 100, 8); octal(0, 108, 8); octal(0, 116, 8); octal(size, 124, 12); octal(time, 136, 12);
  b.fill(' ', 148, 156);
  b.write('0', 156); b.write('ustar\u000000', 257, 'latin1');
  octal(b.reduce((sum, x) => sum + x, 0), 148, 7);
  return b;
}
function stranger(name) {
  const { publicKey, privateKey } = generateKeyPairSync('ec', { namedCurve: 'P-256' });
  const digest = createHash('sha256').update(publicKey.export({ type: 'spki', format: 'der' })).digest();
  const fingerprint = Array.from({ length: 8 }, (_, i) => String(digest.readUInt16BE(2 * i)).padStart(5, '0')).join(' ');
  /** Archiv aus unterschriebenem Verzeichnis und Dateien; files: [Name, Inhalt, Inhalt laut Verzeichnis]. */
  const archive = (kind, document, files = []) => {
    const createdAt = new Date().toISOString();
    const time = Math.floor(Date.parse(createdAt) / 1000);
    const head = { format: 'vorrat-' + kind, version: 1, createdAt, sender: { name, fingerprint }, ...document };
    const json = Buffer.from(kind === 'paket' ? JSON.stringify({ ...head, files: files.map(([n, , listed]) => ({ name: n, size: listed.length, sha256: sha(listed) })) }) : JSON.stringify(head));
    const entries = [[kind + '.json', json], [kind + '.sig', sign('sha256', json, privateKey)], ['absender.pem', Buffer.from(publicKey.export({ type: 'spki', format: 'pem' }).trimEnd() + '\n')], ...files];
    return Buffer.concat([...entries.flatMap(([n, bytes]) => [header(n, bytes.length, time), bytes, Buffer.alloc((512 - bytes.length % 512) % 512)]), Buffer.alloc(1024)]);
  };
  return { fingerprint, card: () => archive('absender', {}), parcel: (counter, files) => archive('paket', { id: randomUUID().replaceAll('-', ''), counter, receiver: null, partBytes: null, updates: [], assumed: { revisions: [], files: [] } }, files) };
}

// ----- Abgleich -----

test('Die Demo zeigt ihre fehlende Verbindung nicht als Fehler', { skip, timeout: 60_000 }, async () => {
  await go('abgleich');
  await page.getByRole('heading', { name: 'Dieser Server ist auf dem Stand von Microsoft.' }).waitFor();
  await button('Jetzt abgleichen').click();
  await dialog().getByText('Die Demo verbindet sich nie nach außen.').waitFor();
  await page.keyboard.press('Escape');
  await go('abgleich/dateien');
  await page.getByRole('heading', { name: 'Alle Dateien sind da.' }).waitFor();
  assert.equal(await page.locator('.page .notice-error, .page .notice-warning, .page .sup-trouble').count(), 0);
  page.assertClean([401]);
});

test('Zeitplan: die Vorschau rechnet mit, das Gespeicherte steht auf der Seite', { skip, timeout: 60_000 }, async () => {
  await go('abgleich');
  await button('Zeitplan ändern').click();
  await dialog().getByRole('radio', { name: /^4-mal am Tag/ }).check();
  await dialog().getByRole('combobox', { name: 'Erster Abgleich des Tages' }).selectOption('5');
  await dialog().getByText('jeden Tag um 05:00, 11:00, 17:00 und 23:00 nach').waitFor();
  await button('Speichern', dialog()).click();
  await dialog().waitFor({ state: 'detached' });
  await page.getByText('Jeden Tag um 05:00, 11:00, 17:00 und 23:00').waitFor();
  assert.deepEqual((await get('/settings/sync.schedule')).value, { enabled: true, hour: 5, runsPerDay: 4 });
});

test('Auswahl: im Baum suchen, ankreuzen, der Vorschlag oben zieht mit, speichern und verwerfen', { skip, timeout: 60_000 }, async () => {
  await go('abgleich/auswahl');
  const card = page.locator('.pick-card').filter({ hasText: 'Windows Server 2025' }).getByRole('checkbox');
  assert.equal(await card.isChecked(), false);
  await page.getByText('Alle Produkte von Microsoft').click();
  await page.getByRole('searchbox', { name: /Produkt suchen/ }).fill('server 2025');
  await page.getByText('1 Treffer').waitFor();
  await page.locator('.ptree').getByRole('checkbox', { name: /Windows Server 2025/ }).check();
  assert.ok(await card.isChecked());
  await button('Verwerfen').click();
  assert.equal(await card.isChecked(), false);
  await card.check();
  await button('Speichern').click();
  await page.getByText('Der nächste Abgleich holt, was neu dazukam.').first().waitFor();
  assert.ok((await get('/sync/selection')).products.find(p => p.id === 'b256987d-4693-4c87-955d-dbb9341205eb').selected);
});

test('Ohne Internet arbeiten: erst nach Rückfrage, dann erklärt die Seite, wie Updates kommen; und zurück', { skip, timeout: 60_000 }, async () => {
  await go('abgleich');
  await button('Verbindung ändern').click();
  await button('Dieser Server soll ohne Internet arbeiten …').click();
  await dialog().getByText('Danach baut dieser Server nie mehr eine Verbindung nach außen auf.').waitFor();
  await button('Ohne Internet arbeiten', dialog()).click();
  await page.getByRole('heading', { name: 'Dieser Server verbindet sich nie nach außen.' }).waitFor();
  await page.getByText('So kommen Updates hierher').waitFor();
  await go('uebergabe');
  assert.match(await page.locator('.scene-label.is-here').textContent(), /Anlagennetz/);
  assert.match(await page.locator('.big-way').first().textContent(), /Updates einlesen/);
  await go('abgleich');
  await button('Updates von Microsoft holen …').click();
  await button('Mit Microsoft verbinden', dialog()).click();
  await page.getByRole('heading', { name: 'Dieser Server ist auf dem Stand von Microsoft.' }).waitFor();
});

// ----- Übergabe -----

test('Ausgeben: Empfänger aus seiner Schlüsseldatei, Umfang, Teile, danach die nächsten Schritte und der Begleitschein', { skip, timeout: 90_000 }, async () => {
  const lab = stranger('Labor Ost');
  await go('uebergabe/ausgeben');
  await page.locator('input[type=file]').setInputFiles({ name: 'vorrat-absender-labor-ost.vorrat', mimeType: 'application/octet-stream', buffer: lab.card() });
  await page.getByText('Das ist das erste Paket für Labor Ost.').waitFor();
  assert.ok(await page.getByRole('radio', { name: /Labor Ost/ }).isChecked());
  await button('Weiter').click();
  await page.locator('.sup-sum').waitFor();
  await page.getByRole('checkbox', { name: /Freigaben mitgeben/ }).check();
  await page.locator('.sup-sum').getByText('Freigaben').waitFor();
  await button('Weiter').click();
  await page.getByRole('radio', { name: /Teile zu 4 GB/ }).check();
  await page.getByText(/^\d Dateien$/).waitFor();
  await button('Weiter').click();
  await page.getByText(/Das wird Paket \d+, für Labor Ost\./).waitFor();
  await button('Paket anlegen').click();
  await page.getByRole('heading', { name: 'Das Paket ist fertig.' }).waitFor();
  assert.ok(await page.getByRole('link', { name: 'Herunterladen' }).count() > 1, 'jeder Teil hat seinen Verweis');
  await button('Begleitschein').click();
  const { identity } = await get('/transfer');
  await page.locator('.slip').waitFor();
  assert.equal((await page.locator('.slip .finger li > span:nth-child(2)').allTextContents()).join(' '), identity.fingerprint);
  assert.equal(await page.locator('.slip-signs > div').count(), 3);
  page.assertClean([401]);
});

test('Einlesen: hochladen, Fingerabdruck vergleichen, beschädigter Inhalt wird abgewiesen', { skip, timeout: 90_000 }, async () => {
  const office = stranger('Büro West');
  const file = (name, buffer) => ({ name, mimeType: 'application/octet-stream', buffer });
  const good = Buffer.from('<Update/>'.padEnd(900, ' '));
  const parcel = office.parcel(7, [['metadaten/b0000000-0000-4000-8000-000000000001.200.xml', Buffer.from('<Update?>'.padEnd(900, ' ')), good]]);
  await go('uebergabe/einlesen');
  const input = page.locator('input[type=file]');

  await input.setInputFiles([file('vorrat-a-000001.001.vorrat', parcel), file('vorrat-a-000001.003.vorrat', parcel)]);
  await page.getByText('Es fehlen noch Teile: Nummer 2.').waitFor();
  // an einer Stelle des Verzeichnisses verändert: Die Unterschrift passt nicht mehr
  const forged = Buffer.from(parcel);
  forged[512 + 40] ^= 1;
  await input.setInputFiles(file('vorrat-buero-west-000006.vorrat', forged));
  await button('Weiter').click();
  await page.getByRole('heading', { name: 'Das Paket ist beschädigt' }).waitFor();

  await input.setInputFiles(file('vorrat-buero-west-000007.vorrat', parcel));
  await page.getByText('vorrat-buero-west-000007: 1 Datei').waitFor();
  await button('Weiter').click();
  await page.getByText('Das ist das erste Paket von Büro West.').waitFor();
  assert.equal((await page.locator('.finger li > span:nth-child(2)').allTextContents()).join(' '), office.fingerprint);
  await button('Weiter').click();
  await page.getByText('Bitte vergleichen Sie zuerst die Ziffern').waitFor();
  await page.getByRole('radio', { name: /Nein, es gibt einen Unterschied/ }).check();
  await button('Weiter').click();
  await page.getByText('Hier geht es nicht weiter').waitFor();
  assert.equal((await get('/transfer/peers')).items.find(p => p.name === 'Büro West').trusted, false);
  await page.getByRole('radio', { name: /Ja, ich habe sie verglichen/ }).check();
  await button('Weiter').click();
  await page.getByText('Paket 7 von Büro West').waitFor();
  await button('Updates jetzt einlesen').click();
  await page.getByRole('heading', { name: 'Das Paket ist beschädigt' }).waitFor();
  await page.getByText('Nichts wurde übernommen').waitFor();
  assert.equal((await get('/transfer/peers')).items.find(p => p.name === 'Büro West').lastImported, 0);

  await go('uebergabe/partner');
  const peer = page.locator('.peer').filter({ hasText: 'Büro West' });
  await peer.getByText('Vertraut, Pakete werden angenommen').waitFor();
  await peer.getByRole('button', { name: 'Weitere Aktionen' }).click();
  await page.getByRole('menuitem', { name: 'Vertrauen entziehen' }).click();
  await button('Vertrauen entziehen', dialog()).click();
  await peer.getByText('Noch nicht verglichen').waitFor();
  page.assertClean([401, 422]);
});
