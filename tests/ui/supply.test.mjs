// SPDX-License-Identifier: MIT
// Tests für die reinen Hilfen von Abgleich, Update-Dateien und Übergabe.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { contentState, dayStrip, filterTree, productsUnder, productTree, runShare, scheduleTimes, sortKinds, spaceParts, suggestedGroups, syncState } from '../../src/Vorrat/wwwroot/ui/pages/sync-model.js';
import { checkSelection, fingerprintGroups, fits, packageProgress, sameFingerprint, troubleOf } from '../../src/Vorrat/wwwroot/ui/pages/transfer-model.js';

const cat = (id, name, parentId, kind = 'product') => ({ id, name, parentId, kind });
const LIST = [cat('m', 'Microsoft', null, 'category'), cat('w', 'Windows', 'm', 'category'), cat('w11', 'Windows 11', 'w'), cat('w10', 'Windows 10', 'w'), cat('o', 'Office', 'm', 'category'), cat('o24', 'Office 2024', 'o'), cat('x', 'Leer', 'm', 'category')];

test('Produktbaum: der einzige Hersteller fällt weg, leere Ordner auch', () => {
  const tree = productTree(LIST);
  assert.deepEqual(tree.map(n => n.item.name), ['Office', 'Windows']);
  assert.deepEqual(tree[1].children.map(n => n.item.name), ['Windows 10', 'Windows 11']);
  assert.deepEqual(productsUnder(tree[1]).map(p => p.id), ['w10', 'w11']);
  assert.deepEqual(productTree([]), []);
  assert.deepEqual(productTree([cat('a', 'Allein', 'fehlt')]).map(n => n.item.id), ['a'], 'ohne bekannten Ordner steht ein Produkt oben');
});

test('Suche im Baum: Treffer samt Ordner, geläufige Namen zählen mit', () => {
  const tree = productTree(LIST);
  assert.deepEqual(filterTree(tree, 'win 11').map(n => [n.item.name, n.children.map(c => c.item.name)]), [['Windows', ['Windows 11']]]);
  assert.equal(filterTree(tree, 'windows')[0].children.length, 2, 'ein passender Ordner zeigt alles');
  assert.deepEqual(filterTree(tree, 'büro', x => (x.id === 'o24' ? 'Büro' : '')).map(n => n.item.name), ['Office']);
  assert.deepEqual(filterTree(tree, 'gibt es nicht'), []);
  assert.equal(filterTree(tree, '  '), tree);
});

test('Vorschlag nach Gruppen, Unbekanntes geht nicht verloren', () => {
  const groups = suggestedGroups([{ id: '8c3fcc84-7410-4a95-8b89-a166a0190486', suggested: true }, { id: '72e7624a-5b00-45d2-b92f-e561c0a6a160', suggested: true }, { id: 'neu', suggested: true }, { id: 'nein', suggested: false }]);
  assert.deepEqual(groups.map(g => [g.group, g.items.length]), [['client', 2], ['protection', 1]]);
});

test('Arten: Sicherheit zuerst, Unbekanntes zuletzt', () => {
  assert.deepEqual(sortKinds([{ id: 'z', name: 'Z' }, { id: 'cd5ffd1e-e932-4e3a-bf74-18bf0b1bbd83', name: 'Updates' }, { id: '0fa1201d-4330-4fa8-8ae9-b877473b6441', name: 'S' }]).map(x => x.name), ['S', 'Updates', 'Z']);
});

test('Lage des Abgleichs', () => {
  const s = { mode: 'online', configured: true, current: null, last: { state: 'succeeded' }, lastSuccessAt: '2026-12-30T02:00:00Z' };
  assert.equal(syncState(s), 'ok');
  assert.equal(syncState({ ...s, mode: 'offline', last: { state: 'failed' } }), 'offline', 'ohne Verbindung zählt ein alter Fehler nicht');
  assert.equal(syncState({ ...s, current: {} }), 'running');
  assert.equal(syncState({ ...s, configured: false }), 'empty');
  assert.equal(syncState({ ...s, last: { state: 'failed' } }), 'failed');
  assert.equal(syncState({ ...s, lastSuccessAt: null, last: null }), 'waiting');
  assert.equal(runShare({ done: 0, total: 0 }), null);
  assert.equal(runShare({ done: 5, total: 4 }), 1);
});

test('Zeitplan wie auf dem Server: gleichmäßig, über Mitternacht hinweg', () => {
  assert.deepEqual(scheduleTimes(3, 1), ['03:00']);
  assert.deepEqual(scheduleTimes(22, 4), ['22:00', '04:00', '10:00', '16:00']);
  assert.deepEqual(scheduleTimes(0, 5), ['00:00', '04:48', '09:36', '14:24', '19:12']);
});

