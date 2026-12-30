// SPDX-License-Identifier: MIT
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Hosting.WindowsServices;
using Vorrat.Core;
using Vorrat.Core.Audit;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Demo;
using Vorrat.Core.Operations;
using Vorrat.Core.Security;
using Vorrat.Hosting;

namespace Vorrat.Commands;

/// <summary>Befehle der Konsole (ARCHITEKTUR.md Abschnitt 7). Rückgabe 0 = in Ordnung, 1 = gescheitert, 2 = falscher Aufruf, 3 und 4 siehe <see cref="StatusAsync"/>.</summary>
internal static partial class CommandLine
{
    private const string Help = """
        Vorrat – update server for Windows computers

        Usage
          vorrat [options]                             start the server
          vorrat --demo                                server with made-up data in a temporary folder of its own
                     [--language <code>]                 language of the data: en, de, es, fr or zh-Hans; the system's by default

          vorrat sync                                  fetch new updates from Microsoft and wait for the end
                     [--categories]                      only products and classifications
                     [--no-wait]                         return at once
          vorrat export <folder>                       write a transfer package with all approved updates
                     [--peer <name>]                     receiver, by name or fingerprint
                     [--missing]                         only what the receiver does not have yet; needs --peer
                     [--approvals]                       take the approvals along
                     [--part-size <MB>]                  split into files of this size
          vorrat import <file|folder>                  verify a transfer package and take it over
                     [--trust <fingerprint>]             confirm an unknown sender after comparing its fingerprint
                     [--check]                           only show what it contains and whether it can be imported
          vorrat status [--json]                       state of server, computers and sync, for monitoring

          vorrat admin reset-password [name]           set a new password and lift a lock
                     [--generate]                        create a password and show it instead of asking
                     [--make-administrator]              give the account the administrator role
          vorrat audit verify                          recalculate the chain of the audit log
          vorrat backup [--output <file>]              back up SQLite while the server runs
                     [--include-key]                     put the master key into the backup
          vorrat restore <file>                        restore a backup (stop the server first)
          vorrat restore --after-pg-restore            PostgreSQL: required after pg_restore, before the server starts
          vorrat certificate create [--name <host>]…   self-signed HTTPS certificate for the management [--days 825]
          vorrat certificate client --name <host>…     certificate authority and certificate for the Windows access
          vorrat service install|uninstall             Windows service or systemd unit [--user <account>, Linux only]
          vorrat --info                                version, data folder and addresses
          vorrat --version

        Options
          --data <folder>            data folder
          --urls <a;b>               addresses of the management, e.g. http://127.0.0.1:9330 or https://*:9443
          --client-urls <a;b>        addresses for Windows computers, e.g. https://*:8531; none = closed
          --database <kind>          sqlite or postgresql (connection in VORRAT_DATABASE_CONNECTION_STRING)
          --certificate <file>       HTTPS certificate of the management (PFX or PEM), with --certificate-key <file>
          --trusted-proxies <a;b>    addresses of the reverse proxies, e.g. 10.0.0.5
          --log-level <level>        trace, debug, information, warning, error

        Exit codes
          0  done; status: everything is fine
          1  failed, the reason is on the error output
          2  wrong call
          3  status only: something needs attention
          4  status only: serious problem, or the server is not running

        The same settings go into vorrat.json in the data folder and into VORRAT_… variables; the command line wins.
        Details: docs/command-line.md
        """;

    private static readonly string[] Switches = ["demo", "info", "version", "help", "include-key", "make-administrator", "generate", "after-pg-restore", "categories", "no-wait", "missing", "approvals", "check", "json"];

    /// <summary>Optionen mit Wert und ihre Entsprechung in <c>vorrat.json</c> (leer = nur für den Befehl).</summary>
    private static readonly Dictionary<string, string> Valued = new(StringComparer.Ordinal)
    {
        ["data"] = "", ["urls"] = "urls", ["client-urls"] = "clientUrls", ["database"] = "database.kind", ["certificate"] = "https.certificate", ["certificate-key"] = "https.key",
        ["trusted-proxies"] = "trustedProxies", ["log-level"] = "log.level", ["output"] = "", ["name"] = "", ["days"] = "", ["user"] = "",
        ["peer"] = "", ["part-size"] = "", ["trust"] = "", ["language"] = "",
    };

