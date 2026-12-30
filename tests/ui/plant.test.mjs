// SPDX-License-Identifier: MIT
// Reine Hilfen der Seiten Rechner, Gruppen, Rechner anbinden und Nachweis.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';
import { setMessages, LANGUAGES } from '../../src/Vorrat/wwwroot/ui/i18n.js';
import { arcs, foldEvents, osName, sortUpdates, standingParts } from '../../src/Vorrat/wwwroot/ui/pages/computers-model.js';
import { DAY, WEEK, arrivals, changesOf, clockOf, dates, dayKind, durationOf, endOffset, fits, fromDrag, minutesOf, resize, segments, shift, toDraft, toInput, weekMinute, weekOrder } from '../../src/Vorrat/wwwroot/ui/pages/groups-model.js';
import { windowsSentence } from '../../src/Vorrat/wwwroot/ui/pages/groups-week.js';
import { hostCovered, serverAddress } from '../../src/Vorrat/wwwroot/ui/pages/connect-model.js';
import { atEnd, rangeError, rangeName, rangeOf, trendPoints } from '../../src/Vorrat/wwwroot/ui/pages/reports-model.js';

const night = { key: 'a', id: 'a', version: 1, days: ['saturday'], start: 22 * 60, duration: 480, weekOfMonth: null, timeZone: 'Europe/Berlin' };

test('Updates eines Rechners: Freigegebenes kommt, der Rest wartet auf eine Entscheidung', () => {
  const items = ['failed', 'installedPendingRestart', 'needed', 'needed', 'downloaded', 'needed', 'installed', 'notApplicable'].map((state, i) => ({ id: String(i), state }));
  const ids = (s) => Object.fromEntries(Object.entries(s).map(([k, v]) => [k, v.map(u => u.id).join('')]));
  const reasons = new Map([['2', { reason: 'approved' }], ['4', { reason: 'waitingForWindow' }], ['5', { reason: 'detectOnly' }]]);
  assert.deepEqual(ids(sortUpdates(items, reasons)), { failed: '0', restart: '1', coming: '24', undecided: '35', installed: '6' });
  assert.deepEqual(ids(sortUpdates(items, null)).coming, '2345', 'ohne Recht auf Updates bleibt offen, was freigegeben ist');
});

test('Ring: füllt den Umfang genau, auch wenn Kleines sichtbar bleibt', () => {
  const all = arcs([{ id: 'a', value: 997 }, { id: 'b', value: 1 }, { id: 'c', value: 2 }, { id: 'd', value: 0 }], 500, { gap: 4, min: 6 });
  assert.deepEqual(all.map(a => a.id), ['a', 'b', 'c']);
  assert.ok(all.every(a => a.length >= 6 - 1e-9));
  assert.ok(Math.abs(all.reduce((s, a) => s + a.length + 4, 0) - 500) < 1e-6);
  assert.deepEqual(arcs([{ id: 'a', value: 3 }], 500).map(a => [a.from, a.length]), [[0, 500]]);
  assert.deepEqual(arcs([{ id: 'a', value: 0 }], 500), []);
});

test('Stände: überall dieselbe Reihenfolge; wofür nichts freigegeben ist, zählt nicht als aktuell', () => {
  const parts = standingParts({ computers: 10, current: 6, behind: 2, failed: 1, silent: 1, nothingApproved: 4 });
  assert.deepEqual(parts.map(p => [p.id, p.value]), [['current', 2], ['behind', 2], ['failed', 1], ['silent', 1], ['nothing', 4]]);
  assert.deepEqual(standingParts(null).map(p => p.value), [0, 0, 0, 0, 0]);
});

