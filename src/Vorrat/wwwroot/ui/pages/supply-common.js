// SPDX-License-Identifier: MIT
// Was Abgleich, Update-Dateien, Übergabe und Einrichtung gemeinsam zeigen.

import { t, h, button, errorText, fmt, getLanguage, icon, store } from '../kit.js';
import { fingerprintGroups, troubleOf } from './transfer-model.js';

/**
 * Kopf einer Seite: Bild, ein Satz groß, was er bedeutet, der nächste Schritt.
 * @param {{art?: Node|null, title: string, sub?: string|Node|null, body?: any, actions?: Array<object|Node|null>, id?: string}} o fertige Texte
 */
export function hero(o) {
  const actions = (o.actions || []).filter(Boolean).map(a => (a instanceof Node ? a : button(a)));
  return h('section', { class: ['card', 'sup-hero', !o.art && 'sup-hero-wide'] }, o.art,
    h('div', { class: 'sup-hero-text' }, h('h2', { class: 'answer-title' }, o.title), o.sub ? h('p', { class: 'answer-text' }, o.sub) : null, o.body, actions.length ? h('div', { class: 'sup-hero-actions' }, actions) : null));
}

/**
 * Angabe mit Beschriftung, Wert, Zusatz und Weg zum Ändern.
 * @param {{icon: string, label: string, value: string|Node, sub?: string|Node|null, foot?: Node|null}} o fertige Texte
 */
export const fact = (o) => h('section', { class: 'sup-fact' }, h('h3', { class: 'sup-fact-label' }, icon(o.icon, { size: 16 }), o.label), h('div', { class: 'sup-fact-value' }, o.value),
  o.sub ? h('div', { class: 'sup-fact-sub' }, o.sub) : null, o.foot ? h('div', { class: 'sup-fact-foot' }, o.foot) : null);

/** Knopf, der wie ein Verweis aussieht; label ist ein Sprachschlüssel, focus der Schlüssel für keepFocus(). */
export const textButton = (label, onClick, focus) => h('button', { type: 'button', class: 'linklike', 'data-focus': focus, onclick: onClick }, t(label));

/** Hinweis in der Demo: Was fehlt, fehlt mit Absicht. Außerhalb der Demo null. */
export const demoNote = (key) => (store.info?.demo ? h('p', { class: 'demo-note' }, icon('info', { size: 16 }), h('span', {}, t(key))) : null);

/**
 * Fingerabdruck in acht Gruppen, groß zum Vorlesen. Screenreader hören Gruppe für Gruppe, Ziffer für Ziffer.
 * @param {string} text
 * @param {{small?: boolean, label?: string}} [o] label: fertiger Text
 */
export function fingerprint(text, o = {}) {
  return h('ol', { class: ['finger', o.small && 'finger-small'], 'aria-label': o.label || t('transfer.fingerprint') }, fingerprintGroups(text).map((g, i) =>
    h('li', {}, h('small', { 'aria-hidden': 'true' }, String(i + 1)), h('span', { 'aria-hidden': 'true' }, g), h('span', { class: 'sr-only' }, g.split('').join(' ')))));
}

const TROUBLE_ICON = { damaged: 'block', unreadable: 'help', unknown: 'user', older: 'history', incomplete: 'layers', base: 'layers', space: 'save', folder: 'folder', interrupted: 'power', running: 'clock', filesMissing: 'clock', nothing: 'success', other: 'alert' };
const TROUBLE_BAD = ['damaged', 'unreadable'];

/**
 * Hindernis mit Überschrift, dem Satz des Servers und einem Rat.
 * @param {{key?: string, code?: string, args?: object}} error
 * @param {Array<object|Node|null>} [actions]
 */
export function trouble(error, actions = []) {
  const kind = troubleOf(error);
  const list = actions.filter(Boolean).map(a => (a instanceof Node ? a : button(a)));
  return h('section', { class: ['sup-trouble', TROUBLE_BAD.includes(kind) && 'is-bad'], role: 'alert' }, h('span', { class: 'sup-trouble-icon' }, icon(TROUBLE_ICON[kind], { size: 22 })),
    h('div', {}, h('h3', {}, t('transfer.trouble.' + kind)), h('p', {}, errorText(error)), h('p', { class: 'muted' }, t('transfer.trouble.' + kind + '.advice')), list.length ? h('div', { class: 'sup-hero-actions' }, list) : null));
}

/**
 * Auswahl eines von wenigen Wegen, mit Symbol, Erklärung und Angabe am Rand.
 * @param {{name: string, legend: string|null, value: any, options: Array<{value: string, icon?: string, title: string, text?: string|null, side?: string|null, disabled?: boolean}>, onChange: (value: string) => void}} o fertige Texte
 * @returns {HTMLFieldSetElement}
 */
export function options(o) {
  return /** @type {any} */ (h('fieldset', { class: 'sup-option-list' }, o.legend ? h('legend', {}, o.legend) : null, o.options.map(x => h('label', { class: 'sup-option' },
    h('input', { type: 'radio', name: o.name, value: x.value, checked: x.value === o.value, disabled: x.disabled, onchange: () => o.onChange(x.value) }), x.icon ? icon(x.icon, { size: 20 }) : h('span'),
    h('span', { class: 'sup-option-text' }, h('strong', {}, x.title), x.text ? h('span', {}, x.text) : null), x.side ? h('span', { class: 'sup-option-side' }, x.side) : null))));
}

/**
 * Wenige große Zahlen nebeneinander.
 * @param {Array<[string, string]|null>} items Beschriftung und Wert, fertige Texte
 */
export const sums = (items) => h('dl', { class: 'sup-sum' }, items.filter(Boolean).map(([label, value]) => h('div', {}, h('dt', {}, label), h('dd', {}, value))));

/** Uhrzeit „03:00“ in der Schreibweise der Sprache. */
export function clock(time) {
  const [hour, minute] = time.split(':').map(Number);
  return new Date(2026, 0, 1, hour, minute).toLocaleTimeString(getLanguage(), { hour: '2-digit', minute: '2-digit' });
}

/** Zeitpunkt, wie man ihn sagt: heute, morgen und gestern mit Namen, sonst das Datum. */
export function moment(value, now = new Date()) {
  const d = new Date(value);
  const days = Math.round((new Date(d.getFullYear(), d.getMonth(), d.getDate()).getTime() - new Date(now.getFullYear(), now.getMonth(), now.getDate()).getTime()) / 86_400_000);
  const time = clock(d.getHours() + ':' + d.getMinutes());
  const key = { '-1': 'yesterday', 0: 'today', 1: 'tomorrow' }[days];
  return key ? t('sync.when.' + key, { time }) : t('sync.when.date', { date: fmt.date(d), time });
}
