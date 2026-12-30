// SPDX-License-Identifier: MIT
// Angaben zum Server: Version, Laufzeit, Datenbank, Knoten, Speicherplatz.

import { t, api, can, download, fmt, form, has, pageHeader, card, kv, table, button, copyText, dialog, notice, replace, toast, stat, h, ago, isAbort } from '../kit.js';
import { throwRest } from './security-users.js';

/** Fragt nach den Namen und stellt das Zertifikat aus. Liefert den neuen Zustand oder null. */
function issue(names) {
  const f = form({ values: { names }, fields: [{ name: 'names', type: 'chips', label: 'operations.clientAccess.names', help: 'operations.clientAccess.namesHelp', max: 50 }] });
  return dialog({
    title: t('operations.clientAccess.issue'), icon: 'shield', body: h('div', { class: 'stack' }, h('p', { class: 'dlg-text' }, t('operations.clientAccess.issueText')), f),
    actions: [{ label: 'ui.common.cancel', value: null }, { label: 'operations.clientAccess.issue', kind: 'primary', submit: true, onClick: async () => {
      const v = f.getValues();
      if (!v.ok) return false;
      try { return await api.post('/operations/client-access/certificate', v.values); } catch (e) { return throwRest(f, e); }
    } }],
  }).closed;
}

/** Windows-Zugang: Adressen, Zertifikat, Zertifizierungsstelle zum Herunterladen. */
async function clientAccessCard(ctx) {
  const body = h('div', { class: 'stack' });
  function draw(a) {
    const edit = a.editable && can('operations.settings');
    replace(body,
      h('p', { class: 'muted' }, t('operations.clientAccess.intro')),
      a.restartRequired ? notice('info', t('operations.clientAccess.restart')) : a.addresses.length ? null : notice('warning', t('operations.clientAccess.none')),
      kv([
        [t('operations.clientAccess.addresses'), a.addresses.join(', ')],
        a.certificate ? [t('operations.clientAccess.certificate'), h('span', {}, a.certificate.names.join(', ') || a.certificate.subject, h('span', { class: 'cell-under' }, t('operations.clientAccess.until', { date: fmt.date(a.certificate.notAfter) })))] : null,
        a.authority ? [t('operations.clientAccess.authority'), h('span', {}, a.authority.subject, h('span', { class: 'cell-under' }, t('operations.clientAccess.until', { date: fmt.date(a.authority.notAfter) })))] : null,
        a.authority ? [t('operations.clientAccess.fingerprint'), h('span', { class: 'mono hash' }, a.authority.sha256)] : null,
      ], { skipEmpty: true }),
      h('div', { class: 'row' },
        edit ? button({ label: a.certificate ? 'operations.clientAccess.change' : 'operations.clientAccess.issue', icon: 'shield', kind: a.certificate ? undefined : 'primary', onClick: async () => {
          const next = await issue(a.certificate?.names || []);
          if (next) { draw(next); toast(t('operations.clientAccess.issued'), 'success'); }
        } }) : null,
        a.authority ? button({ label: 'operations.clientAccess.download', icon: 'download', onClick: () => download('/operations/client-access/authority').catch(toast) }) : null));
  }
  draw(await api.get('/operations/client-access', { signal: ctx.signal }));
  return card({ title: t('operations.clientAccess.title'), body });
}

export default {
  id: 'operations.system', route: '/verwaltung/system', nav: { section: 'operations', label: 'ui.nav.system', icon: 'monitor', order: 50, permission: 'operations.system' },
  async render(el, ctx) {
    const [s, access] = await Promise.all([api.get('/system', { signal: ctx.signal }), clientAccessCard(ctx)]);
    const db = { sqlite: 'SQLite', postgresql: 'PostgreSQL' }[s.database.kind] || s.database.kind;
    // zum Einfügen in eine Anfrage: nur technische Angaben, keine Namen
    const text = [`Vorrat ${s.version} (${s.commit || '-'})`, s.runtime, `${s.os} ${s.architecture}`, `${db} ${s.database.version}`, ...s.database.schema.map(x => `${x.module} ${x.number}`)].join('\n');
    const copy = button({ label: 'operations.system.copy', icon: 'copy', onClick: () => copyText(text).then(() => toast(t('ui.common.copied'), 'success')).catch((e) => { if (!isAbort(e)) toast(e); }) });
    el.append(pageHeader({ title: t('ui.nav.system'), subtitle: 'Vorrat ' + s.version, actions: [copy] }),
      h('div', { class: 'stats' }, stat({ label: t('operations.system.database'), value: s.database.sizeBytes == null ? t('operations.system.measuring') : fmt.bytes(s.database.sizeBytes), sub: db + ' ' + s.database.version, icon: 'table' }),
        stat({ label: t('operations.system.content'), value: fmt.integer(s.content.objects), sub: fmt.bytes(s.content.bytes), icon: 'package' }),
        s.dataFolderFreeBytes != null ? stat({ label: t('operations.system.free'), value: fmt.bytes(s.dataFolderFreeBytes), sub: t('operations.system.dataFolder'), icon: 'folder', tone: s.dataFolderFreeBytes < 1e9 ? 'warning' : undefined }) : null,
        stat({ label: t('operations.system.running'), value: ago(s.startedAt), sub: fmt.dateTime(s.startedAt), icon: 'clock' })),
      access,
      h('div', { class: 'grid-2' },
        card({ title: t('operations.system.program'), body: kv([[t('operations.system.version'), s.version], [t('operations.system.commit'), s.commit, { mono: true }], [t('operations.system.runtime'), s.runtime], [t('operations.system.os'), s.os], [t('operations.system.architecture'), s.architecture], [t('audit.column.node'), s.node]]) }),
        card({ title: t('operations.system.schema'), body: kv(s.database.schema.map(x => [x.module === 'data' ? t('operations.system.basics') : has('audit.area.' + x.module) ? t('audit.area.' + x.module) : x.module, fmt.integer(x.number)])) })),
      card({ title: t('operations.system.nodes'), body: table({
        rows: s.nodes, filter: false, label: t('operations.system.nodes'),
        columns: [{ key: 'id', label: 'audit.column.node', minWidth: 160 }, { key: 'version', label: 'operations.system.version', width: 120 }, { key: 'startedAt', label: 'operations.system.started', width: 160, format: 'dateTime' }, { key: 'seenAt', label: 'operations.system.seen', width: 160, render: (n) => ago(n.seenAt) }],
      }) }));
  },
};