test('Nächste Termine: ein ausgefallenes Fenster steht mit seiner Sperrzeit dabei, ein verkürztes nur mit dem Rest', () => {
  const stock = { groupId: null, startsAt: '2027-01-07T23:00:00Z', endsAt: '2027-01-10T23:00:00Z', reason: 'Inventur' };
  const order = { groupId: 'a', startsAt: '2027-01-02T05:00:00Z', endsAt: '2027-01-05T05:00:00Z', reason: null };
  const other = { groupId: 'b', startsAt: '2027-01-01T00:00:00Z', endsAt: '2027-02-01T00:00:00Z', reason: 'andere Gruppe' };
  const m = { group: { id: 'a' }, openings: [{ start: '2027-01-10T23:00:00Z', end: '2027-01-11T04:00:00Z' }], blocked: [{ start: '2027-01-03T21:00:00Z', end: '2027-01-04T04:00:00Z' }, { start: '2027-01-10T21:00:00Z', end: '2027-01-11T04:00:00Z' }] };
  const rows = dates(m, [stock, order, other], Date.UTC(2026, 11, 30));
  assert.deepEqual(rows.map(r => [r.start, r.blackout]), [['2027-01-03T21:00:00Z', order], ['2027-01-10T23:00:00Z', null]]);
  assert.equal(dates(m, [stock, order], Date.UTC(2027, 0, 11, 1))[0].open, true);
  assert.deepEqual(dates({ group: { id: 'a' }, openings: [] }, []), []);
});

test('Was zu einer Gruppe unterwegs ist: steht vorher still, kommt noch, ist da, steht hier still', () => {
  const rollout = (state, wave, started) => ({ state, wave, waves: ['test', 'pilot', 'production'].map((w, i) => ({ wave: w, startedAt: i < started ? 'x' : null, finishedAt: i < started - 1 ? 'x' : null })) });
  const of = (r, wave) => arrivals([r], wave).map(x => x.state);
  assert.deepEqual(of(rollout('paused', 'pilot', 2), 'production'), ['paused']);
  assert.deepEqual(of(rollout('running', 'pilot', 2), 'production'), ['waits']);
  assert.deepEqual(of(rollout('running', 'pilot', 2), 'pilot'), ['here']);
  assert.deepEqual(of(rollout('paused', 'pilot', 2), 'pilot'), ['stopped']);
  assert.deepEqual(of(rollout('running', 'pilot', 2), 'test'), [], 'schon vorbei');
  assert.deepEqual(of(rollout('running', 'pilot', 2), null), [], 'eine Gruppe ohne Welle nimmt nicht teil');
});

test('Nachweis über einen vergangenen Zeitraum: es zählt sein letzter aufgezeichneter Tag', () => {
  const days = [{ day: '2026-09-29', total: { computers: 4, current: 3 } }, { day: '2026-09-30', total: { computers: 0, current: 0 } }];
  assert.deepEqual(atEnd({ days, to: '2026-09-30' }), { day: '2026-09-29', counts: days[0].total });
  assert.equal(atEnd({ days: [], to: '2026-09-30' }), null);
});

test('Verlauf: Gleiches hintereinander wird eine Zeile; Name von Windows ohne Hersteller', () => {
  const e = (type, id, at) => ({ type, update: { id }, error: null, at });
  assert.deepEqual(foldEvents([e('installed', '1', 9), e('installed', '1', 8), e('installed', '2', 7), e('installed', '1', 6)]).map(x => [x.update.id, x.times, x.at, x.since]), [['1', 2, 9, 8], ['2', 1, 7, 7], ['1', 1, 6, 6]]);
  assert.equal(osName('Microsoft Windows 11 Pro'), 'Windows 11 Pro');
  assert.equal(osName(null), '');
});

test('Fenster: Uhrzeiten, Ende am nächsten Tag, Mitternacht', () => {
  assert.equal(minutesOf('22:30'), 1350);
  for (const bad of ['24:00', '7', '', null, '12:60']) assert.equal(minutesOf(bad), null, String(bad));
  assert.equal(clockOf(1350 + DAY), '22:30');
  assert.equal(endOffset(night), 1);
  assert.equal(endOffset({ start: 19 * 60, duration: 300 }), 0, 'bis Mitternacht gehört zum selben Tag');
  assert.equal(durationOf(1320, 360, 1), 480);
  assert.equal(durationOf(1140, 0, 0), 300);
  assert.equal(durationOf(600, 540, 0), null);
  assert.equal(durationOf(0, 60, 7), null, 'länger als eine Woche');
  // Ende und Tage ergeben zusammen wieder dieselbe Länge
  for (const w of [night, { start: 0, duration: 15 }, { start: 0, duration: DAY }, { start: 1, duration: DAY }, { start: 0, duration: WEEK }, { start: 700, duration: WEEK }]) assert.equal(durationOf(w.start, (w.start + w.duration) % DAY, endOffset(w)), w.duration);
  const api = { id: 'a', groupId: 'g', days: ['sunday', 'monday'], weekOfMonth: null, start: '22:00', end: '06:00', durationMinutes: 480, timeZone: 'UTC', version: 3 };
  assert.deepEqual(toInput(toDraft(api)), { days: ['monday', 'sunday'], start: '22:00', durationMinutes: 480, weekOfMonth: null, timeZone: 'UTC' });
});

