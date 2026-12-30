// SPDX-License-Identifier: MIT
// Tests für die reinen Hilfen von Übersicht, Updates, Verteilung und Regeln (ui/pages/*-logic.js, rules-text.js).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { QUICK, articleUrl, decisionOf, downloadSize, endOfDay, isKnown, mergeQuery, needCount, newestOf, parts, quickOf, splitForApproval } from '../../src/Vorrat/wwwroot/ui/pages/updates-logic.js';
import { countdown, defaultPlan, hoursOf, laneBeside, lanes, nextWave, planHours, restParts, startedIn, waitOf, waited, waveState } from '../../src/Vorrat/wwwroot/ui/pages/rollouts-logic.js';
import { attention, firstSteps, isFirstRun, nextWindows, trendPoints, verdict } from '../../src/Vorrat/wwwroot/ui/pages/overview-logic.js';
import { definitionOf, isTooWide, valuesOf } from '../../src/Vorrat/wwwroot/ui/pages/rules-text.js';

const NOW = Date.UTC(2026, 11, 30, 12);

test('Schnellfilter: Ersetztes nur dort, wo es hingehört; unbekannte Kennung gilt als „alle aktuellen“', () => {
  for (const id of ['current', 'new', 'needed', 'critical', 'undecided']) assert.equal(quickOf(id).query(NOW)['filter.superseded'], 'false', id);
  assert.equal(quickOf('superseded').query()['filter.superseded'], 'true');
  assert.equal(quickOf('new').query(NOW)['filter.importedAt'], '>=2026-11-30T12:00:00.000Z');
  assert.equal(quickOf('quatsch'), QUICK[0]);
});

test('Schnellfilter und eigener Filter auf demselben Feld gelten beide', () => {
  assert.deepEqual(mergeQuery({ 'filter.severity': 'important', q: 'edge' }, { 'filter.severity': 'critical', limit: 1 }), { 'filter.severity': ['important', 'critical'], q: 'edge', limit: 1 });
});

test('Zählung: wem es fehlt, wer noch nichts gemeldet hat, was der Balken zeigt', () => {
  const counts = { needed: 5, downloaded: 1, installedPendingRestart: 2, installed: 9, failed: 1, notApplicable: 4, unknown: 3 };
  assert.equal(needCount(counts), 9);
  assert.equal(needCount(null), 0);
  assert.equal(isKnown({ unknown: 120 }), false);
  assert.equal(isKnown({ notApplicable: 1, unknown: 9 }), true);
  assert.deepEqual(parts(counts).map(p => p.value), [9, 8, 1, 3]);
});

test('Größe zum Laden: was schon da ist, zählt nicht; ohne Angaben zählt alles', () => {
  assert.deepEqual(downloadSize([{ size: 10, content: { readyBytes: 4, totalBytes: 10 } }, { size: 5, content: { readyBytes: 5, totalBytes: 5 } }, { size: 7, content: null }]), { total: 22, open: 13 });
});

test('Entscheidung: Ablehnung geht vor, zurückgezogen vor freigegeben', () => {
  assert.equal(decisionOf({ summary: 'declined' }, { expired: true }).id, 'declined');
  assert.equal(decisionOf({ summary: 'approved' }, { expired: true }).id, 'withdrawn');
  assert.equal(decisionOf({ summary: 'undecided' }, { deployable: false }).id, 'unusable');
  assert.equal(decisionOf({ summary: 'partlyApproved' }).id, 'partly');
  assert.equal(decisionOf(null), null);
  const split = splitForApproval([{ id: 1, deployable: true, approvals: { summary: 'undecided' } }, { id: 2, deployable: true, approvals: { summary: 'declined' } }, { id: 3, deployable: false }]);
  assert.deepEqual([split.ready, split.declined, split.unusable].map(x => x.map(u => u.id)), [[1], [2], [3]]);
});

test('Nachfolger, Adresse des Artikels, Ende eines Tages', () => {
  const refs = [{ id: 'a', title: '2026-10 X' }, { id: 'b', title: '2026-12 X', expired: true }, { id: 'c', title: '2026-11 X' }];
  assert.equal(newestOf(refs).id, 'c');
  assert.equal(newestOf([refs[1]]).id, 'b');
  assert.equal(newestOf([]), null);
  assert.equal(articleUrl({ kb: '5990200' }), 'https://support.microsoft.com/help/5990200');
  assert.equal(articleUrl({ kb: '1', moreInfoUrl: 'https://example.com' }), 'https://example.com');
  assert.equal(articleUrl({}), null);
  const d = new Date(endOfDay('2026-12-31'));
  assert.deepEqual([d.getDate(), d.getHours(), d.getMinutes()], [31, 23, 59]);
});

