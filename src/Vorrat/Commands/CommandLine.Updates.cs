// SPDX-License-Identifier: MIT
using System.Globalization;
using Vorrat.Core;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Reports;
using Vorrat.Core.Security;
using Vorrat.Core.Sync;
using Vorrat.Core.Transfer;
using Vorrat.Hosting;

namespace Vorrat.Commands;

/// <summary>Befehle rund um Updates: Abgleich, Pakete und der Zustand für die Überwachung.</summary>
internal static partial class CommandLine
{
    /// <summary>So lange darf das letzte Lebenszeichen eines Servers her sein; gemeldet wird alle acht Sekunden.</summary>
    private static readonly TimeSpan Alive = TimeSpan.FromSeconds(30);

    private const int Attention = 3, Critical = 4;

    /// <summary>Verlangt einen Abgleich. Ausführen muss ihn der Server: Nur er lädt danach auch die Dateien.</summary>
    private static async Task<int> SyncAsync(Arguments args)
    {
        var options = Options(args);
        var (scope, wait) = (args.Has("categories") ? SyncScope.Categories : SyncScope.Full, !args.Has("no-wait"));
        args.CheckAllUsed();
        return await WithDatabaseAsync(options, async services =>
        {
            if (!await IsServerRunningAsync(services)) throw new ConfigurationException("Der Server läuft nicht. Der Abgleich ist seine Arbeit; bitte zuerst starten.");
            var sync = services.GetRequiredService<SyncService>();
            var access = services.GetRequiredService<IAccessFactory>().System("Konsole");
            var run = await sync.StartAsync(access, SyncTrigger.Command, scope);
            Console.WriteLine("Abgleich mit Microsoft verlangt.");
            if (!wait) return 0;
            using var progress = new Progress();
            using var stop = new Interruption();
            while (run.State == SyncRunState.Running)
            {
                progress.Show(run.Total == 0 ? null : (double)run.Done / run.Total, $"{run.Done} von {run.Total} Beschreibungen");
                if (!await stop.DelayAsync(TimeSpan.FromSeconds(1)))
                {
                    await sync.CancelAsync(access, run.Id);
                    throw new ConfigurationException("Abgebrochen. Schon Geladenes bleibt; der nächste Abgleich macht dort weiter.");
                }
                run = await sync.GetAsync(access, run.Id);
            }
            progress.Clear();
            if (run.State != SyncRunState.Succeeded)
            {
                Console.Error.WriteLine(run.Error is null ? "Der Abgleich wurde abgebrochen." : $"Der Abgleich ist gescheitert: {Explain(services, run.Error)}");
                return 1;
            }
            Console.WriteLine($"Fertig: {run.NewUpdates} neue Updates, {run.Done} Beschreibungen geladen{(run.Rejected == 0 ? "" : $", {run.Rejected} nicht lesbar")}.");
            return 0;
        });
    }

    /// <summary>Schreibt ein Paket in einen Ordner. Geht mit und ohne laufenden Server.</summary>
    private static async Task<int> ExportAsync(Arguments args, string folder)
    {
        var options = Options(args);
        var (peerName, missing, approvals, partSize) = (args.Value("peer"), args.Has("missing"), args.Has("approvals"), args.Number("part-size", 1, 100_000_000));
        args.CheckAllUsed();
        if (missing && peerName is null) throw new UsageException("Zu --missing gehört der Empfänger mit --peer.");
        var target = Path.GetFullPath(folder);
        if (!Directory.Exists(target)) throw new ConfigurationException($"Diesen Ordner gibt es nicht: {target}");
        return await WithTransferAsync(options, async (services, access) =>
        {
            var peer = peerName is null ? null : await FindPeerAsync(services, access, peerName);
            var exports = services.GetRequiredService<ExportService>();
            var input = new ExportInput { PeerId = peer?.Id, Content = missing ? ExportContent.Missing : ExportContent.All, Sources = approvals ? ["approvals"] : [], PartBytes = partSize * 1024L * 1024L, Folder = target, AnyFolder = true };
            var package = await FollowAsync(services, access, await exports.StartAsync(access, input), exports.CancelAsync);
            if (package.State != TransferState.Succeeded) return Failed(services, package, "ausgegeben");
            Console.WriteLine($"""
                Paket geschrieben: {package.Location}
                Nummer {package.Counter}{(package.Peer is null ? "" : $" für „{package.Peer.Name}“")}: {package.Contents.Updates} Updates, {package.Contents.Files} Dateien, {Megabytes(package.PackageBytes)}
                Absender ist dieser Server, Fingerabdruck {(await services.GetRequiredService<TransferIdentity>().GetAsync(access)).Fingerprint}
                """);
            return 0;
        });
    }

