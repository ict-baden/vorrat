// SPDX-License-Identifier: MIT
// Plan einer Verteilung als Formularfeld: die Wellen nebeneinander mit ihren Gruppen, Wartezeiten und dem, was die Verteilung anhält.
// Benutzt vom Dialog „Freigeben“, vom Assistenten und von den Regeln.

import { t, h, fmt, icon, replace, uniqueId } from '../kit.js';
import { computersText, groupName } from './updates-common.js';
import { WAVES, defaultPlan, hoursOf, lanes, planHours, waitOf } from './rollouts-logic.js';

/** Name einer Welle. */
export const waveName = (wave) => (wave ? t('rollouts.wave.' + wave) : t('rollouts.wave.none'));

/** Wartezeit in Worten: „3 Tage“. */
export function waitText(hours) {
  const w = waitOf(hours);
  return t('rollouts.wait.' + w.unit, { count: w.value });
}

/** Grenzen, die auch der Server prüft. */
const MAX_HOURS = 24 * 90;
const LIMITS = { minInstalledPercent: [0, 100], maxFailed: [0, 100_000], deadlineDays: [0, 365] };

const whole = (input) => (input.value.trim() === '' ? null : Number(input.value));
const inside = (v, [min, max]) => Number.isInteger(v) && v >= min && v <= max;

/**
 * Feld für form(): { type: 'custom', control: planControl(groups), validate: planError }.
 * @param {object[]} groups aus GET /computer-groups; leer: ohne Angaben zu den Gruppen
 */
export const planControl = (groups) => ({ value, changed }) => {
  const plan = value || defaultPlan();
  const byWave = lanes(groups);
  const root = /** @type {any} */ (h('div', { class: 'plan' }));
  const waves = new Map();

  function number(value, [min, max], label, o = {}) {
    const input = /** @type {HTMLInputElement} */ (h('input', { type: 'number', class: 'input input-num', min, max, step: 1, value: value ?? '', placeholder: o.placeholder, 'aria-label': label, inputmode: 'numeric' }));
    input.addEventListener('input', () => { input.toggleAttribute('aria-invalid', input.value.trim() === '' ? !o.optional || input.validity.badInput : !inside(Number(input.value), [min, max])); changed(); });
    return input;
  }

  const row = h('ol', { class: 'plan-waves' }, WAVES.map((wave, i) => {
    const set = plan.waves.find(w => w.wave === wave) || { wave, automatic: true, waitHours: 72 };
    const members = byWave.get(wave);
    const used = !groups.length || members.length > 0;
    const last = i === WAVES.length - 1;
    const wait = waitOf(set.waitHours);
    const amount = number(wait.value, [0, MAX_HOURS], t('rollouts.plan.waitOf', { wave: waveName(wave) }));
    const unit = h('select', { class: 'input', 'aria-label': t('rollouts.plan.unit'), onchange: changed }, ['days', 'hours'].map(u => h('option', { value: u, selected: u === wait.unit }, t('rollouts.plan.' + u))));
    const auto = h('select', { class: 'input', 'aria-label': t('rollouts.plan.goOn'), onchange: changed }, [['true', 'auto'], ['false', 'ask']].map(([v, k]) => h('option', { value: v, selected: String(set.automatic) === v }, t('rollouts.plan.' + k))));
    waves.set(wave, { amount, unit, auto });
    return h('li', { class: ['plan-wave', !used && 'is-unused'] },
      h('span', { class: 'plan-node', 'aria-hidden': 'true' }, String(i + 1)),
      h('div', { class: 'plan-card' },
        h('h4', {}, waveName(wave)),
        groups.length ? h('p', { class: 'small muted' }, used ? members.map(groupName).join(', ') + ' · ' + computersText(members.reduce((a, g) => a + g.computers, 0)) : t('rollouts.plan.unused')) : null,
        h('div', { class: 'plan-wait', hidden: !used },
          h('span', { class: 'field-label' }, t(last ? 'rollouts.plan.doneAfter' : 'rollouts.plan.waitAfter')), h('div', { class: 'plan-wait-row' }, amount, unit), last ? null : auto)));
  }));

  const percent = number(plan.minInstalledPercent, LIMITS.minInstalledPercent, t('rollouts.plan.percent'));
  const failed = number(plan.maxFailed, LIMITS.maxFailed, t('rollouts.plan.failed'));
  const deadline = number(plan.deadlineDays, LIMITS.deadlineDays, t('rollouts.plan.deadline'), { optional: true, placeholder: t('rollouts.plan.noDeadline') });
  const rule = (ic, key, input, unit) => {
    const id = uniqueId('plan');
    input.setAttribute('aria-describedby', id);
    return h('div', { class: 'plan-rule' }, icon(ic, { size: 18 }), h('div', {}, h('span', { class: 'field-label' }, t('rollouts.plan.' + key)), h('span', { class: 'field-help', id }, t(`rollouts.plan.${key}Help`))), h('div', { class: 'input-unit' }, input, unit ? h('span', { class: 'field-unit' }, unit) : null));
  };
  const gist = h('span', {});
  /** Was gilt, ohne aufzuklappen; Unvollständiges fehlt einfach. */
  function sum() {
    const [p, f, d] = [whole(percent), whole(failed), whole(deadline)];
    gist.textContent = ' ' + [p != null && t('rollouts.plan.gistPercent', { percent: p }), f != null && t('rollouts.plan.gistFailed', { count: f }), d != null && t('rollouts.plan.gistDeadline', { count: d })].filter(Boolean).join(', ');
  }
  const more = h('details', { class: 'plan-more' }, h('summary', {}, h('strong', {}, t('rollouts.plan.more')), gist),
    h('div', { class: 'plan-rules' }, rule('chart', 'percent', percent, '%'), rule('pause', 'failed', failed, t('rollouts.plan.computers')), rule('clock', 'deadline', deadline, t('rollouts.plan.days'))));
  more.addEventListener('input', sum);
  sum();
  replace(root, row, more);

  root.getValue = () => ({
    waves: WAVES.map(wave => { const w = waves.get(wave); return { wave, automatic: w.auto.value === 'true', waitHours: whole(w.amount) == null ? null : hoursOf(whole(w.amount), w.unit.value) }; }),
    minInstalledPercent: whole(percent), maxFailed: whole(failed), deadlineDays: whole(deadline),
  });
  root.setValue = (v) => {
    const next = v || defaultPlan();
    for (const w of next.waves) {
      const f = waves.get(w.wave);
      const wait = waitOf(w.waitHours ?? 72);
      [f.amount.value, f.unit.value, f.auto.value] = [String(wait.value), wait.unit, String(w.automatic)];
    }
    [percent.value, failed.value, deadline.value] = [next.minInstalledPercent, next.maxFailed, next.deadlineDays ?? ''].map(String);
    sum();
  };
  return root;
};

