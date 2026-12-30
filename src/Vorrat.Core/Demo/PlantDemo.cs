// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using Vorrat.Core.Approvals;
using Vorrat.Core.Catalog;
using Vorrat.Core.Computers;
using Vorrat.Core.Content;
using Vorrat.Core.Data;
using Vorrat.Core.Operations;
using Vorrat.Core.Reports;
using Vorrat.Core.Security;
using Vorrat.Core.Serving;
using Vorrat.Core.Sync;
using Vorrat.Core.Transfer;
using Vorrat.Protocol;
using Vorrat.Upstream.Metadata;
using UpdateIdentity = Vorrat.Protocol.UpdateIdentity;

namespace Vorrat.Core.Demo;

/// <summary>
/// Drei Monate in einem erfundenen Werk: Ein Paket der Zentrale füllt den Server, 120 Rechner melden sich, jeden Monat gehen Updates in Wellen durch das Haus. Die jüngste Verteilung hat
/// sich in der Pilotwelle angehalten, weil drei Laborrechner Fehler melden. Alles läuft zu seiner Zeit über die echten Dienste; nur Läufe des Abgleichs, Dateien und das Paket sind
/// eingetragen, denn dafür müsste die Demo nach außen oder viel Platz haben.
/// </summary>
public sealed class PlantDemo : IDemoSeeder
{
    /// <inheritdoc/>
    public int Order => 100;

    /// <inheritdoc/>
    public Task SeedAsync(DemoContext context, CancellationToken ct) => new Story(context, ct).TellAsync();

    /// <summary>Eine Gruppe. Name, Beschreibung und Namen ihrer Rechner stehen unter <c>demo.group.*</c> und <c>demo.computer.*</c> in den Sprachdateien.</summary>
    private sealed record Place(string Key, int Count, Wave Wave, DemoSystem System, string Network);

    private static readonly Place[] Places =
    [
        new("test", 6, Wave.Test, DemoSystem.Windows11, "192.0.2."),
        new("lab", 14, Wave.Pilot, DemoSystem.Windows11, "192.0.2.4"),
        new("line1", 18, Wave.Production, DemoSystem.Ltsc, "198.51.100."),
        new("line2", 16, Wave.Production, DemoSystem.Ltsc, "198.51.100.1"),
        new("control", 8, Wave.Production, DemoSystem.Windows11, "203.0.113."),
        new("office", 42, Wave.Production, DemoSystem.Windows11, "192.0.2.1"),
        new("warehouse", 14, Wave.Production, DemoSystem.Windows11, "203.0.113.1"),
    ];

    private sealed class Computer
    {
        /// <summary>Fester Schlüssel, in jeder Sprache gleich: Gruppe und Nummer, zum Beispiel <c>lab-04</c>.</summary>
        public required string Key { get; init; }

        public required string Name { get; init; }

        public required string ClientId { get; init; }

        public required string Address { get; init; }

        public required DemoSystem System { get; init; }

        /// <summary>Schlüssel der Gruppe; leer = noch keiner zugeordnet.</summary>
        public required string Place { get; init; }

        public string Id { get; set; } = "";

        public string GroupId { get; set; } = "";

        /// <summary>Installiertes je Reihe, die höchste Stelle.</summary>
        public Dictionary<string, int> Installed { get; } = new(StringComparer.Ordinal);

        /// <summary>Gescheitertes mit Fehlernummer.</summary>
        public Dictionary<Guid, uint> Failed { get; } = [];

        public HashSet<Guid> AwaitingRestart { get; } = [];

        /// <summary>Meldet sich nach dem Anfang nicht mehr.</summary>
        public bool Silent { get; init; }
    }

    private sealed class Story(DemoContext context, CancellationToken ct)
    {
        private readonly PriorityQueue<Func<Task>, (DateTimeOffset, int)> _plan = new();
        private readonly Random _random = new(20260113);
        private readonly List<Computer> _computers = [];
        private readonly HashSet<(string, Wave)> _waves = [];
        private readonly List<string> _rollouts = [];
        private readonly DateTimeOffset _now = context.Time.Present.AddMinutes(-10);
        private readonly TimeZoneInfo _zone = TimeZoneInfo.TryFindSystemTimeZoneById("Europe/Berlin", out var zone) ? zone : TimeZoneInfo.Utc;
        private IReadOnlyList<DemoUpdate> _updates = [];
        private Dictionary<Guid, DemoUpdate> _byId = [];
        private IAccess _anna = null!, _frank = null!, _lena = null!;
        private int _order;

        private Db Db => context.Get<Db>();

        private DemoTexts Texts => context.Texts;

        private DateTimeOffset Begin => _now - DemoContext.History + TimeSpan.FromMinutes(20);

