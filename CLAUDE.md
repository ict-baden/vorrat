# CLAUDE.md – Vorrat

Vorrat: Update-Server der ICT Baden GmbH für Windows-Rechner in Werken, Laboren und abgeschotteten Netzen, Ersatz für WSUS. .NET 10 / ASP.NET Core, SQLite oder PostgreSQL, Web-Oberfläche in fünf Sprachen.

**Zuerst [`ARCHITEKTUR.md`](ARCHITEKTUR.md) lesen** (Module, Daten, zwei Zugänge, Paket, Grenzen). Weicht der Code davon ab, erst das Dokument ändern. Für die Oberfläche zusätzlich `src/Vorrat/wwwroot/ui/KIT.md`, für den Aufbau eines Moduls `docs/development.md`.

Das Repository ist für die Öffentlichkeit bestimmt (`github.com/ict-baden/vorrat`).

## Bauen und testen

```bash
dotnet build Vorrat.slnx -c Release
dotnet test Vorrat.slnx -c Release
node --test tests/ui/*.test.mjs
npm ci --prefix tests/e2e && (cd tests/e2e && node --test "*.test.mjs")   # Browsertests, überspringen sich ohne Chrome/Edge
dotnet run --project src/Vorrat -- --demo      # http://127.0.0.1:9330, Beispieldaten
```

„Fertig“ heißt für jede Änderung: Build ohne Fehler und **ohne neue Warnungen**, Tests grün, keine Texte fest im Code, SPDX-Kopf in jeder neuen `.cs`-, `.js`- und `.css`-Datei, öffentliche Typen und Methoden mit deutscher `<summary>`, kein `TODO` ohne Eintrag in `docs/limitations.md`.

## Regeln

- Commit-Nachrichten, Kommentare und Protokollmeldungen auf Deutsch; Bezeichner, API und Datenbank auf Englisch. `docs/` und `CHANGELOG.md` auf Englisch, Änderungen unter „Unreleased“.
- Kein Text fest im Code: jeder neue Text in alle Sprachdateien (`wwwroot/i18n/<modul>.<sprache>.json`; en, de, es, fr, zh-Hans). Unsicher: englischen Text eintragen und den Schlüssel in `_todo` aufnehmen.
- Fehler immer als `ApiException` mit Code `VOR-nnnn`, eingetragen in `docs/error-codes.md`.
- Rechte prüft der Dienst in `Vorrat.Core`. Jede ändernde Aktion schreibt in derselben Transaktion in den Systemverlauf.
- SQL läuft auf SQLite und PostgreSQL unverändert. Keine Zeichenkettenverkettung mit Werten, nur Parameter. Migrationen nur anfügen.
- In Schreibtransaktionen nie senden, laden oder auf das Netz warten.
- **Zwei Zugänge:** Endpunkte für Windows-Rechner nur über `IClientEndpointModule`, alles andere nur über `IApiModule`. Der Windows-Zugang hat keine Anmeldung; alles, was dort ankommt, gilt als feindlich und braucht Grenzen für Größe, Tiefe, Zahl und Zeit.
- Metadaten von Microsoft werden nie verändert, eigene Updates gibt es nicht.
- Kein `innerHTML` mit Daten, keine Inline-Skripte oder -Styles.
- Neue Fremdbibliotheken nur mit freizügiger Lizenz (MIT, BSD, Apache-2.0, ISC, Zlib, PostgreSQL) und Eintrag in `THIRD-PARTY-NOTICES.txt`.
- **Nie Microsofts Server oder fremde Rechner ansprechen:** Tests und Ausprobieren nur gegen Nachbauten auf `127.0.0.1`. Eigene Datenordner in Temp, keine echten Einstellungen des Benutzers verändern.
- Testdaten ohne echte Rechner-, Firmen- oder Personennamen.

## Herkunft des Codes

Code entsteht aus `ARCHITEKTUR.md`, eigenen Beschreibungen und den offenen Spezifikationen von Microsoft (MS-WUSP, MS-WSUSSS, MS-WSUSOD, MS-CAB). Nichts aus WSUS selbst; keine Marken anderer Hersteller in Produktnamen oder Symbolen. Interne Unterlagen, Zugangsdaten und Kundendaten gehören nicht ins Repository.
