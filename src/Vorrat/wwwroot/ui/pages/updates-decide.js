// SPDX-License-Identifier: MIT
// Dialoge zu einem oder mehreren Updates: freigeben (sofort oder in Wellen), ablehnen, Entscheidung zurücknehmen.
// Jeder sagt vorher in Sätzen, was geschieht.

import { t, h, api, can, dialog, fmt, form, icon, isAbort, notice, replace, seg, toast } from '../kit.js';
import { downloadSize, endOfDay, isKnown, needCount, splitForApproval } from './updates-logic.js';
import { computersText, groupName, updateNames } from './updates-common.js';
import { WAVES, UNASSIGNED } from './rollouts-logic.js';
import { lastWaveStart, planControl, planError, waveName } from './rollouts-plan.js';

const optional = (path) => api.get(path).catch((e) => { if (isAbort(e)) throw e; return null; });

/** Was die Dialoge wissen müssen: Gruppen, freier Platz und bei einem einzelnen Update, wer es braucht. */
async function background(items) {
  const ids = items.map(u => u.id);
  const [groups, content, single, rollouts] = await Promise.all([
    can('computers.view') ? api.get('/computer-groups').then(r => r.items) : null,
    optional('/content'),
    items.length === 1 ? optional('/updates/' + seg(items[0].id)) : null,
    // Eine lange Auswahl passt nicht in die Adresse; dann meldet es der Server beim Beginnen.
    ids.length <= 40 ? optional('/rollouts?' + new URLSearchParams({ 'filter.state': 'running,paused', 'filter.update': ids.join(','), limit: '20' })) : null,
  ]);
  return { rollouts: rollouts?.items || [], groups: groups || (single?.approvals?.groups || []).map(g => ({ id: g.groupId, name: g.groupName, nameKey: g.groupNameKey, wave: null, computers: 0, position: 0 })), content, single };
}

/** Zeile „Das passiert“ mit Symbol. */
const fact = (ic, text, tone) => h('li', { class: tone && 'is-' + tone }, icon(ic, { size: 17 }), h('span', {}, text));

/** Sätze zum Laden der Dateien und zum Platz. */
export function sizeFacts(items, content) {
  const { total, open } = downloadSize(items);
  const free = content ? content.space.freeBytes - content.space.reservedBytes - content.space.openBytes : null;
  return [
    !open ? fact('check', t('updates.size.here', { size: fmt.bytes(total) })) : fact('download', t('updates.size.load', { size: fmt.bytes(open) })),
    open && free != null && open > free ? fact('alert', t('updates.size.tight', { size: fmt.bytes(open), free: fmt.bytes(Math.max(0, free)) }), 'warning') : null,
  ];
}

/** Wie viele Rechner einer Gruppe das Update brauchen, als Zusatz in der Auswahl. */
function groupHelp(g, single) {
  const counts = single?.computers?.groups?.find(x => x.groupId === g.id)?.counts;
  const approved = single?.approvals?.groups?.find(x => x.groupId === g.id)?.action === 'install';
  const need = !counts || !isKnown(counts) ? computersText(g.computers) : t('updates.approve.groupNeed', { count: needCount(counts), all: g.computers });
  return [need, approved && t('updates.approve.groupHas')].filter(Boolean).join(' · ');
}

/**
 * Gibt Updates frei, nach Rückfrage im Dialog.
 * @param {object[]} rows Updates aus Liste oder Einzelansicht
 * @returns {Promise<object|null>} die Antwort des Servers oder null bei Abbruch
 */