        public async Task TellAsync()
        {
            (_anna, _frank, _lena) = (await context.AsAsync(DemoAccounts.Administrator, ct), await context.AsAsync(DemoAccounts.Approver, ct), await context.AsAsync(DemoAccounts.Caretaker, ct));
            var releases = DemoCatalog.Releases(_now, 6);
            _updates = DemoCatalog.Updates(Texts, _now, releases);
            _byId = _updates.ToDictionary(u => u.Id);
            Invent();

            var old = _updates.Where(u => u.CreatedAt < Begin.AddDays(4)).ToList();
            At(Begin, () => ReceiveAsync(old));
            At(Begin.AddHours(1), SetUpAsync);
            At(Begin.AddHours(2), () => WelcomeAsync(old));
            At(Begin.AddHours(5), () => ApproveOldAsync(old));
            for (var day = 1; day < 90; day++) At(Local(Begin.AddDays(day), 2), YesterdayAsync);
            foreach (var update in _updates.Except(old).GroupBy(u => Local(u.CreatedAt.AddHours(6), 3, after: u.CreatedAt))) At(update.Key < _now ? update.Key : _now.AddMinutes(-90), () => ArriveAsync([.. update]));
            for (var day = 0; day < 90; day++) At(Local(Begin.AddDays(day), 23).AddMinutes(30), () => RunAsync("reports.standings"));
            for (var at = Begin.AddDays(1); at < _now; at = at.AddHours(6)) At(at, AdvanceAsync);

            var recent = releases.Where(r => r > Begin.AddDays(4)).ToList();
            foreach (var release in recent.Skip(1)) At(Local(release.AddDays(2), 9).AddMinutes(20), () => DistributeAsync(release, 72));
            At(Local(_now.AddDays(-10), 9).AddMinutes(10), () => DistributeAsync(recent[0], 160));
            At(_now.AddDays(-4).AddHours(-2), () => DecideRestAsync(recent[0]));
            At(_now.AddDays(-23), TwinsAsync);
            At(_now.AddDays(-2), RemarksAsync);
            await RunPlanAsync(_now.AddHours(-20));

            foreach (var computer in _computers.Where(c => !c.Silent).OrderBy(_ => _random.Next())) At(_now.AddMinutes(-_random.Next(5, 1150)), () => LastReportAsync(computer));
            At(_now.AddMinutes(-3), AdvanceAsync);
            await RunPlanAsync(_now);
            await RunAsync("reports.standings");
        }

        private void At(DateTimeOffset time, Func<Task> action) => _plan.Enqueue(action, (time, _order++));

        private async Task RunPlanAsync(DateTimeOffset until)
        {
            var later = new List<(Func<Task>, (DateTimeOffset, int))>();
            while (_plan.TryDequeue(out var action, out var when))
            {
                if (when.Item1 > until)
                {
                    if (when.Item1 <= _now) later.Add((action, when));
                    continue;
                }
                ct.ThrowIfCancellationRequested();
                context.Time.TravelTo(when.Item1);
                await action();
            }
            foreach (var (action, when) in later) _plan.Enqueue(action, when);
        }

        /// <summary>Volle Stunde der Ortszeit an diesem Tag, auf Wunsch frühestens nach einem Zeitpunkt.</summary>
        private DateTimeOffset Local(DateTimeOffset day, int hour, DateTimeOffset? after = null)
        {
            var date = TimeZoneInfo.ConvertTime(day, _zone).Date.AddHours(hour);
            while (true)
            {
                var at = new DateTimeOffset(date, _zone.GetUtcOffset(date));
                if (after is null || at > after) return at;
                date = date.AddDays(1);
            }
        }

        // ---- Anfang ----

        private void Invent()
        {
            foreach (var place in Places)
            {
                for (var n = 1; n <= place.Count; n++)
                {
                    var server = place.Key == "control" && n > 6;
                    var (kind, number) = server ? ("server", n - 6) : (place.Key, n);
                    Add($"{kind}-{number:00}", Texts.Get("computer." + kind, ("number", $"{number:00}")), $"{place.Network}{n + 10}", server ? DemoSystem.Server : place.System, place.Key, (place.Key, n) is ("warehouse", 11) or ("line2", 14) or ("office", 37));
                }
            }
            Add("new-01", Texts.Get("computer.new", ("number", "01")), "192.0.2.201", DemoSystem.Windows11, "", false);
            Add("new-02", "DESKTOP-4F7K2Q", "192.0.2.202", DemoSystem.Windows11, "", false);

            void Add(string key, string name, string address, DemoSystem system, string place, bool silent) =>
                _computers.Add(new Computer { Key = key, Name = name, ClientId = DemoCatalog.IdOf(key).ToString("D"), Address = address, System = system, Place = place, Silent = silent });
        }

        /// <summary>Das erste Paket der Zentrale: Damit beginnt der Server nicht leer.</summary>
        private async Task ReceiveAsync(IReadOnlyList<DemoUpdate> updates)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var publicKey = key.ExportSubjectPublicKeyInfo();
            var sender = new TransferParty(Texts["headOffice"], TransferKey.Fingerprint(publicKey));
            var peers = context.Get<PeerService>();
            var card = new SenderCard { Format = "vorrat-" + TransferFormat.CardKind, Version = TransferFormat.Version, CreatedAt = Now, Sender = sender };
            var peer = await peers.AddAsync(_anna, Sign(TransferFormat.CardKind, TransferFormat.Write(card)).File(), ct);
            await peers.TrustAsync(_anna, peer.Id, new TrustInput(peer.Fingerprint), ct);

