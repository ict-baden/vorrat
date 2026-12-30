// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Xml;
using Vorrat.Upstream.Cabinet;

namespace Vorrat.Upstream;

/// <summary>
/// Holt Updatelisten und Metadaten von Microsoft (MS-WSUSSS). Anmeldung, Ablauf der Cookies, Wiederholungen und die Aufteilung in Pakete
/// erledigt der Client selbst. Er darf aus mehreren Threads benutzt werden.
/// </summary>
public sealed class UpstreamClient : IDisposable
{
    private const string Sync = "http://www.microsoft.com/SoftwareDistribution";
    private const string DssAuth = Sync + "/Server/DssAuthWebService";
    private const string SyncPath = "/ServerSyncWebService/ServerSyncWebService.asmx";
    private const int MaxLogins = 2;

    /// <summary>So viele Ablehnungen ohne einen einzigen Erfolg gelten als Ausfall des Servers.</summary>
    private const int MaxRefusals = 16;

    /// <summary>Microsofts Dienst meldet auch bleibende Fehler als InternalServerError; bei Metadaten hilft Teilen dann mehr als Warten.</summary>
    private const int FaultAttempts = 2;

    private readonly UpstreamOptions _options;
    private readonly HttpClient _http;
    private readonly SoapChannel _soap;
    private readonly Uri _syncAddress;
    private readonly SemaphoreSlim _loginGate = new(1, 1);
    private volatile Session? _session;

    /// <summary>Client mit eigenen Verbindungen.</summary>
    /// <exception cref="ArgumentException">Eine Einstellung ist unzulässig.</exception>
    public UpstreamClient(UpstreamOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var address = options.BaseAddress;
        if (!address.IsAbsoluteUri || address.UserInfo.Length != 0 || !(address.Scheme == Uri.UriSchemeHttps || (address.Scheme == Uri.UriSchemeHttp && address.IsLoopback)))
            throw new ArgumentException("Die Adresse muss mit https:// beginnen und darf keine Anmeldedaten enthalten.", nameof(options));
        if (options.AccountId == Guid.Empty) throw new ArgumentException("Die Kennung der Installation fehlt.", nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxAttempts, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxParallelRequests, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxBatchSize, 1);

        _options = options;
        _syncAddress = new Uri(address, SyncPath);
        _http = new HttpClient(MicrosoftTrust.CreateHandler(options.Proxy)) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Vorrat");
        _soap = new SoapChannel(_http, options);
    }

    /// <summary>Bisher empfangene Bytes.</summary>
    public long ReceivedBytes => _soap.ReceivedBytes;

    /// <summary>Meldet sich an, falls nötig, und gibt die Angaben des Servers zurück. Eignet sich als Verbindungstest.</summary>
    /// <exception cref="UpstreamException">Der Server ist nicht erreichbar oder lehnt ab.</exception>
    public async Task<UpstreamServerInfo> GetServerInfoAsync(CancellationToken ct = default) => (await SessionAsync(ct).ConfigureAwait(false)).Info;

    /// <summary>Kategorien, Produkte, Klassifikationen und Erkennungsregeln, die seit <paramref name="anchor"/> neu oder geändert sind.</summary>
    /// <param name="anchor">Zeichen aus dem letzten Abgleich der Kategorien; <c>null</c> für alle.</param>
    /// <param name="ct">Abbruch.</param>
    /// <exception cref="UpstreamException">Der Abgleich ist gescheitert.</exception>
    public Task<RevisionList> GetCategoryRevisionsAsync(string? anchor = null, CancellationToken ct = default) => RevisionsAsync(null, anchor, ct);

