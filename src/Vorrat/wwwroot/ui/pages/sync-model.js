// SPDX-License-Identifier: MIT
// Reine Hilfen für Abgleich, Auswahl und Update-Dateien, ohne DOM (Tests: tests/ui/supply.test.mjs).

import { fold, isoDay } from '../util.js';

/** Produkte aus dem Vorschlag, deren Name bei Microsoft wenig verrät. text: Teil des Sprachschlüssels sync.product.<text>, group: Überschrift. */
export const PRODUCTS = {
  '72e7624a-5b00-45d2-b92f-e561c0a6a160': { text: 'win11', group: 'client' },
  'b3c75dc1-155f-4be4-b015-3f1a91758e52': { text: 'win10', group: 'client' },
  'a3c2375d-0c8a-42f9-bce0-28333e198407': { text: 'win10old', group: 'client' },
  'd2085b71-5f1f-43a9-880d-ed159016d5c6': { text: 'ltsc', group: 'client' },
  'b256987d-4693-4c87-955d-dbb9341205eb': { text: 'server2025', group: 'server' },
  '71718f13-7324-4b0f-8f9e-2ca9dc978e53': { text: 'server2022', group: 'server' },
  'f702a48c-919b-45d6-9aef-ca4248d50397': { text: 'server2019', group: 'server' },
  '569e8e8f-c6cd-42c8-92a3-efbb20a0f6f5': { text: 'server2016', group: 'server' },
  '8c3fcc84-7410-4a95-8b89-a166a0190486': { text: 'defender', group: 'protection' },
};

/** Reihenfolge der Gruppen im Vorschlag. */
export const PRODUCT_GROUPS = ['client', 'server', 'protection'];

/** Arten von Updates mit Erklärung (sync.kind.<text>), die wichtigste zuerst. */
export const KINDS = {
  '0fa1201d-4330-4fa8-8ae9-b877473b6441': 'security',
  'e6cf1350-c01b-414d-a61f-263d14d133b4': 'critical',
  'e0789628-ce08-4437-be74-2495b842f43b': 'definitions',
  '28bc880e-0592-4cbf-8f95-c79b17911d5f': 'rollups',
  'cd5ffd1e-e932-4e3a-bf74-18bf0b1bbd83': 'updates',
  '68c5b0a3-d1a6-4553-ae49-01d3a7827828': 'servicePacks',
  'b54e7d24-7add-428f-8b75-90a396fa584f': 'featurePacks',
  'b4832bd8-e735-4761-8daf-37f882276dab': 'tools',
  '3689bdc8-b205-4af4-8d4a-a63924c5e9d5': 'upgrades',
};

/** Arten in der Reihenfolge, in der man über sie nachdenkt; unbekannte zuletzt nach Namen. */
export function sortKinds(list) {
  const order = Object.keys(KINDS);
  const place = (x) => { const i = order.indexOf(x.id); return i < 0 ? order.length : i; };
  return [...list].sort((a, b) => place(a) - place(b) || a.name.localeCompare(b.name));
}

/**
 * Vorgeschlagene Produkte nach Gruppen, in der Reihenfolge von PRODUCTS; leere Gruppen fehlen.
 * @param {Array<{id: string, suggested: boolean}>} products
 */
export function suggestedGroups(products) {
  const by = new Map(products.filter(p => p.suggested).map(p => [p.id, p]));
  const known = Object.entries(PRODUCTS).filter(([id]) => by.has(id));
  const rest = [...by.values()].filter(p => !PRODUCTS[p.id]);
  return PRODUCT_GROUPS.map(group => ({ group, items: [...known.filter(([, x]) => x.group === group).map(([id]) => by.get(id)), ...(group === 'client' ? rest : [])] })).filter(g => g.items.length);
}

/**
 * Flache Liste → Baum. Ein einziger Hersteller ganz oben sagt nichts und fällt weg; Ordner stehen vor Produkten, beide nach Namen.
 * Ordner ohne Produkt darin fehlen.
 * @param {Array<{id: string, name: string, kind: string, parentId: string|null}>} list
 * @returns {Array<{item: object, children: object[]}>}
 */
export function productTree(list) {
  const nodes = new Map(list.map(item => [item.id, { item, children: [] }]));
  const roots = [];
  for (const n of nodes.values()) (nodes.get(n.item.parentId)?.children || roots).push(n);
  const isFolder = (n) => n.item.kind !== 'product';
  const tidy = (some) => some.map(n => ({ ...n, children: tidy(n.children) })).filter(n => !isFolder(n) || n.children.length)
    .sort((a, b) => (b.children.length ? 1 : 0) - (a.children.length ? 1 : 0) || a.item.name.localeCompare(b.item.name, undefined, { numeric: true }));
  let top = tidy(roots);
  while (top.length === 1 && isFolder(top[0])) top = top[0].children;
  return top;
}

