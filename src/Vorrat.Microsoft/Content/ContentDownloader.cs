// SPDX-License-Identifier: MIT
using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace Vorrat.Upstream.Content;

/// <summary>
/// Lädt Update-Dateien. Prüft Größe, SHA-1 und SHA-256 schon beim Empfang, setzt unterbrochene Downloads fort, auch nach einem Neustart, und
/// stellt eine Datei erst unter ihrem endgültigen Namen bereit, wenn alles stimmt. Darf aus mehreren Threads benutzt werden.
/// </summary>
public sealed class ContentDownloader : IDisposable
{
    private const int MaxRedirects = 5;
    private const int BufferSize = 256 * 1024;

    private readonly ContentDownloadOptions _options;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _slots;
    private readonly ConcurrentDictionary<string, byte> _active = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>Mit den Einstellungen; ohne Angabe gelten die Vorgaben.</summary>
    public ContentDownloader(ContentDownloadOptions? options = null)
    {
        _options = options ?? new ContentDownloadOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.MaxParallelDownloads, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(_options.MaxAttempts, 1);
        _slots = new SemaphoreSlim(_options.MaxParallelDownloads);
        _http = new HttpClient(MicrosoftTrust.CreateHandler(_options.Proxy)) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Vorrat");
    }

    /// <summary>Die Adresse führt über HTTP oder HTTPS zu einem erlaubten Server.</summary>
    public bool IsAllowed(Uri url)
    {
        ArgumentNullException.ThrowIfNull(url);
        if (!url.IsAbsoluteUri || url.UserInfo.Length != 0 || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps)) return false;
        var host = url.IdnHost.TrimEnd('.');
        return _options.AllowedHosts.Any(allowed => host.Equals(allowed, StringComparison.OrdinalIgnoreCase) || (host.Length > allowed.Length && host.EndsWith("." + allowed, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>Lädt eine Datei. Liegt sie schon richtig am Ziel, geschieht nichts weiter.</summary>
    /// <param name="request">Datei und Ziel.</param>
    /// <param name="progress">Fortschritt, höchstens etwa zehnmal je Sekunde.</param>
    /// <param name="ct">Abbruch. Der empfangene Teil bleibt für den nächsten Versuch liegen.</param>
    /// <exception cref="ContentDownloadException">Die Datei ließ sich nicht laden oder stimmt nicht.</exception>
    /// <exception cref="IOException">Schreiben gescheitert.</exception>
    public async Task DownloadAsync(ContentRequest request, IProgress<ContentProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegative(request.Size);
        var expected = new Digests(Hash(request.Sha1, 20, nameof(request.Sha1)), Hash(request.Sha256, 32, nameof(request.Sha256)));
        if (!IsAllowed(request.Url)) throw Forbidden(request.Url);
        if (request.Size > _options.MaxFileBytes) throw new ContentDownloadException(ContentError.TooLarge, $"Die Datei ist größer als {_options.MaxFileBytes} Bytes.");

        var target = Path.GetFullPath(request.TargetPath);
        if (!_active.TryAdd(target, 0)) throw new InvalidOperationException("Diese Datei wird bereits geladen.");
        try
        {
            await _slots.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(_options.MaxDuration);
                try
                {
                    await LoadAsync(request, target, expected, progress, limit.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
                {
                    throw new ContentDownloadException(ContentError.Timeout, $"Die Datei war nach {_options.MaxDuration} nicht vollständig.", ex);
                }
            }
            finally
            {
                _slots.Release();
            }
        }
        finally
        {
            _active.TryRemove(target, out _);
        }
    }

    /// <summary>Schließt die Verbindungen.</summary>
    public void Dispose()
    {
        _http.Dispose();
        _slots.Dispose();
    }

    private async Task LoadAsync(ContentRequest request, string target, Digests expected, IProgress<ContentProgress>? progress, CancellationToken ct)
    {
        if (await MatchesAsync(target, request.Size, expected, ct).ConfigureAwait(false))
        {
            progress?.Report(new ContentProgress(request.Size, request.Size));
            return;
        }
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var part = target + ".part";
        for (var fresh = false; ; fresh = true)
        {
            bool resumed;
            // FileShare.None hält einen zweiten Prozess fern, der dieselbe Datei lädt
            await using (var file = new FileStream(part, fresh ? FileMode.Create : FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.Asynchronous))
            using (var hashes = new Hashes())
            {
                if (file.Length > request.Size) file.SetLength(0);
                resumed = file.Length != 0;
                await hashes.AddAsync(file, ct).ConfigureAwait(false);
                resumed = await ReceiveAsync(request, file, hashes, resumed, progress, ct).ConfigureAwait(false);
                if (hashes.Match(expected))
                {
                    file.Flush(flushToDisk: true);
                    file.Close();
                    File.Move(part, target, overwrite: true);
                    return;
                }
                file.SetLength(0);
            }
            File.Delete(part);
            // Der alte Teil kann der Fehler gewesen sein; ganz neu geladen ist das Ergebnis endgültig.
            if (!resumed) throw new ContentDownloadException(ContentError.Corrupt, "Die Prüfsumme der geladenen Datei stimmt nicht.");
        }
    }

    /// <summary>Füllt die Datei bis zur vollen Größe. Gibt zurück, ob ein Teil aus einem früheren Versuch stammt.</summary>
    private async Task<bool> ReceiveAsync(ContentRequest request, FileStream file, Hashes hashes, bool resumed, IProgress<ContentProgress>? progress, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        var nextReport = 0L;
        try
        {
            Report(force: true);
            for (var attempt = 1; file.Length < request.Size;)
            {
                var before = file.Length;
                try
                {
                    using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    stall.CancelAfter(_options.StallTimeout);
                    using var response = await SendAsync(request.Url, file.Length, stall.Token).ConfigureAwait(false);
                    if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable && file.Length != 0)
                    {
                        Restart(); // auf dem Server liegt eine kürzere Datei als hier erwartet
                        before = 0;
                        throw new HttpRequestException("Der Server kennt den verlangten Abschnitt nicht.");
                    }
                    CheckStatus(response);
                    if (response.StatusCode == HttpStatusCode.PartialContent)
                    {
                        var range = response.Content.Headers.ContentRange;
                        if (range?.From != file.Length || (range.Length is { } length && length != request.Size)) throw new ContentDownloadException(ContentError.Corrupt, "Der Server liefert einen anderen Abschnitt oder eine andere Größe als verlangt.");
                    }
                    else
                    {
                        if (file.Length != 0) Restart(); // Server ohne Teilabruf schickt alles
                        before = 0;
                        if (response.Content.Headers.ContentLength is { } announced && announced != request.Size) throw new ContentDownloadException(ContentError.Corrupt, $"Die Datei ist auf dem Server {announced} statt {request.Size} Bytes groß.");
                    }

                    await using var body = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
                    while (true)
                    {
                        stall.CancelAfter(_options.StallTimeout);
                        var read = await body.ReadAsync(buffer.AsMemory(0, BufferSize), stall.Token).ConfigureAwait(false);
                        if (read == 0) break;
                        if (file.Length + read > request.Size) throw new ContentDownloadException(ContentError.Corrupt, "Der Server schickt mehr als angekündigt.");
                        hashes.Add(buffer.AsSpan(0, read));
                        try
                        {
                            await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        }
                        catch (IOException ex)
                        {
                            throw new StorageException(ex);
                        }
                        Report(force: false);
                        if (_options.Throttle is { } throttle)
                        {
                            stall.CancelAfter(Timeout.InfiniteTimeSpan);
                            await throttle(read, ct).ConfigureAwait(false);
                        }
                    }
                    if (file.Length < request.Size) throw new HttpRequestException("Die Verbindung endete zu früh.");
                }
                catch (StorageException ex)
                {
                    throw new IOException(ex.InnerException!.Message, ex.InnerException);
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
                {
                    if (file.Length > before) attempt = 0; // es ging voran
                    if (++attempt > _options.MaxAttempts) throw new ContentDownloadException(ContentError.Unreachable, $"{request.Url.Host}: {(ex is OperationCanceledException ? "Der Server antwortet nicht mehr." : ex.Message)}", ex);
                    var delay = _options.RetryDelay * Math.Pow(2, Math.Min(Math.Max(attempt - 2, 0), 20)) * (0.75 + (Random.Shared.NextDouble() / 2));
                    await Task.Delay(delay < _options.MaxRetryDelay ? delay : _options.MaxRetryDelay, ct).ConfigureAwait(false);
                }
            }
            Report(force: true);
            return resumed;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        void Restart()
        {
            file.SetLength(0);
            file.Position = 0;
            hashes.Reset();
            resumed = false;
        }

        void Report(bool force)
        {
            if (progress is null || (!force && Environment.TickCount64 < nextReport)) return;
            nextReport = Environment.TickCount64 + 100;
            progress.Report(new ContentProgress(file.Length, request.Size));
        }
    }

    private async Task<HttpResponseMessage> SendAsync(Uri url, long from, CancellationToken ct)
    {
        for (var hop = 0; ; hop++)
        {
            using var message = new HttpRequestMessage(HttpMethod.Get, url);
            if (from != 0) message.Headers.Range = new RangeHeaderValue(from, null);
            var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)) return response;

            var location = response.Headers.Location;
            response.Dispose();
            if (location is null || hop >= MaxRedirects) throw new ContentDownloadException(ContentError.Unavailable, "Die Weiterleitung des Servers führt zu keinem Ziel.");
            url = new Uri(url, location);
            if (!IsAllowed(url)) throw Forbidden(url);
        }
    }

    private static void CheckStatus(HttpResponseMessage response)
    {
        var status = (int)response.StatusCode;
        if (status is 200 or 206) return;
        if (status is 408 or 429 or >= 500) throw new HttpRequestException($"Der Server antwortet mit HTTP {status}.");
        throw new ContentDownloadException(ContentError.Unavailable, $"Der Server gibt die Datei nicht heraus (HTTP {status}).");
    }

    private static ContentDownloadException Forbidden(Uri url) => new(ContentError.ForbiddenAddress, $"Von „{(url.IsAbsoluteUri ? url.Host : url.OriginalString)}“ wird nichts geladen.");

    private static async Task<bool> MatchesAsync(string path, long size, Digests expected, CancellationToken ct)
    {
        if (!File.Exists(path)) return false;
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (file.Length != size) return false;
        using var hashes = new Hashes();
        await hashes.AddAsync(file, ct).ConfigureAwait(false);
        return hashes.Match(expected);
    }

    private static byte[] Hash(string value, int length, string name)
    {
        ArgumentNullException.ThrowIfNull(value, name);
        var bytes = new byte[length];
        return value.Length == length * 2 && Convert.FromHexString(value, bytes, out _, out _) == OperationStatus.Done ? bytes : throw new ArgumentException("Keine gültige Prüfsumme.", name);
    }

    /// <summary>Fehler beim Schreiben, abgegrenzt von Fehlern der Verbindung, die ebenfalls als <see cref="IOException"/> kommen.</summary>
    private sealed class StorageException(IOException inner) : Exception(inner.Message, inner);

    private readonly record struct Digests(byte[] Sha1, byte[] Sha256);

    private sealed class Hashes : IDisposable
    {
        private readonly IncrementalHash _sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1), _sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        public void Add(ReadOnlySpan<byte> data)
        {
            _sha1.AppendData(data);
            _sha256.AppendData(data);
        }

        public async Task AddAsync(FileStream file, CancellationToken ct)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
            try
            {
                for (int read; (read = await file.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0;) Add(buffer.AsSpan(0, read));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        public void Reset()
        {
            _sha1.GetHashAndReset();
            _sha256.GetHashAndReset();
        }

        public bool Match(Digests expected)
        {
            Span<byte> sha1 = stackalloc byte[20], sha256 = stackalloc byte[32];
            _sha1.GetHashAndReset(sha1);
            _sha256.GetHashAndReset(sha256);
            return sha1.SequenceEqual(expected.Sha1) && sha256.SequenceEqual(expected.Sha256);
        }

        public void Dispose()
        {
            _sha1.Dispose();
            _sha256.Dispose();
        }
    }
}
