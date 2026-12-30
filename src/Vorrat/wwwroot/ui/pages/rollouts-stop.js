// SPDX-License-Identifier: MIT
// Angehaltene Verteilung: Ursache in einem Satz, betroffene Rechner, und was sich jetzt tun lässt. Dazu die Rückfragen zu jeder Aktion.

import { t, h, api, button, can, confirm, icon, isAbort, loading, replace, seg, toast, errorNotice } from '../kit.js';
import { failedList, loadFailed } from './updates-failed.js';
import { nextWave } from './rollouts-logic.js';
import { waveName } from './rollouts-plan.js';

/** Warum eine Verteilung steht, mit Zahlen. */
export function stopText(r) {
  const wave = r.waves.find(w => w.wave === r.wave);
  const c = wave?.computers;
  if (r.pausedReason === 'tooManyFailed' && c) return t('rollouts.stop.tooManyFailed', { count: c.failed, max: r.maxFailed, wave: waveName(r.wave) });
  if (r.pausedReason === 'tooFewInstalled' && c) return t('rollouts.stop.tooFewInstalled', { installed: c.installed, computers: c.relevant, percent: r.minInstalledPercent, wave: waveName(r.wave) });
  return t('approvals.rollout.pause.' + (r.pausedReason || 'manual'));
}

/** Aktionen mit ihrer Rückfrage. text(r) sagt in einem Satz, was geschieht. */
const ACTIONS = {
  resume: { icon: 'play', text: (r) => t('rollouts.ask.resume', { wave: waveName(r.wave) }) },
  next: { icon: 'arrowRight', text: (r) => { const n = nextWave(r); return n ? t('rollouts.ask.next', { wave: waveName(n.wave), count: (n.groups || []).length }) : t('rollouts.ask.finish'); } },
  pause: { icon: 'pause', text: () => t('rollouts.ask.pause') },
  cancel: { icon: 'stop', danger: true, text: () => t('rollouts.ask.cancel') },
};

/** Beschriftung: Nach der letzten Welle heißt „nächste Welle“ abschließen. */
export const actionLabel = (r, name) => (name === 'next' && !nextWave(r) ? 'rollouts.do.finish' : 'rollouts.do.' + name);

/**
 * Fragt nach und führt aus.
 * @param {object} r Verteilung
 * @param {'resume'|'next'|'pause'|'cancel'} name
 * @returns {Promise<object|null>} der neue Stand oder null
 */
export async function act(r, name) {
  const a = ACTIONS[name];
  const label = actionLabel(r, name);
  if (!await confirm({ title: t(label) + '?', text: a.text(r), confirmLabel: label, danger: a.danger })) return null;
  try {
    const next = await api.post(`/rollouts/${seg(r.id)}/${name}`, undefined, { version: r.version });
    toast(t('rollouts.did.' + (label.endsWith('finish') ? 'finish' : name)), 'success');
    return next;
  } catch (e) {
    if (!isAbort(e)) toast(e);
    return e?.isConflict ? r : null;
  }
}

/** Knopf zu einer Aktion. */
export const actionButton = (r, name, done, o = {}) => button({ label: actionLabel(r, name), icon: ACTIONS[name].icon, focus: 'do:' + name, ...o, onClick: async () => { const next = await act(r, name); if (next) done(next); } });

/**
 * Fläche für eine angehaltene Verteilung.
 * @param {object} r
 * @param {object} ctx Seitenkontext
 * @param {(next: object) => void} done bekommt den neuen Stand
 */
export function stopPanel(r, ctx, done) {
  const wave = r.waves.find(w => w.wave === r.wave);
  const failing = wave?.computers?.failed > 0;
  const who = h('div', { class: 'stop-who' });
  if (failing && can('computers.view')) {
    replace(who, loading());
    loadFailed(r.updateList.map(u => u.id), { groups: (wave.groups || []).map(g => g.id), signal: ctx.signal })
      .then(d => replace(who, d.items.length ? [h('h3', {}, t('rollouts.stop.computers', { count: d.total })), failedList(d, { withUpdate: r.updateList.length > 1 })] : null))
      .catch(e => { if (!isAbort(e)) replace(who, errorNotice(e)); });
  }
  const choice = (name, extra) => h('li', { class: 'stop-choice' }, icon(ACTIONS[name].icon, { size: 22 }), h('div', {}, h('h4', {}, t(actionLabel(r, name))), h('p', {}, ACTIONS[name].text(r))), actionButton(r, name, done, extra));
  const waits = r.pausedReason === 'tooFewInstalled' ? 'rollouts.stop.waitInstalling' : 'rollouts.stop.wait';
  return h('section', { class: ['card stop', r.pausedReason === 'manual' && 'is-manual'], 'aria-labelledby': 'stop-title' },
    h('div', { class: 'stop-head' }, h('span', { class: 'stop-icon', 'aria-hidden': 'true' }, icon('pause', { size: 26 })),
      h('div', {}, h('h2', { id: 'stop-title', class: 'answer-title' }, t(r.pausedReason === 'manual' ? 'rollouts.stop.titleManual' : 'rollouts.stop.title')), h('p', { class: 'answer-text' }, stopText(r)))),
    who,
    can('updates.approve') ? h('div', { class: 'stop-choices-box' }, h('h3', {}, t('rollouts.stop.choices')), h('ul', { class: 'stop-choices' },
      choice('resume', { kind: 'primary' }), nextWave(r) && r.pausedReason === 'tooFewInstalled' ? choice('next') : null,
      h('li', { class: 'stop-choice' }, icon('clock', { size: 22 }), h('div', {}, h('h4', {}, t('rollouts.stop.waitTitle')), h('p', {}, t(waits))), h('a', { class: 'btn', href: '#/verteilung' }, t('rollouts.stop.leave'))),
      choice('cancel', { kind: 'danger' }))) : h('p', { class: 'muted' }, t('rollouts.stop.noRight')));
}