    /// <summary>Der Server als Dienst.</summary>
    internal static ServiceSetup Service { get; } = new()
    {
        Name = ServerHost.ServiceName, Unit = ServerHost.ServiceName, DisplayName = ProductInfo.Name, Description = "Vorrat – Update-Server für Windows-Rechner", State = "ictbaden/vorrat", DefaultFolder = DataFolder.DefaultPath(),
        Hint = folder => $"Einrichtungscode beim ersten Start: {Path.Combine(folder, SetupService.CodeFile)}",
    };

    public static async Task<int> RunAsync(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            var arguments = Arguments.Parse(args, Switches, Valued);
            if (arguments.Has("help"))
            {
                Console.WriteLine(Help);
                return 0;
            }
            if (arguments.Has("version"))
            {
                Console.WriteLine($"{ProductInfo.Name} {ProductInfo.Version}{(ProductInfo.Commit is null ? "" : $" ({ProductInfo.Commit})")}");
                return 0;
            }
            if (arguments.Has("info")) return Info(arguments);
            try
            {
                return await RunAsync(arguments);
            }
            finally
            {
                if (arguments.Words is [not "service", ..]) GiveBack(arguments);
            }
        }
        catch (Exception ex) when (ReportToWindows(ex))
        {
            throw; // kommt nie vor: ReportToWindows vermerkt nur und lässt die Behandlung unten entscheiden
        }
        catch (UsageException ex)
        {
            Console.Error.WriteLine($"{ex.Message} Aufruf und Optionen: vorrat --help");
            return 2;
        }
        catch (ConfigurationException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        catch (ApiException ex)
        {
            Console.Error.WriteLine(ex.Message);
            foreach (var (field, errors) in ex.Fields ?? new Dictionary<string, IReadOnlyList<FieldError>>())
            {
                foreach (var error in errors) Console.Error.WriteLine($"  {field}: {error.Key} {string.Join(", ", (error.Args ?? new Dictionary<string, object?>()).Select(a => $"{a.Key}={a.Value}"))}");
            }
            return 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    /// <summary>
    /// Ein Windows-Dienst hat keine Konsole. Woran sein Start gescheitert ist, steht deshalb auch in der Ereignisanzeige (Windows-Protokolle › Anwendung).
    /// </summary>
    /// <returns>Immer <c>false</c>: Die Ausnahme geht unverändert weiter.</returns>
    private static bool ReportToWindows(Exception exception)
    {
        if (!OperatingSystem.IsWindows() || !WindowsServiceHelpers.IsWindowsService()) return false;
        try
        {
            System.Diagnostics.EventLog.WriteEntry(ServerHost.ServiceName, exception is ConfigurationException or ApiException ? exception.Message : exception.ToString(), System.Diagnostics.EventLogEntryType.Error);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            // ohne eingerichtete Quelle geht es nicht; der Dienst scheitert dann wie bisher
        }
        return false;
    }

    private static Task<int> RunAsync(Arguments args) => args.Words switch
    {
        [] => ServeAsync(args),
        ["sync"] => SyncAsync(args),
        ["export", var folder] => ExportAsync(args, folder),
        ["export"] => throw new UsageException("Zu export fehlt der Ordner."),
        ["import", var location] => ImportAsync(args, location),
        ["import"] => throw new UsageException("Zu import fehlt das Paket."),
        ["status"] => StatusAsync(args),
        ["admin", "reset-password"] => ResetPasswordAsync(args, null),
        ["admin", "reset-password", var name] => ResetPasswordAsync(args, name),
        ["audit", "verify"] => VerifyAsync(args),
        ["backup"] => BackupAsync(args),
        ["restore", var file] => RestoreAsync(args, file),
        ["certificate", "create"] => Task.FromResult(CreateCertificate(args)),
        ["certificate", "client"] => Task.FromResult(CreateClientCertificate(args)),
        ["service", "install"] => Task.FromResult(Service.Install(Options(args).DataFolder, args.Value("user"), args.CheckAllUsed)),
        ["service", "uninstall"] => Task.FromResult(Service.Uninstall(args.CheckAllUsed)),
        ["restore"] when args.Has("after-pg-restore") => AfterPgRestoreAsync(args),
        ["restore"] => throw new UsageException("Zu restore fehlt die Datei der Sicherung."),
        _ => throw new UsageException($"Den Befehl „{string.Join(' ', args.Words)}“ gibt es nicht."),
    };

    /// <summary>Nach einem Befehl mit sudo: Was dabei im Datenordner entstanden ist, gehört wieder dem Dienst.</summary>
    private static void GiveBack(Arguments args)
    {
        try
        {
            UnixOwner.GiveBack(Options(args).DataFolder);
        }
        catch (ConfigurationException)
        {
            // daran ist schon der Befehl gescheitert
        }
    }

    private static VorratOptions Options(Arguments args) => Configuration.Load(args.Value("data"), args.Overrides);

    private static async Task<int> ServeAsync(Arguments args)
    {
        string? temporary = null;
        VorratOptions options;
        if (args.Has("demo"))
        {
            // Die Demo liest weder die eingerichtete Konfiguration noch die Umgebung: Sie darf nie echte Daten berühren.
            var folder = args.Value("data") ?? (temporary = Path.Combine(Path.GetTempPath(), $"vorrat-demo-{Environment.ProcessId}"));
            if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any()) throw new ConfigurationException($"Die Demo braucht einen leeren Ordner: {folder}");
            options = Configuration.Load(folder, args.Overrides, _ => null) with { Demo = true, DemoLanguage = DemoLanguage(args.Value("language")) };
            if (!options.LoopbackOnly || !options.EffectiveClientUrls().All(VorratOptions.IsLoopback)) throw new ConfigurationException("Die Demo hat bekannte Kennwörter und hört deshalb nur auf dem eigenen Rechner (127.0.0.1).");
            if (options.Database.Kind != DatabaseKind.Sqlite) throw new ConfigurationException("Die Demo läuft nur mit SQLite.");
        }
        else
        {
            options = Options(args);
        }
        args.CheckAllUsed();
        try
        {
            await using var app = ServerHost.Build(options);
            try
            {
                await app.StartAsync();
            }
            catch (IOException ex) when (ex.InnerException is Microsoft.AspNetCore.Connections.AddressInUseException)
            {
                throw new ConfigurationException($"Die Adresse ist schon belegt ({string.Join(", ", options.Urls.Concat(options.EffectiveClientUrls()))}). Läuft der Server bereits? Andere Adressen mit --urls und --client-urls.");
            }
            Announce(app, options);
            await app.WaitForShutdownAsync();
            return 0;
        }
        finally
        {
            if (temporary is not null) DeleteQuietly(temporary);
        }
    }

    /// <summary>Sprache der Beispieldaten: die verlangte, sonst die des Systems, sonst Englisch.</summary>
    private static string DemoLanguage(string? wanted) => wanted is null
        ? ProductInfo.MatchLanguage(System.Globalization.CultureInfo.CurrentUICulture.Name) ?? "en"
        : ProductInfo.MatchLanguage(wanted) ?? throw new UsageException($"Die Sprache „{wanted}“ gibt es nicht. Möglich sind {string.Join(", ", ProductInfo.Languages)}.");

    private static void Announce(WebApplication app, VorratOptions options)
    {
        var listeners = app.Services.GetRequiredService<Listeners>();
        var addresses = listeners.Addresses(client: false);
        var client = listeners.Addresses(client: true);
        app.Logger.LogInformation("Vorrat {Version} läuft. Verwaltung: {Addresses}. Windows-Zugang: {Client}", ProductInfo.Version, string.Join(", ", addresses), client.Count == 0 ? "keiner" : string.Join(", ", client));
        if (options.Demo)
        {
            // Wer die Demo ausprobiert, liest zuerst diese Zeilen: Sie stehen in ihrer Sprache, anders als die übrigen Meldungen der Konsole.
            var texts = app.Services.GetRequiredService<ITexts>();
            var demo = new DemoTexts(texts, options.DemoLanguage);
            string Role(string name) => texts.Get(options.DemoLanguage, "security.role." + name);
            Console.WriteLine($"""

                Demo: {addresses.First()}   {demo["console.stop"]}
                {demo.Get("console.accounts", ("password", DemoAccounts.Password))}
                  {DemoAccounts.Administrator,-8} {Role(BuiltInRoles.Administrator)}
                  {DemoAccounts.Approver,-8} {Role(BuiltInRoles.Approver)}
                  {DemoAccounts.Caretaker,-8} {Role(BuiltInRoles.Caretaker)}
                  {DemoAccounts.Viewer,-8} {Role(BuiltInRoles.Viewer)}

                """);
        }
        else if (app.Services.GetRequiredService<ServerStart>().SetupCode is { } code)
        {
            Console.WriteLine($"""

                Der Server ist noch nicht eingerichtet. Im Browser öffnen: {addresses.First()}
                Einrichtungscode: {code}

                """);
        }
    }

    private static async Task<int> ResetPasswordAsync(Arguments args, string? name)
    {
        var options = Options(args);
        var (generate, makeAdministrator) = (args.Has("generate"), args.Has("make-administrator"));
        args.CheckAllUsed();
        return await WithDatabaseAsync(options, async services =>
        {
            var users = services.GetRequiredService<UserService>();
            if (name is null)
            {
                var names = await users.AdministratorNamesAsync();
                if (names.Count != 1) throw new ConfigurationException($"Bitte den Anmeldenamen angeben. Administratoren: {(names.Count == 0 ? "keine" : string.Join(", ", names))}");
                name = names[0];
            }
            var password = generate ? GeneratePassword() : ReadPassword(name);
            try
            {
                await users.ResetFromConsoleAsync(name, password, makeAdministrator);
            }
            catch (ApiException ex) when (ex.Code == CommonErrors.NotFound.Code)
            {
                throw new ConfigurationException($"Ein Konto „{name}“ gibt es nicht. Administratoren: {string.Join(", ", await users.AdministratorNamesAsync())}");
            }
            Console.WriteLine($"Kennwort für „{name}“ gesetzt. Es muss bei der nächsten Anmeldung geändert werden; offene Sitzungen sind beendet.");
            if (generate) Console.WriteLine($"Kennwort: {password}");
            return 0;
        });
    }

    private static async Task<int> VerifyAsync(Arguments args)
    {
        var options = Options(args);
        args.CheckAllUsed();
        return await WithDatabaseAsync(options, async services =>
        {
            var result = await services.GetRequiredService<AuditChain>().VerifyAsync();
            if (result.Ok)
            {
                Console.WriteLine($"In Ordnung: {result.Checked} Einträge geprüft{(result.Checked == 0 ? "" : $" ({result.FirstNumber} bis {result.LastNumber})")}.");
                if (result.LastNumber is not null) Console.WriteLine($"Prüfsumme des letzten Eintrags: {result.LastHash}");
                return 0;
            }
            Console.Error.WriteLine($"NICHT in Ordnung: Eintrag {result.Problem!.Number} {result.Problem.Kind switch
            {
                "missing" => "fehlt",
                "truncated" => "und folgende fehlen am Ende",
                "unsealed" => "am Ende ist nicht mit dem Hauptschlüssel dieses Servers versiegelt; das Ende wurde außerhalb von Vorrat geändert, oder der Schlüssel ist ein anderer",
                _ => "oder sein Vorgänger wurde nachträglich verändert",
            }}. Geprüft: {result.Checked}.");
            return 1;
        });
    }

    private static async Task<int> BackupAsync(Arguments args)
    {
        var options = Options(args);
        var (output, includeKey) = (args.Value("output"), args.Has("include-key"));
        args.CheckAllUsed();
        if (options.Database.Kind != DatabaseKind.Sqlite)
        {
            throw new ConfigurationException("PostgreSQL sichert Vorrat nicht selbst. Mit den Werkzeugen von PostgreSQL:\n"
                + "  pg_dump --format=custom --file=vorrat.dump <Datenbank>\n"
                + $"Dazu den Hauptschlüssel sichern: {Path.Combine(options.DataFolder, MasterKey.FileName)}\nAusführlich: docs/backup.md");
        }
        return await WithDatabaseAsync(options, async services =>
        {
            var path = await services.GetRequiredService<BackupService>().CreateAsync(Actor.System("Konsole"), output, includeKey);
            Console.WriteLine($"Gesichert: {path} ({new FileInfo(path).Length / 1024.0 / 1024.0:0.0} MiB)");
            Console.WriteLine(includeKey
                ? "Die Sicherung enthält den Hauptschlüssel und damit alle gespeicherten Geheimnisse. Entsprechend verwahren."
                : $"Nicht enthalten ist der Hauptschlüssel. Ohne ihn sind gespeicherte Geheimnisse verloren; einmal getrennt sichern: {Path.Combine(options.DataFolder, MasterKey.FileName)}");
            return 0;
        });
    }

    private static async Task<int> RestoreAsync(Arguments args, string file)
    {
        var options = Options(args);
        args.CheckAllUsed();
        if (options.Database.Kind != DatabaseKind.Sqlite)
        {
            throw new ConfigurationException("PostgreSQL mit seinen eigenen Werkzeugen zurückspielen (alle Vorrat-Server vorher beenden):\n"
                + "  pg_restore --clean --if-exists --no-owner --single-transaction --dbname=<Datenbank> vorrat.dump\n"
                + "Danach und vor dem ersten Start: vorrat restore --after-pg-restore\nAusführlich: docs/backup.md");
        }
        var folder = new DataFolder(options.DataFolder);
        using var gate = FolderLock.TryTake(folder) ?? throw new ConfigurationException("Der Server läuft noch. Bitte zuerst beenden.");
        var result = await BackupService.RestoreAsync(Path.GetFullPath(file), folder, ServerHost.Modules, options, new Clock(TimeProvider.System));
        string? files;
        await using (var services = ServerHost.BuildServices(options))
        {
            await services.GetRequiredService<Migrator>().RunAsync();
            await services.GetRequiredService<RestoreCleanupService>().RunPendingAsync(Actor.System("Konsole"));
            files = await services.GetRequiredService<ContentFolder>().RestoreNoteAsync();
        }
        Console.WriteLine($"Zurückgespielt: Stand vom {result.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm} (Version {result.Version}). Der Server kann wieder starten.");
        foreach (var note in files is null ? result.Notes : result.Notes.Append(files)) Console.WriteLine(note);
        return 0;
    }

    /// <summary>
    /// PostgreSQL wird mit seinen eigenen Werkzeugen zurückgespielt. Was der alte Stand noch vorhatte, darf danach nicht von selbst weiterlaufen.
    /// </summary>
    private static async Task<int> AfterPgRestoreAsync(Arguments args)
    {
        var options = Options(args);
        args.CheckAllUsed();
        if (options.Database.Kind != DatabaseKind.PostgreSql) throw new ConfigurationException("Diesen Schritt gibt es nur mit PostgreSQL. SQLite: vorrat restore <datei>");
        await using var services = ServerHost.BuildServices(options);
        var db = services.GetRequiredService<Db>();
        string? files;
        try
        {
            if (!await db.ReadAsync(r => r.Dialect.TableExistsAsync(r, "schema_migrations"))) throw new ConfigurationException("In dieser Datenbank gibt es keine Tabellen von Vorrat. Zuerst pg_restore ausführen.");
            await services.GetRequiredService<Migrator>().RunAsync();
            await services.GetRequiredService<RestoreCleanupService>().RunAfterForeignRestoreAsync(Actor.System("Konsole"));
            files = await services.GetRequiredService<ContentFolder>().RestoreNoteAsync();
        }
        catch (Exception ex) when (db.IsUnavailable(ex))
        {
            throw new ConfigurationException($"Die Datenbank ist nicht erreichbar: {ex.Message}");
        }
        Console.WriteLine("Aufgeräumt: Sitzungen beendet, Alleinrechte gelöst, offene Arbeiten des alten Standes angehalten. Die Server können wieder starten.");
        if (files is not null) Console.WriteLine(files);
        return 0;
    }

    private static int CreateCertificate(Arguments args)
    {
        var options = Options(args);
        var names = args.Values("name");
        var days = args.Number("days", 1, 3650) ?? 825;
        args.CheckAllUsed();
        if (names.Count == 0) names = [.. new[] { Dns.GetHostName(), "localhost", "127.0.0.1", "::1" }.Distinct(StringComparer.OrdinalIgnoreCase)];
        foreach (var name in names)
        {
            if (Uri.CheckHostName(name) == UriHostNameType.Unknown) throw new ConfigurationException($"„{name}“ ist weder Rechnername noch IP-Adresse.");
        }
        var folder = new DataFolder(options.DataFolder);
        var path = folder.Path(CertificateHolder.DefaultFile);
        if (File.Exists(path)) throw new ConfigurationException($"Es gibt schon ein Zertifikat: {path}. Zum Ersetzen vorher löschen.");
        DataFolder.WritePrivateFile(path, CertificateHolder.CreateSelfSigned(names, DateTimeOffset.UtcNow, days));
        Console.WriteLine($"""
            Zertifikat angelegt: {path}
            Gilt {days} Tage für: {string.Join(", ", names)}
            Der Server benutzt es, sobald eine https-Adresse eingetragen ist, z. B. in {Configuration.FileName}: "urls": ["https://*:9443"]
            Browser warnen, bis das Zertifikat auf den Rechnern als vertrauenswürdig eingetragen ist. Für den Betrieb besser eines der eigenen Zertifizierungsstelle verwenden.
            """);
        return 0;
    }

    private static int CreateClientCertificate(Arguments args)
    {
        var options = Options(args);
        var names = args.Values("name");
        args.CheckAllUsed();
        if (names.Count == 0) throw new UsageException("Mit --name den Namen angeben, unter dem die Rechner den Server erreichen; mehrere sind möglich.");
        if (names.FirstOrDefault(n => !ClientAuthority.IsName(n)) is { } wrong) throw new ConfigurationException($"„{wrong}“ ist weder Rechnername noch IP-Adresse.");
        if (!string.IsNullOrWhiteSpace(options.ClientHttps.Certificate) || options.ClientHttps.Names.Count > 0) throw new ConfigurationException("Das Zertifikat des Windows-Zugangs steht in der Konfiguration (clientHttps); dort ändern.");
        using var services = ServerHost.BuildServices(options);
        var issued = services.GetRequiredService<ClientAuthority>().Create(names);
        Console.WriteLine($"""
            Zertifikat für den Windows-Zugang angelegt, gültig bis {issued.NotAfter.ToLocalTime():yyyy-MM-dd} für: {string.Join(", ", issued.Names)}
            Es erneuert sich von selbst. Auf die Rechner gehört das Zertifikat der Stelle: {Path.Combine(options.DataFolder, DataFolder.ClientAccessName, ClientAuthority.AuthorityFile)}
            Der Server benutzt es ab seinem nächsten Start auf {string.Join(", ", options.EffectiveClientUrls())}.
            """);
        return 0;
    }

    private static int Info(Arguments args)
    {
        var options = Options(args);
        args.CheckAllUsed();
        var client = options.EffectiveClientUrls();
        Console.WriteLine($"""
            {ProductInfo.Name} {ProductInfo.Version}{(ProductInfo.Commit is null ? "" : $" ({ProductInfo.Commit})")}
            Datenordner:     {options.DataFolder}
            Datenbank:       {(options.Database.Kind == DatabaseKind.Sqlite ? "SQLite" : "PostgreSQL")}
            Verwaltung:      {string.Join(", ", options.Urls)}
            Windows-Zugang:  {(client.Count == 0 ? "keiner" : string.Join(", ", client))}
            """);
        return 0;
    }

    /// <summary>
    /// Öffnet eine vorhandene Datenbank. Läuft kein Server, wird sie vorher auf den Stand dieses Programms gebracht; läuft einer, hat er
    /// das schon getan. Die Alleinnutzung des Ordners gilt nur für diese Vorbereitung: Der Server soll starten können, auch während eine
    /// lange Sicherung oder Prüfung läuft.
    /// </summary>
    private static async Task<int> WithDatabaseAsync(VorratOptions options, Func<IServiceProvider, Task<int>> work)
    {
        if (options.Database.Kind == DatabaseKind.Sqlite && !File.Exists(Path.Combine(options.DataFolder, DatabaseOptions.SqliteFileName)))
        {
            throw new ConfigurationException($"In diesem Ordner gibt es keine Datenbank von Vorrat: {options.DataFolder}. Anderer Ordner mit --data.");
        }
        await using var services = ServerHost.BuildServices(options);
        var db = services.GetRequiredService<Db>();
        try
        {
            if (options.Database.Kind == DatabaseKind.Sqlite)
            {
                using var gate = FolderLock.TryTake(services.GetRequiredService<DataFolder>());
                if (gate is not null) await services.GetRequiredService<Migrator>().RunAsync(() => services.GetRequiredService<BackupService>().BeforeUpgradeAsync());
            }
            return await work(services);
        }
        catch (ApiException ex) when (ex.Fields is null)
        {
            throw new ConfigurationException($"{Explain(services, ex.ToInfo())}");
        }
        catch (Exception ex) when (db.IsUnavailable(ex))
        {
            throw new ConfigurationException($"Die Datenbank ist nicht erreichbar: {ex.Message}");
        }
    }

    /// <summary>Text eines Fehlers wie in der Oberfläche; die Konsole spricht Deutsch.</summary>
    private static string Explain(IServiceProvider services, ErrorInfo error) => $"{TextArgs.Get(services.GetRequiredService<ITexts>(), "de", error.Key, error.Args)} ({error.Code})";

    private static string ReadPassword(string name)
    {
        if (Console.IsInputRedirected) return Console.In.ReadLine() ?? "";
        var password = ReadHidden($"Neues Kennwort für „{name}“: ");
        return ReadHidden("Noch einmal: ") == password ? password : throw new ConfigurationException("Die Eingaben stimmen nicht überein.");
    }

    private static string ReadHidden(string prompt)
    {
        Console.Write(prompt);
        var text = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace && text.Length > 0) text.Length--;
            else if (!char.IsControl(key.KeyChar)) text.Append(key.KeyChar);
        }
        Console.WriteLine();
        return text.ToString();
    }

    /// <summary>Kennwort, das jede einstellbare Regel erfüllt und sich ohne Verwechslungen abtippen lässt.</summary>
    internal static string GeneratePassword()
    {
        const string letters = "abcdefghijkmnpqrstuvwxyz";
        const string capitals = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string digits = "23456789";
        while (true)
        {
            var password = string.Join('-', Enumerable.Range(0, 6).Select(_ => RandomNumberGenerator.GetString(letters + capitals + digits, 4)));
            if (password.Any(char.IsAsciiLetterLower) && password.Any(char.IsAsciiLetterUpper) && password.Any(char.IsAsciiDigit)) return password;
        }
    }

    private static void DeleteQuietly(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Der Ordner der Demo ließ sich nicht löschen: {folder}");
        }
    }
}