            CatalogSource[] sources = [.. DemoCatalog.Categories(Texts, Now.AddYears(-2)), .. updates.SelectMany(u => u.Sources)];
            var result = await ImportAsync(sources);
            var own = await context.Get<TransferIdentity>().PartyAsync(_anna.Actor, ct);
            var files = await context.Get<ICatalog>().FilesAsync([.. (await context.Get<ICatalog>().GraphAsync(ct)).Nodes.Select(n => n.RevisionId)], ct);
            var manifest = new PackageManifest
            {
                Format = "vorrat-" + TransferFormat.PackageKind, Version = TransferFormat.Version, CreatedAt = Now.AddDays(-1), Sender = sender, Id = Ids.New(Now), Counter = 1, Receiver = own, PartBytes = TransferFormat.Fat32Limit, Updates = [.. updates.Select(u => u.Id)],
                Assumed = new PackageBase([], []),
                Files = [.. sources.Select(s => PackageManifest.Metadata(s.Identity, s.Xml.Length, Convert.ToHexStringLower(SHA256.HashData(s.Xml.Span)))), .. files.Select(f => PackageManifest.Content(f.Sha256!, f.Size))],
            };
            var document = Sign(TransferFormat.PackageKind, TransferFormat.Write(manifest));
            await RecordPackageAsync("import", peer, manifest, document, $"vorrat-{TransferFormat.Slug(sender.Name)}-000001", null, result.NewUpdates);
            await Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE transfer_peers SET last_counter = 1 WHERE id = @Id", new { peer.Id }), ct);

            SignedDocument Sign(string kind, byte[] json) => new(kind, json, key.SignData(json, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence), publicKey, Now.ToUnixTimeSeconds());
        }

        private async Task RecordPackageAsync(string direction, TransferPeer peer, PackageManifest manifest, SignedDocument document, string name, string? location, int? added)
        {
            var bytes = PackageLayout.Of(document.Head().Length, manifest).TotalBytes;
            var row = new PackageRow
            {
                Id = manifest.Id, Direction = direction, State = "succeeded", PeerId = peer.Id, PeerName = peer.Name, Counter = manifest.Counter, Location = location, RequestedBy = _anna.Actor.ToRef().ToColumn(), StartedAt = Now, FinishedAt = Now.AddMinutes(14),
                DoneBytes = 2 * bytes, TotalBytes = 2 * bytes, SummaryText = VorratJson.Write(new PackageSummary { Name = name, Contents = PackageContents.Of(manifest), PackageBytes = bytes, NewUpdates = added }),
            };
            var store = context.Get<IContentStore>();
            await Db.WriteAsync(async tx =>
            {
                await PackageRow.InsertAsync(tx, row);
                foreach (var (part, content) in new[] { (TransferFormat.PackageJson, document.Json), (TransferFormat.PackageSignature, document.Signature) })
                {
                    await tx.ExecuteAsync("INSERT INTO transfer_contents (package_id, name, content_sha256) VALUES (@Id, @part, @sha)", new { row.Id, part, sha = await store.PutAsync(tx, content) });
                }
                if (added is { } count)
                {
                    await context.Get<IEventLog>().AppendAsync(tx, new OperationalEvent("transfer", TransferTopics.Imported, EventSeverity.Info)
                    {
                        Args = new Dictionary<string, object?> { ["sender"] = peer.Name, ["counter"] = manifest.Counter, ["count"] = count }, Actor = _anna.Actor.ToRef(), Subject = new EventSubject("transferPackage", row.Id, name),
                    });
                }
            }, ct);
        }

        private async Task SetUpAsync()
        {
            var folder = Path.Combine(context.Get<DataFolder>().Root, Texts["folder"]);
            Directory.CreateDirectory(folder);
            await Db.WriteAsync(tx => context.Get<ISettings>().UpdateAsync<TransferSettings>(tx, _anna.Actor, s => s with { Folders = [folder] }), ct);
            // Die Demo lädt keine Dateien. Mit der üblichen Reserve von 20 GB finge sie auf einem kleinen Rechner mit einer Warnung an, die nichts bedeutet.
            await Db.WriteAsync(tx => context.Get<ISettings>().UpdateAsync<ContentSettings>(tx, _anna.Actor, s => s with { MinFreeGigabytes = 1 }), ct);

            var selection = context.Get<SyncSelectionService>();
            await selection.SaveAsync(_anna, new SyncSelectionInput
            {
                Products = [DemoCatalog.ProductWindows11, DemoCatalog.ProductLtsc, DemoCatalog.ProductServer, DemoCatalog.ProductDefender, DemoCatalog.ProductEdge, DemoCatalog.ProductRuntime],
                Classifications = [KnownClassifications.SecurityUpdates, KnownClassifications.CriticalUpdates, KnownClassifications.DefinitionUpdates, KnownClassifications.UpdateRollups, KnownClassifications.Updates],
            }, (await selection.GetAsync(_anna, Texts.Language, ct)).Version, ct);
            await Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE sync_selection SET synced_at = added_at"), ct);

            // Aus den mitgelieferten Gruppen werden die eigenen, eine je Welle; weitere kommen dazu.
            var groups = context.Get<ComputerGroupService>();
            var builtIn = new Queue<string>([ComputerGroup.TestId, ComputerGroup.PilotId, ComputerGroup.ProductionId]);
            for (var n = 0; n < Places.Length; n++)
            {
                var place = Places[n];
                var input = new ComputerGroupInput { Name = Texts["group." + place.Key], Description = Texts[$"group.{place.Key}.description"], Wave = (Wave?)place.Wave, Position = n + 1 };
                var group = builtIn.TryDequeue(out var id) ? await groups.UpdateAsync(_lena, id, input, 1, ct) : await groups.CreateAsync(_lena, input, ct);
                context.GroupIds[place.Key] = group.Id;
            }
            var maintenance = context.Get<MaintenanceService>();
            foreach (var (key, day, start, minutes) in new[] { ("line1", DayOfWeek.Saturday, "22:00", 480), ("line2", DayOfWeek.Sunday, "22:00", 420), ("control", DayOfWeek.Wednesday, "02:00", 120), ("warehouse", DayOfWeek.Friday, "19:00", 600) })
            {
                await maintenance.CreateWindowAsync(_lena, new MaintenanceWindowInput { GroupId = context.GroupIds[key], Days = new Optional<IReadOnlyList<DayOfWeek>>([day], true), Start = start, DurationMinutes = minutes, TimeZone = "Europe/Berlin" }, ct);
            }
            var rules = context.Get<ApprovalRuleService>();
            await rules.CreateAsync(_frank, new ApprovalRuleInput { Name = Texts["rule.definitions"], Definition = new ApprovalRuleDefinition { Classifications = [KnownClassifications.DefinitionUpdates], Action = ApprovalRuleAction.Approve, AllGroups = true } }, ct);
            await rules.CreateAsync(_frank, new ApprovalRuleInput
            {
                Name = Texts["rule.edge"], Enabled = false, Definition = new ApprovalRuleDefinition { Products = [DemoCatalog.ProductEdge], Action = ApprovalRuleAction.Rollout, Rollout = new RolloutPlan { Waves = [new RolloutWavePlan(Wave.Test, true, 24), new RolloutWavePlan(Wave.Pilot, true, 48), new RolloutWavePlan(Wave.Production)] } },
            }, ct);
        }

