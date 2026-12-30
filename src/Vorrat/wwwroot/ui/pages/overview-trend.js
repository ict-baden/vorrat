// SPDX-License-Identifier: MIT
// Verlauf der Übersicht: Anteil der aktuellen Rechner je Tag als Fläche mit Linie. Maus und Pfeiltasten zeigen einen Tag.

import { t, h, svg, fmt, replace } from '../kit.js';
import { trendPoints } from './overview-logic.js';

const MIN_HEIGHT = 200;
const LEFT = 44;
const RIGHT = 10;
const TOP = 12;
const BOTTOM = 26;

/** Mittag UTC eines Tags in der Zeit dieses Rechners bleibt derselbe Tag; Mitternacht läge westlich davon am Vortag. */
const dayOf = (p) => new Date(p.time + 43_200_000);

/**
 * Verlauf.
 * @param {Array<{day: string, total: object}>} items aus GET /reports/trend
 * @param {object} ctx Seitenkontext
 */
export function trendChart(items, ctx) {
  const points = trendPoints(items);
  const plot = h('div', { class: 'trend-plot', tabindex: '0', role: 'group', 'aria-label': t('overview.trend.label') });
  const tip = h('div', { class: 'chart-tip trend-tip', hidden: true, 'aria-hidden': 'true' });
  const live = h('div', { class: 'sr-only', 'aria-live': 'polite' });
  const known = points.filter(p => p.percent != null);
  const root = h('div', { class: 'trend' }, plot, tip, live,
    h('details', { class: 'more trend-table' }, h('summary', {}, t('overview.trend.table')), h('div', { class: 'trend-rows' }, h('table', { class: 'tbl-table' },
      h('thead', {}, h('tr', {}, h('th', { scope: 'col' }, t('overview.trend.day')), h('th', { scope: 'col', class: 'num' }, t('reports.standing.current')), h('th', { scope: 'col', class: 'num' }, t('overview.trend.share')))),
      h('tbody', {}, [...known].reverse().map(p => h('tr', {}, h('th', { scope: 'row' }, fmt.date(dayOf(p))), h('td', { class: 'num' }, t('overview.ofCount', { current: p.current, count: p.computers })), h('td', { class: 'num' }, fmt.percent(p.percent / 100)))))))));
  let at = -1;
  let xOf = null;
  let mark = null;
  let height = MIN_HEIGHT;

  function draw() {
    const width = plot.clientWidth || 640;
    height = Math.max(MIN_HEIGHT, plot.clientHeight);
    const right = width - RIGHT;
    const bottom = height - BOTTOM;
    const step = (right - LEFT) / Math.max(1, points.length - 1);
    xOf = (i) => LEFT + i * step;
    const yOf = (v) => bottom - (v / 100) * (bottom - TOP);
    const el = svg('svg', { width, height, viewBox: `0 0 ${width} ${height}`, class: 'trend-svg', 'aria-hidden': 'true' });
    const id = 'trend-fill';
    el.append(svg('defs', {}, svg('linearGradient', { id, x1: 0, y1: 0, x2: 0, y2: 1 }, svg('stop', { offset: 0, class: 'trend-from' }), svg('stop', { offset: 1, class: 'trend-to' }))));
    for (const v of [0, 50, 100]) el.append(svg('line', { x1: LEFT, x2: right, y1: yOf(v), y2: yOf(v), class: v ? 'trend-grid' : 'trend-axis' }), svg('text', { x: LEFT - 8, y: yOf(v) + 4, class: 'trend-text', 'text-anchor': 'end' }, fmt.percent(v / 100)));
    // Monatsanfänge; am Rand ist für die Beschriftung kein Platz
    points.forEach((p, i) => {
      if (!p.day.endsWith('-01') || xOf(i) > right - 34) return;
      el.append(svg('line', { x1: xOf(i), x2: xOf(i), y1: bottom, y2: bottom + 5, class: 'trend-axis' }), svg('text', { x: xOf(i), y: height - 6, class: 'trend-text', 'text-anchor': 'middle' }, fmt.day(dayOf(p))));
    });
    // zusammenhängende Strecken; Tage ohne Aufzeichnung bleiben Lücken
    let run = [];
    const flush = () => {
      if (!run.length) return;
      const line = run.map(([x, y], i) => `${i ? 'L' : 'M'}${x.toFixed(1)} ${y.toFixed(1)}`).join('');
      if (run.length > 1) el.append(svg('path', { d: `${line}L${run.at(-1)[0].toFixed(1)} ${bottom}L${run[0][0].toFixed(1)} ${bottom}Z`, fill: `url(#${id})` }), svg('path', { d: line, class: 'trend-line' }));
      else el.append(svg('circle', { cx: run[0][0], cy: run[0][1], r: 2, class: 'trend-dot' }));
      run = [];
    };
    points.forEach((p, i) => { if (p.percent == null) flush(); else run.push([xOf(i), yOf(p.percent)]); });
    flush();
    const last = points.findLastIndex(p => p.percent != null);
    mark = svg('g', { class: 'trend-mark' }, svg('line', { y1: TOP, y2: bottom, class: 'trend-cross' }), svg('circle', { r: 5, class: 'trend-dot' }));
    el.append(svg('circle', { cx: xOf(last), cy: yOf(points[last]?.percent ?? 0), r: 4.5, class: 'trend-dot' }), mark);
    mark.setAttribute('visibility', 'hidden');
    replace(plot, el);
    if (at >= 0) show(at);
  }

  function show(i, say = false) {
    const p = points[i];
    if (!p || p.percent == null || !mark) return;
    at = i;
    const x = xOf(i);
    const y = height - BOTTOM - (p.percent / 100) * (height - BOTTOM - TOP);
    mark.setAttribute('visibility', 'visible');
    mark.firstElementChild.setAttribute('x1', x);
    mark.firstElementChild.setAttribute('x2', x);
    mark.lastElementChild.setAttribute('cx', x);
    mark.lastElementChild.setAttribute('cy', y);
    const text = t('overview.ofCount', { current: p.current, count: p.computers });
    replace(tip, h('div', { class: 'chart-tip-time' }, fmt.date(dayOf(p))), h('strong', { class: 'trend-tip-value' }, fmt.percent(p.percent / 100)), h('div', { class: 'chart-tip-label' }, text));
    tip.hidden = false;
    tip.style.left = Math.min(Math.max(0, x + 12), plot.clientWidth - tip.offsetWidth) + 'px';
    if (x + 12 + tip.offsetWidth > plot.clientWidth) tip.style.left = Math.max(0, x - 12 - tip.offsetWidth) + 'px';
    tip.style.top = Math.max(0, y - 60) + 'px';
    if (say) live.textContent = `${fmt.date(dayOf(p))}: ${fmt.percent(p.percent / 100)}, ${text}`;
  }
  function hide() { at = -1; tip.hidden = true; mark?.setAttribute('visibility', 'hidden'); }

  plot.addEventListener('pointermove', (e) => { const i = Math.round((e.clientX - plot.getBoundingClientRect().left - LEFT) / (xOf(1) - xOf(0) || 1)); show(Math.min(points.length - 1, Math.max(0, i))); });
  plot.addEventListener('pointerleave', hide);
  plot.addEventListener('blur', hide);
  plot.addEventListener('focus', () => { if (plot.matches(':focus-visible')) show(points.length - 1, true); });
  plot.addEventListener('keydown', (e) => {
    const go = { ArrowLeft: at - 1, ArrowRight: at + 1, Home: points.findIndex(p => p.percent != null), End: points.length - 1 }[e.key];
    if (go == null) return;
    e.preventDefault();
    let i = Math.min(points.length - 1, Math.max(0, go));
    while (points[i]?.percent == null && i > 0 && i < points.length - 1) i += go < at ? -1 : 1;
    show(i, true);
  });
  const ro = new ResizeObserver(draw);
  ro.observe(plot);
  ctx.onDispose(() => ro.disconnect());
  return root;
}
