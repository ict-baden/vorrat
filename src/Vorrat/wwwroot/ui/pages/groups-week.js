// SPDX-License-Identifier: MIT
// Wochenansicht der Wartungsfenster: mit der Maus aufziehen, verschieben, länger ziehen; mit der Tastatur über die Pfeiltasten.
// Dazu die Sätze, die ein Fenster beschreiben, und die kleine Woche auf den Karten.

import { t, h, svg, replace, announce, fmt, getLanguage, icon, keepFocus } from '../kit.js';
import { DAY, DAYS, clockOf, dayKind, endOffset, fromDrag, resize, segments, shift, weekMinute, weekOrder } from './groups-model.js';

const STEP = 30;
/** So weit muss die Maus wandern, bis aus einem Klick ein Ziehen wird. */
const SLOP = 4;

/** Name eines Wochentags, „long“ oder „short“. */
export function dayName(day, style = 'long') {
  return new Intl.DateTimeFormat(getLanguage(), { weekday: style, timeZone: 'UTC' }).format(new Date(Date.UTC(2024, 0, 1 + DAYS.indexOf(day)))); // der 1. Januar 2024 war ein Montag
}

/** Erster Tag der Woche in der Sprache: 1 = Montag … 7 = Sonntag. */
function firstDay() {
  try {
    const l = new Intl.Locale(getLanguage());
    return (l.getWeekInfo?.() || /** @type {any} */ (l).weekInfo)?.firstDay || 1;
  } catch { return 1; }
}

const endText = (w) => { const end = clockOf(w.start + w.duration); return end === '00:00' ? '24:00' : end; };

/** Tage als Teil eines Satzes: „samstags und sonntags“, „täglich“, „montags bis freitags“. */
export function daysPhrase(days) {
  const kind = dayKind(days);
  return kind === 'some' ? t('groups.onList', { days: fmt.list(days.map(d => t('groups.on.' + d))) }) : t('groups.on.' + kind);
}

/** Wann ein Fenster offen ist, als Teil eines Satzes: „samstags von 22:00 bis 06:00 Uhr am nächsten Tag“. */
export function windowPhrase(w) {
  const when = w.weekOfMonth ? t('groups.monthly.' + w.weekOfMonth, { days: fmt.list(w.days.map(d => dayName(d))) }) : daysPhrase(w.days);
  return t('groups.phrase', { when, start: clockOf(w.start), end: endText(w), offset: endOffset(w) });
}

/** Der Satz unter der Woche: „Installationen werden samstags von … angeboten.“ */
export function windowsSentence(windows) {
  const known = windows.filter(w => w.days.length);
  return known.length > 1 ? t('groups.sentenceMany', { phrases: known.map(windowPhrase).join('; ') }) : known.length ? t('groups.sentence', { phrases: windowPhrase(known[0]) }) : t('groups.sentenceAlways');
}

/** Kleine Woche ohne Bedienung für eine Karte. Ohne Fenster ist alles gefüllt: jederzeit. */
export function miniWeek(windows) {
  const [W, H, gap] = [20, 34, 4];
  const order = weekOrder(firstDay());
  const bars = windows.flatMap(segments);
  return svg('svg', { class: 'mini-week', viewBox: `0 0 ${7 * W + 6 * gap} ${H + 16}`, role: 'img', 'aria-label': windowsSentence(windows) }, order.map((day, i) => {
    const x = i * (W + gap);
    return svg('g', {}, svg('rect', { class: 'mini-day', x, y: 0, width: W, height: H, rx: 4 }),
      (windows.length ? bars.filter(b => b.day === day) : [{ from: 0, to: DAY }]).map(b => svg('rect', { class: windows.length ? 'mini-open' : 'mini-open mini-any', x, y: b.from / DAY * H, width: W, height: Math.max(2, (b.to - b.from) / DAY * H), rx: 3 })),
      svg('text', { class: 'mini-label', x: x + W / 2, y: H + 13, 'text-anchor': 'middle' }, dayName(DAYS[day], 'narrow')));
  }));
}

/**
 * Wochenansicht.
 * @param {{windows: object[], editable: boolean, timeZone: string, onChange: (windows: object[], key: string) => void, onSelect: (key: string|null) => void, onOpen: (key: string) => void}} o
 *   windows wie in groups-model.js; onChange bekommt alle Fenster neu, key ist das bewegte; onOpen: Eingabetaste oder Doppelklick
 * @returns {HTMLElement & {update: (windows: object[], selected: string|null, timeZone?: string) => void}}
 */
