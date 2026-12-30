// SPDX-License-Identifier: MIT
// Startet den echten Server auf einem freien Port von 127.0.0.1 mit eigenem Datenordner in Temp und sucht einen installierten Browser.

import { spawn } from 'node:child_process';
import { existsSync, mkdtempSync, rmSync, statSync } from 'node:fs';
import { createServer } from 'node:net';
import { availableParallelism, tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = join(dirname(fileURLToPath(import.meta.url)), '..', '..');

/** Pfad eines installierten Browsers (VORRAT_BROWSER, sonst Chrome, Edge oder Chromium) oder null. */
export function findBrowser() {
  const env = process.env;
  if (env.VORRAT_BROWSER) return existsSync(env.VORRAT_BROWSER) ? env.VORRAT_BROWSER : null;
  const windows = [env.ProgramFiles, env['ProgramFiles(x86)'], env.LOCALAPPDATA].filter(Boolean).flatMap(d => [join(d, 'Google/Chrome/Application/chrome.exe'), join(d, 'Microsoft/Edge/Application/msedge.exe')]);
  const others = ['/usr/bin/google-chrome', '/usr/bin/google-chrome-stable', '/usr/bin/microsoft-edge', '/usr/bin/chromium', '/usr/bin/chromium-browser', '/snap/bin/chromium', '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome'];
  return [...windows, ...others].find(p => existsSync(p)) || null;
}

/** playwright-core oder null, wenn „npm ci“ in tests/e2e noch nicht lief. */
export async function loadPlaywright() {
  try { return (await import('playwright-core')).chromium; } catch (e) { if (e.code === 'ERR_MODULE_NOT_FOUND') return null; throw e; }
}

/**
 * Freier Port für einen Server. Bis er ihn belegt, vergeht mit Beispieldaten eine halbe Minute; so lange darf ihn niemand bekommen. Darum liegt
 * er unter den Bereichen, aus denen Linux (ab 32768) und Windows (ab 49152) von selbst Ports vergeben, und jeder Platz hat seinen eigenen Block.
 */
async function freePort(place) {
  for (let i = 0; i < 200; i++) {
    const port = 20_000 + place % 10 * 1000 + Math.floor(Math.random() * 1000);
    const free = await new Promise(resolve => {
      const s = createServer();
      s.on('error', () => resolve(false));
      s.listen({ port, host: '127.0.0.1', exclusive: true }, () => s.close(() => resolve(true)));
    });
    if (free) return port;
  }
  throw new Error('Kein freier Port auf 127.0.0.1');
}

/** Gebauter Server: VORRAT_DLL oder der jüngste Bau aus bin. */
function serverDll() {
  if (process.env.VORRAT_DLL) return process.env.VORRAT_DLL;
  const found = ['Release', 'Debug'].map(c => join(ROOT, 'src/Vorrat/bin', c, 'net10.0', 'vorrat.dll')).filter(p => existsSync(p)).sort((a, b) => statSync(b).mtimeMs - statSync(a).mtimeMs)[0];
  if (!found) throw new Error('vorrat.dll fehlt: zuerst „dotnet build Vorrat.slnx“ ausführen.');
  return found;
}

/**
 * node --test startet jede Datei gleichzeitig, jede mit eigenem Server und eigenem Browser. Allein die Beispieldaten kosten eine halbe Minute
 * Rechenzeit; alle auf einmal nehmen sich gegenseitig die Zeit weg, bis Wartezeiten ablaufen. Deshalb läuft nur eine Datei je vier Kerne zugleich
 * (VORRAT_E2E_PARALLEL ändert das), die übrigen warten hier. Der Platz ist ein Port auf 127.0.0.1: Den gibt das Betriebssystem auch nach einem
 * Absturz frei.
 */
let place = null;
function takePlace() {
  return place ??= (async () => {
    const places = Number(process.env.VORRAT_E2E_PARALLEL) || Math.max(2, Math.floor(availableParallelism() / 4));
    for (;;) {
      for (let i = 0; i < places; i++) {
        const taken = await new Promise(resolve => {
          const s = createServer();
          s.on('error', () => resolve(false));
          s.listen({ port: 19_610 + i, host: '127.0.0.1', exclusive: true }, () => { s.unref(); resolve(true); });
        });
        if (taken) return i;
      }
      await new Promise(r => setTimeout(r, 250));
    }
  })();
}

/**
 * Startet den Server und wartet, bis er antwortet. restart() beendet ihn hart, wie bei einem Stromausfall, und startet ihn mit denselben Daten
 * unter derselben Adresse neu.
 * @param {{demo?: boolean, language?: string, setupCode?: string, clients?: boolean}} [o] language: Sprache der Beispieldaten, sonst Deutsch; clients: auch ein Zugang für Windows-Rechner, unter clientUrl
 * @returns {Promise<{url: string, clientUrl: string|null, output: () => string, password: () => string|null, restart: () => Promise<void>, stop: () => Promise<void>}>}
 */
export async function startServer(o = {}) {
  const own = await takePlace();
  const dll = serverDll();
  const port = await freePort(own);
  const url = 'http://127.0.0.1:' + port;
  const clientUrl = o.clients ? 'http://127.0.0.1:' + await freePort(own) : null;
  const data = mkdtempSync(join(tmpdir(), 'vorrat-e2e-'));
  let text = '';
  let child, ended;
  const kill = async () => {
    if (child.exitCode === null) child.kill('SIGKILL');
    await ended;
  };
  const stop = async () => {
    await kill();
    rmSync(data, { recursive: true, force: true, maxRetries: 10, retryDelay: 200 });
  };
  const start = async () => {
    child = spawn('dotnet', [dll, '--urls', url, '--data', join(data, 'data'), ...(o.demo ? ['--demo', '--language', o.language ?? 'de'] : []), ...(clientUrl ? ['--client-urls', clientUrl] : [])], {
      cwd: dirname(dll), env: { ...process.env, DOTNET_gcServer: '0', ...(o.setupCode ? { VORRAT_SETUP_CODE: o.setupCode } : {}) }, stdio: ['ignore', 'pipe', 'pipe'], windowsHide: true,
    });
    child.stdout.on('data', (d) => { text += d; });
    child.stderr.on('data', (d) => { text += d; });
    ended = new Promise(resolve => child.on('exit', resolve));
    for (let i = 0; ; i++) {
      if (child.exitCode !== null || i > 300) { await stop(); throw new Error('Der Server startet nicht:\n' + text); }
      try { if ((await fetch(url + '/api/v1/info')).ok) break; } catch { /* noch nicht bereit */ }
      await new Promise(r => setTimeout(r, 200));
    }
  };
  await start();
  return { url, clientUrl, stop, restart: async () => { await kill(); await start(); }, output: () => text, password: () => /^Demo: .*\n[^:：\n]*[:：]\s*(\S+)/m.exec(text)?.[1] ?? null };
}

/** Grund, warum die Browsertests hier nicht laufen können, oder false. Mit VORRAT_E2E=required ist das ein Fehler. */
export async function missing() {
  const reason = !await loadPlaywright() ? 'playwright-core fehlt: „npm ci“ in tests/e2e' : !findBrowser() ? 'kein Chrome, Edge oder Chromium installiert' : false;
  if (reason && process.env.VORRAT_E2E === 'required') throw new Error(reason);
  return reason;
}

/**
 * Öffnet den installierten Browser ohne Fenster. Jede Seite hat eigene Cookies und sammelt Fehler.
 * @param {string} url
 */
export async function openBrowser(url, args = []) {
  const chromium = await loadPlaywright();
  // Ohne Grafikkarte: Teilen sich viele Browser eine, bleiben sekundenlang die Bilder aus, und Playwright wartet vergeblich, dass ein Knopf stillsteht.
  const browser = await chromium.launch({ executablePath: findBrowser(), headless: true, args: ['--disable-gpu', ...args] });
  const pages = [];
  return {
    /** Schließt den Browser. Mit VORRAT_E2E_SHOTS=<Ordner> vorher ein Bild vom letzten Stand jeder Seite. */
    async close() {
      const shots = process.env.VORRAT_E2E_SHOTS;
      if (shots) for (const [i, p] of pages.entries()) await p.screenshot({ path: join(shots, `${new URL(url).port}-${i}.png`) }).catch(() => {});
      await browser.close();
    },
    /** Neue Seite in eigener Sitzung. page.assertClean(erlaubt) prüft auf Skriptfehler und unerwartete HTTP-Fehler. */
    async page({ locale = 'de-DE', width = 1360, height = 860, path = '', colorScheme = 'light', touch = false, scale = 1 } = {}) {
      const context = await browser.newContext({ locale, colorScheme, reducedMotion: 'reduce', viewport: { width, height }, deviceScaleFactor: scale, hasTouch: touch, isMobile: touch });
      const page = await context.newPage();
      pages.push(page);
      page.setDefaultTimeout(15_000);
      const problems = [];
      const statuses = [];
      const pending = new Map(); // offene oder gescheiterte Anfragen
      page.on('request', r => pending.set(r, 'offen ' + r.url()));
      page.on('requestfinished', r => pending.delete(r));
      page.on('requestfailed', r => pending.set(r, `gescheitert ${r.failure()?.errorText} ${r.url()}`));
      page.on('pageerror', e => problems.push(e.stack || String(e)));
      // „Failed to load resource“ steht schon unter den HTTP-Fehlern
      page.on('console', m => { if (m.type() === 'error' && !m.text().startsWith('Failed to load resource')) problems.push(m.text()); });
      page.on('response', r => { if (r.status() >= 400) statuses.push([r.status(), r.url()]); });
      // waitForFunction braucht eval und scheitert an der strengen CSP; „networkidle“ kommt wegen des Ereignisstroms nie
      page.settled = async () => {
        for (let calm = 0, i = 0; calm < 3; i++) {
          if (i > 150) throw new Error('Die Seite wird nicht fertig: ' + page.url());
          await page.waitForTimeout(100);
          calm = await page.evaluate(() => !!document.querySelector('.page h1') && !document.querySelector('.page [aria-busy=true], .page .spinner')) ? calm + 1 : 0;
        }
      };
      page.report = () => [...problems, ...pending.values(), ...statuses.map(x => x.join(' '))].join('\n');
      page.assertClean = (allowed = []) => {
        const bad = [...problems, ...statuses.filter(([s]) => !allowed.includes(s)).map(x => x.join(' '))];
        if (bad.length) throw new Error('Fehler im Browser:\n' + bad.join('\n'));
      };
      await page.goto(url + '/' + path);
      return page;
    },
    /** Anmeldeformular ausfüllen und absenden. */
    async signIn(page, userName, password) {
      try { await page.fill('[name=userName]', userName, { timeout: 30_000 }); } catch (e) {
        throw new Error(`Keine Anmeldeseite unter ${page.url()}\n${page.report()}\nInhalt: ${(await page.locator('body').innerHTML()).slice(0, 600)}`, { cause: e });
      }
      await page.fill('[name=password]', password);
      await page.locator('form button[type=submit]').click();
    },
    /** Über das Benutzermenü abmelden. */
    async signOut(page) {
      await page.locator('.user-button').click();
      await page.getByRole('menuitem').last().click();
      await page.locator('[name=userName]').waitFor();
    },
  };
}