export async function approve(rows) {
  const { ready, declined, unusable } = splitForApproval(rows);
  if (!ready.length) {
    await dialog({ title: t('updates.approve.nothing'), icon: 'info', size: 'small', body: h('p', { class: 'dlg-text' }, t(declined.length ? 'updates.approve.nothingDeclined' : 'updates.approve.nothingUsable')) }).closed;
    return null;
  }
  let known;
  try { known = await background(ready); } catch (e) { if (!isAbort(e)) toast(e); return null; }
  const { groups, content, single, rollouts } = known;
  const ids = ready.map(u => u.id);
  // was schon verteilt wird, lässt sich nicht noch einmal in Wellen verteilen
  const waves = rollouts.length ? [] : WAVES.filter(w => groups.some(g => g.wave === w));
  const facts = h('ul', { class: 'facts' });
  const eula = h('label', { class: 'check-row eula-row', hidden: !single?.hasEula }, h('input', { type: 'checkbox', class: 'check' }), h('span', {}, t('updates.approve.eula')));
  const accepted = () => /** @type {HTMLInputElement} */ (eula.firstElementChild).checked;
  const isWaves = (v) => v.way === 'waves';
  const f = form({
    values: { way: waves.length > 1 ? 'waves' : 'now', groups: [], name: ready.length === 1 ? '' : t('updates.approve.nameDefault', { month: fmt.month(Date.now()) }) },
    onChange: () => summary(),
    fields: [
      waves.length ? { name: 'way', type: 'radio', cards: true, label: 'updates.approve.way', wide: true, options: [
        { value: 'waves', label: 'updates.approve.waves', help: 'updates.approve.wavesHelp', icon: 'rollout' },
        { value: 'now', label: 'updates.approve.now', help: 'updates.approve.nowHelp', icon: 'check' },
      ] } : null,
      { name: 'groups', type: 'multi', label: 'updates.approve.groups', wide: true, visibleIf: v => !isWaves(v), options: groups.map(g => ({ value: g.id, text: groupName(g), helpText: groupHelp(g, single) })) },
      { name: 'plan', type: 'custom', label: 'updates.approve.plan', wide: true, visibleIf: isWaves, control: planControl(groups), validate: planError },
      { name: 'name', type: 'text', label: 'updates.approve.name', help: 'updates.approve.nameHelp', wide: true, optional: ready.length === 1, maxLength: 200, visibleIf: isWaves },
      { name: 'deadline', type: 'date', label: 'updates.approve.deadline', help: 'updates.approve.deadlineHelp', optional: true, visibleIf: v => !isWaves(v), validate: d => (d && endOfDay(d) <= new Date().toISOString() ? { key: 'common.notInFuture' } : null) },
      { name: 'comment', type: 'textarea', label: 'updates.comment', help: 'updates.commentHelp', optional: true, rows: 2, maxLength: 1000, wide: true, visibleIf: v => !isWaves(v) },
    ].filter(Boolean),
  });
  const current = () => ({ way: 'now', ...f.raw() });

  function summary() {
    const v = current();
    let who;
    if (isWaves(v)) {
      const plan = v.plan;
      const first = groups.filter(g => g.wave === waves[0]);
      who = [fact('play', t('updates.approve.factFirst', { wave: waveName(waves[0]), groups: fmt.list(first.map(groupName)), count: first.reduce((a, g) => a + g.computers, 0) })),
        waves.length > 1 && !planError(plan) ? fact('calendar', t(plan.waves.some(w => waves.slice(0, -1).includes(w.wave) && !w.automatic) ? 'updates.approve.factAsk' : 'updates.approve.factLater', { wave: waveName(waves.at(-1)), date: lastWaveStart(plan, waves) })) : null];
    } else {
      const chosen = groups.filter(g => v.groups.includes(g.id));
      who = [chosen.length ? fact('monitor', t('updates.approve.factGroups', { groups: chosen.length > 3 ? t('updates.approve.groupCount', { count: chosen.length }) : fmt.list(chosen.map(groupName)), count: chosen.reduce((a, g) => a + g.computers, 0) })) : fact('info', t('updates.approve.factNone')),
        chosen.length ? fact('clock', t('updates.approve.factWindow')) : null];
    }
    const go = ctrl?.el.querySelector('button[type=submit] .btn-label');
    if (go) go.textContent = t(isWaves(v) ? 'updates.approve.startRollout' : 'updates.approve');
    replace(facts, who, sizeFacts(ready, content));
  }

  let ctrl = null;
  const all = h('div', { class: 'row group-tools' }, ['all', 'none'].map(k => h('button', { type: 'button', class: 'btn-link small', onclick: () => { f.setValues({ groups: k === 'all' ? groups.filter(g => g.id !== UNASSIGNED).map(g => g.id) : [] }); summary(); } }, t('updates.approve.' + k))));
  f.input('groups')?.before(all);
  ctrl = dialog({
    title: t('updates.approve.title', { count: ready.length }), icon: 'check', size: 'wide', className: 'dlg-approve', isDirty: () => f.isDirty(),
    body: h('div', { class: 'stack' }, updateNames(ready),
      declined.length || unusable.length ? notice('info', t('updates.approve.leftOut', { count: declined.length + unusable.length })) : null,
      ready.some(u => u.superseded) ? notice('warning', t('updates.approve.superseded', { count: ready.filter(u => u.superseded).length })) : null,
      rollouts.length ? notice('info', t('updates.approve.inRollout', { names: fmt.list(rollouts.map(r => r.name)) })) : null,
      f, eula, h('section', { class: 'facts-box', 'aria-live': 'polite' }, h('h3', {}, t('updates.whatHappens')), facts)),
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'updates.approve', icon: 'check', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      const acceptEula = accepted();
      try {
        if (isWaves(current())) {
          const r = await api.post('/rollouts', { name: v.values.name || undefined, updateIds: ids, acceptEula, plan: v.values.plan });
          toast(t('updates.approve.started', { name: r.name }), 'success', { action: { label: 'updates.show', onClick: () => { location.hash = '#/verteilung/' + seg(r.id); } } });
          return r;
        }
        const r = await api.post('/approvals', { updateIds: ids, groupIds: v.values.groups, deadline: v.values.deadline ? endOfDay(v.values.deadline) : null, comment: v.values.comment, acceptEula });
        toast(t('updates.approve.done', { count: ids.length }), 'success');
        return r;
      } catch (e) {
        // erst der Server weiß bei mehreren Updates, ob Lizenzbedingungen dabei sind
        if (e.key === 'approvals.eulaRequired') { eula.hidden = false; eula.querySelector('input').focus(); }
        f.setErrors(e);
        throw e;
      }
    } }],
  });
  summary();
  return await ctrl.closed || null;
}

