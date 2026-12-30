// SPDX-License-Identifier: MIT
// Reine Hilfen für die Übergabe, ohne DOM (Tests: tests/ui/supply.test.mjs).

/** Größen für die Dateien eines Pakets. bytes null: eine einzige Datei. */
export const PART_SIZES = [
  { id: 'one', bytes: null, icon: 'file' },
  { id: 'fat32', bytes: 4_294_967_295, icon: 'save' },
  { id: 'dvd', bytes: 4_700_000_000, icon: 'record' },
  { id: 'own', bytes: undefined, icon: 'settings' },
];

/** Fingerabdruck in seine Gruppen zerlegt; Leerzeichen und Trennzeichen beim Abtippen zählen nicht. */
export function fingerprintGroups(text) {
  const digits = String(text ?? '').replace(/\D/g, '');
  return digits.match(/.{1,5}/g) || [];
}

/** Gleicher Fingerabdruck, egal wie er geschrieben ist? */
export const sameFingerprint = (a, b) => { const x = fingerprintGroups(a).join(''); return x.length === 40 && x === fingerprintGroups(b).join(''); };

/** Abschnitte eines Vorgangs in ihrer Reihenfolge. */
export const PHASES = { export: ['writing'], import: ['verifying', 'copying', 'finishing'] };

/**
 * Wie weit ein Paket ist.
 * @param {{direction: string, state: string, phase: string|null, doneBytes: number, totalBytes: number, startedAt: string}} p
 * @param {number} [now] Millisekunden
 * @returns {{share: number, left: number|null}} left: geschätzte Millisekunden bis zum Ende, null solange es zu früh dafür ist
 */
export function packageProgress(p, now = Date.now()) {
  const share = p.state === 'succeeded' ? 1 : p.totalBytes > 0 ? Math.min(1, p.doneBytes / p.totalBytes) : 0;
  const spent = now - Date.parse(p.startedAt);
  const left = p.state === 'running' && share > 0.03 && share < 1 && spent > 8000 ? spent * (1 - share) / share : null;
  return { share, left };
}

const TROUBLE = {
  'transfer.signatureInvalid': 'damaged', 'transfer.fileCorrupt': 'damaged', 'transfer.unreadable': 'unreadable', 'transfer.senderUnknown': 'unknown',
  'transfer.outdated': 'older', 'transfer.incomplete': 'incomplete', 'transfer.baseMissing': 'base', 'content.diskFull': 'space', 'transfer.folderFull': 'space',
  'transfer.folderUnavailable': 'folder', 'transfer.interrupted': 'interrupted', 'transfer.running': 'running', 'transfer.filesMissing': 'filesMissing', 'transfer.nothingToSend': 'nothing',
};

/** Art eines Hindernisses; Überschrift und Rat stehen unter transfer.trouble.<Art>. */
export const troubleOf = (error) => TROUBLE[error?.key] || 'other';

/** Name ohne Nummer eines Teils: „vorrat-werk-000012.003.vorrat“ → „vorrat-werk-000012“. */
export const packageStem = (name) => name.replace(/\.vorrat$/i, '').replace(/\.\d{3}$/, '');

/**
 * Prüft ausgewählte Dateien, bevor stundenlang etwas hochgeladen wird.
 * @param {Array<{name: string}>} files
 * @returns {{ok: boolean, reason: 'none'|'mixed'|'type'|'gap'|null, missing: number[], stem: string}} gap: Es fehlen Teile in der Mitte; das Ende kennt erst das Paket selbst
 */
export function checkSelection(files) {
  const stem = files.length ? packageStem(files[0].name) : '';
  const bad = (reason, missing = []) => ({ ok: false, reason, missing, stem });
  if (!files.length) return bad('none');
  if (files.some(f => !/\.vorrat$/i.test(f.name))) return bad('type');
  if (new Set(files.map(f => packageStem(f.name))).size > 1) return bad('mixed');
  const numbers = files.map(f => Number(/\.(\d{3})\.vorrat$/i.exec(f.name)?.[1] || 0)).filter(Boolean);
  const missing = numbers.length ? Array.from({ length: Math.max(...numbers) }, (_, i) => i + 1).filter(n => !numbers.includes(n)) : [];
  return missing.length ? bad('gap', missing) : { ok: true, reason: null, missing: [], stem };
}

/** Ordner für ein neues Paket: Der freie Platz muss reichen (unbekannt gilt als genug). */
export const fits = (folder, bytes) => folder.freeBytes == null || bytes == null || folder.freeBytes >= bytes;