test('Tagesleiste: der letzte Lauf des Tages entscheidet, abgebrochene zählen nicht', () => {
  const at = (d, h) => new Date(2026, 11, d, h).toISOString();
  const strip = dayStrip([
    { state: 'failed', startedAt: at(28, 3), newUpdates: 0 }, { state: 'succeeded', startedAt: at(28, 4), newUpdates: 3 },
    { state: 'succeeded', startedAt: at(29, 3), newUpdates: 1 }, { state: 'failed', startedAt: at(29, 15), newUpdates: 0 },
    { state: 'cancelled', startedAt: at(30, 3), newUpdates: 0 },
  ], 4, new Date(2026, 11, 30, 12));
  assert.deepEqual(strip.map(d => [d.day, d.state, d.count]), [['2026-12-27', 'none', 0], ['2026-12-28', 'ok', 3], ['2026-12-29', 'failed', 1], ['2026-12-30', 'none', 0]]);
});

test('Platz: Abschnitte ergeben zusammen den Datenträger', () => {
  const p = spaceParts({ usedBytes: 100, openBytes: 30, freeBytes: 80, reservedBytes: 20 });
  assert.deepEqual(p, { used: 100, open: 30, usable: 30, reserved: 20, total: 180, missing: 0 });
  const full = spaceParts({ usedBytes: 100, openBytes: 30, freeBytes: 15, reservedBytes: 20 });
  assert.deepEqual(full, { used: 100, open: 0, usable: 0, reserved: 15, total: 115, missing: 30 });
  assert.equal(full.used + full.open + full.usable + full.reserved, full.total);
});

test('Dateien: Ohne Verbindung ist nur dann etwas offen, wenn wirklich etwas fehlt', () => {
  const c = (activity, files) => ({ activity, files: { missing: 0, queued: 0, loading: 0, ready: 0, failed: 0, ...files }, space: {} });
  assert.equal(contentState(c('offline', { ready: 31 })), 'ready');
  assert.equal(contentState(c('offline', { ready: 31, missing: 2 })), 'offline');
  assert.equal(contentState(c('idle', {})), 'empty');
  assert.equal(contentState(c('loading', { loading: 1 })), 'loading');
  assert.equal(contentState(c('folderUnavailable', { ready: 3 })), 'folderUnavailable');
});

test('Fingerabdruck: Gruppen und Vergleich ohne Rücksicht auf Leerzeichen', () => {
  const f = '38151 26208 33438 49227 36333 44292 05985 02583';
  assert.equal(fingerprintGroups(f).length, 8);
  assert.ok(sameFingerprint(f, f.replaceAll(' ', '-')));
  assert.ok(!sameFingerprint(f, f.replace('38151', '38152')));
  assert.ok(!sameFingerprint('', ''), 'nichts ist nicht gleich nichts');
  assert.ok(!sameFingerprint('12345', '12345'), 'ein Anfang genügt nicht');
});

test('Fortschritt eines Pakets und geschätzte Restzeit', () => {
  const p = { direction: 'export', state: 'running', phase: 'writing', doneBytes: 25, totalBytes: 100, startedAt: '2026-12-30T10:00:00Z' };
  const now = Date.parse('2026-12-30T10:01:00Z');
  assert.deepEqual(packageProgress(p, now), { share: 0.25, left: 180_000 });
  assert.equal(packageProgress({ ...p, doneBytes: 1 }, now).left, null, 'zu früh für eine Schätzung');
  assert.deepEqual(packageProgress({ ...p, state: 'succeeded', doneBytes: 0 }, now), { share: 1, left: null });
});

test('Hindernisse: bekannte bekommen einen eigenen Rat', () => {
  assert.equal(troubleOf({ key: 'transfer.fileCorrupt' }), 'damaged');
  assert.equal(troubleOf({ key: 'common.internal' }), 'other');
  assert.equal(troubleOf(null), 'other');
});

test('Auswahl vor dem Hochladen: fremde, gemischte und fehlende Teile', () => {
  const files = (...names) => names.map(name => ({ name }));
  assert.equal(checkSelection([]).reason, 'none');
  assert.equal(checkSelection(files('a.zip')).reason, 'type');
  assert.equal(checkSelection(files('vorrat-a-000001.vorrat', 'vorrat-b-000001.vorrat')).reason, 'mixed');
  assert.deepEqual(checkSelection(files('vorrat-a-000001.001.vorrat', 'vorrat-a-000001.004.vorrat')).missing, [2, 3]);
  assert.deepEqual(checkSelection(files('vorrat-a-000001.002.vorrat', 'vorrat-a-000001.001.vorrat')), { ok: true, reason: null, missing: [], stem: 'vorrat-a-000001' });
  assert.ok(checkSelection(files('vorrat-a-000001.vorrat')).ok);
});

test('Platz im Ordner; unbekannt gilt als genug', () => {
  assert.ok(fits({ freeBytes: null }, 5));
  assert.ok(!fits({ freeBytes: 4 }, 5));
});