/** Prüft einen Plan: null oder { key, args } für das Feld. */
export function planError(plan) {
  if (plan.waves.some(w => !inside(w.waitHours, [0, MAX_HOURS]))) return { key: 'rollouts.plan.errWait', args: { max: MAX_HOURS / 24 } };
  if (!inside(plan.minInstalledPercent, LIMITS.minInstalledPercent)) return { key: 'rollouts.plan.errPercent' };
  if (!inside(plan.maxFailed, LIMITS.maxFailed)) return { key: 'rollouts.plan.errFailed' };
  if (plan.deadlineDays != null && !inside(plan.deadlineDays, LIMITS.deadlineDays)) return { key: 'rollouts.plan.errDeadline', args: { max: LIMITS.deadlineDays[1] } };
  return null;
}

/** Plan in einem Satz, für Zusammenfassungen und Regeln: „Test → 3 Tage → Pilot → 3 Tage → Produktion“. */
export function planLine(plan, waves = WAVES) {
  const list = plan.waves.filter(w => waves.includes(w.wave));
  return h('span', { class: 'plan-line' }, list.map((w, i) => [h('strong', {}, waveName(w.wave)), i < list.length - 1 ? h('span', { class: 'muted' }, icon('arrowRight', { size: 13 }), w.automatic ? waitText(w.waitHours) : t('rollouts.plan.askShort', { wait: waitText(w.waitHours) }), icon('arrowRight', { size: 13 })) : null]));
}

/** Tag, an dem die letzte Welle frühestens beginnt, wenn alles glattgeht. */
export function lastWaveStart(plan, waves, now = Date.now()) {
  const list = plan.waves.filter(w => waves.includes(w.wave));
  return fmt.date(now + planHours({ waves: list.slice(0, -1) }, waves) * 3_600_000);
}