        /// <summary>Alle Rechner melden sich zum ersten Mal, Lena ordnet sie zu.</summary>
        private async Task WelcomeAsync(IReadOnlyList<DemoUpdate> old)
        {
            var computers = context.Get<IComputers>();
            foreach (var computer in _computers.Where(c => c.Place.Length > 0))
            {
                foreach (var update in old.Where(u => u.Series is not (DemoCatalog.Preview or DemoCatalog.Runtime or DemoCatalog.Edge) && u.Systems.HasFlag(computer.System))) computer.Installed[update.Series] = Math.Max(computer.Installed.GetValueOrDefault(update.Series, -1), update.Number);
                await IntroduceAsync(computers, computer);
            }
            foreach (var place in _computers.Where(c => c.Id.Length > 0).GroupBy(c => c.Place))
            {
                var groupId = context.GroupIds[place.Key];
                await context.Get<ComputerService>().AssignAsync(_lena, [.. place.Select(c => c.Id)], groupId, ct);
                foreach (var computer in place) computer.GroupId = groupId;
            }
            context.Time.TravelTo(Now.AddMinutes(40));
            foreach (var computer in _computers.Where(c => c.Id.Length > 0)) await ReportAsync(computer);
        }

        private async Task IntroduceAsync(IComputers computers, Computer computer)
        {
            computer.Id = (await computers.IdentifyAsync(new ComputerHello(computer.ClientId, computer.Name, null, computer.Address), ct))!.Id;
            computer.GroupId = ComputerGroup.UnassignedId;
            var (name, build, type, model) = computer.System switch
            {
                DemoSystem.Ltsc => ("Microsoft Windows 10 Enterprise LTSC", 19044, 1, "model.panel"),
                DemoSystem.Server => ("Microsoft Windows Server 2022 Standard", 20348, 3, "model.server"),
                _ => ("Microsoft Windows 10 Pro", 26200, 1, computer.Place == "warehouse" ? "model.forklift" : "model.desktop"),
            };
            await computers.RegisterAsync(computer.Id, new ComputerInfo
            {
                DnsName = computer.Name, OsMajorVersion = 10, OsBuildNumber = build, OsLocale = Texts.Locale, OsDescription = name, Manufacturer = Texts["model.manufacturer"], Model = Texts[model], BiosVersion = "1.14.2", ProcessorArchitecture = "AMD64", OldProductType = type,
                ClientVersion = new Version(10, 0, build, 1),
            }, ct);
        }

        private Task ApproveOldAsync(IReadOnlyList<DemoUpdate> old) => ApproveAsync(_frank, [.. old.Where(u => u.Series is not (DemoCatalog.Preview or DemoCatalog.Runtime or DemoCatalog.Edge)).GroupBy(u => u.Series).Select(s => s.MaxBy(u => u.Number)!.Id)], null, Texts["headOffice.comment"]);

        // ---- Jeden Tag ----

        /// <summary>Rechner melden sich jeden Tag, meist ohne Neues. Hier genügt der Vermerk.</summary>
        private Task YesterdayAsync() => Db.WriteAsync(tx => tx.ExecuteAsync(
            "UPDATE computers SET last_seen_at = @now, last_sync_at = @now, last_report_at = @now WHERE last_report_at IS NOT NULL AND id NOT {IN silent}", new { now = Now, silent = JsonList.Of(_computers.Where(c => c.Silent && Now > _now.AddDays(-26)).Select(c => c.Id)) }), ct);

