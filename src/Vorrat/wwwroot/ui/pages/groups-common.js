// SPDX-License-Identifier: MIT
// Dialoge der Gruppen: anlegen, ändern, löschen, Sperrzeiten.

import { t, h, replace, api, seg, can, card, confirm, dialog, emptyState, fmt, form, menu, button, icon, shownName, toast } from '../kit.js';
import { groupOptions } from './computers-common.js';
import { UNASSIGNED } from './rollouts-logic.js';
import { throwRest } from './security-users.js';

const WAVES = ['test', 'pilot', 'production'];
export { UNASSIGNED };

/** Legt eine Gruppe an oder ändert sie. Liefert den neuen Stand oder null. */
export async function editGroup(group) {
  const fixed = group?.id === UNASSIGNED;
  let others = [];
  try { if (!group && can('updates.approve')) others = (await api.get('/computer-groups')).items; } catch (e) { toast(e); }
  const f = form({ values: { name: group ? shownName(group) : '', description: group?.description, wave: group?.wave }, fields: [
    { name: 'name', type: 'text', label: 'groups.field.name', maxLength: 100 },
    { name: 'description', type: 'textarea', label: 'groups.field.description', help: 'groups.field.descriptionHelp', maxLength: 500, optional: true, rows: 2 },
    fixed ? null : { name: 'wave', type: 'radio', label: 'groups.field.wave', help: 'groups.field.waveHelp', optional: true, hideOptional: true, options: [{ value: null, label: 'groups.wave.none', help: 'groups.wave.none.help' }, ...WAVES.map(w => ({ value: w, label: 'groups.wave.' + w, help: 'groups.wave.' + w + '.help' }))] },
    others.length ? { name: 'copyFrom', type: 'select', label: 'groups.copy', help: 'groups.copy.help', optional: true, hideOptional: true, emptyLabel: 'groups.copy.none', options: groupOptions(others) } : null,
  ] });
  if (!group) f.setValues({ wave: null });
  f.markSaved();
  return dialog({
    title: group ? t('groups.edit', { name: shownName(group) }) : t('groups.create'), icon: 'group', body: f,
    actions: [{ label: 'ui.common.cancel', value: null }, { label: group ? 'ui.common.save' : 'ui.common.create', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      // ein mitgelieferter Name bleibt übersetzt, solange ihn niemand ändert
      const { copyFrom, ...values } = group ? f.changes() : v.values;
      let result;
      try { result = group ? await api.put('/computer-groups/' + seg(group.id), values, { version: group.version }) : await api.post('/computer-groups', values); } catch (e) { return throwRest(f, e); }
      // Die Gruppe gibt es jetzt schon; ein Fehler beim Übernehmen darf nicht noch eine anlegen
      if (copyFrom) try { toast(t('groups.copy.done', { count: (await api.post('/approvals/copy', { fromGroupId: copyFrom, toGroupId: result.id })).changed }), 'success'); } catch (e) { toast(e); }
      return result;
    } }],
  }).closed;
}

/** Fragt, wohin die Rechner sollen, und löscht die Gruppe. true, wenn sie weg ist. */
export async function deleteGroup(group) {
  const name = shownName(group);
  try {
    const others = (await api.get('/computer-groups')).items.filter(g => g.id !== group.id);
    const f = group.computers ? form({ values: { moveTo: UNASSIGNED }, fields: [{ name: 'moveTo', type: 'select', label: 'groups.delete.moveTo', labelArgs: { count: group.computers }, options: groupOptions(others) }] }) : null;
    const ok = await dialog({
      title: t('groups.delete', { name }), icon: 'trash', className: 'dlg-danger', body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, t('groups.delete.text')), f), initialFocus: 'cancel',
      actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.delete', kind: 'danger', submit: true, onClick: async () => { await api.del('/computer-groups/' + seg(group.id), { version: group.version, query: { moveTo: f?.getValues().values.moveTo } }); } }],
    }).closed;
    if (ok) toast(t('groups.deleted', { name }), 'success');
    return !!ok;
  } catch (e) { toast(e); return false; }
}

