// SPDX-License-Identifier: MIT
// Rechner anbinden: Adresse und Zertifikat, Gruppe und Zeitplan, dann Skript, Registrierungsdatei oder Richtlinien samt Warten auf den ersten Rechner.

import { t, h, replace, api, can, live, ago, fmt, announce, button, confirm, copyButton, debounce, errorNotice, field, form, icon, isAbort, kv, loading, notice, pageHeader, saveBlob, seg, shownName, tabs, toast, wizard, getLanguage } from '../kit.js';
import { DAYS, clockOf, fits, toDraft } from './groups-model.js';
import { dayName, daysPhrase, windowsSentence } from './groups-week.js';
import { groupOptions } from './computers-common.js';
import { UNASSIGNED } from './groups-common.js';
import { osName } from './computers-model.js';
import { fileBlob, hostCovered, serverAddress } from './connect-model.js';
import { options } from './supply-common.js';

const OTHER = 'other';
/** So oft fragt der Wartebereich nach, falls ein Ereignis verloren ging. */
const POLL = 20_000;

/** Datei des Servers speichern. */
const save = (file) => saveBlob(fileBlob(file.content), file.fileName);
const saveButton = (file, kind) => button({ label: 'connect.download', icon: 'download', kind, onClick: () => save(file) });

/** Text einer Datei zum Ansehen, mit Kopieren und Herunterladen. */
function fileBox(file) {
  return h('div', { class: 'con-file' }, h('div', { class: 'con-file-head' }, h('span', { class: 'mono' }, file.fileName), h('span', { class: 'grow' }), copyButton(file.text, { title: 'connect.copyFile' }), saveButton(file)),
    h('pre', { class: 'code-block con-code', tabindex: '0', 'aria-label': file.fileName }, file.text.replaceAll('\r\n', '\n').trimEnd()));
}

const steps = (...items) => h('ol', { class: 'do-steps' }, items.filter(Boolean).map(x => h('li', {}, x)));

/** Befehl zum Kopieren. */
const commandBox = (text) => h('div', { class: 'command' }, h('pre', { class: 'code-block' }, text), copyButton(text));

// ---------- Schritt 1: Adresse ----------

function addressStep(info, data) {
  const about = h('div', { class: 'con-about', 'aria-live': 'polite' });
  const input = /** @type {HTMLInputElement} */ (h('input', { type: 'text', class: 'input', name: 'address', value: data.typed, placeholder: 'https://updates.example.com:8531', autocomplete: 'off', spellcheck: 'false', inputmode: 'url' }));
  const own = h('div', { class: 'con-own' }, field(t('connect.address.own'), input, { help: t('connect.address.ownHelp') }));
  const cards = info.addresses.length ? options({
    name: 'server', legend: t('connect.address.text'), value: data.choice, onChange: (value) => { data.choice = value; draw(); if (value === OTHER) input.focus(); },
    options: [...info.addresses.map(a => ({ value: a.url, icon: a.encrypted ? 'lock' : 'unlock', title: a.url, text: t(a.local ? 'connect.address.local' : a.encrypted ? 'connect.address.https' : 'connect.address.http') })),
      { value: OTHER, icon: 'edit', title: t('connect.address.other'), text: t('connect.address.otherHelp') }],
  }) : null;
  function draw() {
    own.hidden = !!cards && data.choice !== OTHER;
    const address = serverAddress(data.choice === OTHER || !cards ? data.typed : data.choice);
    data.address = address;
    if (!address) { replace(about, null); return; }
    const names = info.certificate?.names || [];
    const local = ['localhost', '127.0.0.1', '::1'].includes(address.host);
    const wrongName = address.encrypted && info.certificate && !hostCovered(address.host, names);
    replace(about,
      local ? notice('warning', t('connect.warn.local')) : null,
      !address.encrypted ? notice('warning', [h('strong', {}, t('connect.warn.http')), ' ', t('connect.warn.httpText')]) : null,
      wrongName ? notice('warning', [h('strong', {}, t('connect.warn.name', { host: address.host })), ' ', t('connect.warn.nameText', { names: fmt.list(names) })]) : null,
      address.encrypted && !wrongName ? notice('success', [h('strong', {}, t('connect.good.https')), ' ', t(info.authority ? 'connect.good.authority' : info.certificate ? 'connect.good.foreign' : 'connect.good.unknown')]) : null);
  }
  input.addEventListener('input', () => { data.typed = input.value; input.removeAttribute('aria-invalid'); draw(); });
  draw();
  return h('div', { class: 'stack con-step' }, cards ? null : h('p', { class: 'con-lead' }, t('connect.address.text')),
    info.restartRequired ? notice('info', t('connect.warn.restart')) : !info.addresses.length ? notice('warning', [h('strong', {}, t('connect.warn.closed')), ' ', t(can('operations.system') ? 'connect.warn.closedText' : 'connect.warn.closedAsk')], can('operations.system') ? h('a', { class: 'btn btn-small', href: '#/verwaltung/system' }, t('connect.warn.closedOpen')) : null) : null,
    cards, own, about);
}

