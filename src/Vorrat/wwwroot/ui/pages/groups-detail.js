// SPDX-License-Identifier: MIT
// Eine Gruppe: Stand, Wartungsfenster in der Wochenansicht, nächste Termine, Sperrzeiten.

import { t, h, replace, api, seg, can, live, fmt, getLanguage, button, breadcrumb, card, debounce, field, icon, keepFocus, pageHeader, saveBar, shownName, stat, toast, isAbort } from '../kit.js';
import { timeZoneOptions } from './operations-settings.js';
import { STANDINGS, TONES } from './computers-model.js';
import { dayTime, ring, standingBar, undecidedNote, upToDate, waveChip } from './computers-common.js';
import { UNASSIGNED, blackoutsCard, deleteGroup, editGroup } from './groups-common.js';
import { DAYS, arrivals, changesOf, clockOf, dates, durationOf, endOffset, minutesOf, toDraft, toInput } from './groups-model.js';
import { dayName, daysPhrase, weekView, windowPhrase, windowsSentence } from './groups-week.js';
import { waveName } from './rollouts-plan.js';

/** So viele Tage im Voraus zeigt die Seite Termine; mehr nimmt der Server nicht an. */
const AHEAD = 60;

/** Eingaben zu einem Fenster: Tage, Beginn, Ende, Woche des Monats. */
function windowForm(w, change, remove) {
  const error = h('p', { class: 'field-error', role: 'alert', hidden: true }, t('groups.errDuration'));
  const start = /** @type {HTMLInputElement} */ (h('input', { type: 'time', class: 'input', value: clockOf(w.start), name: 'start', 'data-focus': 'start:' + w.key }));
  const end = /** @type {HTMLInputElement} */ (h('input', { type: 'time', class: 'input', value: clockOf(w.start + w.duration), name: 'end', 'data-focus': 'end:' + w.key }));
  const offset = /** @type {HTMLSelectElement} */ (h('select', { class: 'input', name: 'offset', 'data-focus': 'offset:' + w.key }, [0, 1, 2, 3, 4, 5, 6, 7].map(n => h('option', { value: String(n) }, t('groups.offset', { days: n })))));
  offset.value = String(endOffset(w));
  const nth = /** @type {HTMLSelectElement} */ (h('select', { class: 'input', name: 'nth', 'data-focus': 'nth:' + w.key }, h('option', { value: '' }, t('groups.everyWeek')), [1, 2, 3, 4, 5].map(n => h('option', { value: String(n) }, t('groups.nth.' + n)))));
  nth.value = w.weekOfMonth ? String(w.weekOfMonth) : '';
  const times = (moved) => {
    const [a, b] = [minutesOf(start.value), minutesOf(end.value)];
    if (a == null || b == null) return;
    // wer 22:00 bis 06:00 eintippt, meint den nächsten Morgen
    if (moved && Number(offset.value) < 2) offset.value = b <= a && b !== 0 ? '1' : '0';
    const duration = durationOf(a, b, Number(offset.value));
    error.hidden = duration != null;
    for (const x of [start, end]) if (duration == null) x.setAttribute('aria-invalid', 'true'); else x.removeAttribute('aria-invalid');
    if (duration != null) change({ ...w, start: a, duration });
  };
  start.addEventListener('change', () => times(true));
  end.addEventListener('change', () => times(true));
  offset.addEventListener('change', () => times(false));
  nth.addEventListener('change', () => change({ ...w, weekOfMonth: nth.value ? Number(nth.value) : null }));
  return h('div', { class: 'win-form' },
    h('div', { class: 'field' }, h('div', { class: 'field-label', id: 'days-' + w.key }, t('groups.field.days')), h('div', { class: 'day-pick', role: 'group', 'aria-labelledby': 'days-' + w.key }, DAYS.map(d => {
      const on = w.days.includes(d);
      return h('button', { type: 'button', class: ['day-btn', on && 'is-on'], 'aria-pressed': String(on), 'aria-label': dayName(d), title: dayName(d), 'data-focus': `day:${w.key}:${d}`,
        onclick: () => { const days = DAYS.filter(x => (x === d ? !on : w.days.includes(x))); if (days.length) change({ ...w, days }); else toast(t('groups.errDays'), 'warning'); } }, dayName(d, 'short').replace('.', ''));
    }))),
    h('div', { class: 'win-times' }, field(t('groups.field.start'), start), field(t('groups.field.end'), end), field(t('groups.field.offset'), offset)), error,
    field(t('groups.field.nth'), nth), h('div', {}, button({ label: 'groups.removeWindow', icon: 'trash', kind: 'ghost-danger', size: 'small', onClick: remove })));
}