export function weekView(o) {
  let windows = o.windows;
  let selected = null;
  let timeZone = o.timeZone;
  let drag = null;
  let fresh = 0;
  const order = weekOrder(firstDay());
  const columns = new Map();
  const live = h('div', { class: 'wk-tip', hidden: true });
  const body = h('div', { class: 'wk-body' }, h('div', { class: 'wk-hours', 'aria-hidden': 'true' }, [0, 3, 6, 9, 12, 15, 18, 21, 24].map(n => h('span', { style: { top: n / 24 * 100 + '%' } }, String(n).padStart(2, '0') + ':00'))),
    order.map((day) => { const col = h('div', { class: ['wk-day', day > 4 && 'is-weekend'], dataset: { day: String(day) } }); columns.set(day, col); return col; }));
  const root = /** @type {any} */ (h('div', { class: ['wk', o.editable && 'is-editable'], role: 'group', 'aria-label': t('groups.week') },
    h('div', { class: 'wk-head', 'aria-hidden': 'true' }, h('span'), order.map(day => h('span', { class: day > 4 && 'is-weekend' }, h('span', { class: 'wk-long' }, dayName(DAYS[day], 'long')), h('span', { class: 'wk-short' }, dayName(DAYS[day], 'short'))))), body, live));

  /** Minute der Woche unter dem Zeiger; außerhalb gilt der nächste Rand. */
  function minuteAt(e) {
    const boxes = order.map(day => [day, columns.get(day).getBoundingClientRect()]);
    const [day, box] = boxes.find(([, b]) => e.clientX < b.right) || boxes.at(-1);
    return { day, minute: Math.min(DAY, Math.max(0, (e.clientY - box.top) / box.height * DAY)) };
  }
  const place = (day) => order.indexOf(day);
  const snap = (x) => Math.round(x / STEP) * STEP;

  function block(w, s, ghost) {
    const night = s.first && s.last;
    const el = h(o.editable && s.first && !ghost ? 'button' : 'div', {
      type: o.editable && s.first && !ghost ? 'button' : undefined, class: ['wk-win', w.key === selected && 'is-on', s.first && 'is-first', s.last && 'is-last', ghost && 'is-new', w.weekOfMonth && 'is-monthly'], dataset: { key: w.key, origin: s.origin },
      style: { top: s.from / DAY * 100 + '%', height: (s.to - s.from) / DAY * 100 + '%' },
      ...(s.first && !ghost ? { 'data-focus': `win:${w.key}:${s.origin}`, 'aria-label': t('groups.windowLabel', { phrase: windowPhrase(w) }), 'aria-pressed': o.editable ? String(w.key === selected) : undefined, 'aria-describedby': o.editable ? 'wk-keys' : undefined } : { 'aria-hidden': 'true' }),
    }, o.editable && s.first ? h('span', { class: 'wk-grip wk-grip-top', dataset: { edge: 'start' } }) : null,
    s.to - s.from >= 60 ? h('span', { class: 'wk-time' }, night ? clockOf(w.start) + '–' + endText(w) : s.first ? clockOf(w.start) : s.last ? '–' + endText(w) : '') : null,
    w.weekOfMonth && s.first && s.to - s.from >= 120 ? h('span', { class: 'wk-note' }, t('groups.monthlyShort.' + w.weekOfMonth)) : null,
    o.editable && s.last ? h('span', { class: 'wk-grip wk-grip-end', dataset: { edge: 'end' } }) : null);
    return el;
  }

  function draw() {
    const shown = drag?.now && drag.kind !== 'new' ? windows.map(w => (w.key === drag.now.key ? drag.now : w)) : windows;
    const now = weekMinute(new Date(), timeZone);
    for (const [day, col] of columns) {
      replace(col, shown.flatMap(w => segments(w).filter(s => s.day === day).map(s => block(w, s, false))), drag?.kind === 'new' && drag.now ? segments(drag.now).filter(s => s.day === day).map(s => block(drag.now, s, true)) : null,
        Math.floor(now / DAY) === day ? h('i', { class: 'wk-now', style: { top: now % DAY / DAY * 100 + '%' }, title: t('groups.now') }) : null);
    }
    live.hidden = !drag?.now;
    if (drag?.now) live.textContent = windowPhrase(drag.now);
  }
  const redraw = () => keepFocus(root, draw);

  function commit(next) {
    windows = windows.map(w => (w.key === next.key ? next : w));
    o.onChange(windows, next.key);
    announce(windowPhrase(next));
  }

  // ----- Maus, Stift, Finger -----
  function stop() {
    window.removeEventListener('pointermove', onMove);
    window.removeEventListener('pointerup', onUp);
    window.removeEventListener('pointercancel', onCancel);
    document.removeEventListener('keydown', onEsc, true);
    root.classList.remove('is-dragging');
  }
  function onMove(e) {
    if (e.pointerId !== drag.id) return;
    if (!drag.now && Math.hypot(e.clientX - drag.x, e.clientY - drag.y) < SLOP) return;
    const at = minuteAt(e);
    root.classList.add('is-dragging');
    if (drag.kind === 'new') {
      // nach rechts über den Rand eines Tages hinaus geht es am nächsten weiter, rückwärts nicht
      const days = Math.max(0, place(at.day) - place(drag.day));
      drag.now = { ...fromDrag(drag.day * DAY + drag.minute, (drag.day + days) * DAY + at.minute, STEP), key: 'new', weekOfMonth: null, timeZone };
    } else if (drag.kind === 'move') drag.now = shift(drag.window, place(at.day) - place(drag.day), snap(at.minute - drag.minute));
    else drag.now = resize(drag.window, drag.kind, snap((place(at.day) - place(drag.day)) * DAY + at.minute - drag.minute));
    draw();
  }
  function onUp(e) {
    if (e.pointerId !== drag.id) return;
    const { kind, now, window: w, touch } = drag;
    const at = minuteAt(e);
    stop();
    drag = null;
    if (kind === 'new' && (now || touch)) {
      const made = { ...(now || { ...fromDrag(at.day * DAY + Math.floor(at.minute / 60) * 60, at.day * DAY + Math.floor(at.minute / 60) * 60 + 120), weekOfMonth: null, timeZone }), key: 'neu-' + (++fresh) + '-' + Date.now() };
      windows = [...windows, made];
      o.onChange(windows, made.key);
      announce(windowPhrase(made));
    } else if (now) commit(now); else { draw(); o.onSelect(w ? w.key : null); }
    if (w) /** @type {HTMLElement} */ (root.querySelector(`button[data-key="${CSS.escape(w.key)}"]`))?.focus({ preventScroll: true });
  }
  function onCancel() { stop(); drag = null; draw(); }
  function onEsc(e) { if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); onCancel(); } }

  if (o.editable) {
    body.addEventListener('pointerdown', (e) => {
      if (e.button !== 0 || drag) return;
      const target = /** @type {HTMLElement} */ (e.target);
      const win = /** @type {HTMLElement} */ (target.closest('.wk-win'));
      if (!win && !target.closest('.wk-day')) return;
      const at = minuteAt(e);
      const w = win ? windows.find(x => x.key === win.dataset.key) : null;
      const kind = w ? /** @type {HTMLElement} */ (target.closest('[data-edge]'))?.dataset.edge || 'move' : 'new';
      drag = { id: e.pointerId, kind, window: w, x: e.clientX, y: e.clientY, day: at.day, minute: at.minute, now: null, touch: e.pointerType === 'touch' };
      if (e.pointerType !== 'touch') e.preventDefault(); // kein Markieren von Text
      window.addEventListener('pointermove', onMove);
      window.addEventListener('pointerup', onUp);
      window.addEventListener('pointercancel', onCancel);
      document.addEventListener('keydown', onEsc, true);
    });
    body.addEventListener('dblclick', (e) => { const win = /** @type {HTMLElement} */ (/** @type {HTMLElement} */ (e.target).closest('.wk-win')); if (win) o.onOpen(win.dataset.key); });
    // ----- Tastatur -----
    body.addEventListener('keydown', (e) => {
      const el = /** @type {HTMLElement} */ (/** @type {HTMLElement} */ (e.target).closest('.wk-win'));
      const w = el && windows.find(x => x.key === el.dataset.key);
      if (!w || e.ctrlKey || e.metaKey || e.altKey) return;
      const by = { ArrowUp: -STEP, ArrowDown: STEP }[e.key];
      const days = { ArrowLeft: -1, ArrowRight: 1 }[e.key];
      let next = null;
      if (by) next = e.shiftKey ? resize(w, 'end', by) : shift(w, 0, by);
      else if (days) next = shift(w, days, 0);
      else if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); o.onOpen(w.key); return; }
      else if (e.key === 'Delete') { e.preventDefault(); windows = windows.filter(x => x !== w); o.onChange(windows, w.key); announce(t('groups.windowRemoved')); return; }
      if (!next) return;
      e.preventDefault();
      const origin = DAYS.indexOf(el.dataset.origin);
      commit(next);
      // der Block steht nun woanders: dem Tag folgen, auf dem der Fokus lag
      const went = days || (by && !e.shiftKey ? Math.floor((w.start + by) / DAY) : 0);
      const day = DAYS[(origin + went + 7) % 7];
      /** @type {HTMLElement} */ (root.querySelector(`[data-focus="win:${CSS.escape(w.key)}:${day}"]`))?.focus({ preventScroll: true });
    });
    root.append(h('p', { class: 'wk-hint muted small', id: 'wk-keys' }, icon('info', { size: 14 }), h('span', {}, t('groups.weekHint'))));
  }
  root.update = (next, key, zone) => { windows = next; selected = key; if (zone) timeZone = zone; if (!drag) redraw(); };
  draw();
  return root;
}