test('Wochenansicht: Stücke über Mitternacht und über das Ende der Woche', () => {
  assert.deepEqual(segments(night).map(s => [s.day, s.from, s.to, s.first, s.last]), [[5, 1320, 1440, true, false], [6, 0, 360, false, true]]);
  assert.deepEqual(segments({ ...night, days: ['sunday'] }).map(s => s.day), [6, 0]);
  assert.equal(segments({ ...night, days: ['monday'], start: 0, duration: WEEK }).length, 7);
});

test('Ziehen: verschieben, über Mitternacht, am Rand, aufziehen', () => {
  assert.deepEqual([shift(night, 1, 0).days, shift(night, 2, 0).days], [['sunday'], ['monday']]);
  const late = shift(night, 0, 180);
  assert.deepEqual([late.days, late.start], [['sunday'], 60]);
  const early = shift({ ...night, days: ['monday', 'friday'], start: 30 }, 0, -60);
  assert.deepEqual([early.days, early.start], [['thursday', 'sunday'], 1410]);
  assert.equal(resize(night, 'end', 60).duration, 540);
  assert.equal(resize(night, 'end', -9999).duration, 15);
  const start = resize(night, 'start', 60);
  assert.deepEqual([start.start, start.duration], [1380, 420], 'das Ende bleibt stehen');
  assert.equal(resize(night, 'start', 9999).duration, 15);
  assert.deepEqual(fromDrag(2 * DAY + 130, 2 * DAY + 290), { days: ['wednesday'], start: 120, duration: 180 });
  assert.deepEqual(fromDrag(2 * DAY + 290, 2 * DAY + 130), fromDrag(2 * DAY + 130, 2 * DAY + 290), 'auch von unten nach oben');
  assert.deepEqual(fromDrag(6 * DAY + 1320, 7 * DAY + 360), { days: ['sunday'], start: 1320, duration: 480 });
  assert.equal(fromDrag(10, 10).duration, 30);
});

test('Änderungen: neu, geändert, entfernt; Unverändertes wird nicht gespeichert', () => {
  const other = { ...night, key: 'b', id: 'b' };
  const fresh = { ...night, key: 'neu', id: undefined };
  const c = changesOf([night, other], [{ ...night, start: 60 }, fresh]);
  assert.deepEqual([c.create.map(w => w.key), c.update.map(w => w.key), c.remove.map(w => w.key)], [['neu'], ['a'], ['b']]);
  const none = changesOf([night], [{ ...night }]);
  assert.equal(none.create.length + none.update.length + none.remove.length, 0);
});

test('Zeitplan passt ins Fenster; Reihenfolge der Tage; Minute der Woche in einer Zeitzone', () => {
  assert.ok(fits([night], null, 3) && fits([night], 'sunday', 5) && fits([night], 'saturday', 22) && fits([], 'monday', 3));
  assert.ok(!fits([night], 'saturday', 3) && !fits([night], 'sunday', 6) && !fits([night], null, 12));
  assert.deepEqual([weekOrder(1), weekOrder(7)], [[0, 1, 2, 3, 4, 5, 6], [6, 0, 1, 2, 3, 4, 5]]);
  assert.equal(weekMinute(new Date('2026-12-30T23:30:00Z'), 'Europe/Berlin'), 3 * DAY + 30);
  assert.deepEqual([dayKind(['monday', 'tuesday', 'wednesday', 'thursday', 'friday']), dayKind(['saturday', 'sunday'])], ['weekdays', 'some']);
});