/** Tag mit Wochentag, z. B. „Sonntag, 3. Januar“. */
const longDay = (at) => new Intl.DateTimeFormat(getLanguage(), { weekday: 'long', day: 'numeric', month: 'long' }).format(new Date(at));

/** „Wird hier am Sonntag installiert?“ in einem Satz, dazu was dann ankommt und was nicht. */
function outlook(m, blackouts, rollouts, group, counts, manage) {
  const rows = dates(m, blackouts);
  const [first] = rows;
  const next = rows.find(x => !x.blackout);
  const then = next ? t('groups.outlook.then', { at: dayTime(next.start) }) : t('groups.noNext');
  let [tone, symbol, title, text] = ['good', 'clock', t('groups.outlook.always'), manage ? t('groups.outlook.alwaysText') : null];
  if (!m.windows.length) { if (!m.open) [tone, symbol, title, text] = ['warning', 'block', t('groups.outlook.blocked', { at: dayTime(m.nextAt || m.until) }), null]; }
  else if (!first) [tone, symbol, title, text] = ['warning', 'calendar', t('groups.noNext'), null];
  else if (first.blackout) [tone, symbol, title, text] = ['warning', 'block', t('groups.outlook.skipped', { day: longDay(first.start) }), (first.blackout.reason ? t('groups.outlook.skippedReason', { reason: first.blackout.reason }) : t('groups.outlook.skippedText')) + ' ' + then];
  else if (first.open) [tone, symbol, title, text] = ['good', 'play', t('groups.outlook.open', { at: dayTime(first.end) }), null];
  else [tone, symbol, title, text] = ['off', 'calendar', t('groups.outlook.next', { at: dayTime(first.start) }), t('groups.outlook.nextText', { at: dayTime(first.end) })];
  const ways = rollouts && arrivals(rollouts, group.wave);
  const missing = (counts?.behind || 0) + (counts?.failed || 0);
  const facts = [
    ...(ways || []).map(({ rollout, state }) => h('li', { class: (state === 'paused' || state === 'stopped') && 'is-warning' }, icon(state === 'here' ? 'success' : state === 'waits' ? 'clock' : 'pause', { size: 18 }),
      h('span', {}, t('groups.outlook.rollout.' + state, { name: rollout.name, wave: waveName(rollout.wave) }), ' ', h('a', { href: '#/verteilung/' + seg(rollout.id) }, t('updates.show'))))),
    ways && !ways.length && group.wave ? h('li', {}, icon('check', { size: 18 }), h('span', {}, t('groups.outlook.rollout.none'))) : null,
    missing ? h('li', {}, icon('download', { size: 18 }), h('span', {}, t(m.windows.length ? 'groups.outlook.missing' : 'groups.outlook.missingAlways', { count: missing }))) : null,
  ].filter(Boolean);
  return h('section', { class: ['card', 'verdict', 'grp-outlook', 'tone-' + tone] }, h('span', { class: 'verdict-icon' }, icon(symbol, { size: 26 })),
    h('div', { class: 'verdict-main' }, h('h2', { class: 'answer-title' }, title), text ? h('p', { class: 'answer-text' }, text) : null, facts.length ? h('ul', { class: 'facts' }, facts) : null));
}