/** Sperrzeit anlegen oder ändern. groupId: Vorgabe beim Anlegen, null für alle Gruppen. */
export async function editBlackout(blackout, groups, groupId = null) {
  const tomorrow = new Date();
  tomorrow.setDate(tomorrow.getDate() + 1);
  tomorrow.setHours(0, 0, 0, 0);
  const f = form({ columns: 2, values: blackout || { startsAt: tomorrow, endsAt: new Date(tomorrow.getTime() + 86_400_000), groupId }, fields: [
    { name: 'startsAt', type: 'datetime', label: 'groups.blackout.from' }, { name: 'endsAt', type: 'datetime', label: 'groups.blackout.to', validate: (v, all) => (new Date(v) <= new Date(all.startsAt) ? 'common.endBeforeStart' : null) },
    blackout ? null : { name: 'groupId', type: 'select', label: 'groups.blackout.group', optional: true, hideOptional: true, emptyLabel: 'groups.blackout.all', wide: true, options: groupOptions(groups) },
    { name: 'reason', type: 'text', label: 'groups.blackout.reason', help: 'groups.blackout.reasonHelp', optional: true, maxLength: 200, wide: true },
  ] });
  const r = await dialog({
    title: t(blackout ? 'groups.blackout.edit' : 'groups.blackout.create'), icon: 'block', body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, t('groups.blackout.text')), f),
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'ui.common.save', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      try { return blackout ? await api.put('/maintenance/blackouts/' + seg(blackout.id), v.values, { version: blackout.version }) : await api.post('/maintenance/blackouts', v.values); } catch (e) { return throwRest(f, e); }
    } }],
  }).closed;
  if (r) toast(t('ui.common.saved'), 'success');
  return r;
}

async function deleteBlackout(b, span) {
  if (!await confirm({ title: t('groups.blackout.delete'), text: t('groups.blackout.deleteText', { span }), confirmLabel: 'ui.common.delete', danger: true })) return false;
  try { await api.del('/maintenance/blackouts/' + seg(b.id), { version: b.version }); return true; } catch (e) { toast(e); return false; }
}

/**
 * Karte mit den Sperrzeiten.
 * @param {{blackouts: object[], groups: object[], groupId?: string, onChange: () => void}} o groupId: nur die dieser Gruppe und die für alle
 */
export function blackoutsCard(o) {
  const items = o.blackouts.filter(b => !o.groupId || !b.groupId || b.groupId === o.groupId);
  const manage = can('computers.manage');
  const body = h('div');
  const add = () => editBlackout(null, o.groups, o.groupId || null).then(r => { if (r) o.onChange(); });
  replace(body, items.length ? h('ul', { class: 'blackouts' }, items.map(b => {
    const span = t('ui.period.range', { from: fmt.dateTimeShort(b.startsAt), to: fmt.dateTimeShort(b.endsAt) });
    const now = Date.now();
    const running = new Date(b.startsAt).getTime() <= now && now < new Date(b.endsAt).getTime();
    const name = b.groupId ? shownName(o.groups.find(g => g.id === b.groupId)) : t('groups.blackout.all');
    const more = manage ? button({ icon: 'more', title: 'ui.table.moreActions', kind: 'ghost', size: 'small', focus: 'blackout:' + b.id, attrs: { 'aria-haspopup': 'menu' } }) : null;
    more?.addEventListener('click', () => menu(more, [{ label: 'ui.common.edit', icon: 'edit', onClick: () => editBlackout(b, o.groups).then(r => { if (r) o.onChange(); }) }, { label: 'ui.common.delete', icon: 'trash', danger: true, onClick: () => deleteBlackout(b, span).then(r => { if (r) o.onChange(); }) }]));
    return h('li', { class: running && 'is-running' }, h('span', { class: 'blackout-mark', 'aria-hidden': 'true' }), h('div', {}, h('strong', {}, b.reason || t('groups.blackout.noReason')), h('p', { class: 'muted small' }, span, ' · ', name, running ? ' · ' + t('groups.blackout.running') : '')), more);
  })) : emptyState({ compact: true, icon: 'calendar', title: t('groups.blackout.none'), text: t('groups.blackout.noneText') }));
  return card({ title: h('span', { class: 'row' }, icon('block', { size: 16 }), t('groups.blackouts')), actions: manage ? [{ label: 'groups.blackout.create', icon: 'plus', focus: 'blackout-new', onClick: add }] : [], body });
}