    /// <summary>Updates der Auswahl, die seit <paramref name="anchor"/> neu oder geändert sind, samt den Teilen ihrer Bündel.</summary>
    /// <param name="filter">Produkte und Klassifikationen.</param>
    /// <param name="anchor">Zeichen aus dem letzten Abgleich der Updates; <c>null</c> für alle.</param>
    /// <param name="ct">Abbruch.</param>
    /// <exception cref="UpstreamException">Der Abgleich ist gescheitert.</exception>
    public Task<RevisionList> GetUpdateRevisionsAsync(UpstreamFilter filter, string? anchor = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        // Fehlt eine der beiden Listen, übergeht der Server auch die andere und liefert den gesamten Katalog.
        if (filter.Products.Count == 0 || filter.Classifications.Count == 0) throw new ArgumentException("Mindestens ein Produkt und eine Klassifikation wählen.", nameof(filter));
        return RevisionsAsync(filter, anchor, ct);
    }

    /// <summary>
    /// Lädt Metadaten in Paketen und gibt sie in der verlangten Reihenfolge der Pakete zurück. Entpackt wird erst beim Weitergeben, damit nie
    /// mehrere große Updates zugleich im Speicher liegen. Fehlt oder misslingt eine einzelne Revision, steht das in
    /// <see cref="UpstreamUpdate.Failure"/>; ein Ausfall des Servers beendet die Aufzählung mit <see cref="UpstreamException"/>.
    /// </summary>
    /// <param name="revisions">Verlangte Revisionen; doppelte zählen einmal.</param>
    /// <param name="progress">Fortschritt nach jeder Revision.</param>
    /// <param name="ct">Abbruch.</param>
    public async IAsyncEnumerable<UpstreamUpdate> GetUpdatesAsync(IEnumerable<UpdateIdentity> revisions, IProgress<UpstreamProgress>? progress = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(revisions);
        var wanted = revisions.Distinct().ToArray();
        if (wanted.Length == 0) yield break;
        var session = await SessionAsync(ct).ConfigureAwait(false);

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = new Queue<Task<List<RawUpdate>>>();
        using var batches = wanted.Chunk(Math.Min(_options.MaxBatchSize, session.Info.MaxUpdatesPerRequest)).GetEnumerator();
        var done = 0;
        try
        {
            while (true)
            {
                while (running.Count < _options.MaxParallelRequests && batches.MoveNext())
                {
                    var batch = batches.Current;
                    running.Enqueue(Task.Run(() => FetchAsync(batch, stop.Token), stop.Token));
                }
                if (!running.TryDequeue(out var next)) yield break;
                var updates = await next.ConfigureAwait(false);
                for (var i = 0; i < updates.Count; i++)
                {
                    var update = Unpack(updates[i], ct);
                    updates[i] = default; // gepackte Daten freigeben
                    progress?.Report(new UpstreamProgress(++done, wanted.Length, ReceivedBytes));
                    yield return update;
                }
            }
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(running).ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).ConfigureAwait(false);
        }
    }

    /// <summary>Schließt die Verbindungen.</summary>
    public void Dispose()
    {
        _http.Dispose();
        _loginGate.Dispose();
    }

    private async Task<RevisionList> RevisionsAsync(UpstreamFilter? filter, string? anchor, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(anchor)) anchor = null;
        try
        {
            return await RevisionsOnceAsync(filter, anchor, ct).ConfigureAwait(false);
        }
        catch (UpstreamException ex) when (anchor is not null && ex.ServerCode is "ServerChanged" or "InvalidParameters")
        {
            // Der Server kennt den Anker nicht mehr: von vorn beginnen, wie MS-WSUSSS es für ServerChanged verlangt.
            return await RevisionsOnceAsync(filter, null, ct).ConfigureAwait(false);
        }
    }

    private Task<RevisionList> RevisionsOnceAsync(UpstreamFilter? filter, string? anchor, CancellationToken ct) => WithSessionAsync("GetRevisionIdList", (xml, cookie) =>
    {
        cookie.Write(xml);
        xml.WriteStartElement("filter");
        if (anchor is not null) xml.WriteElementString("Anchor", anchor);
        xml.WriteElementString("GetConfig", filter is null ? "true" : "false");
        xml.WriteElementString("Get63LanguageOnly", "false");
        if (filter is not null)
        {
            var added = filter.AddedSinceAnchor.ToHashSet();
            WriteSelection("Categories", filter.Products);
            WriteSelection("Classifications", filter.Classifications);

            void WriteSelection(string name, IReadOnlyCollection<Guid> ids)
            {
                xml.WriteStartElement(name);
                foreach (var id in ids.Distinct())
                {
                    xml.WriteStartElement("IdAndDelta");
                    xml.WriteElementString("Id", id.ToString("D"));
                    xml.WriteElementString("Delta", anchor is not null && !added.Contains(id) ? "true" : "false");
                    xml.WriteEndElement();
                }
                xml.WriteEndElement();
            }
        }
        xml.WriteEndElement();
    }, walker =>
    {
        var revisions = new List<UpdateIdentity>();
        string? next = null;
        walker.Children(() => walker.Children(() => // …Result > Anchor, NewRevisions
        {
            if (walker.Reader.LocalName == "Anchor") next = walker.Text();
            else if (walker.Reader.LocalName == "NewRevisions") walker.Children(() =>
            {
                if (revisions.Count >= _options.MaxRevisions) throw new XmlException($"Mehr als {_options.MaxRevisions} Revisionen.");
                revisions.Add(ReadIdentity(walker));
            });
        }));
        return new RevisionList(revisions, string.IsNullOrEmpty(next) ? null : next, anchor is null);
    }, ct);

    /// <summary>
    /// Lädt ein Paket. Nennt der Server fehlende Revisionen, geht es ohne sie weiter. Lehnt er ohne Angabe ab, wird das Paket geteilt, bis nur
    /// die störenden Revisionen übrig sind. Kommt dabei nichts an, liegt es nicht an einzelnen Updates, und der Fehler geht weiter.
    /// </summary>
    private async Task<List<RawUpdate>> FetchAsync(UpdateIdentity[] batch, CancellationToken ct)
    {
        var result = new Dictionary<UpdateIdentity, RawUpdate>();
        var open = new Stack<UpdateIdentity[]>([batch]);
        int delivered = 0, refused = 0;
        while (open.TryPop(out var ids))
        {
            List<RawUpdate> received = [];
            IReadOnlyList<UpdateIdentity> unknown = [];
            var reason = "Der Server hat diese Revision nicht geliefert.";
            try
            {
                received = await UpdateDataAsync(ids, ct).ConfigureAwait(false);
            }
            catch (UpstreamException ex) when (ex.InnerException is SoapCallException inner && (ex.Error == UpstreamError.Rejected || inner.IsTooLarge || inner.Code == "InternalServerError"))
            {
                unknown = inner.MissingRevisions;
                reason = ex.Message;
                if (unknown.Count == 0 && ++refused >= MaxRefusals && delivered == 0) throw;
            }

            var rest = ids.ToHashSet();
            foreach (var update in received)
            {
                if (!rest.Remove(update.Identity)) continue;
                result[update.Identity] = update;
                delivered++;
            }
            foreach (var id in unknown)
            {
                if (rest.Remove(id)) result[id] = new RawUpdate(id, null, null, [], "Der Server kennt diese Revision nicht.");
            }

            if (rest.Count == 0) continue;
            if (rest.Count < ids.Length) open.Push([.. ids.Where(rest.Contains)]);
            else if (ids.Length == 1) result[ids[0]] = new RawUpdate(ids[0], null, null, [], reason);
            else
            {
                open.Push(ids[(ids.Length / 2)..]);
                open.Push(ids[..(ids.Length / 2)]);
            }
        }
        return [.. batch.Select(id => result[id])];
    }

    private Task<List<RawUpdate>> UpdateDataAsync(UpdateIdentity[] ids, CancellationToken ct) => WithSessionAsync("GetUpdateData", (xml, cookie) =>
    {
        cookie.Write(xml);
        xml.WriteStartElement("updateIds");
        foreach (var id in ids)
        {
            xml.WriteStartElement("UpdateIdentity");
            xml.WriteElementString("UpdateID", id.UpdateId.ToString("D"));
            xml.WriteElementString("RevisionNumber", id.Revision.ToString(CultureInfo.InvariantCulture));
            xml.WriteEndElement();
        }
        xml.WriteEndElement();
    }, walker =>
    {
        var updates = new List<(UpdateIdentity Id, byte[]? Packed, string? Plain, List<string>? Digests)>();
        var urls = new Dictionary<string, Uri>();
        walker.Children(() => walker.Children(() => // …Result > updates, fileUrls
        {
            if (walker.Reader.LocalName == "updates") walker.Children(() =>
            {
                if (updates.Count >= ids.Length) throw new XmlException("Mehr Updates als verlangt.");
                updates.Add(ReadUpdate(walker));
            });
            else if (walker.Reader.LocalName == "fileUrls") walker.Children(() => ReadUrl(walker, urls));
        }));
        return updates.ConvertAll(u => new RawUpdate(u.Id, u.Packed, u.Plain,
            u.Digests is null ? [] : [.. u.Digests.Where(urls.ContainsKey).Distinct().Select(d => new UpstreamFileUrl(d, urls[d]))], null));
    }, ct, FaultAttempts);

    private static (UpdateIdentity Id, byte[]? Packed, string? Plain, List<string>? Digests) ReadUpdate(XmlWalker walker)
    {
        UpdateIdentity? id = null;
        byte[]? packed = null;
        string? plain = null;
        List<string>? digests = null;
        walker.Children(() =>
        {
            switch (walker.Reader.LocalName)
            {
                case "Id": id = ReadIdentity(walker); break;
                case "XmlUpdateBlobCompressed": packed = walker.Base64(); break;
                case "XmlUpdateBlob": plain = walker.Text(int.MaxValue); break;
                case "FileDigestList":
                    digests = [];
                    walker.Children(() => digests.Add(Convert.ToHexStringLower(walker.Base64())));
                    break;
            }
        });
        return (id ?? throw new XmlException("Update ohne Kennung."), packed, plain, digests);
    }

    private static void ReadUrl(XmlWalker walker, Dictionary<string, Uri> urls)
    {
        string? digest = null, address = null;
        walker.Children(() =>
        {
            if (walker.Reader.LocalName == "FileDigest") digest = Convert.ToHexStringLower(walker.Base64());
            else if (walker.Reader.LocalName == "MUUrl") address = walker.Text().Trim();
        });
        if (digest is { Length: 40 } && Uri.TryCreate(address, UriKind.Absolute, out var url) && (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps)) urls[digest] = url;
    }

    private static UpdateIdentity ReadIdentity(XmlWalker walker)
    {
        Guid? id = null;
        int? revision = null;
        walker.Children(() =>
        {
            if (walker.Reader.LocalName == "UpdateID") id = Guid.Parse(walker.Text());
            else if (walker.Reader.LocalName == "RevisionNumber") revision = int.Parse(walker.Text(), NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture);
        });
        return id is { } i && revision is { } r ? new UpdateIdentity(i, r) : throw new XmlException("Kennung unvollständig.");
    }

    private UpstreamUpdate Unpack(RawUpdate raw, CancellationToken ct)
    {
        if (raw.Failure is not null) return Failed(UpstreamUpdateFailure.NotDelivered, raw.Failure);
        if (raw.Packed is null) return raw.Plain is null ? Failed(UpstreamUpdateFailure.Unreadable, "Die Metadaten fehlen.") : new UpstreamUpdate(raw.Identity, Encoding.Unicode.GetBytes(raw.Plain), raw.Files);
        try
        {
            var limits = new CabinetLimits { MaxCabinetBytes = _options.MaxResponseBytes, MaxFolderBytes = _options.MaxXmlBytes, MaxFiles = 1, MaxFolders = 1 };
            return new UpstreamUpdate(raw.Identity, CabinetReader.ExtractSingle(raw.Packed, limits, ct), raw.Files);
        }
        catch (CabinetException ex)
        {
            return Failed(UpstreamUpdateFailure.Unreadable, ex.Message);
        }

        UpstreamUpdate Failed(UpstreamUpdateFailure failure, string detail) => new(raw.Identity, default, []) { Failure = failure, FailureDetail = detail };
    }

    /// <summary>Ruft eine Operation mit gültiger Anmeldung auf und erneuert diese, wenn der Server sie nicht mehr annimmt.</summary>
    private async Task<T> WithSessionAsync<T>(string operation, Action<XmlWriter, Cookie> body, Func<XmlWalker, T> read, CancellationToken ct, int faultAttempts = int.MaxValue)
    {
        for (var logins = 0; ; logins++)
        {
            var session = await SessionAsync(ct).ConfigureAwait(false);
            try
            {
                return await RetryAsync(() => _soap.CallAsync(_syncAddress, Sync, operation, xml => body(xml, session.Cookie), read, ct), ct, faultAttempts).ConfigureAwait(false);
            }
            catch (UpstreamException ex) when (ex.Error == UpstreamError.Unauthorized && logins < MaxLogins)
            {
                Interlocked.CompareExchange(ref _session, null, session); // nur die abgelehnte Anmeldung verwerfen, nicht eine inzwischen neue
            }
        }
    }

    private async Task<Session> SessionAsync(CancellationToken ct)
    {
        if (_session is { } current && DateTimeOffset.UtcNow < current.RenewAt) return current;
        await _loginGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_session is { } other && DateTimeOffset.UtcNow < other.RenewAt) return other;
            return _session = await LoginAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _loginGate.Release();
        }
    }

    private async Task<Session> LoginAsync(CancellationToken ct)
    {
        var service = await RetryAsync(() => _soap.CallAsync(_syncAddress, Sync, "GetAuthConfig", static _ => { }, ReadAuthService, ct), ct).ConfigureAwait(false);
        // Der Server nennt einen Pfad. Eine Adresse auf einem anderen Rechner wird nicht befolgt.
        if (!Uri.TryCreate(new Uri(_options.BaseAddress, "/"), service, out var address) || address.GetLeftPart(UriPartial.Authority) != _syncAddress.GetLeftPart(UriPartial.Authority))
            throw new UpstreamException(UpstreamError.InvalidResponse, "Der Server verweist für die Anmeldung auf eine fremde Adresse.");

        // Das Protokoll verlangt einen Namen. Gesendet wird die zufällige Kennung, nie der Name des Rechners.
        var account = _options.AccountId.ToString("D");
        var (plugIn, data) = await RetryAsync(() => _soap.CallAsync(address, DssAuth, "GetAuthorizationCookie", xml =>
        {
            xml.WriteElementString("accountName", account);
            xml.WriteElementString("accountGuid", account);
        }, ReadAuthorizationCookie, ct), ct).ConfigureAwait(false);

        var cookie = await RetryAsync(() => _soap.CallAsync(_syncAddress, Sync, "GetCookie", xml =>
        {
            xml.WriteStartElement("authCookies");
            xml.WriteStartElement("AuthorizationCookie");
            xml.WriteElementString("PlugInId", plugIn);
            xml.WriteElementString("CookieData", data);
            xml.WriteEndElement();
            xml.WriteEndElement();
            xml.WriteElementString("protocolVersion", _options.ProtocolVersion);
        }, ReadCookie, ct), ct).ConfigureAwait(false);

        var info = await RetryAsync(() => _soap.CallAsync(_syncAddress, Sync, "GetConfigData", cookie.Write, ReadServerInfo, ct), ct).ConfigureAwait(false);

        // Rechtzeitig erneuern. Geht die eigene Uhr falsch, wirkt jedes Cookie abgelaufen; dann entscheidet der Server.
        var now = DateTimeOffset.UtcNow;
        var expires = DateTimeOffset.TryParse(cookie.Expiration, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed) ? parsed : now;
        var lifetime = expires - now - TimeSpan.FromMinutes(5);
        if (lifetime < TimeSpan.FromMinutes(1) || lifetime > TimeSpan.FromHours(4)) lifetime = TimeSpan.FromMinutes(15);
        return new Session(cookie, info, now + lifetime);
    }

    private async Task<T> RetryAsync<T>(Func<Task<T>> call, CancellationToken ct, int faultAttempts = int.MaxValue)
    {
        for (var attempt = 1; ; attempt++)
        {
            TimeSpan delay;
            try
            {
                return await call().ConfigureAwait(false);
            }
            catch (SoapCallException ex)
            {
                if (!ex.IsTransient || attempt >= _options.MaxAttempts || (ex.Code == "InternalServerError" && attempt >= faultAttempts)) throw new UpstreamException(ex.Error, ex.Message, ex) { ServerCode = ex.Code };
                var backoff = _options.RetryDelay * Math.Pow(2, Math.Min(attempt - 1, 20)) * (0.75 + (Random.Shared.NextDouble() / 2));
                delay = ex.RetryAfter > backoff ? ex.RetryAfter.Value : backoff;
                if (delay > _options.MaxRetryDelay) delay = _options.MaxRetryDelay;
            }
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
    }

    private static string ReadAuthService(XmlWalker walker)
    {
        string? service = null;
        walker.Children(() => walker.Children(() => // …Result > AuthInfo
        {
            if (walker.Reader.LocalName != "AuthInfo") return;
            walker.Children(() =>
            {
                string? plugIn = null, url = null;
                walker.Children(() =>
                {
                    if (walker.Reader.LocalName == "PlugInID") plugIn = walker.Text();
                    else if (walker.Reader.LocalName == "ServiceUrl") url = walker.Text().Trim();
                });
                if (service is null || plugIn == "DssTargeting") service = url ?? service;
            });
        }));
        return string.IsNullOrEmpty(service) ? throw new XmlException("Kein Anmeldedienst genannt.") : service;
    }

    private static (string PlugIn, string Data) ReadAuthorizationCookie(XmlWalker walker)
    {
        string plugIn = "", data = "";
        walker.Children(() => walker.Children(() =>
        {
            if (walker.Reader.LocalName == "PlugInId") plugIn = walker.Text();
            else if (walker.Reader.LocalName == "CookieData") data = walker.Text();
        }));
        return data.Length != 0 ? (plugIn, data) : throw new XmlException("Das Anmeldecookie fehlt.");
    }

    private static Cookie ReadCookie(XmlWalker walker)
    {
        string expiration = "", data = "";
        walker.Children(() => walker.Children(() =>
        {
            if (walker.Reader.LocalName == "Expiration") expiration = walker.Text();
            else if (walker.Reader.LocalName == "EncryptedData") data = walker.Text();
        }));
        return expiration.Length != 0 && data.Length != 0 ? new Cookie(expiration, data) : throw new XmlException("Das Cookie fehlt.");
    }

    private static UpstreamServerInfo ReadServerInfo(XmlWalker walker)
    {
        var catalogOnly = false;
        var maxUpdates = 0;
        string? version = null;
        walker.Children(() => walker.Children(() =>
        {
            switch (walker.Reader.LocalName)
            {
                case "CatalogOnlySync": catalogOnly = XmlConvert.ToBoolean(walker.Text()); break;
                case "MaxNumberOfUpdatesPerRequest": maxUpdates = XmlConvert.ToInt32(walker.Text()); break;
                case "ProtocolVersion": version = walker.Text(); break;
            }
        }));
        return maxUpdates > 0 ? new UpstreamServerInfo(catalogOnly, maxUpdates, version) : throw new XmlException("Die Höchstzahl je Anfrage fehlt.");
    }

    /// <summary>Cookie des Servers; für den Client undurchsichtig und unverändert zurückzugeben.</summary>
    private sealed record Cookie(string Expiration, string EncryptedData)
    {
        public void Write(XmlWriter xml)
        {
            xml.WriteStartElement("cookie");
            xml.WriteElementString("Expiration", Expiration);
            xml.WriteElementString("EncryptedData", EncryptedData);
            xml.WriteEndElement();
        }
    }

    private sealed record Session(Cookie Cookie, UpstreamServerInfo Info, DateTimeOffset RenewAt);

    private readonly record struct RawUpdate(UpdateIdentity Identity, byte[]? Packed, string? Plain, IReadOnlyList<UpstreamFileUrl> Files, string? Failure);
}
