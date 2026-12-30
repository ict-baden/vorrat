// SPDX-License-Identifier: MIT
// Reine Hilfen für „Rechner anbinden“ (ohne DOM, geprüft in tests/ui/plant.test.mjs).

/** Übliche Ports des Windows-Zugangs. */
export const PORTS = { https: 8531, http: 8530 };

/**
 * Macht aus einer Eingabe eine vollständige Adresse: Ohne Schema gilt https, ohne Port der übliche.
 * @param {string} text z. B. „updates.example“
 * @returns {{url: string, host: string, port: number, encrypted: boolean}|null} null, wenn es keine Adresse eines Servers ist
 */
export function serverAddress(text) {
  const s = String(text ?? '').trim();
  if (!s || /\s/.test(s)) return null;
  const full = /^[a-z][a-z0-9+.-]*:\/\//i.test(s) ? s : 'https://' + s;
  let u;
  try { u = new URL(full); } catch { return null; }
  if ((u.protocol !== 'https:' && u.protocol !== 'http:') || u.username || u.password || u.pathname !== '/' || u.search || u.hash || !u.hostname) return null;
  const kind = u.protocol.slice(0, -1);
  // der Port steht nach dem Lesen nicht mehr da, wenn er der des Schemas ist; wer :443 schreibt, meint es so
  const written = /:(\d+)\/?$/.exec(full.replace(/^[a-z][a-z0-9+.-]*:\/\//i, '').replace(/^\[[^\]]*\]/, ''));
  const port = written ? Number(written[1]) : PORTS[kind];
  return { url: `${kind}://${u.hostname}:${port}`, host: u.hostname.replace(/^\[|\]$/g, ''), port, encrypted: kind === 'https' };
}

/** Gilt ein Zertifikat mit diesen Namen für den Server? „*.werk.example“ deckt genau eine Stufe ab. */
export function hostCovered(host, names) {
  const h = String(host).toLowerCase();
  return (names || []).some(n => {
    const name = String(n).toLowerCase();
    return name === h || (name.startsWith('*.') && h.split('.').length === name.split('.').length && h.endsWith(name.slice(1)));
  });
}

/** Inhalt einer Datei aus der Antwort des Servers (Base64) als Blob, Byte für Byte. */
export function fileBlob(base64, type = 'application/octet-stream') {
  return new Blob([Uint8Array.from(atob(base64), c => c.charCodeAt(0))], { type });
}
