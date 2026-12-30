// SPDX-License-Identifier: MIT
// Zeichnungen für Abgleich und Übergabe. Farben kommen aus supply.css; was sie bedeuten, sagt immer ein Text daneben.

import { h, svg } from '../kit.js';

/** Weg des Datenträgers vom Büro ins Anlagennetz, auch in supply.css (offset-path). */
const ROUTE = 'M226 142 C268 142 288 78 360 78 S452 142 494 142';

/** Lagerkiste aus dem App-Symbol, 24 × 20 um die Mitte. */
const crate = (x, y, scale = 1) => svg('g', { class: 'art-crate', transform: `translate(${x} ${y}) scale(${scale})` },
  svg('path', { d: 'M-12 -8V6a3 3 0 0 0 3 3H9a3 3 0 0 0 3-3V-8' }), svg('path', { d: 'M-12 1H12' }), svg('path', { d: 'M0-14V-5M-4-8.5 0-4.5 4-8.5' }));

/** Ein Server als Kasten mit der Kiste darin. on: hervorgehoben. */
const server = (x, y, on) => svg('g', { class: ['art-server', on && 'is-here'] },
  svg('rect', { x, y, width: 56, height: 68, rx: 9 }), crate(x + 28, y + 32, 1.15), svg('path', { class: 'art-foot', d: `M${x + 17} ${y + 57}h22` }));

const windows = (x, y, cols, rows) => Array.from({ length: cols * rows }, (_, i) => svg('rect', { class: 'art-window', x: x + (i % cols) * 25, y: y + Math.floor(i / cols) * 25, width: 14, height: 14, rx: 2.5 }));

const monitor = (x, y) => svg('g', { class: 'art-monitor' }, svg('rect', { x, y, width: 34, height: 23, rx: 4 }), svg('path', { d: `M${x + 17} ${y + 23}v7M${x + 9} ${y + 30}h16` }), svg('path', { class: 'art-tick', d: `M${x + 11} ${y + 12}l4 4 8-8` }));

/**
 * Der Weg eines Pakets: Büro mit Internet, Datenträger über die Grenze, Werk.
 * @param {{here: 'office'|'plant', moving?: boolean, labels: Array<{title: string, text: string}>, you: string}} o fertige Texte
 */
export function transferScene(o) {
  const picture = svg('svg', { class: ['art', 'art-scene', o.moving && 'is-moving'], viewBox: '24 18 676 168', 'aria-hidden': 'true', focusable: 'false' },
    svg('path', { class: 'art-ground', d: 'M34 176H690' }),
    // Büro
    svg('rect', { class: 'art-house', x: 54, y: 66, width: 98, height: 110, rx: 7 }), windows(71, 80, 3, 3), svg('path', { class: 'art-door', d: 'M95 176v-15h16v15' }),
    svg('path', { class: 'art-cloud', d: 'M178 72h42a13 13 0 0 0 1-26 19 19 0 0 0-36-4 15 15 0 0 0-7 30Z' }), svg('path', { class: 'art-arrow', d: 'M198 80v18M192 92.5l6 6 6-6' }),
    server(170, 108, o.here === 'office'),
    // Grenze
    svg('g', { class: 'art-fence' }, svg('path', { d: 'M328 118v58M344 118v58M360 118v58M376 118v58M392 118v58' }), svg('path', { d: 'M322 132h76M322 158h76' })),
    svg('path', { class: 'art-route', d: ROUTE }),
    svg('g', { class: 'art-carrier' }, svg('rect', { x: -27, y: -16, width: 44, height: 32, rx: 7 }), svg('path', { class: 'art-plug', d: 'M17 -9h13v18H17' }), crate(-5, 3, 0.8)),
    // Werk
    server(494, 108, o.here === 'plant'),
    svg('path', { class: 'art-chimney', d: 'M664 176V44h15v132' }),
    svg('path', { class: 'art-house', d: 'M562 176V98l34-22v22l34-22v22l34-22v100Z' }), monitor(574, 122), monitor(617, 122));
  return h('figure', { class: 'scene' }, picture, h('figcaption', { class: 'scene-labels' }, o.labels.map((x, i) => {
    const here = (i === 0 && o.here === 'office') || (i === 2 && o.here === 'plant');
    return h('div', { class: ['scene-label', here && 'is-here'] }, h('strong', {}, x.title), h('span', {}, x.text), here ? h('span', { class: 'scene-you' }, o.you) : null);
  })));
}

const BADGE = {
  ok: 'M-7 0.5 -2 5.5 7-4.5', failed: 'M-5.5-5.5 5.5 5.5M5.5-5.5-5.5 5.5', offline: 'M-7-7 7 7', waiting: 'M0-6.5V0.5L4.5 3.5', empty: 'M-6 0h0.01M0 0h0.01M6 0h0.01',
};

/**
 * Verbindung zwischen Microsoft und diesem Server.
 * @param {'ok'|'running'|'failed'|'offline'|'waiting'|'empty'} state
 */
export function linkArt(state) {
  return svg('svg', { class: ['art', 'art-link', 'is-' + state], viewBox: '0 0 260 96', 'aria-hidden': 'true', focusable: 'false' },
    svg('g', { class: 'art-globe' }, svg('circle', { cx: 44, cy: 48, r: 33 }), svg('ellipse', { cx: 44, cy: 48, rx: 14, ry: 33 }), svg('path', { d: 'M11 48h66M16 31h56M16 65h56' })),
    svg('path', { class: 'art-line', d: 'M88 48H188' }),
    state === 'running' ? svg('g', { class: 'art-flow' }, [0, 1, 2].map(i => svg('circle', { class: 'art-dot art-dot-' + i, cx: 92, cy: 48, r: 5 }))) : svg('g', { class: 'art-badge', transform: 'translate(138 48)' }, svg('circle', { r: 16 }), svg('path', { d: BADGE[state] || BADGE.empty })),
    server(196, 14, true));
}