// ---------- Schritt 2: Gruppe und Zeitplan ----------

function planStep(info, data, groups, plan) {
  const hint = h('div', { class: 'stack' });
  const recap = h('p', {});
  const f = data.form = form({ columns: 2, values: data.plan, fields: [
    { name: 'groupId', type: 'select', label: 'connect.plan.group', help: 'connect.plan.groupHelp', optional: true, hideOptional: true, emptyLabel: 'connect.plan.later', wide: true, options: groupOptions(groups.filter(g => g.id !== UNASSIGNED)) },
    { name: 'mode', type: 'radio', label: 'connect.plan.mode', cards: true, wide: true, options: [{ value: 'automatic', label: 'connect.plan.automatic', help: 'connect.plan.automaticHelp' }, { value: 'notify', label: 'connect.plan.notify', help: 'connect.plan.notifyHelp' }] },
    { name: 'day', type: 'select', label: 'connect.plan.day', visibleIf: (v) => v.mode === 'automatic', options: [{ value: 'daily', label: 'connect.plan.daily' }, ...DAYS.map(d => ({ value: d, text: dayName(d) }))] },
    { name: 'hour', type: 'select', label: 'connect.plan.hour', visibleIf: (v) => v.mode === 'automatic', options: Array.from({ length: 24 }, (_, i) => ({ value: i, text: clockOf(i * 60) })) },
  ], onChange: draw });
  /** Zeit, die der Server zu den Fenstern dieser Gruppe vorschlägt; ohne Fenster keine. */
  const advised = () => plan.groups.find(g => g.group.id === data.plan.groupId)?.install;
  function adapt() {
    const best = advised();
    if (best) f.setValues({ day: best.day ?? 'daily', hour: best.hour });
    draw();
  }
  function draw() {
    const before = data.plan.groupId;
    const v = data.plan = f.raw();
    if (v.groupId !== before && advised()) { adapt(); return; }
    const group = groups.find(g => g.id === v.groupId);
    const windows = (plan.groups.find(g => g.group.id === v.groupId)?.windows || []).map(toDraft);
    const day = v.day === 'daily' ? null : v.day;
    replace(recap, v.mode === 'automatic' ? t('connect.plan.recap', { when: daysPhrase(day ? [day] : DAYS), hour: clockOf((v.hour ?? 3) * 60) }) : t('connect.plan.recapNotify'), ' ',
      group ? t('connect.plan.recapGroup', { group: shownName(group) }) : t('connect.plan.recapLater'));
    replace(hint,
      group && info.assignment === 'server' ? notice('warning', [h('strong', {}, t('connect.assign.title')), ' ', t('connect.assign.text')], { label: 'connect.assign.change', onClick: assign }) : null,
      group && windows.length ? notice(v.mode !== 'automatic' || fits(windows, day, v.hour ?? 3) ? 'info' : 'warning', [windowsSentence(windows), ' ', v.mode !== 'automatic' ? '' : t(fits(windows, day, v.hour ?? 3) ? 'connect.plan.fits' : 'connect.plan.misfit')],
        v.mode === 'automatic' && !fits(windows, day, v.hour ?? 3) ? { label: 'connect.plan.adapt', onClick: adapt } : null) : null);
  }
  async function assign() {
    if (!await confirm({ title: t('connect.assign.change'), text: t('connect.assign.confirm'), confirmLabel: 'connect.assign.change' })) return;
    try {
      const s = await api.get('/settings/computers.registration');
      await api.put('/settings/computers.registration', { value: { ...s.value, assignment: 'policy' } }, { version: s.version });
      info.assignment = 'policy';
      toast(t('connect.assign.done'), 'success');
      draw();
    } catch (e) { toast(e); }
  }
  draw();
  return h('div', { class: 'stack con-step' }, h('p', { class: 'con-lead' }, t('connect.plan.text')), f, hint, h('div', { class: 'con-recap' }, icon('calendar', { size: 20 }), recap));
}

