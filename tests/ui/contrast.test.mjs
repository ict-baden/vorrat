// SPDX-License-Identifier: MIT
// Kontrast der Farbschlüssel (WCAG 2.1 AA) in hell und dunkel, gelesen aus ui/style.css.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { join, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const css = readFileSync(join(dirname(fileURLToPath(import.meta.url)), '..', '..', 'src', 'Vorrat', 'wwwroot', 'ui', 'style.css'), 'utf8');

function block(selector) {
  const i = css.indexOf(selector + ' {');
  assert.ok(i >= 0, 'Block fehlt: ' + selector);
  const body = css.slice(i, css.indexOf('}', i));
  const vars = {};
  for (const m of body.matchAll(/--([\w-]+):\s*(#[0-9a-fA-F]{6})/g)) vars[m[1]] = m[2];
  return vars;
}

function lum(hex) {
  const c = [1, 3, 5].map(i => parseInt(hex.slice(i, i + 2), 16) / 255).map(v => (v <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4));
  return 0.2126 * c[0] + 0.7152 * c[1] + 0.0722 * c[2];
}

function ratio(a, b) {
  const [x, y] = [lum(a), lum(b)].sort((p, q) => q - p);
  return (x + 0.05) / (y + 0.05);
}

const light = block(':root');
const dark = { ...light, ...block(':root[data-theme="dark"]') };

for (const [name, v] of [['hell', light], ['dunkel', dark]]) {
  test(`Kontrast ${name}: Texte mindestens 4,5:1, Bedienelemente 3:1`, () => {
    const text = [
      ['ink', 'surface'], ['ink', 'page'], ['ink-2', 'surface'], ['muted', 'surface'], ['muted', 'page'], ['muted', 'surface-2'], ['ink-2', 'surface-2'],
      ['accent', 'surface'], ['accent', 'page'], ['accent-ink', 'accent'], ['accent', 'accent-soft'], ['ink', 'sel'],
      ['good-text', 'surface'], ['warning-text', 'surface'], ['warning-text', 'warning-bg'], ['critical-text', 'surface'],
      ['ink', 'danger-bg'], ['ink', 'warning-bg'], ['ink', 'good-bg'],
    ];
    for (const [fg, bg] of text) {
      const r = ratio(v[fg], v[bg]);
      assert.ok(r >= 4.5, `${fg} auf ${bg}: ${r.toFixed(2)}:1`);
    }
    for (const [fg, bg] of [['field', 'surface'], ['good', 'surface'], ['critical', 'surface']]) {
      const r = ratio(v[fg], v[bg]);
      assert.ok(r >= 3, `${fg} auf ${bg}: ${r.toFixed(2)}:1`);
    }
  });
}

test('Akzent bleibt blau und damit von den Zustandsfarben unterscheidbar', () => {
  for (const c of [light.accent, dark.accent]) {
    const [r, g, b] = [1, 3, 5].map(i => parseInt(c.slice(i, i + 2), 16));
    assert.ok(b > g && g > r, c);
  }
});