        /// <summary>Neue Updates kommen mit dem nächtlichen Abgleich; danach entscheidet die Regel.</summary>
        private async Task ArriveAsync(IReadOnlyList<DemoUpdate> updates)
        {
            var result = await ImportAsync([.. updates.SelectMany(u => u.Sources)]);
            var at = Now;
            await SyncedAsync(at, result.NewUpdates, result.Added);
            await context.Get<IEventLog>().WriteAsync(new OperationalEvent("sync", SyncTopics.NewUpdates, EventSeverity.Info) { Args = new Dictionary<string, object?> { ["count"] = result.NewUpdates } }, ct);
            context.Time.TravelTo(at.AddMinutes(3));
            await context.Get<ApprovalRuleService>().ApplyAllAsync(ct);
            await FilesArriveAsync();
            await context.Get<ApprovalRuleService>().ApplyAllAsync(ct); // nimmt die ersetzten Fassungen zurück
            if (updates.Any(u => u.Series == DemoCatalog.Platform)) foreach (var place in Places) await ScheduleAsync(place);
        }

        private async Task<CatalogImportResult> ImportAsync(IReadOnlyList<CatalogSource> sources)
        {
            var writer = context.Get<ICatalogWriter>();
            var result = await writer.ImportAsync(Actor.System(), Each(), null, ct);
            if (result.Rejected.Count > 0) throw new InvalidOperationException($"Beispielupdate nicht lesbar: {result.Rejected[0].Reason}");
            await writer.PublishAsync(Actor.System(), ct);
            return result;

            async IAsyncEnumerable<CatalogSource> Each()
            {
                foreach (var source in sources) yield return source;
                await Task.CompletedTask;
            }
        }

        /// <summary>Trägt den Lauf ein, dazu die ereignislosen der Tage davor; einer davon ist gescheitert.</summary>
        private async Task SyncedAsync(DateTimeOffset at, int added, int revisions)
        {
            var last = await Db.ReadAsync(r => r.ScalarAsync<long?>("SELECT MAX(started_at) FROM sync_runs"), ct) is { } known ? DateTimeOffset.FromUnixTimeMilliseconds(known) : Begin.AddHours(3);
            for (var day = Local(last.AddDays(1), 3); day < at.AddHours(-1); day = Local(day.AddDays(1), 3))
            {
                var fails = Math.Abs((_now.AddDays(-34) - day).TotalHours) <= 12;
                await RunRowAsync(day, 0, 0, fails ? SyncErrors.Unreachable.Error().ToInfo() : null);
                if (!fails) continue;
                var log = context.Get<IEventLog>();
                await log.WriteAsync(new OperationalEvent("sync", SyncTopics.Failed, EventSeverity.Error) { Error = SyncErrors.Unreachable.Error().ToInfo(), ConditionKey = SyncTopics.Failed, OccurredAt = day.AddMinutes(2) }, ct);
                await log.WriteAsync(new OperationalEvent("sync", SyncTopics.Recovered, EventSeverity.Info) { ConditionKey = SyncTopics.Failed, Resolved = true, OccurredAt = Local(day.AddDays(1), 3).AddMinutes(4) }, ct);
            }
            await RunRowAsync(at, added, revisions, null);
        }

        private Task RunRowAsync(DateTimeOffset at, int added, int revisions, ErrorInfo? error) => Db.WriteAsync(tx => tx.ExecuteAsync(
            """
            INSERT INTO sync_runs (id, trigger_kind, scope, state, started_at, finished_at, done, total, received_bytes, new_updates, rejected, error)
            VALUES (@id, 'schedule', 'full', @state, @at, @end, @revisions, @revisions, @bytes, @added, 0, @error)
            """, new
            {
                id = Ids.New(at), state = error is null ? "succeeded" : "failed", at = at.ToUnixTimeMilliseconds(), end = at.AddSeconds(error is null ? 95 + 9 * revisions : 131).ToUnixTimeMilliseconds(), revisions, bytes = 418_000L + 61_000L * revisions, added,
                error = error is null ? null : VorratJson.Write(error),
            }), ct);

        /// <summary>Angeforderte Dateien gelten eine Weile später als geladen; es gibt sie nur in der Datenbank.</summary>
        private async Task FilesArriveAsync()
        {
            context.Time.TravelTo(Now.AddMinutes(25));
            await Db.WriteAsync(async tx =>
            {
                if (await tx.ExecuteAsync("UPDATE content_files SET state = 'ready', ready_at = @now, checked_at = @now WHERE state <> 'ready'", new { now = Now }) > 0) await context.Get<IStamps>().BumpAsync(tx, ContentTopics.Stamp);
            }, ct);
        }

        private async Task ApproveAsync(IAccess who, IReadOnlyList<Guid> updates, string[]? groups, string? comment, DateTimeOffset? deadline = null)
        {
            await context.Get<ApprovalService>().ApproveAsync(who, new ApprovalInput { UpdateIds = updates, GroupIds = groups, AllGroups = groups is null, Comment = comment, Deadline = deadline }, ct);
            await FilesArriveAsync();
        }

        private Task RunAsync(string task) => context.Get<IEnumerable<IScheduledTask>>().Single(t => t.Name == task).RunAsync(ct);

        // ---- Verteilungen ----