// ---------- Schritt 3: Ergebnis ----------

/** Deutscher Name eines Ordners oder einer Richtlinie, wie ihn ein deutsches Windows zeigt; er steht in jeder Sprachdatei gleich. */
const german = (key) => t('connect.win.' + key);
const folderOf = (path) => (path.endsWith('Manage end user experience') ? 'folderUser' : path.endsWith('Legacy Policies') ? 'folderLegacy' : 'folderServer');

function policies(files, data, group) {
  const de = getLanguage() === 'de';
  const both = (en, dt) => (de ? [[dt, 'de'], [en, 'en']] : [[en, 'en'], [dt, 'de']]);
  const pair = (en, dt, cls) => h('div', { class: ['con-pair', cls] }, both(en, dt).map(([text, lang]) => h('div', {}, h('span', { class: 'con-lang', 'aria-hidden': 'true' }, lang.toUpperCase()), h('span', { lang }, text), copyButton(text))));
  const day = data.plan.day === 'daily' || !data.plan.day ? t('connect.plan.daily') : dayName(data.plan.day);
  const todo = (id) => (id === 'automaticUpdates' ? t(data.plan.mode === 'automatic' ? 'connect.do.automatic' : 'connect.do.notify', { day, hour: clockOf((data.plan.hour ?? 3) * 60) }) : t('connect.do.' + id, { server: data.address.url, group: group?.name || '', hours: files.schedule.searchHours }));
  const byPath = Map.groupBy ? Map.groupBy(files.policies, p => p.path) : files.policies.reduce((m, p) => m.set(p.path, [...(m.get(p.path) || []), p]), new Map());
  return h('div', { class: 'stack' }, h('p', {}, t('connect.policy.text')),
    files.authority ? h('section', { class: 'con-folder' }, h('h4', {}, t('connect.policy.certificate')), h('p', {}, t('connect.policy.certificateText')),
      pair(t('connect.win.trustEn'), german('trustDe'), 'con-path'), h('div', {}, saveButton(files.authority))) : null,
    [...byPath].map(([path, items]) => h('section', { class: 'con-folder' }, h('h4', {}, icon('folder', { size: 16 }), t('connect.policy.folder')), pair(path.replaceAll('\\', ' › '), german('root') + ' › ' + german(folderOf(path)), 'con-path'),
      h('ol', { class: 'con-policies' }, items.map(p => h('li', {}, pair(p.name, german(p.id)), h('p', { class: 'con-do' }, icon('check', { size: 15 }), h('span', {}, todo(p.id))))))),
    ), h('p', { class: 'muted small' }, t('connect.policy.domain')));
}