    /// <summary>Prüft ein Paket und übernimmt es. Geht mit und ohne laufenden Server.</summary>
    private static async Task<int> ImportAsync(Arguments args, string location)
    {
        var options = Options(args);
        var (trust, check) = (args.Value("trust"), args.Has("check"));
        args.CheckAllUsed();
        var source = Path.GetFullPath(location);
        if (!Directory.Exists(source) && !File.Exists(source)) throw new ConfigurationException($"Das Paket gibt es nicht: {source}");
        return await WithTransferAsync(options, async (services, access) =>
        {
            var imports = services.GetRequiredService<ImportService>();
            var input = new ImportInput { Location = source, AnyFolder = true };
            var preview = await imports.InspectAsync(access, input);
            if (trust is not null && !preview.Sender.Trusted)
            {
                try
                {
                    await services.GetRequiredService<PeerService>().TrustAsync(access, preview.Sender.Id, new TrustInput(trust));
                }
                catch (ApiException ex) when (ex.Code == CommonErrors.Invalid.Code)
                {
                    throw new ConfigurationException($"Der Fingerabdruck stimmt nicht. Das Paket kommt von „{preview.Sender.Name}“ mit {preview.Sender.Fingerprint}. Nichts wurde übernommen.");
                }
                preview = await imports.InspectAsync(access, input);
            }
            Console.WriteLine($"""
                Paket {preview.Name} vom {preview.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm}, Nummer {preview.Counter}
                Absender: {preview.Sender.Name} ({(preview.Sender.Trusted ? "bestätigt" : "nicht bestätigt")}), Fingerabdruck {preview.Sender.Fingerprint}
                Inhalt: {preview.Contents.Updates} Updates, {preview.Contents.Files} Dateien, {Megabytes(preview.PackageBytes)}
                """);
            if (preview.Problems.Count > 0)
            {
                foreach (var problem in preview.Problems) Console.Error.WriteLine(Explain(services, problem));
                if (!preview.Sender.Trusted) Console.Error.WriteLine("Den Fingerabdruck mit der Anzeige auf dem anderen Server vergleichen, dann mit --trust \"<Fingerabdruck>\" bestätigen.");
                return 1;
            }
            if (check)
            {
                Console.WriteLine("Das Paket lässt sich einlesen. Die Prüfsummen der Dateien prüft erst das Einlesen.");
                return 0;
            }
            var package = await FollowAsync(services, access, await imports.StartAsync(access, input), imports.CancelAsync);
            if (package.State != TransferState.Succeeded) return Failed(services, package, "eingelesen");
            Console.WriteLine($"Eingelesen: {package.NewUpdates} neue Updates.");
            foreach (var note in package.Notes) Console.WriteLine(TextArgs.Get(services.GetRequiredService<ITexts>(), "de", note.Key, note.Args));
            return 0;
        });
    }