export default {
  id: 'groups.detail', parent: 'groups', route: '/rechner/gruppen/:id', permission: 'computers.view',
  async render(el, ctx) {
    const id = ctx.params.id;
    const manage = can('computers.manage');
    let group, status, plan, groups, rollouts;
    let saved = [];
    let draft = [];
    let selected = null;

    async function fetchAll(background) {
      const opts = { signal: ctx.signal, background };
      const from = new Date();
      [group, status, plan, groups, rollouts] = await Promise.all([api.get('/computer-groups/' + seg(id), opts), api.get('/reports/status', opts), api.get('/maintenance', { ...opts, query: { from, to: new Date(from.getTime() + AHEAD * 86_400_000) } }), api.get('/computer-groups', opts).then(x => x.items),
        can('updates.view') ? api.get('/rollouts', { ...opts, query: { 'filter.state': 'running,paused', limit: 20 } }).then(x => x.items) : null]);
      ctx.title(shownName(group));
    }
    const mine = () => plan.groups.find(x => x.group.id === id);
    const dirty = () => { const c = changesOf(saved, draft); return c.create.length + c.update.length + c.remove.length > 0; };
    const zone = () => draft[0]?.timeZone || saved[0]?.timeZone || plan.timeZone;

    await fetchAll(false);
    saved = mine().windows.map(toDraft);
    draft = saved.slice();

    const head = h('div');
    const top = h('div');
    const outlookBox = h('div');
    const sentence = h('div', { class: 'win-sentence', 'aria-live': 'polite' });
    const windowList = h('div', { class: 'win-list' });
    const nextBox = h('div');
    const blackoutBox = h('div');

    const week = weekView({
      windows: draft, editable: manage, timeZone: zone(),
      onChange: (next, key) => { draft = next; selected = next.some(w => w.key === key) ? key : null; changed(); },
      onSelect: (key) => { selected = key; changed(); },
      onOpen: (key) => { selected = key; changed(); /** @type {HTMLElement} */ (windowList.querySelector('.win-form .day-btn'))?.focus(); },
    });
    const bar = saveBar({
      ctx, isDirty: dirty,
      onReset: () => { draft = saved.slice(); selected = null; changed(); },
      onReload: async (keep) => { await fetchAll(true); const before = saved; saved = mine().windows.map(toDraft); draft = keep ? merge(before, draft, saved) : saved.slice(); drawAll(); },
      onSave: async () => {
        const c = changesOf(saved, draft);
        for (const w of c.remove) { await api.del('/maintenance/windows/' + seg(w.id), { version: w.version }); saved = saved.filter(x => x.id !== w.id); }
        for (const w of c.update) take(w, await api.put('/maintenance/windows/' + seg(w.id), toInput(w), { version: w.version }));
        for (const w of c.create) take(w, await api.post('/maintenance/windows', { groupId: id, ...toInput(w) }));
        await fetchAll(true);
        drawAll();
        toast(t('groups.savedSentence', { sentence: windowsSentence(saved) }), 'success');
      },
    });
    /** Ein Fenster ist gespeichert. Scheitert danach ein anderes, ist dieses schon richtig; was inzwischen jemand daran geändert hat, bleibt offen. */
    function take(sent, answer) {
      const w = toDraft(answer);
      saved = [...saved.filter(x => x.id !== w.id), w];
      draft = draft.map(x => (x === sent ? w : x.key === sent.key ? { ...x, key: w.key, id: w.id, version: w.version } : x));
      if (selected === sent.key) selected = w.key;
    }

    function changed() {
      const args = [draft, selected, zone()];
      week.update(...args);
      drawSentence();
      keepFocus(windowList, drawWindows);
      bar.update();
    }
    function drawSentence() {
      replace(sentence, icon(draft.length ? 'calendar' : 'clock', { size: 22 }), h('div', {}, h('p', { class: 'win-says' }, windowsSentence(draft)), h('p', { class: 'muted small' }, t(draft.length ? 'groups.offered' : 'groups.offeredAlways')), installHint()));
    }
    /** Wozu die Richtlinie der Rechner passen muss: Der Server bietet nur an, installiert wird nach der Einstellung am Rechner. */
    function installHint() {
      const plan = mine().install;
      if (!plan || !draft.length) return null;
      if (dirty()) return h('p', { class: 'win-policy' }, t('groups.install.text'));
      return h('div', { class: 'win-policy' }, h('p', {}, t('groups.install', { when: daysPhrase(plan.day ? [plan.day] : DAYS), time: clockOf(plan.hour * 60), hours: plan.searchHours }), ' ', manage ? h('a', { href: '#/anbinden?gruppe=' + seg(id) }, t('groups.install.go')) : null),
        plan.warnings.map(w => h('p', { class: 'win-warn' }, icon('alert', { size: 15 }), h('span', {}, t(w.key, w.args)))));
    }
    function add() {
      const key = 'neu-' + Date.now();
      draft = [...draft, { key, days: ['saturday'], start: 22 * 60, duration: 8 * 60, weekOfMonth: null, timeZone: zone() }];
      selected = key;
      changed();
      /** @type {HTMLElement} */ (windowList.querySelector('.win-form .day-btn'))?.focus();
    }
    function drawWindows() {
      const zones = new Set(draft.map(w => w.timeZone));
      const tz = /** @type {HTMLSelectElement} */ (h('select', { class: 'input', disabled: !manage, 'data-focus': 'zone' }, zones.size > 1 ? h('option', { value: '' }, t('groups.zoneMixed')) : null, timeZoneOptions([zone()]).map(z => h('option', { value: z.value }, z.text))));
      tz.value = zones.size > 1 ? '' : zone();
      tz.addEventListener('change', () => { if (tz.value) { draft = draft.map(w => ({ ...w, timeZone: tz.value })); changed(); } });
      replace(windowList, draft.length ? h('ul', { class: 'win-items' }, draft.map(w => {
        const on = manage && w.key === selected;
        const text = windowPhrase(w);
        return h('li', { class: on && 'is-on' }, manage ? h('button', { type: 'button', class: 'win-item', 'aria-expanded': String(on), 'data-focus': 'item:' + w.key, onclick: () => { selected = on ? null : w.key; changed(); } }, h('span', { class: 'win-key', 'aria-hidden': 'true' }), h('span', {}, text), icon(on ? 'chevronUp' : 'chevronDown', { size: 15 })) : h('span', { class: 'win-item' }, h('span', { class: 'win-key', 'aria-hidden': 'true' }), text),
          on ? windowForm(w, (next) => { draft = draft.map(x => (x.key === w.key ? next : x)); changed(); }, () => { draft = draft.filter(x => x.key !== w.key); selected = null; changed(); }) : null);
      })) : h('p', { class: 'muted' }, t(manage ? 'groups.noWindowsManage' : 'groups.noWindows')),
      manage ? button({ label: 'groups.addWindow', icon: 'plus', focus: 'win-new', onClick: add }) : null,
      draft.length ? field(t('groups.field.zone'), tz, { help: t('groups.field.zoneHelp') }) : null);
    }
    function drawNext() {
      const m = mine();
      if (!m.windows.length) { replace(nextBox, null); return; }
      const rows = dates(m, plan.blackouts);
      replace(nextBox, card({ title: t('groups.next'), body: rows.length ? h('ul', { class: 'next-list' }, rows.slice(0, 6).map(x => h('li', { class: x.open ? 'is-open' : x.blackout && 'is-skipped' }, h('span', { class: 'next-day' }, dayTime(x.start)),
        h('span', { class: 'muted' }, !x.blackout ? t('groups.until', { at: dayTime(x.end) }) : x.blackout.reason ? t('groups.skippedReason', { reason: x.blackout.reason }) : t('groups.skipped'))))) : h('p', { class: 'muted' }, t('groups.noNext')) }));
    }
    function drawHead() {
      const own = status.groups.find(x => x.group.id === id);
      const counts = own?.counts;
      const name = shownName(group);
      replace(head, breadcrumb([{ text: t('groups.nav'), href: '#/rechner/gruppen' }, { text: name }]), pageHeader({
        title: name, icon: 'group', subtitle: h('span', { class: 'row' }, waveChip(group.wave), group.description || (id === UNASSIGNED ? t('groups.unassignedAbout') : null)),
        actions: manage ? [{ label: 'ui.common.edit', icon: 'edit', focus: 'edit', onClick: async () => { if (await editGroup(group)) refresh(); } }, id === UNASSIGNED ? null : { label: 'ui.common.delete', icon: 'trash', kind: 'danger', focus: 'delete', onClick: async () => { if (await deleteGroup(group)) { ctx.guard(() => false); ctx.navigate('#/rechner/gruppen'); } } }] : [],
      }));
      replace(top, counts?.computers ? h('section', { class: 'card cmp-hero' }, ring(counts, { size: 96 }), h('div', { class: 'cmp-hero-main' }, h('h2', { class: 'answer-title' }, t('computers.hero', { current: upToDate(counts), count: counts.computers })),
        h('p', { class: 'muted' }, t('groups.approved', { count: own.approved })), undecidedNote(counts), standingBar(counts), h('div', { class: 'pills' }, STANDINGS.filter(s => counts[s]).map(s => h('a', { class: 'pill', href: `#/rechner?gruppe=${seg(id)}&stand=${s}` }, h('span', { class: 'dot dot-' + TONES[s], 'aria-hidden': 'true' }), t('reports.standing.' + s), h('strong', {}, fmt.integer(counts[s])))))))
        : h('div', { class: 'stats' }, stat({ label: t('ui.nav.computers'), value: '0', icon: 'monitor', sub: t('groups.emptyHelp'), href: '#/rechner' })));
      replace(outlookBox, counts?.computers ? outlook(mine(), plan.blackouts, rollouts, group, counts, manage) : null);
      replace(blackoutBox, blackoutsCard({ blackouts: plan.blackouts, groups, groupId: id, onChange: refresh }));
    }
    function drawAll() { keepFocus(el, () => { drawHead(); drawNext(); changed(); }); }

    async function refresh() {
      try {
        const before = saved;
        await fetchAll(true);
        const now = mine().windows.map(toDraft);
        const same = JSON.stringify(now) === JSON.stringify(before.slice().sort((a, b) => now.findIndex(x => x.id === a.id) - now.findIndex(x => x.id === b.id)));
        if (!same && dirty()) bar.outdated(); else if (!same) { saved = now; draft = now.slice(); }
        drawAll();
      } catch (e) { if (!isAbort(e)) { if (e.status === 404) ctx.missing(); else console.warn(e); } }
    }
    const soon = debounce(refresh, 500);
    ctx.onDispose(live.on('computers', soon));
    ctx.onDispose(live.on('approvals', soon));
    ctx.onDispose(live.onResync(soon));
    ctx.onDispose(() => soon.cancel());

    drawAll();
    el.append(head, h('div', { class: 'stack grp-top' }, top, outlookBox), h('section', { class: 'card win-card' }, h('div', { class: 'card-head' }, h('h2', { class: 'card-title' }, icon('calendar', { size: 16 }), t('groups.windows'))),
      h('div', { class: 'win-layout' }, h('div', {}, week, sentence), windowList)), h('div', { class: 'grid-2 grp-below' }, nextBox, blackoutBox), bar);
  },
};

/** Eigene Änderungen auf einen neueren Stand übertragen: Neues bleibt, Geändertes gilt mit neuer Fassung, Gelöschtes bleibt gelöscht. */
function merge(before, draft, now) {
  const c = changesOf(before, draft);
  return [...now.filter(w => !c.remove.some(r => r.id === w.id)).map(w => { const own = c.update.find(u => u.id === w.id); return own ? { ...own, version: w.version } : w; }), ...c.create];
}