/** Wartebereich: zeigt neue Rechner, sobald sie sich melden. */
function waiting(ctx, holder) {
  const box = h('section', { class: 'con-wait', 'aria-labelledby': 'con-wait-title' });
  const seen = new Set();
  let since = null;
  async function load() {
    try {
      // die Uhr des Servers zählt, nicht die des Browsers
      since ??= (await api.get('/reports/status', { signal: ctx.signal, background: true })).generatedAt;
      const r = await api.get('/computers', { query: { 'filter.firstSeenAt': '>=' + since, sort: '-firstSeenAt', limit: 20 }, signal: ctx.signal, background: true });
      for (const c of r.items) if (!seen.has(c.id)) { seen.add(c.id); announce(t('connect.wait.announce', { name: c.name })); }
      draw(r.items, r.total ?? r.items.length);
    } catch (e) { if (!isAbort(e)) console.warn(e); }
  }
  function draw(items, total) {
    box.classList.toggle('is-there', items.length > 0);
    replace(box, h('div', { class: 'con-radar', 'aria-hidden': 'true' }, h('i'), h('i'), icon(items.length ? 'check' : 'monitor', { size: 26 })),
      h('div', { class: 'con-wait-main' }, h('h3', { id: 'con-wait-title' }, items.length ? t('connect.wait.there', { count: total }) : t('connect.wait.title')),
        items.length ? h('ul', { class: 'con-new' }, items.map(c => h('li', {}, h('div', {}, h('a', { href: '#/rechner/' + seg(c.id) }, c.name), h('span', { class: 'muted small' }, [osName(c.os), shownName(c.group)].filter(Boolean).join(' · '))),
          h('span', { class: 'con-marks' }, h('span', { class: 'is-ok' }, icon('check', { size: 14 }), t('connect.wait.contact')), h('span', { class: c.lastReportAt ? 'is-ok' : 'is-open' }, icon(c.lastReportAt ? 'check' : 'clock', { size: 14 }), t(c.lastReportAt ? 'connect.wait.reported' : 'connect.wait.reporting'))), h('span', { class: 'muted small' }, ago(c.lastSeenAt)))))
          : h('p', {}, t('connect.wait.text'))));
  }
  draw([], 0);
  const soon = debounce(load, 400);
  const off = live.on('computers', soon);
  const timer = setInterval(load, POLL);
  const stop = () => { off(); clearInterval(timer); soon.cancel(); };
  ctx.onDispose(stop);
  holder.stop?.();
  holder.stop = stop;
  load();
  return box;
}