const commentField = { name: 'comment', type: 'textarea', label: 'updates.comment', help: 'updates.commentHelp', optional: true, rows: 2, maxLength: 1000 };

/** Gemeinsamer Aufbau von Ablehnen und Zurücknehmen. */
async function decide(rows, o) {
  const f = form({ fields: [commentField] });
  return await dialog({
    title: t(o.title, { count: rows.length }), icon: o.icon, body: h('div', { class: 'stack' }, updateNames(rows), h('ul', { class: 'facts' }, o.facts.map(([ic, key]) => fact(ic, t(key, { count: rows.length })))), f),
    actions: [{ label: 'ui.common.cancel', value: null }, { label: o.label, icon: o.icon, kind: o.kind, submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      const r = await api.post(o.path, { updateIds: rows.map(u => u.id), comment: v.values.comment });
      toast(t(o.done, { count: rows.length }), 'success');
      return r;
    } }],
  }).closed || null;
}

/** Lehnt Updates für alle Gruppen ab. */
export const decline = (rows) => {
  const open = rows.filter(u => u.approvals?.summary !== 'declined');
  const approved = open.some(u => u.approvals?.approvedGroups);
  return decide(open, {
    title: 'updates.decline.title', label: 'updates.decline', icon: 'block', kind: 'danger', path: '/approvals/decline', done: 'updates.decline.done',
    facts: [['block', 'updates.decline.factNobody'], ...(approved ? [['undo', 'updates.decline.factApproved']] : []), ['monitor', 'updates.decline.factInstalled'], ['info', 'updates.decline.factUndo']],
  });
};

/** Nimmt Freigaben und Ablehnungen zurück. */
export const reset = (rows) => {
  const decided = rows.filter(u => u.approvals?.summary !== 'undecided');
  return decide(decided, {
    title: 'updates.reset.title', label: 'updates.reset', icon: 'undo', kind: 'danger', path: '/approvals/reset', done: 'updates.reset.done',
    facts: [['undo', 'updates.reset.factOpen'], ...(decided.some(u => u.approvals?.approvedGroups) ? [['rollout', 'updates.reset.factRollout']] : []), ['monitor', 'updates.reset.factInstalled']],
  });
};