        /// <summary>Frank verteilt die Updates eines Monats. Zwei Fehler sind erlaubt, beim dritten hält die Verteilung an.</summary>
        private async Task DistributeAsync(DateTimeOffset release, int testHours)
        {
            string[] series = [DemoCatalog.Windows11, DemoCatalog.Ltsc, DemoCatalog.Server, DemoCatalog.Framework, DemoCatalog.Removal, .. testHours > 72 ? Array.Empty<string>() : [DemoCatalog.Edge]];
            _rollouts.Add(await context.Get<RolloutService>().StartAsync(_frank, new RolloutInput
            {
                Name = Texts.Get("rollout", ("month", Texts.Month(TimeZoneInfo.ConvertTime(release, _zone)))), UpdateIds = [.. _updates.Where(u => u.CreatedAt == release && series.Contains(u.Series)).Select(u => u.Id)],
                Plan = new RolloutPlan { Waves = [new RolloutWavePlan(Wave.Test, true, testHours), new RolloutWavePlan(Wave.Pilot), new RolloutWavePlan(Wave.Production, true, 168)], MaxFailed = 2 },
            }, ct));
            await FilesArriveAsync();
            await AdvanceAsync();
        }

        /// <summary>Ein Blick auf die Verteilungen; beginnt eine Welle, installieren ihre Rechner in den nächsten Stunden oder im nächsten Wartungsfenster.</summary>
        private async Task AdvanceAsync()
        {
            var rollouts = context.Get<RolloutService>();
            foreach (var id in _rollouts)
            {
                await rollouts.StepAsync(id, ct);
                foreach (var started in await Db.ReadAsync(r => r.QueryAsync<string>("SELECT wave FROM rollout_waves WHERE rollout_id = @id AND started_at IS NOT NULL", new { id }), ct))
                {
                    var wave = EnumText.Parse<Wave>(started);
                    if (!_waves.Add((id, wave))) continue;
                    foreach (var place in Places.Where(p => p.Wave == wave)) await ScheduleAsync(place);
                }
            }
        }

        private async Task ScheduleAsync(Place place)
        {
            var groupId = context.GroupIds[place.Key];
            var schedule = (await Db.ReadAsync(r => ApprovalStore.SchedulesAsync(r, [groupId]), ct))[groupId];
            foreach (var computer in _computers.Where(c => c.GroupId == groupId && !(c.Silent && Now > _now.AddDays(-30))))
            {
                var at = schedule.HasWindows ? schedule.OpenFrom(Now.AddHours(1))!.Value.AddMinutes(_random.Next(4, 100)) : Now.AddMinutes(_random.Next(90, 1500));
                At(at, () => InstallAsync(computer));
            }
        }

        /// <summary>Installiert, was für die Gruppe gerade freigegeben ist, und meldet das Ergebnis.</summary>
        private async Task InstallAsync(Computer computer)
        {
            var events = new List<ReportingEvent>();
            foreach (var update in (await context.Get<IApprovals>().DecideAsync(computer.GroupId, ct)).Updates.Values.Where(d => d.Install).Select(d => _byId.GetValueOrDefault(d.Update.UpdateId)).OfType<DemoUpdate>().Where(u => Needs(computer, u)).OrderBy(u => u.Number))
            {
                var age = _updates.Where(u => u.Series == update.Series).Max(u => u.Number) - update.Number; // 0 ist das jüngste, 1 das des Vormonats
                var error = (computer.Key, update.Series, age) switch
                {
                    ("lab-04" or "lab-12", DemoCatalog.Windows11, 0) => 0x80070070u, // Datenträger voll
                    ("lab-09", DemoCatalog.Windows11, 0) => 0x80070005u, // Zugriff verweigert
                    ("line1-03", DemoCatalog.Ltsc, 1) => 0x800F0922u, // Windows hat zurückgenommen
                    ("warehouse-06", DemoCatalog.Framework, 1) => 0x80070643u, // Installationsprogramm meldet Fehler
                    _ => 0u,
                };
                if (error == 0)
                {
                    computer.Installed[update.Series] = update.Number;
                    computer.Failed.Remove(update.Id);
                    events.Add(Event(update.Restarts && computer.Key == "office-08" && age == 1 ? 184 : 183, update));
                    if (events[^1].EventId == 184) computer.AwaitingRestart.Add(update.Id);
                    continue;
                }
                computer.Failed[update.Id] = error;
                events.Add(Event(182, update, error));
                await context.Get<IEventLog>().WriteAsync(new OperationalEvent("serving", ServingTopics.UpdateFailed, EventSeverity.Warning)
                {
                    Args = new Dictionary<string, object?> { ["title"] = update.Title, ["computer"] = computer.Name, ["error"] = $"0x{error:X8}" }, Subject = new EventSubject("update", UpdateIds.Text(update.Id), update.Title),
                }, ct);
            }
            if (events.Count > 0) await ReportAsync(computer, events);
        }

        // ---- Letzte Tage ----