    /// <summary>
    /// Zustand für die Überwachung: 0 = in Ordnung, 3 = etwas braucht Aufmerksamkeit (Warnung, letzter Abgleich gescheitert, Verteilung von selbst angehalten), 4 = ernstes Problem oder der
    /// Server läuft nicht. Fehlende Updates auf Rechnern sind Alltag und ändern nichts daran; die Zahlen stehen in der Ausgabe.
    /// </summary>
    private static async Task<int> StatusAsync(Arguments args)
    {
        var options = Options(args);
        var json = args.Has("json");
        args.CheckAllUsed();
        return await WithDatabaseAsync(options, async services =>
        {
            var access = services.GetRequiredService<IAccessFactory>().System("Konsole");
            var running = await IsServerRunningAsync(services);
            var report = await services.GetRequiredService<ReportService>().StatusAsync(access);
            var sync = await services.GetRequiredService<ISync>().StatusAsync();
            var paused = await services.GetRequiredService<Db>().ReadAsync(r => r.QueryAsync<string>("SELECT name FROM rollouts WHERE state = 'paused' AND paused_reason <> 'manual' ORDER BY created_at, id"));
            var texts = services.GetRequiredService<ITexts>();
            var language = json ? "en" : "de";
            var notices = (await services.GetRequiredService<NoticeService>().GetAsync(new NoticeContext(access, false))).Where(n => n.Severity > NoticeSeverity.Info)
                .Select(n => (n.Id, n.Severity, Text: n.Text ?? TextArgs.Get(texts, language, n.Key!, n.Args))).ToList();
            var syncFailed = sync.Last?.State == SyncRunState.Failed;
            var code = !running || notices.Any(n => n.Severity == NoticeSeverity.Critical) ? Critical : notices.Count > 0 || syncFailed || paused.Count > 0 ? Attention : 0;
            if (json)
            {
                Console.WriteLine(VorratJson.Write(new
                {
                    state = code switch { 0 => "ok", Attention => "attention", _ => "critical" }, server = new { running, version = ProductInfo.Version }, computers = report.Total, attention = report.Attention,
                    sync = new { mode = sync.Mode, sync.LastSuccessAt, sync.NextAt, failed = syncFailed, error = syncFailed ? sync.Last!.Error?.Code : null }, rolloutsStopped = paused, notices = notices.Select(n => new { n.Id, severity = n.Severity, text = n.Text }),
                }));
                return code;
            }
            var total = report.Total;
            Console.WriteLine($"""
                Zustand:   {code switch { 0 => "in Ordnung", Attention => "etwas braucht Aufmerksamkeit", _ => "ernstes Problem" }}
                Server:    {(running ? "läuft" : "läuft nicht")}
                Rechner:   {(total.Computers == 0 ? "noch keine" : $"{total.Current} von {total.Computers} aktuell ({(total.Percent is { } percent ? $"{percent} %" : "es ist nichts freigegeben")}), {total.Behind} unvollständig, {total.Failed} mit Fehlern, {total.Silent} ohne Meldung")}
                Abgleich:  {(sync.Mode == OperatingMode.Offline ? "aus, nur Pakete" : $"zuletzt gelungen {Time(sync.LastSuccessAt)}, nächster {Time(sync.NextAt)}")}{(syncFailed ? $"; der letzte ist gescheitert{(sync.Last!.Error is { } e ? $": {Explain(services, e)}" : "")}" : "")}
                """);
            if (total.Undecided > 0) Console.WriteLine($"  {total.Undecided} Rechner brauchen Updates, über die für ihre Gruppe niemand entschieden hat.");
            if (total.NothingApproved > 0) Console.WriteLine($"  {total.NothingApproved} Rechner stehen in Gruppen, für die nichts freigegeben ist.");
            foreach (var name in paused) Console.WriteLine($"  Die Verteilung „{name}“ hat sich angehalten.");
            foreach (var (_, severity, text) in notices) Console.WriteLine($"  {(severity == NoticeSeverity.Critical ? "Kritisch" : "Warnung")}: {text}");
            return code;
        });

        static string Time(DateTimeOffset? at) => at is { } time ? time.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) : "–";
    }

    /// <summary>SQLite: Der Server hält die Sperre des Ordners. PostgreSQL: Mindestens ein Knoten hat sich gerade gemeldet.</summary>
    private static async Task<bool> IsServerRunningAsync(IServiceProvider services)
    {
        var db = services.GetRequiredService<Db>();
        if (db.Kind == DatabaseKind.Sqlite)
        {
            using var gate = FolderLock.TryTake(services.GetRequiredService<DataFolder>());
            return gate is null;
        }
        var clock = services.GetRequiredService<Clock>();
        return await db.ReadAsync(async r => await r.ScalarAsync<long>("SELECT COUNT(*) FROM nodes WHERE seen_at > @since", new { since = await r.Dialect.NowAsync(r, clock) - (long)Alive.TotalMilliseconds })) > 0;
    }

    /// <summary>Pakete brauchen ein Alleinrecht, das jemand verlängert, solange die Arbeit dauert.</summary>
    private static Task<int> WithTransferAsync(VorratOptions options, Func<IServiceProvider, IAccess, Task<int>> work) => WithDatabaseAsync(options, async services =>
    {
        var leases = services.GetRequiredService<Leases>();
        await leases.StartAsync(default);
        try
        {
            return await work(services, services.GetRequiredService<IAccessFactory>().System("Konsole"));
        }
        finally
        {
            await leases.StopAsync(default);
        }
    });

    private static async Task<TransferPackage> FollowAsync(IServiceProvider services, IAccess access, TransferPackage package, Func<IAccess, string, CancellationToken, Task<TransferPackage>> cancel)
    {
        var packages = services.GetRequiredService<PackageService>();
        using var progress = new Progress();
        using var stop = new Interruption();
        var cancelled = false;
        while (package.State == TransferState.Running)
        {
            progress.Show(package.TotalBytes == 0 ? null : (double)package.DoneBytes / package.TotalBytes, package.Phase is { } phase ? services.GetRequiredService<ITexts>().Get("de", $"transfer.phase.{EnumText.Of(phase)}") : "");
            if (!cancelled && !await stop.DelayAsync(TimeSpan.FromMilliseconds(500)))
            {
                cancelled = true;
                await cancel(access, package.Id, default); // zu spät, wenn die Updates schon gültig werden; dann wird es fertig
            }
            else if (cancelled) await Task.Delay(200);
            package = await packages.GetAsync(access, package.Id);
        }
        await services.GetRequiredService<TransferJobs>().WaitAsync(package.Id);
        progress.Clear();
        return package;
    }

    private static int Failed(IServiceProvider services, TransferPackage package, string what)
    {
        Console.Error.WriteLine($"Das Paket wurde nicht {what}: {(package.Error is null ? "abgebrochen" : Explain(services, package.Error))}");
        return 1;
    }

    private static async Task<TransferPeer> FindPeerAsync(IServiceProvider services, IAccess access, string name)
    {
        var peers = await services.GetRequiredService<PeerService>().ListAsync(access);
        var digits = string.Concat(name.Where(char.IsAsciiDigit));
        var found = peers.Where(p => NameKey.Of(p.Name) == NameKey.Of(name) || (digits.Length == 40 && string.Concat(p.Fingerprint.Where(char.IsAsciiDigit)) == digits)).ToList();
        return found.Count switch
        {
            1 => found[0],
            0 => throw new ConfigurationException($"Einen Server „{name}“ gibt es hier nicht. Bekannt: {(peers.Count == 0 ? "keiner" : string.Join(", ", peers.Select(p => p.Name)))}"),
            _ => throw new ConfigurationException($"Mehrere Server heißen „{name}“. Bitte den Fingerabdruck angeben: {string.Join("; ", found.Select(p => p.Fingerprint))}"),
        };
    }

    private static string Megabytes(long bytes) => $"{bytes / 1024.0 / 1024.0:0.0} MiB";

    /// <summary>Fortschritt in einer Zeile, die sich selbst überschreibt; in einer Datei oder Leitung hat er nichts verloren.</summary>
    private sealed class Progress : IDisposable
    {
        private int _length;

        public void Show(double? share, string what)
        {
            if (Console.IsOutputRedirected) return;
            var text = $"{(share is { } s ? $"{Math.Clamp(s, 0, 1) * 100:0} %" : "…")}  {what}";
            Console.Write("\r" + text.PadRight(_length));
            _length = text.Length;
        }

        public void Clear()
        {
            if (_length > 0) Console.Write("\r" + new string(' ', _length) + "\r");
            _length = 0;
        }

        public void Dispose() => Clear();
    }

    /// <summary>Strg+C bricht die Arbeit geordnet ab, statt den Prozess mitten darin zu beenden.</summary>
    private sealed class Interruption : IDisposable
    {
        private readonly CancellationTokenSource _pressed = new();

        public Interruption() => Console.CancelKeyPress += Press;

        /// <summary>Wartet; <c>false</c>, wenn jemand abbrechen will.</summary>
        public async Task<bool> DelayAsync(TimeSpan time)
        {
            await Task.Delay(time, _pressed.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return !_pressed.IsCancellationRequested;
        }

        public void Dispose()
        {
            Console.CancelKeyPress -= Press;
            _pressed.Dispose();
        }

        private void Press(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            _pressed.Cancel();
        }
    }
}
