// SPDX-License-Identifier: MIT
// Der Weg einer Verteilung von links nach rechts: je Welle ein Knoten mit Ring für den Fortschritt, daran die Gruppen als Stationen, dazwischen die Strecke.
// Auf schmalen Fenstern läuft der Weg von oben nach unten.

import { t, h, svg, fmt, getLanguage, icon } from '../kit.js';
import { groupName, segments } from './updates-common.js';
import { countdown, restParts, waited, waveParts, waveState } from './rollouts-logic.js';
import { waitText, waveName } from './rollouts-plan.js';

const SIZE = 64;
const RADIUS = 28;
const AROUND = 2 * Math.PI * RADIUS;
const SYMBOL = { done: 'check', stopped: 'pause', upcoming: 'clock', skipped: 'block' };

/** Knoten: Ring mit dem Anteil fertiger Rechner, darin Haken, Pause oder Prozent. */
function node(state, percent) {
  const share = state === 'done' ? 1 : state === 'active' || state === 'stopped' ? (percent ?? 0) / 100 : 0;
  return h('span', { class: 'path-node', 'aria-hidden': 'true' },
    svg('svg', { viewBox: `0 0 ${SIZE} ${SIZE}`, width: SIZE, height: SIZE },
      svg('circle', { cx: SIZE / 2, cy: SIZE / 2, r: RADIUS, class: 'path-ring' }),
      share > 0 ? svg('circle', { cx: SIZE / 2, cy: SIZE / 2, r: RADIUS, class: 'path-ring-done', 'stroke-dasharray': `${(AROUND * share).toFixed(1)} ${AROUND.toFixed(1)}`, transform: `rotate(-90 ${SIZE / 2} ${SIZE / 2})` }) : null),
    h('span', { class: 'path-symbol' }, SYMBOL[state] ? icon(SYMBOL[state], { size: 24 }) : h('strong', {}, percent == null ? '…' : fmt.percent(percent / 100))));
}

/** Restzeit in ganzen Wörtern: „2 Tage 4 Stunden“. */
const restText = (rest) => restParts(rest).map(([unit, n]) => new Intl.NumberFormat(getLanguage(), { style: 'unit', unit, unitDisplay: 'long' }).format(n)).join(' ');

/** Wann es weitergeht, als Satz mit Restzeit. */
function whenNext(rollout, wave, last, now) {
  const rest = countdown(wave.waitUntil, now);
  if (!rest) return h('p', { class: 'path-when' }, icon('clock', { size: 16 }), h('span', {}, t('rollouts.path.waitOpen')));
  if (rest.over) return h('p', { class: 'path-when' }, icon('clock', { size: 16 }), h('span', {}, t(last ? 'rollouts.path.soonDone' : wave.automatic ? 'rollouts.path.soon' : 'rollouts.path.yours')));
  return h('div', { class: 'path-count' },
    h('span', { class: 'path-count-label' }, t(last ? 'rollouts.path.doneIn' : wave.automatic ? 'rollouts.path.nextIn' : 'rollouts.path.askIn')),
    h('strong', { class: 'path-count-rest', title: fmt.dateTime(wave.waitUntil) }, restText(rest)),
    h('span', { class: 'path-count-bar', 'aria-hidden': 'true' }, h('i', { style: { width: waited(wave.waitUntil, wave.waitHours, now).toFixed(1) + '%' } })));
}

function waveBody(rollout, wave, state, last, now) {
  const c = wave.computers;
  const groups = wave.groups || [];
  const texts = { installed: 'rollouts.path.installed', open: 'rollouts.path.open', failed: 'rollouts.path.failed' };
  const parts = waveParts(c).map(p => ({ ...p, text: t(texts[p.id], { count: p.value }) }));
  return h('div', { class: 'path-body' },
    h('h3', {}, waveName(wave.wave)),
    h('p', { class: ['path-state', state === 'stopped' && 'is-critical'] }, state === 'done' ? t('rollouts.path.done', { date: fmt.date(wave.finishedAt || rollout.finishedAt) }) : state === 'upcoming' ? t('rollouts.path.upcoming') : t('rollouts.path.' + state)),
    c && c.relevant ? h('div', { class: 'path-progress' }, segments(parts, { label: waveName(wave.wave) }),
      h('p', { class: 'small' }, h('strong', {}, t('rollouts.path.of', { installed: c.installed, count: c.relevant })), c.failed ? h('span', { class: 'text-critical' }, ' · ' + t('rollouts.path.failed', { count: c.failed })) : null)) : null,
    state === 'active' && rollout.state === 'running' ? whenNext(rollout, wave, last, now) : null,
    state === 'upcoming' && !last ? h('p', { class: 'small muted' }, t(wave.automatic ? 'rollouts.path.planAuto' : 'rollouts.path.planAsk', { wait: waitText(wave.waitHours) })) : null,
    groups.length ? h('ul', { class: 'path-stations', 'aria-label': t('rollouts.path.stations') }, groups.map(g => h('li', {}, groupName(g)))) : null);
}

/**
 * Weg einer Verteilung.
 * @param {object} rollout Einzelheiten aus GET /rollouts/{id}
 * @param {number} [now]
 */
export function rolloutPath(rollout, now = Date.now()) {
  return h('ol', { class: ['path', 'path-' + rollout.waves.length], 'aria-label': t('rollouts.path.label') }, rollout.waves.map((wave, i) => {
    const state = waveState(rollout, wave);
    return h('li', { class: ['path-wave', 'is-' + state], 'aria-current': rollout.wave === wave.wave && state !== 'done' ? 'step' : undefined },
      node(state, wave.computers?.percent), waveBody(rollout, wave, state, i === rollout.waves.length - 1, now));
  }));
}

/** Kurzform für Listen: drei Punkte mit Strichen. */
export function miniPath(rollout) {
  const states = rollout.waves.map(w => [w, waveState(rollout, w)]);
  return h('span', { class: 'mini-path', role: 'img', 'aria-label': states.map(([w, s]) => waveName(w.wave) + ': ' + t('rollouts.state.' + s)).join(', ') }, states.map(([, s]) => h('span', { class: 'mini-node is-' + s }, SYMBOL[s] ? icon(SYMBOL[s], { size: 11 }) : null)));
}