        /// <summary>Frank entscheidet über den Rest: Edge fürs Büro eilig, Vorschauen nicht für den Betrieb. Anderes bleibt offen, damit es etwas zu entscheiden gibt.</summary>
        private async Task DecideRestAsync(DateTimeOffset release)
        {
            await ApproveAsync(_frank, [_updates.Single(u => u.Series == DemoCatalog.Edge && u.CreatedAt == release).Id], [context.GroupIds["office"]], Texts["comment.urgent"], _now.AddDays(3));
            var preview = _updates.Where(u => u.Series == DemoCatalog.Preview).MinBy(u => u.Number)!;
            await context.Get<ApprovalService>().DeclineAsync(_frank, new DecisionInput { UpdateIds = [preview.Id], Comment = Texts["comment.preview"] }, ct);
            await ImportAsync([DemoCatalog.Withdrawn(_updates.Single(u => u.Series == DemoCatalog.Other))]);
            foreach (var computer in _computers.Where(c => c.Place == "office" && _random.Next(10) > 0 && !c.Silent)) At(Now.AddMinutes(_random.Next(60, 1400)), () => InstallAsync(computer));
            At(_now.AddDays(-3), () => SendAsync());
            var maintenance = context.Get<MaintenanceService>();
            await maintenance.CreateBlackoutAsync(_lena, new BlackoutInput { StartsAt = Local(_now.AddDays(9), 0), EndsAt = Local(_now.AddDays(12), 0), Reason = Texts["blackout.stocktaking"] }, ct);
            await maintenance.CreateBlackoutAsync(_lena, new BlackoutInput { GroupId = context.GroupIds["line2"], StartsAt = Local(_now.AddDays(3), 6), EndsAt = Local(_now.AddDays(6), 6), Reason = Texts["blackout.order"] }, ct);
        }