function resultStep(ctx, data, groups, holder) {
  const box = h('div', { class: 'stack con-step' }, loading());
  const group = groups.find(g => g.id === data.plan.groupId);
  const { mode, day, hour, groupId } = data.plan;
  async function load() {
    try {
      const files = await api.post('/connect/files', { server: data.address.url, groupId: groupId || null, mode, day: day === 'daily' ? null : day, hour: hour ?? 3 }, { signal: ctx.signal });
      const panel = h('div', { id: 'con-panel', role: 'tabpanel', class: 'stack' });
      const show = (id) => replace(panel, {
        script: () => h('div', { class: 'stack' }, h('p', {}, t(files.authority ? 'connect.script.text' : 'connect.script.textPlain')), steps(
          h('div', {}, t('connect.script.step1'), h('div', { class: 'con-get' }, saveButton(files.script, 'primary'))),
          h('div', {}, t('connect.script.step2'), commandBox('powershell -ExecutionPolicy Bypass -File .\\' + files.script.fileName))),
        h('details', { class: 'more' }, h('summary', {}, t('connect.showText')), fileBox(files.script))),
        registry: () => h('div', { class: 'stack' }, h('p', {}, t('connect.registry.text')), steps(
          files.authority ? h('div', {}, t('connect.registry.certificate'), h('div', { class: 'con-get' }, saveButton(files.authority))) : null,
          h('div', {}, t('connect.registry.step1'), h('div', { class: 'con-get' }, saveButton(files.registry, 'primary'))), t('connect.registry.step2')),
        h('details', { class: 'more' }, h('summary', {}, t('connect.showText')), fileBox(files.registry))),
        policy: () => policies(files, data, group),
      }[id]());
      replace(box, h('p', { class: 'con-lead' }, t('connect.result.text')),
        files.schedule.withinWindow ? notice('warning', t('connect.plan.withinWindow')) : null, files.warnings.map(w => notice('warning', t(w.key, w.args))),
        h('section', { class: 'con-ways' }, tabs({ label: t('connect.result.ways'), panelId: 'con-panel', active: 'script', onChange: show, items: [{ id: 'script', label: 'connect.way.script', icon: 'monitor' }, { id: 'registry', label: 'connect.way.registry', icon: 'file' }, { id: 'policy', label: 'connect.way.policy', icon: 'network' }] }), panel),
        waiting(ctx, holder),
        h('details', { class: 'more' }, h('summary', {}, t('connect.check.title')), steps(t('connect.check.search'),
          h('div', {}, t('connect.check.reach'), commandBox(`Test-NetConnection ${data.address.host} -Port ${data.address.port}`)),
          h('div', {}, t('connect.check.values'), kv([['WUServer', data.address.url, { mono: true }], ['UseWUServer', '1', { mono: true }]], { className: 'con-values' })), t('connect.check.policy'))),
        h('details', { class: 'more' }, h('summary', {}, t('connect.undo.title')), h('div', { class: 'stack' }, h('p', {}, t(files.authority ? 'connect.undo.textCertificate' : 'connect.undo.text')), h('div', { class: 'row' }, h('span', {}, t('connect.way.script')), saveButton(files.undoScript), h('span', {}, t('connect.way.registry')), saveButton(files.undoRegistry)), fileBox(files.undoScript))));
      show('script');
    } catch (e) { if (!isAbort(e)) replace(box, errorNotice(e, load)); }
  }
  load();
  return box;
}

export default {
  id: 'connect', route: '/anbinden', nav: { section: 'connect', label: 'ui.nav.connect', icon: 'link', permission: 'computers.manage' },
  async render(el, ctx) {
    const opts = { signal: ctx.signal };
    const [info, groups, plan] = await Promise.all([api.get('/connect', opts), api.get('/computer-groups', opts).then(r => r.items), api.get('/maintenance', opts)]);
    const best = info.addresses.find(a => !a.local) || info.addresses[0];
    // von der Seite einer Gruppe aus ist sie schon gewählt, mit der Zeit, die zu ihren Fenstern passt
    const wanted = groups.find(g => g.id === ctx.query.gruppe && g.id !== UNASSIGNED);
    const fitting = plan.groups.find(g => g.group.id === wanted?.id)?.install;
    const data = { choice: best?.url || OTHER, typed: '', address: null, plan: { groupId: wanted?.id ?? null, mode: 'automatic', day: fitting?.day ?? 'daily', hour: fitting?.hour ?? 3 }, form: null };
    const holder = {};
    const wiz = wizard({
      finishLabel: 'connect.done', onFinish: async () => { ctx.navigate('#/rechner'); }, leave: () => holder.stop?.(),
      steps: [
        { id: 'address', label: 'connect.step.address', render: () => addressStep(info, data), next: async () => {
          if (data.address) return true;
          const input = /** @type {HTMLElement} */ (wiz.querySelector('[name=address]'));
          input.setAttribute('aria-invalid', 'true');
          input.focus();
          throw { key: 'common.urlInvalid', code: '' };
        } },
        { id: 'plan', label: 'connect.step.plan', render: () => planStep(info, data, groups, plan), next: async () => data.form.getValues().ok },
        { id: 'result', label: 'connect.step.result', render: () => resultStep(ctx, data, groups, holder) },
      ],
    });
    el.append(pageHeader({ title: t('ui.nav.connect'), subtitle: t('connect.intro') }), h('div', { class: 'card con-wizard' }, wiz));
  },
};