test('Der Satz unter der Woche in jeder Sprache', () => {
  const file = (lang) => JSON.parse(readFileSync(join(dirname(fileURLToPath(import.meta.url)), '..', '..', 'src', 'Vorrat', 'wwwroot', 'i18n', `groups.${lang}.json`), 'utf8'));
  const en = file('en');
  const early = { ...night, days: ['sunday'], start: 120, duration: 180 };
  const says = (lang, windows) => { setMessages(lang, file(lang), en); return windowsSentence(windows); };
  try {
    assert.equal(says('en', [early]), 'Installations are offered on Sundays from 02:00 to 05:00.');
    assert.equal(says('de', [early]), 'Installationen werden sonntags von 02:00 bis 05:00 Uhr angeboten.');
    assert.equal(says('de', [night, { ...early, days: ['monday', 'wednesday'], duration: 22 * 60 }]), 'Installationen werden angeboten: samstags von 22:00 bis 06:00 Uhr am nächsten Tag; montags und mittwochs von 02:00 bis 24:00 Uhr.');
    assert.equal(says('de', [{ ...early, weekOfMonth: 5 }]), 'Installationen werden am letzten Sonntag im Monat von 02:00 bis 05:00 Uhr angeboten.');
    assert.equal(says('es', [early]), 'Las instalaciones se ofrecen los domingos de 02:00 a 05:00.');
    assert.equal(says('fr', [early]), 'Les installations sont proposées le dimanche de 02:00 à 05:00.');
    for (const lang of LANGUAGES) for (const w of [[], [night], [{ ...night, weekOfMonth: 1 }], [{ ...night, days: ['monday', 'tuesday', 'wednesday', 'thursday', 'friday'] }]]) assert.doesNotMatch(says(lang, w), /[⟦{]/);
  } finally { setMessages('en', en); }
});

test('Adresse des Servers: Ergänzen von Schema und Port, Ablehnen von allem anderen', () => {
  assert.deepEqual(serverAddress(' updates.example '), { url: 'https://updates.example:8531', host: 'updates.example', port: 8531, encrypted: true });
  assert.equal(serverAddress('http://updates.example/').url, 'http://updates.example:8530');
  assert.equal(serverAddress('https://updates.example:443').url, 'https://updates.example:443');
  assert.equal(serverAddress('updates.example:9000').url, 'https://updates.example:9000');
  assert.deepEqual([serverAddress('https://[2001:db8::1]').url, serverAddress('https://[2001:db8::1]').host], ['https://[2001:db8::1]:8531', '2001:db8::1']);
  for (const bad of ['', 'a b', 'ftp://x', 'https://x/pfad', 'https://u:p@x', 'https://x?y', 'https://']) assert.equal(serverAddress(bad), null, bad);
  assert.ok(hostCovered('Updates.Example', ['updates.example']) && hostCovered('a.werk.example', ['*.werk.example']));
  assert.ok(!hostCovered('a.b.werk.example', ['*.werk.example']) && !hostCovered('werk.example', ['*.werk.example']) && !hostCovered('x', []));
});

test('Zeiträume des Nachweises und die Linie', () => {
  const now = new Date(2027, 0, 15);
  assert.deepEqual(rangeOf('thisMonth', now), { from: '2027-01-01', to: '2027-01-15' });
  assert.deepEqual(rangeOf('lastMonth', now), { from: '2026-12-01', to: '2026-12-31' });
  assert.deepEqual(rangeOf('lastQuarter', now), { from: '2026-10-01', to: '2026-12-31' });
  assert.deepEqual(rangeOf('thisQuarter', new Date(2026, 10, 15)), { from: '2026-10-01', to: '2026-11-15' });
  assert.equal(rangeName('2026-12-01', '2026-12-31', now), 'lastMonth');
  assert.equal(rangeName('2026-12-02', '2026-12-31', now), 'custom');
  assert.equal(rangeError('2026-12-02', '2026-12-01').key, 'reports.endBeforeStart');
  assert.equal(rangeError('2026-01-01', '2027-01-01'), null);
  assert.equal(rangeError('2026-01-01', '2027-01-02').key, 'reports.tooLong');
  assert.equal(rangeError('', '2027-01-02').key, 'ui.form.errDate');
  const at = (day, percent) => ({ day, total: { percent } });
  assert.deepEqual(trendPoints([at('2026-12-01', 100), at('2026-12-02', null), at('2026-12-03', 50)], '2026-12-01', '2026-12-05', 100, 40).map(p => [p.x, p.y]), [[0, 0], [50, 20]]);
});