        /// <summary>Ein Paket für das Schwesterwerk.</summary>
        private async Task SendAsync()
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var publicKey = key.ExportSubjectPublicKeyInfo();
            var receiver = new TransferParty(Texts["sister"], TransferKey.Fingerprint(publicKey));
            var card = TransferFormat.Write(new SenderCard { Format = "vorrat-" + TransferFormat.CardKind, Version = TransferFormat.Version, CreatedAt = Now, Sender = receiver });
            var peer = await context.Get<PeerService>().AddAsync(_anna, new SignedDocument(TransferFormat.CardKind, card, key.SignData(card, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence), publicKey, Now.ToUnixTimeSeconds()).File(), ct);
            var identity = context.Get<TransferIdentity>();
            var catalog = context.Get<ICatalog>();
            var graph = await catalog.GraphAsync(ct);
            var wanted = new List<Guid>();
            foreach (var usage in context.Get<IEnumerable<IContentUsage>>()) wanted.AddRange(await Db.ReadAsync(usage.WantedAsync, ct));
            var roots = wanted.Distinct().Select(graph.Find).OfType<CatalogNode>().Where(n => n.IsOfferable).OrderBy(n => n.RevisionId).ToList();
            var closure = graph.Close(roots);
            var files = await catalog.FilesAsync([.. closure.Nodes.Select(n => n.RevisionId)], ct);
            var metadata = new List<PackageFile>();
            foreach (var node in closure.Nodes) metadata.Add(await catalog.MetadataAsync(node.RevisionId, ct) is { } xml ? PackageManifest.Metadata(node.Identity, xml.Length, Convert.ToHexStringLower(SHA256.HashData(xml))) : throw new InvalidOperationException("Metadaten fehlen."));
            var counter = await identity.NextCounterAsync(_anna.Actor, ct);
            var manifest = new PackageManifest
            {
                Format = "vorrat-" + TransferFormat.PackageKind, Version = TransferFormat.Version, CreatedAt = Now, Sender = await identity.PartyAsync(_anna.Actor, ct), Id = Ids.New(Now), Counter = counter, Receiver = receiver, PartBytes = TransferFormat.Fat32Limit,
                Updates = [.. roots.Select(r => r.UpdateId)], Assumed = new PackageBase([], []), Files = [.. metadata, .. files.DistinctBy(f => f.Sha256).Select(f => PackageManifest.Content(f.Sha256!, f.Size))],
            };
            var document = await identity.SignAsync(_anna.Actor, TransferFormat.PackageKind, TransferFormat.Write(manifest), Now, ct);
            var name = $"vorrat-{TransferFormat.Slug(manifest.Sender.Name)}-{counter:000000}";
            await RecordPackageAsync("export", peer, manifest, document, name, Path.Combine(context.Get<DataFolder>().Root, Texts["folder"], name), null);
        }

        /// <summary>Zwei Rechner aus demselben Abbild melden sich mit derselben Kennung.</summary>
        private async Task TwinsAsync()
        {
            var computers = context.Get<IComputers>();
            var twin = Known("office-17");
            foreach (var (name, days) in new[] { (twin.Name + "B", -12), (twin.Name, -9), (twin.Name + "B", -5), (twin.Name, -2) })
            {
                At(_now.AddDays(days).AddHours(-1), () => computers.IdentifyAsync(new ComputerHello(twin.ClientId, name, null, twin.Address), ct));
            }
            At(_now.AddDays(-1).AddHours(-3), async () =>
            {
                foreach (var computer in _computers.Where(c => c.Place.Length == 0)) await IntroduceAsync(computers, computer);
            });
            await Task.CompletedTask;
        }

        /// <summary>Lena schreibt dazu, was sie weiß.</summary>
        private async Task RemarksAsync()
        {
            var reports = context.Get<ReportService>();
            var line = Known("line1-03");
            if (line.Failed.Count > 0) await reports.SetReasonAsync(_lena, new ReasonInput { ComputerId = line.Id, UpdateId = line.Failed.Keys.First(), Text = Texts["reason.space"] }, ct);
            await reports.SetReasonAsync(_lena, new ReasonInput { ComputerId = Known("warehouse-11").Id, Text = Texts["reason.repair"] }, ct);
            await reports.SetReasonAsync(_lena, new ReasonInput { ComputerId = Known("line2-14").Id, Text = Texts["reason.spare"] }, ct);
            var notes = context.Get<ComputerService>();
            foreach (var (key, note) in new[] { ("server-01", Texts["note.server"]), ("line1-07", Texts["note.panel"]) })
            {
                var id = Known(key).Id;
                await notes.UpdateAsync(_lena, id, new ComputerInput { Note = note }, (await notes.GetAsync(_lena, id, Texts.Language, ct)).Version, Texts.Language, ct);
            }
        }

        /// <summary>Was die Rechner heute melden, mit dem Virenschutz von gestern oder heute.</summary>
        private async Task LastReportAsync(Computer computer)
        {
            if (computer.Id.Length == 0) return;
            if (computer.Key == "new-01") return; // hat sich nur angemeldet
            if (computer.Place.Length == 0) computer.Installed[DemoCatalog.Windows11] = _updates.Where(u => u.Series == DemoCatalog.Windows11).Max(u => u.Number) - 2;
            var definitions = _updates.Where(u => u.Series == DemoCatalog.Definitions && u.CreatedAt < Now.AddHours(-7)).Select(u => u.Number).DefaultIfEmpty(-1).Max();
            if (computer.Key is not ("warehouse-09" or "lab-07")) computer.Installed[DemoCatalog.Definitions] = Math.Max(definitions, computer.Installed.GetValueOrDefault(DemoCatalog.Definitions, -1));
            computer.Installed[DemoCatalog.Platform] = _updates.Where(u => u.Series == DemoCatalog.Platform).Max(u => u.Number);
            var build = computer.System == DemoSystem.Windows11 ? $"10.0.26200.{7100 + 190 * computer.Installed.GetValueOrDefault(DemoCatalog.Windows11)}" : computer.System == DemoSystem.Ltsc ? $"10.0.19044.{6400 + 95 * computer.Installed.GetValueOrDefault(DemoCatalog.Ltsc)}"
                : $"10.0.20348.{4200 + 88 * computer.Installed.GetValueOrDefault(DemoCatalog.Server)}";
            await context.Get<IComputers>().SeenAsync(computer.Id, computer.Address, new WindowsVersions(Version.Parse(build)), ct);
            await ReportAsync(computer, computer.Key == "office-21" ? [new ReportingEvent { InstanceId = Guid.NewGuid(), Time = Now, NamespaceId = 1, EventId = WindowsEvents.DetectionFailed, HResult = unchecked((int)0x80072EE2) }] : null, searched: computer.Key != "office-21");
        }

        private Computer Known(string key) => _computers.Single(c => c.Key == key);

        // ---- Meldungen ----

        private static bool Needs(Computer computer, DemoUpdate update) => update.Systems.HasFlag(computer.System) && computer.Installed.GetValueOrDefault(update.Series, -1) < update.Number
            && (update.Series != DemoCatalog.Runtime || computer.Place is "lab" or "test");

        /// <summary>Vollständige Zustandsmeldung zu allem, was der Server diesem Rechner nennt, wie nach einer Suche.</summary>
        private async Task ReportAsync(Computer computer, IReadOnlyList<ReportingEvent>? more = null, bool searched = true)
        {
            var offered = (await context.Get<IApprovals>().DecideAsync(computer.GroupId, ct)).Updates.Keys.ToList();
            List<Guid> needed = [], installed = [], failed = [], pending = [];
            foreach (var update in offered.Select(id => _byId.GetValueOrDefault(id)).OfType<DemoUpdate>().Where(u => u.Systems.HasFlag(computer.System)))
            {
                if (Needs(computer, update)) (computer.Failed.ContainsKey(update.Id) ? failed : needed).Add(update.Id);
                else if (computer.AwaitingRestart.Contains(update.Id)) pending.Add(update.Id);
                else if (update.Series != DemoCatalog.Runtime) installed.Add(update.Id);
            }
            static string List(string tag, List<Guid> ids) => $"{tag}={string.Join(';', ids)}";
            var now = Now;
            ReportingEvent Whole(int id) => new() { InstanceId = Guid.NewGuid(), Time = now, NamespaceId = 1, EventId = id, MiscData = ["G=1512.2611.3032.0", List("U", needed), List("V", installed), List("W", pending), List("g", failed)] };
            await context.Get<IComputers>().ReportAsync(computer.Id, now, [.. more ?? [], .. searched ? [Whole(WindowsEvents.DetectionFinished)] : Array.Empty<ReportingEvent>(), Whole(WindowsEvents.Status30)], offered, ct);
        }

        private ReportingEvent Event(int id, DemoUpdate update, uint error = 0) =>
            new() { InstanceId = Guid.NewGuid(), Time = Now.AddMinutes(-2), NamespaceId = 1, EventId = id, HResult = unchecked((int)error), Update = new UpdateIdentity(update.Id, 200) };

        private DateTimeOffset Now => context.Get<Clock>().Now;
    }
}