test('Wellen: Zustand je nach Verteilung', () => {
  const done = { wave: 'test', startedAt: 'x', finishedAt: 'y' };
  const now = { wave: 'pilot', startedAt: 'x', finishedAt: null };
  const later = { wave: 'production', startedAt: null, finishedAt: null };
  const r = (state) => ({ state, wave: 'pilot', waves: [done, now, later] });
  const states = (state) => r(state).waves.map(w => waveState(r(state), w));
  assert.deepEqual(states('running'), ['done', 'active', 'upcoming']);
  assert.deepEqual(states('paused'), ['done', 'stopped', 'upcoming']);
  assert.deepEqual(states('cancelled'), ['done', 'skipped', 'skipped']);
  assert.equal(waveState({ state: 'finished', wave: 'production' }, { wave: 'production', startedAt: 'x' }), 'done');
  assert.equal(nextWave(r('running')).wave, 'production');
  assert.equal(nextWave({ ...r('running'), wave: 'production' }), null);
});

test('Restzeit: die zwei größten Teile, und nach dem Fortsetzen beginnt der Balken neu', () => {
  assert.deepEqual(restParts(countdown(NOW + 52 * 3_600_000 + 60_000, NOW)), [['day', 2], ['hour', 4]]);
  assert.deepEqual(restParts(countdown(NOW + 3 * 86_400_000, NOW)), [['day', 3]]);
  assert.deepEqual(restParts(countdown(NOW + 30_000, NOW)), [['minute', 1]]);
  assert.equal(countdown(NOW - 1, NOW).over, true);
  assert.equal(countdown(null), null);
  assert.equal(countdown('kein Datum'), null);
  assert.equal(waited(NOW + 36 * 3_600_000, 72, NOW), 50);
  assert.equal(waited(NOW + 90 * 3_600_000, 72, NOW), 0);
  assert.equal(waited(NOW, 0, NOW), 100);
});

test('Plan: Tage und Stunden, früheste Dauer nur über Wellen mit Gruppen', () => {
  assert.deepEqual([waitOf(72), waitOf(36), waitOf(0)], [{ value: 3, unit: 'days' }, { value: 36, unit: 'hours' }, { value: 0, unit: 'days' }]);
  assert.deepEqual([hoursOf(3, 'days'), hoursOf(5, 'hours')], [72, 5]);
  assert.equal(planHours(defaultPlan(), ['test', 'production']), 144);
});

test('Tafel: Gruppen in ihrer Reihenfolge, Nachbarfelder, begonnene Wellen', () => {
  const map = lanes([{ id: 'b', wave: 'test', position: 2 }, { id: 'a', wave: 'test', position: 1 }, { id: 'n', wave: null, position: 3 }]);
  assert.deepEqual([...map].map(([k, v]) => [k, v.map(g => g.id)]), [[null, ['n']], ['test', ['a', 'b']], ['pilot', []], ['production', []]]);
  assert.deepEqual([laneBeside(null, -1), laneBeside(null, 1), laneBeside('pilot', 1), laneBeside('production', 1)], [null, 'test', 'production', 'production']);
  const r = { state: 'paused', waves: [{ wave: 'test', startedAt: 'x' }, { wave: 'pilot', startedAt: null }] };
  assert.deepEqual([startedIn([r], 'test').length, startedIn([r], 'pilot').length, startedIn([{ ...r, state: 'finished' }], 'test').length, startedIn([r], null).length], [1, 0, 0, 0]);
});

const status = (over = {}, attentionOver = {}) => ({
  total: { computers: 120, current: 102, behind: 9, failed: 5, silent: 4, percent: 85, ...over },
  groups: [{ group: { id: 'g' }, approved: 20, counts: {} }], attention: { updatesToDecide: 3, rolloutsPaused: 1, computersUnassigned: 2, ...attentionOver },
});

test('Übersicht: Urteil und erster Start', () => {
  assert.deepEqual([{ computers: 0 }, { computers: 5, current: 5, percent: 100 }, { computers: 10, current: 8, percent: 80 }, { computers: 10, current: 6, percent: 60 }, { computers: 10, current: 1, percent: 10 }].map(verdict), ['none', 'all', 'most', 'some', 'few']);
  assert.equal(isFirstRun(status()), false);
  assert.equal(isFirstRun(status({ computers: 0 })), true);
  assert.equal(isFirstRun({ ...status(), groups: [{ approved: 0 }] }), true, 'ohne Freigabe sagt der Anteil nichts');
  const steps = firstSteps({ status: { ...status({ computers: 0 }), groups: [{ approved: 0 }] }, sync: { mode: 'offline' }, updates: 12 });
  assert.deepEqual(steps.map(s => [s.id, s.done, s.now]), [['fetch', true, false], ['connect', false, true], ['approve', false, false]]);
  assert.equal(steps[0].offline, true);
});

