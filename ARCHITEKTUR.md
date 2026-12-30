# Bauplan – Vorrat (Update-Server)

Vorrat versorgt Windows-Rechner in Werken, Laboren und abgeschotteten Netzen mit Microsoft-Updates. Ohne Agent: Windows spricht von sich aus mit dem Server, umgestellt wird nur per Richtlinie wie bei WSUS. Ein Server im IT-Netz holt die Updates, ein zweiter im Anlagennetz verteilt sie. Dazwischen reist ein signiertes Paket auf einem Datenträger.

Dieses Dokument ist der Vertrag für alle Teile. Weicht der Code ab, wird erst dieses Dokument geändert. Das Fundament (Daten, Anmeldung, Rechte, Verlauf, Betrieb, Oberflächenbausteine) stammt aus der [Setzerei](https://github.com/ict-baden/setzerei), ebenfalls von der ICT Baden GmbH und unter MIT.

## 1. Entscheidungen

| Thema | Entscheidung |
|---|---|
| Laufzeit | .NET 10, ASP.NET Core (Kestrel); Windows x64, Linux x64/arm64, Container |
| Daten | SQLite als Vorgabe, PostgreSQL für große Umgebungen; ein SQL-Text für beide |
| Update-Dateien | Ordner `inhalt/` im Datenordner (oder eigener Pfad), benannt nach SHA-256, nie in der Datenbank |
| Microsoft-Seite | eigener schlanker Client für MS-WSUSSS über `HttpClient`, ohne WCF, ohne fremde Programme (kein `cabextract`) |
| Windows-Seite | eigene Umsetzung von MS-WUSP: `client.asmx`, `SimpleAuth.asmx`, `ReportingWebService.asmx`, Dateien mit Teilabruf |
| Zwei Zugänge | **Verwaltung** (Oberfläche und `/api/v1`) und **Windows-Zugang** (nur die drei Dienste und Dateien) lauschen auf getrennten Ports. Auf dem Windows-Zugang gibt es keine Verwaltung und umgekehrt |
| Eigene Zertifizierungsstelle | gilt nur für die Namen und Adressen, mit denen sie entsteht (kritische Namensbeschränkung), denn die Rechner vertrauen ihr für alles. Ein Name, der erst später dazukommt, braucht eine neue Stelle auf jedem Rechner; der Server lehnt ihn ab, statt ein Zertifikat auszustellen, das Windows abwiese |
| Ports | Verwaltung `127.0.0.1:9330`; Windows-Zugang HTTPS 8531, HTTP 8530 nur nach bewusster Entscheidung |
| Betriebsarten | `online` (holt von Microsoft), `offline` (nimmt nur Pakete an, baut nie eine Verbindung nach außen auf) |
| Metadaten | werden unverändert von Microsoft weitergegeben. Eigene oder veränderte Updates gibt es nicht, weder in der Oberfläche noch in der API |
| Verteilung | in Wellen: Test → Pilot → Produktion, von Hand oder automatisch nach Wartezeit und ohne Fehler |
| Wartungsfenster | der Server bietet Installationen einer Gruppe nur in ihren Fenstern an; der Client bleibt unverändert. Wann er sucht, installiert und neu startet, entscheidet Windows nach seiner Richtlinie; die passende dazu erzeugt „Rechner anbinden“ aus den Fenstern der Gruppe |

## 2. Projekte

```
src/Vorrat.Core/          Logik ohne ASP.NET: Daten, Module
src/Vorrat.Microsoft/     MS-WSUSSS-Client, CAB-Entpacker, Update-XML lesen. Reine Bibliothek, kein Bezug auf Core; Namensraum `Vorrat.Upstream`
src/Vorrat.Protocol/      MS-WUSP: SOAP lesen und schreiben, Fragmente (Core, Extended, LocalizedProperties), Ereignisse. Rein, kein Bezug auf Core
src/Vorrat/               Host: Endpunkte, Windows-Zugang, Befehlszeile, wwwroot
tests/Vorrat.Tests/ · tests/Vorrat.Microsoft.Tests/ · tests/Vorrat.Protocol.Tests/ · tests/ui/ · tests/e2e/
```

Module in `Vorrat.Core`, gleichnamig in `src/Vorrat/Api/<Modul>/` und `wwwroot/ui/pages/<modul>*.js`:

| Modul | Inhalt | Fehlercodes `VOR-` |
|---|---|---|
| `Data`, `Security`, `Audit`, `Operations` | Fundament | 1000, 7000 |
| `Catalog` | Produkte, Klassifikationen, Updates, Revisionen, Voraussetzungen, Bündel, Ersetzungen, Texte, Dateien; Suche | 2000 |
| `Sync` | Abgleich mit Microsoft: Auswahl, Zeitplan, Anker, Läufe, Fortschritt | 2500 |
| `Content` | Dateien laden, prüfen (SHA-1 **und** SHA-256), ausliefern, aufräumen, Platzbedarf | 3000 |
| `Computers` | Rechner, Gruppen, Zuordnung, Zustand je Update | 4000 |
| `Approvals` | Freigaben je Gruppe, Ablehnen, Fristen, Wellen, automatische Regeln, Wartungsfenster | 4500 |
| `Serving` | entscheidet, was ein Rechner in `SyncUpdates` bekommt; Ereignisse auswerten | 5000 |
| `Transfer` | signierte Pakete ausgeben und einlesen, Vertrauen | 6000 |
| `Reports` | Stand je Gruppe, Rechner, Update; Verlauf; Nachweis als Druckansicht, CSV, XLSX | 6500 |
| `Demo` | Beispieldaten für `--demo` | – |

## 3. Daten der neuen Module

- `catalog_updates(revision_id INTEGER PRIMARY KEY, update_id, revision, kind, …)`. **`revision_id` ist eine 32-Bit-Zahl, die einmal vergeben und nie geändert oder neu benutzt wird**, auch nicht nach Löschen, Neuabgleich oder Einlesen eines Pakets. Windows merkt sich diese Zahlen. Je `(update_id, revision)` genau eine.
- Vergeben werden die Nummern aus `catalog_sequence` und bleiben für immer in `catalog_revisions`, auch wenn das Update aus `catalog_updates` entfernt ist. Nach dem Zurückspielen einer Sicherung beginnt die Vergabe weit dahinter: Nummern, die seither vergeben wurden, kennt nur noch Windows.
- Aufgenommen wird in Portionen, gültig wird alles zusammen beim **Veröffentlichen** (Stand `catalog.graph`). Freigaben und Windows-Zugang arbeiten mit einem unveränderlichen Graphen dieses Stands im Speicher. Startet der Server mitten in einer Aufnahme neu, sind die gespeicherten Portionen schon sichtbar; der Graph gilt dann als **vorläufig**: Bis zum Veröffentlichen entscheidet keine Regel, keine Welle beginnt und nichts wird aufgeräumt. Verteilungen halten bei Fehlern trotzdem an.
- `kind`: `category`, `classification`, `product`, `detectoid`, `software`, `driver`. Nur die neueste Revision gilt, ältere bleiben lesbar.
- Metadaten (das ursprüngliche XML, gepackt) und die fertigen Fragmente im Inhaltsspeicher des Fundaments (`catalog_contents`). Fragmente zurückgezogener Revisionen, rund drei Viertel des Bestands, entstehen erst beim ersten Abruf. Zurückgezogenes, das kein Bündel, keine Freigabe und kein Rechner mehr braucht, entfernt das Aufräumen nach 30 Tagen; daraus abgeleitete Spalten für Titel, KB-Nummer, Schweregrad, Datum, Größe, Neustartverhalten, „ersetzt durch“.
- `catalog_updates.own_builds`: auf welche Fassungen von Windows eine Revision nach ihrer Regel `IsInstallable` passen kann, als Bereiche von Buildnummern (`26300`, `22621-22631`, `26100-`). Beim Aufnehmen dreiwertig ausgerechnet: Entscheidbar sind nur Bedingungen an die Fassung (`DeviceAttribute OSVersion`, `b.WindowsVersion`), alles andere ist unbekannt. `NULL` heißt, die Regel schließt nichts aus. Für Bündel gilt die Vereinigung ihrer Teile (`CatalogNode.Builds`); neue Fassungen von Windows („Upgrades“) sind ausgenommen.
- `catalog_prerequisites(revision_id, group_no, update_id)`: UND über Gruppen, ODER innerhalb. `catalog_bundles`, `catalog_supersedes`, `catalog_files`, `catalog_texts(revision_id, language, …)`.
- `content_files(sha256, sha1, size, state, …)`; `state`: `missing`, `queued`, `loading`, `ready`, `failed`. Was keine Freigabe mehr braucht, löscht das Aufräumen nach einer Schonfrist. Ohne Netz bleiben dazu die Dateien aller Updates, über die noch niemand entschieden hat, bis jemand sie ablehnt oder ein Nachfolger da ist: Sie kämen sonst nur mit einem neuen Paket wieder. Fehlt der Ordner mit seiner Kennzeichnung, bietet der Windows-Zugang nichts an.
- `computers(id, client_id, name, …)`: `client_id` ist die Kennung des Clients aus dem Anmeldecookie. Doppelte Kennungen (geklonte Rechner) erkennt der Server am wechselnden Namen und meldet sie.
- `computer_groups(id, name, wave, …)`; jeder Rechner in genau einer Gruppe, neue in „Nicht zugeordnet“. Von Anfang an gibt es dazu je Welle eine Gruppe (Test, Pilot, Produktion). Zuordnung durch den Verwalter oder durch die Richtlinie des Rechners (Zielgruppe), einstellbar. Einer anderen Zielgruppe folgt der Server je Rechner höchstens einmal in der Stunde, denn jeder Wechsel steht für immer im Systemverlauf.
- `approvals(update_id, group_id, action, deadline, …)`; `action`: `install`, `detectOnly`, `declined` (gilt für alle Gruppen). `sender` nennt bei Entscheidungen aus einem Paket den Absender, bis hier jemand selbst entscheidet.
- `computer_updates(computer_id, update_id, state, error, at)`; `state`: `unknown`, `notApplicable`, `needed`, `downloaded`, `installedPendingRestart`, `installed`, `failed`. „Passt nicht“, der weitaus häufigste, bekommt keine Zeile: `computer_offers` hält fest, welche Updates ein Rechner bei seiner letzten vollständigen Meldung geprüft hat; was darin steht und keine Zeile hat, passt nicht.
- **„Installiert“ heißt bei Windows auch „mein Stand ist höher“**, selbst wenn ein kumulatives Update für eine andere Fassung gemacht ist. Der Server schreibt deshalb nicht `installed`, wenn das Update auf den Build des Rechners mit Sicherheit nicht passen kann, sondern lässt es bei „passt nicht“. Das geschieht an der einen Stelle, an der Zustände geschrieben werden, damit Listen, Berichte, Anteile und Verteilungen dasselbe sagen. Der Build kommt aus `OSVersion` jeder Suche, ersatzweise aus `RegisterComputer`; `LCUVer` taugt nicht, denn 24H2, 25H2 und 26H2 teilen sich ein kumulatives Update. Die Revision zählt nie, weil das Update sie selbst anhebt. Was der Rechner bekommt, hängt nicht davon ab: Ein zu Unrecht zurückgehaltenes Update fiele niemandem auf.
- `rollouts`: eine Verteilung über Wellen mit Zustand und Verlauf. Die nächste Welle beginnt nach der Wartezeit, wenn genug Rechner der jetzigen installiert haben; bei zu vielen Fehlern hält sie an. Meldungen sind unbestätigt: Es zählen nur Rechner, die jemand zugeordnet hat oder die vor dem Beginn der Welle in der Gruppe waren. Wer erst danach durch seine Richtlinie dazukam, zählt weder als fertig noch als Fehler, bis ihn jemand zuordnet; sind in einer Welle nur solche, geht es nicht von selbst weiter.
- `approval_rules`, `approval_rule_updates`: Eine Regel entscheidet von selbst nur über Updates, deren **erste** Revision nach ihr in den Katalog kam, und über jedes je Gruppe einmal. So ergänzt eine Regel für alle Gruppen auch später angelegte. Nimmt jemand eine Freigabe zurück oder bricht er eine Verteilung ab, gilt das für alle Regeln.
- **Ersetzt** ist ein Update für Freigaben erst durch einen Nachfolger, der weder abgelehnt noch eine Vorabfassung ist. Eine Regel übergeht es nur, wenn der Nachfolger in der Gruppe freigegeben ist oder dieselbe Regel ihn freigibt. Freigaben aus offenen Verteilungen zählen dabei nicht: Bis die Verteilung fertig ist, bleibt das alte Update freigegeben. Nur eine Regel, die selbst verteilt, wartet darauf und beginnt daneben keine Verteilung des alten.
- `maintenance_windows`, `maintenance_blackouts`: Fenster nach der Uhr einer Zeitzone und einmalige Sperrzeiten. Sie enden auch in den Nächten der Zeitumstellung zur gewohnten Uhrzeit.
- `approval_history`: jede Entscheidung mit Zeit, Person, Frist und Bemerkung für den Nachweis, auch zurückgenommene. Nur angefügt, ohne Fremdschlüssel, wird nicht aufgeräumt.
- `report_standings(day, group_id, …)`: Stand der Rechner je Tag und Gruppe, 400 Tage. `report_reasons`: von Hand eingetragene Gründe, warum etwas offen ist.
- **„Aktuell“** ist ein Rechner, wenn jedes für seine Gruppe freigegebene Update, das er braucht, installiert ist. Die eine Rechnung dafür steht in `IStandings`. Was erst nach seiner letzten Meldung freigegeben wurde, zählt drei Tage lang nicht: Mit den täglichen Fassungen des Virenschutzes gälte sonst fast nie ein Rechner als aktuell. Wie viele Rechner etwas brauchen, worüber für ihre Gruppe niemand entschieden hat, steht daneben, und Rechner in Gruppen ohne jede Freigabe zählen im Anteil nicht als aktuell.
- `approval_changes`: wann eine Freigabe zurückgenommen wurde. Ohne diesen Vermerk erführe Windows nichts davon.

Den genauen Vertrag jedes Moduls – Schnittstellen, Tabellen, Stände, Ereignisse, Fehlercodes – enthalten `Contracts.cs` und `Schema.cs` in seinem Ordner. Ein Modul ändert nur eigene Tabellen und benutzt andere über deren Schnittstellen:

| Modul | Schnittstelle | benutzt |
|---|---|---|
| `Catalog` | `ICatalog`, `ICatalogWriter` | fragt `ICatalogUsage` vor dem Aufräumen; `IUpdateExtension` ergänzt Liste und Einzelansicht |
| `Sync` | `ISync` | `ICatalogWriter` |
| `Content` | `IContentFiles` | `ICatalog`; fragt `IContentUsage` vor dem Löschen |
| `Computers` | `IComputers` | `ICatalog`; fragt `IComputerGroupUsage` vor dem Löschen einer Gruppe |
| `Approvals` | `IApprovals` | `ICatalog`, `IComputers`, `IContentFiles`; gibt über `ITransferSource` Freigaben mit in ein Paket |
| `Serving` | `IServingPlan` | `ICatalog`, `IApprovals`, `IContentFiles`, `IComputers` |
| `Transfer` | `ITransferSource` für weitere Inhalte | `ICatalog`, `ICatalogWriter`, `IContentFiles`; fragt `IContentUsage` nach den freigegebenen Updates |
| `Reports` | `IStandings` | `IApprovals`, `IComputers`, `ICatalog`; liest `approval_history` und Tabellen der Rechner in SQL |
| `Demo` | `IDemoSeeder` | alle; legt drei Monate Geschichte über die echten Dienste an, mit einer zurückgestellten Uhr |

## 4. Was Windows bekommt (`Serving`)

1. `GetConfig`: Protokoll 3.2, Registrierung verlangt, Anmeldung `SimpleTargeting`, alle Ereignisse erlaubt, kurze Meldezeit (einstellbar). `LastChange` steigt mit jeder Änderung; ein alter Stand ergibt den Fehler `ConfigChanged`.
2. Cookies sind mit dem Hauptschlüssel gesiegelt (HMAC) und tragen Rechnerkennung, Ablauf und Serverkennung. Falsch oder von einem anderen Server: `InvalidCookie` bzw. `ServerChanged`, abgelaufen: `CookieExpired`. Unbekannte Revisionsnummern führen nie zu einem 500, sie werden übergangen und als „nicht mehr gültig“ gemeldet.
3. `SyncUpdates` Software in Stufen: Wurzeln → Zwischenstufen → Einzelupdates und Teile von Bündeln → Bündel, je Antwort begrenzt, `Truncated`. Nur was für die Freigaben der Gruppe nötig ist; Updates ohne Entscheidung nur zu Produkten und Klassifikationen, die der Abgleich noch holt. Nicht freigegebene, nicht abgelehnte Updates gehen als `PreDeploymentCheck` hinaus: Der Rechner bietet sie nicht an, meldet aber, ob er sie braucht (MS-WUSP 2.2.2.2.4). `Evaluate` bekommen nur Kategorien, Erkennungsregeln und andere Voraussetzungen. Antworten sind in Zahl **und Größe** begrenzt; Fragmente liegen fertig und gepackt vor, sie werden nicht je Anfrage berechnet. Freigegeben und Dateien vollständig: `Install`, nur im Wartungsfenster der Gruppe. Eine Frist geht nur mit, wenn sie vor dem Ende des offenen Fensters liegt, denn mit ihrem Ablauf installiert Windows sofort und fragt niemanden mehr. Abgelehnt oder ersetzt und nicht freigegeben: nicht. Je Update geht eine Revision hinaus; nennen Bündel verschiedene desselben Teils, bekommt das freigegebene seines, und das andere bleibt weg.
4. Treiberdurchlauf: in dieser Fassung immer leer.
5. `GetExtendedUpdateInfo`: Fragmente und Dateiorte auf diesem Server. Titel in der Sprache des Rechners.
6. Ereignisse (`ReportEventBatch`): begrenzt in Zahl und Größe, je Rechner in einer Transaktion. Unbekannte Ereignisse werden gezählt, nicht abgelehnt. Windows schickt sie 1 bis 15 Minuten nach dem Geschehen, auch wenn 1 bis 5 verlangt sind.
7. Der Windows-Zugang ist ohne Anmeldung erreichbar, wie bei WSUS. Deshalb: harte Grenzen für Größe, Tiefe, Zahl und Laufzeit je Anfrage und Adresse (Abrufe von Dateien zählen zu einem Fünfzigstel, weil Windows große Updates in tausenden Stücken holt), `SafeXml`, keine Rückgabe von Daten über andere Rechner, höchstens eine einstellbare Zahl neuer Rechner je Stunde, von einer Adresse (IPv6: /64) höchstens ein Fünftel davon. Wer sich einen Tag lang nicht mit `RegisterComputer` vorstellt, wird entfernt.
   - Gleichzeitig höchstens 32 Anfragen je Adresse und 200 insgesamt, Dateien ausgenommen; darüber 503. Anfragen für Einstellungen, Anmeldung und Vorstellung haben höchstens 64 KB, entschieden vor dem Lesen.
   - Große Antworten teilen sich einen Platz im Speicher, bis der Rechner sie gelesen hat. Keiner hält dabei die anderen auf: Kleinere gehen an größeren vorbei, ein Rechner bekommt eine nach der anderen, eine Adresse höchstens die Hälfte, und auch die größte zählt nur die Hälfte. Nach 20 Sekunden ohne Platz gibt es `ServerBusy`. Wer 30 Sekunden lang keine 256 KB abnimmt, verliert die Verbindung.
   - Fehler von Rechnern werden je Fehlernummer einmal am Tag zum Betriebsereignis, von einem einzelnen Rechner höchstens 20 verschiedene. Fehler beim Suchen und an Updates zählen getrennt, und ein volles Gedächtnis vergisst das Älteste: Erfundene Fehler verschweigen keine echten.

8. `ReportEventBatch2` nennt nur eine Rechnerkennung ohne Cookie und wird deshalb abgelehnt. Von den Geräteangaben speichert der Server nur einzelne, benannte Werte, nie die Mandantenkennung.

**Abgleich mit Microsoft (`Sync`):** Der Anker wird erst gespeichert, wenn alle Revisionen des Laufs gespeichert sind. Microsoft liefert auch mit Anker Bekanntes erneut, und Anker steigen nicht immer; bereits vorhandene Revisionen werden übersprungen. Abgelaufene Updates bleiben im Bestand, weil Bündel auf sie verweisen können, werden aber nicht angeboten.

## 5. Paket für das Anlagennetz (`Transfer`)

Ordner oder Datei `*.vorrat`: `paket.json` (Inhalt mit SHA-256 und Größe jeder Datei, Zähler, Zeit, Kennung des Absenders), `paket.sig` (ECDSA P-256 über `paket.json`), Metadaten, Dateien, auf Wunsch Freigaben.

- Eine Datei `*.vorrat` ist ein ungepacktes Tar-Archiv; ihr Aufbau und die Prüfung von Hand stehen in [`docs/transfer-format.md`](docs/transfer-format.md).
- Große Pakete lassen sich auf mehrere Teile verteilen; ein Folgepaket enthält nur, was das Gegenüber laut dessen Bestandsliste noch nicht hat.
- Einlesen prüft Unterschrift, Absender (Fingerabdruck einmal von Hand bestätigt), Zähler (kein älterer Stand) und jede Datei, **bevor** etwas übernommen wird. Abgebrochenes Einlesen ändert nichts.
- Zusätzlich prüft das Einlesen die Prüfsummen aus den Microsoft-Metadaten.
- Freigaben reisen als vollständiger Stand: alle Freigaben der übertragenen Updates und alle Ablehnungen. Was von diesem Absender stammt, folgt ihm, auch wenn er ablehnt, zurücknimmt oder eine Verteilung anhält. Was im Anlagennetz jemand selbst entschieden hat, bleibt; widerspricht es einer Ablehnung, nennt der Bericht die Updates, und es entsteht ein Betriebsereignis (`approvals.transferConflict`). Dasselbe geschieht, solange der Stand nur ein Vorschlag ist. Kein Widerspruch ist, was der Absender durch einen Nachfolger abgelöst hat.
- Fristen, die beim Einlesen abgelaufen oder weniger als einen Tag entfernt sind, entfallen mit einem Hinweis. Windows installierte sonst sofort und startete neu.
- Dateien, die der Empfänger ohne Netz selbst gelöscht hat, weil er das Update abgelehnt oder einen Nachfolger hat, halten ein Folgepaket nicht auf; alles andere Fehlende schon.

## 6. Oberfläche

Bausteine nach `src/Vorrat/wwwroot/ui/KIT.md`, Farbe Petrol bis Blaugrün, hell und dunkel, fünf Sprachen. Eine Person, die sonst Anlagen betreut und selten IT macht, muss damit zurechtkommen: ganze Sätze statt Kürzel, Fachwort nur, wo es Windows auch so nennt.

| Seite | Zweck |
|---|---|
| **Übersicht** | „Sind meine Rechner aktuell?“ in einem Blick: großer Kreis mit Anteil, je Gruppe ein Balken, was heute Aufmerksamkeit braucht, nächste Wartungsfenster |
| **Updates** | Liste mit Filtern (neu, benötigt, Schweregrad, Produkt), Einzelansicht mit Beschreibung, Dateien, Zustand je Gruppe; Freigeben, Ablehnen |
| **Verteilung** | Wellen als Weg von links nach rechts, laufende Verteilungen mit Fortschritt, Anhalten und Fortsetzen, Regeln |
| **Rechner** | Liste, Gruppen, Wartungsfenster als Wochenansicht, Einzelansicht mit Zustand je Update und Fehlertext |
| **Microsoft-Abgleich** | Produkte und Arten auswählen, Zeitplan, letzter Lauf, Platzbedarf |
| **Übergabe** | Paket ausgeben oder einlesen, Schritt für Schritt |
| **Nachweis** | Bericht je Gruppe und Zeitraum zum Drucken und Abzeichnen |
| **Rechner anbinden** | erzeugt Richtlinie, Registrierungsdatei und PowerShell für die eigene Adresse; Anleitung |
| Verwaltung | Benutzer, Rollen, Anmeldedienste, Einstellungen, Sicherung, Systemverlauf (Fundament) |

Mitgelieferte Rollen: Administrator, Freigeber, Betreuer (Rechner und Gruppen), Betrachter.

## 7. Befehlszeile

`vorrat` (Server), `--demo` (mit `--language`), `--data`, `--urls`, `--client-urls`, `service install|uninstall`, `sync`, `export`, `import`, `status` (Exitcodes für Überwachung), `backup`, `restore`, `audit verify`, `--info`, `--version`.

- Den Abgleich macht der laufende Server, `sync` verlangt ihn nur und wartet. `export` und `import` arbeiten selbst, mit und ohne laufenden Server; ein Alleinrecht in der Datenbank hält sie und den Server auseinander.
- Exitcodes: 0 in Ordnung, 1 gescheitert, 2 falscher Aufruf; `status` kennt dazu 3 (etwas braucht Aufmerksamkeit) und 4 (ernstes Problem oder Server aus). Einzelheiten in [`docs/command-line.md`](docs/command-line.md).
- Die Hilfe ist englisch, Ergebnisse und Meldungen auf der Konsole sind deutsch. Nur die Demo meldet sich in ihrer eigenen Sprache.
- `--demo` verbindet sich mit nichts außerhalb des eigenen Rechners und schreibt nur in seinen Ordner. `--language` wählt die Sprache der Beispieldaten; ohne Angabe gilt die des Systems, sonst Englisch. Namen, Bemerkungen und Titel stehen in `demo.<sprache>.json`.

## 8. Grenzen der ersten Version

Keine Treiber, keine Funktionsupdates mit verschlüsselten Dateien, keine eigenen Pakete, kein Windows 7/8.1 (braucht Dateien zur Selbstaktualisierung). Geprüft an Windows 11 26H2 (Suche, Serverwechsel, Freigabe, Laden, Installieren, Melden), andere Versionen sprechen dasselbe Protokoll.

## 9. Regeln beim Bauen

- Alles aus `CLAUDE.md`. Kommentare und `<summary>` deutsch, Bezeichner, API und Datenbank englisch, Doku in `docs/` englisch.
- Build ohne Warnungen (`TreatWarningsAsErrors`), Tests grün.
- **Nie** Microsofts Server aus Tests ansprechen: Tests laufen gegen einen Nachbau auf `127.0.0.1`.
- Testdaten ohne echte Rechner-, Firmen- oder Personennamen.
- Code entsteht aus den offenen Spezifikationen MS-WUSP, MS-WSUSSS, MS-WSUSOD und MS-CAB. Was aus `microsoft/update-server-server-sync` (MIT) übernommen wird, steht mit Lizenztext in `THIRD-PARTY-NOTICES.txt`. Nichts aus WSUS selbst.

## 10. Uhr, Platz und Wiederherstellung

- **Die Uhr kann falsch gehen**, vor allem ohne Netz. Gespeicherten Zeiten in der Zukunft glaubt der Server nicht: Aufgaben, Zeitplan des Abgleichs, Zustellungen und Wiederholungen gelten dann als fällig, Verteilungen und Regeln laufen ab der jetzigen Zeit weiter, und die Grenzen für neue Rechner zählen solche Zeiten nicht (`Clock.Ahead`), ein Alleinrecht, das später als die doppelte Dauer abläuft, als frei (`LeaseTimes.Longest`).
- **Wenig Platz:** Unter 256 MB neben einer SQLite-Datenbank beginnt kein Abgleich (`VOR-2504`). Scheitert ein Durchgang an der Datenbank selbst, verdoppelt sich die Pause bis zu einer Stunde, damit Microsoft nicht immer wieder dasselbe gefragt wird.
- **Zurückspielen** ersetzt auch die Zertifizierungsstelle des Windows-Zugangs, denn ihr vertrauen die Rechner; die vorhandene kommt nach `backup/`. Fehlt der Ordner der Update-Dateien, nennt der Befehl den nötigen Schritt.
- **Start:** Sicherung und Aktualisierung der Datenbank dürfen beliebig lange dauern. Die systemd-Einheit hat keine Zeitgrenze, der Windows-Dienst meldet sich vorher als gestartet, der Container gilt bis zu einer Stunde als startend.
