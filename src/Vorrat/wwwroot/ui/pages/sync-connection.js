// SPDX-License-Identifier: MIT
// Zeitplan und Verbindung des Abgleichs: Dialoge auf der Seite des Abgleichs, benutzt auch von der Einrichtung.

import { t, h, api, confirm, dialog, field, form, icon, replace, toast, fmt } from '../kit.js';
import { throwRest } from './security-users.js';
import { clock, options } from './supply-common.js';
import { scheduleTimes } from './sync-model.js';

const CONNECTION = '/settings/sync.connection';
const SCHEDULE = '/settings/sync.schedule';

/** Verbindung und Zeitplan mit ihren Fassungen. */
export async function loadSettings(signal, background = false) {
  const [connection, schedule] = await Promise.all([api.get(CONNECTION, { signal, background }), api.get(SCHEDULE, { signal, background })]);
  return { connection, schedule };
}

/**
 * Schaltet zwischen „holt von Microsoft“ und „nimmt nur Pakete“ um, ohne nachzufragen.
 * @param {'online'|'offline'} mode
 */
export async function setMode(mode) {
  const now = await api.get(CONNECTION);
  if (now.value.mode === mode) return now;
  return api.put(CONNECTION, { version: now.version, value: { mode } });
}

/** Fragt nach und schaltet die Betriebsart um. true, wenn sie geändert ist. */
export async function changeMode(mode) {
  if (!await confirm({ title: t('sync.mode.' + mode + '.title'), text: t('sync.mode.' + mode + '.text'), confirmLabel: 'sync.mode.' + mode + '.do' })) return false;
  try { await setMode(mode); toast(t('ui.common.saved'), 'success'); return true; } catch (e) { toast(e); return false; }
}

/** Dialog für den Weg ins Internet. Liefert true, wenn etwas geändert ist. */
export async function editConnection() {
  let setting;
  try { setting = await api.get(CONNECTION); } catch (e) { toast(e); return false; }
  const v = setting.value;
  const f = form({
    values: { way: v.proxyUrl ? 'proxy' : 'direct', proxyUrl: v.proxyUrl, proxyUser: v.proxyUser },
    fields: [
      { name: 'way', type: 'radio', label: 'sync.connection.way', options: ['direct', 'proxy'].map(x => ({ value: x, label: 'sync.connection.' + x, help: 'sync.connection.' + x + '.help' })) },
      { name: 'proxyUrl', type: 'url', label: 'sync.connection.address', help: 'sync.connection.address.help', maxLength: 500, visibleIf: x => x.way === 'proxy' },
      { name: 'proxyUser', type: 'text', label: 'settings.sync.connection.proxyUser', help: 'settings.sync.connection.proxyUser.description', optional: true, maxLength: 200, visibleIf: x => x.way === 'proxy', autocomplete: 'off' },
      { name: 'proxyPassword', type: 'password', label: 'settings.sync.connection.proxyPassword', help: 'settings.sync.connection.proxyPassword.description', optional: true, secretSet: !!v.proxyPassword?.set, visibleIf: x => x.way === 'proxy', autocomplete: 'off' },
    ],
  });
  const d = dialog({
    title: t('sync.connection.title'), icon: 'globe',
    body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, t('sync.connection.text')), f,
      h('div', { class: 'more' }, h('button', { type: 'button', class: 'linklike', onclick: async () => { if (await changeMode('offline')) d.close(true); } }, t('sync.mode.offline.link')))),
    actions: [{ label: 'ui.common.cancel', value: false }, { label: 'ui.common.save', kind: 'primary', submit: true, onClick: async () => {
      const got = f.getValues();
      if (!got.ok) return false;
      const { way, ...values } = got.values;
      const value = way === 'direct' ? { proxyUrl: null, proxyUser: null, proxyPassword: null } : { proxyUrl: values.proxyUrl, proxyUser: values.proxyUser || null, ...('proxyPassword' in f.changes() ? { proxyPassword: values.proxyPassword } : {}) };
      try { await api.put(CONNECTION, { version: setting.version, value }); } catch (e) {
        if (e.fields) e.fields = Object.fromEntries(Object.entries(e.fields).map(([k, x]) => [k.replace(/^value\./, ''), x]));
        return throwRest(f, e);
      }
      return true;
    } }],
  });
  return await d.closed === true;
}

/** Dialog für den Zeitplan. Liefert true, wenn etwas geändert ist. */
export async function editSchedule() {
  let setting;
  try { setting = await api.get(SCHEDULE); } catch (e) { toast(e); return false; }
  const before = setting.value;
  const now = { ...before };
  const preview = h('p', { class: 'demo-note', 'aria-live': 'polite' });
  const hour = /** @type {HTMLSelectElement} */ (h('select', { class: 'input', onchange: () => { now.hour = Number(hour.value); draw(); } },
    Array.from({ length: 24 }, (_, i) => h('option', { value: String(i), selected: i === now.hour }, clock(i + ':00')))));
  const start = field(t('sync.schedule.first'), hour, { help: t('sync.schedule.zone') });
  const often = [...new Set([1, 2, 4, 8, 24, before.runsPerDay])].sort((a, b) => a - b);
  const choice = options({
    name: 'often', legend: t('sync.schedule.often'), value: now.enabled ? String(now.runsPerDay) : 'off',
    options: [...often.map(n => ({ value: String(n), title: t('sync.schedule.runs', { count: n }), text: [1, 4, 24].includes(n) ? t('sync.schedule.runs.' + n) : null })), { value: 'off', title: t('sync.schedule.off'), text: t('sync.schedule.off.help') }],
    onChange: (v) => { now.enabled = v !== 'off'; if (now.enabled) now.runsPerDay = Number(v); draw(); },
  });
  function draw() {
    start.hidden = !now.enabled || now.runsPerDay === 24;
    const times = scheduleTimes(now.hour, now.runsPerDay);
    replace(preview, icon('clock', { size: 16 }), h('span', {}, !now.enabled ? t('sync.schedule.previewOff') : now.runsPerDay === 24 ? t('sync.schedule.previewHourly') : t('sync.schedule.preview', { times: fmt.list([...times].sort().map(clock)) })));
  }
  draw();
  return await dialog({
    title: t('sync.schedule.title'), icon: 'clock', body: h('div', { class: 'stack' }, choice, start, preview),
    isDirty: () => ['enabled', 'hour', 'runsPerDay'].some(k => now[k] !== before[k]),
    actions: [{ label: 'ui.common.cancel', value: false }, { label: 'ui.common.save', kind: 'primary', submit: true, onClick: async () => { await api.put(SCHEDULE, { version: setting.version, value: now }); return true; } }],
  }).closed === true;
}