/** Alle Produkte unter einem Knoten, er selbst eingeschlossen. */
export function productsUnder(node) {
  return [...(node.item.kind === 'product' ? [node.item] : []), ...node.children.flatMap(productsUnder)];
}

/**
 * Baum nur mit Treffern. Ein passender Ordner bringt alles mit, was in ihm liegt.
 * @param {object[]} nodes
 * @param {string} query
 * @param {(item: object) => string} [textOf] zusätzlicher Text je Eintrag, etwa der geläufige Name
 */
export function filterTree(nodes, query, textOf = () => '') {
  const words = fold(query).split(/\s+/).filter(Boolean);
  if (!words.length) return nodes;
  const hit = (n) => { const text = fold(n.item.name + ' ' + textOf(n.item)); return words.every(w => text.includes(w)); };
  return nodes.flatMap((n) => {
    if (hit(n)) return [n];
    const children = filterTree(n.children, query, textOf);
    return children.length ? [{ ...n, children }] : [];
  });
}

/**
 * Lage des Abgleichs in einem Wort. Die Demo darf sich nie verbinden; das ist dort kein Fehler.
 * @param {{mode: string, configured: boolean, current: object|null, last: object|null, lastSuccessAt: string|null}} s
 * @returns {'offline'|'running'|'empty'|'failed'|'waiting'|'ok'}
 */
export function syncState(s) {
  if (s.mode === 'offline') return 'offline';
  if (s.current) return 'running';
  if (!s.configured) return 'empty';
  if (s.last?.state === 'failed') return 'failed';
  return s.lastSuccessAt ? 'ok' : 'waiting';
}

/** Anteil eines Laufs von 0 bis 1 oder null, solange Microsoft den Umfang noch nicht genannt hat. */
export const runShare = (run) => (run?.total > 0 ? Math.min(1, run.done / run.total) : null);

/**
 * Uhrzeiten der Läufe eines Tages, gerechnet wie auf dem Server (SyncSlots).
 * @param {number} hour erste volle Stunde
 * @param {number} runs Läufe je Tag
 * @returns {string[]} „03:00“, aufsteigend ab dem ersten Lauf
 */
export function scheduleTimes(hour, runs) {
  const two = (n) => String(n).padStart(2, '0');
  return Array.from({ length: runs }, (_, i) => { const m = (hour * 60 + Math.floor(i * 1440 / runs)) % 1440; return two(Math.floor(m / 60)) + ':' + two(m % 60); });
}

/**
 * Die letzten Tage, der älteste zuerst. Ein Tag gilt als gescheitert, wenn danach keiner seiner Läufe mehr gelang.
 * @param {Array<{state: string, startedAt: string, newUpdates: number}>} runs
 * @param {number} days
 * @param {Date} [now]
 * @returns {Array<{day: string, date: Date, state: 'none'|'ok'|'failed', count: number}>}
 */
export function dayStrip(runs, days, now = new Date()) {
  const by = new Map();
  for (const r of runs) {
    const day = isoDay(new Date(r.startedAt));
    if (!by.has(day)) by.set(day, []);
    by.get(day).push(r);
  }
  return Array.from({ length: days }, (_, i) => {
    const date = new Date(now.getFullYear(), now.getMonth(), now.getDate() - (days - 1 - i));
    const own = (by.get(isoDay(date)) || []).filter(r => r.state === 'succeeded' || r.state === 'failed').sort((a, b) => a.startedAt.localeCompare(b.startedAt));
    return { day: isoDay(date), date, state: !own.length ? 'none' : own.at(-1).state === 'failed' ? 'failed' : 'ok', count: own.reduce((sum, r) => sum + (r.newUpdates || 0), 0) };
  });
}

/**
 * Datenträger in Abschnitte teilen. „Frei“ meldet der Server samt dem Teil, der frei bleiben soll, und dem, was noch geladen wird.
 * @param {{usedBytes: number, openBytes: number, freeBytes: number, reservedBytes: number}} space
 * @returns {{used: number, open: number, usable: number, reserved: number, total: number, missing: number}} missing: so viel fehlt für alles Verlangte
 */
export function spaceParts(space) {
  const reserved = Math.min(space.reservedBytes, space.freeBytes);
  const free = space.freeBytes - reserved;
  const open = Math.min(space.openBytes, free);
  return { used: space.usedBytes, open, usable: free - open, reserved, total: space.usedBytes + space.freeBytes, missing: Math.max(0, space.openBytes - free) };
}

/**
 * Lage der Update-Dateien. In der Demo und ohne Verbindung lädt niemand etwas; solange nichts fehlt, ist das in Ordnung.
 * @param {{activity: string, files: Record<string, number>, space: {openBytes: number}}} c
 */
export function contentState(c) {
  if (c.activity === 'folderUnavailable' || c.activity === 'diskFull') return c.activity;
  const open = c.files.missing + c.files.queued + c.files.loading + c.files.failed;
  if (!open) return c.files.ready ? 'ready' : 'empty';
  return c.activity === 'idle' ? 'offline' : c.activity;
}