test('Übersicht: das Dringendste zuerst, Fehlendes ohne Recht stört nicht', () => {
  const paused = [{ id: 'r', name: 'Dezember', state: 'paused', pausedReason: 'tooManyFailed', wave: 'pilot', maxFailed: 2, waves: [{ wave: 'pilot', computers: { failed: 3, installed: 11, relevant: 14 } }] }];
  const space = { freeBytes: 100, openBytes: 0, reservedBytes: 20 };
  const list = attention({ status: status(), paused, failed: [{ name: 'A' }, { name: 'B' }, { name: 'C' }, { name: 'D' }], critical: 1, content: { activity: 'offline', space }, sync: { mode: 'online', configured: true, lastSuccessAt: new Date(NOW - 5 * 86_400_000).toISOString() } }, NOW);
  assert.deepEqual(list.map(a => a.id), ['paused.tooManyFailed', 'failed', 'critical', 'fetch.late', 'silent', 'unassigned']);
  assert.deepEqual([list[1].args.names, list[1].args.more, list[2].args.rest], [['A', 'B', 'C'], 2, 2]);
  assert.deepEqual(attention({ status: status({ failed: 0, silent: 0 }, { updatesToDecide: 0, computersUnassigned: 0 }), paused: [], failed: [], critical: null, content: null, sync: null }, NOW), []);
  const tight = (content) => attention({ status: status({ failed: 0, silent: 0 }, { updatesToDecide: 0, computersUnassigned: 0 }), content }, NOW).map(a => a.id);
  assert.deepEqual(tight({ activity: 'loading', space: { ...space, openBytes: 90 } }), ['disk.tight']);
  assert.deepEqual(tight({ activity: 'diskFull', space: { ...space, openBytes: 90 } }), ['disk.diskFull']);
});

test('Wartungsfenster: jetzt offene und nächste, ohne Fenster jederzeit oder gesperrt', () => {
  const at = (h) => new Date(NOW + h * 3_600_000).toISOString();
  const w = [{}];
  const m = { groups: [
    { group: { id: 'late' }, windows: w, open: false, openings: [{ start: at(30), end: at(32) }] }, { group: { id: 'now' }, windows: w, open: true, openings: [{ start: at(-1), end: at(1) }] },
    { group: { id: 'free' }, windows: [], open: true, openings: [] }, { group: { id: 'shut' }, windows: [], open: false, nextAt: at(9), openings: [] }, { group: { id: 'none' }, windows: w, open: false, openings: [] }] };
  const r = nextWindows(m, NOW);
  assert.deepEqual(r.rows.map(x => [x.group.id, x.open]), [['now', true], ['late', false]]);
  assert.deepEqual([r.always.map(g => g.id), r.blocked.map(b => b.group.id)], [['free'], ['shut']]);
});

test('Verlauf: Tage ohne Aufzeichnung bleiben Lücken', () => {
  const day = (d, percent) => ({ day: d, total: { percent, current: 1, computers: 2 } });
  assert.deepEqual(trendPoints([day('2026-02-27', 50), day('2026-03-02', 60)]).map(p => [p.day, p.percent]), [['2026-02-27', 50], ['2026-02-28', null], ['2026-03-01', null], ['2026-03-02', 60]]);
});

test('Regel: Formular und API passen zueinander, zu weite Regeln fallen auf', () => {
  const plan = defaultPlan();
  const rule = { name: 'Edge', enabled: true, definition: { products: ['p'], classifications: [], severities: ['critical'], action: 'rollout', allGroups: false, groupIds: [], deadlineDays: null, rollout: plan } };
  assert.deepEqual(definitionOf(valuesOf(rule)), rule.definition);
  const direct = { ...rule.definition, action: 'approve', groupIds: ['g'], deadlineDays: 5, rollout: null };
  assert.deepEqual(definitionOf(valuesOf({ ...rule, definition: direct })), direct);
  assert.deepEqual(definitionOf({ action: 'all', classifications: ['c'], groupIds: ['alt'] }).groupIds, [], 'nicht mehr gewählte Gruppen gehen nicht mit');
  assert.equal(isTooWide(rule.definition), false);
  assert.equal(isTooWide({ products: [], classifications: [] }), true);
});
