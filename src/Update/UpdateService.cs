using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DualRigControl.Localization;

namespace DualRigControl.Update;

/// <summary>NoStable: ci sono solo versioni beta e le beta non sono richieste.</summary>
public enum UpdateState { UpToDate, Available, NotPublished, NoStable, Failed }

/// <summary>Che cosa risulta su GitHub della versione installata.</summary>
public enum ReleaseChannel { Unknown, Stable, Beta }

/// <summary>Una «release» di GitHub utilizzabile: ha il file di versione e l'installer col nome atteso.</summary>
public sealed record ReleaseEntry(Version Version, string Tag, bool IsBeta);

public sealed record UpdateCheck(UpdateState State, UpdateManifest? Manifest = null, string Problem = "",
    ReleaseEntry? Release = null, ReleaseChannel Installed = ReleaseChannel.Unknown);

/// <summary>Il file scaricato e controllato, oppure il motivo per cui non c'è.</summary>
public sealed record UpdateDownload(string? Path, string Problem = "");

/// <summary>
/// Cerca e scarica le versioni nuove dalle «Releases» di un archivio GitHub pubblico. Una release
/// contrassegnata «pre-release» è una versione <b>beta</b>; senza il contrassegno è <b>stabile</b> (verificata).
/// Si parla solo con i server di GitHub, in HTTPS, senza accessi né dati dell'utente. Gli indirizzi dei file
/// sono costruiti qui: dal file di versione si prendono solo numero, dimensione e impronta, controllati.
/// </summary>
public sealed class UpdateService : IDisposable
{
    /// <summary>L'archivio pubblico del programma. Si può cambiare nelle preferenze.</summary>
    public const string DefaultRepository = "IU4QRW/IU4QRW-RadioStationControl";
    private const int MaxListBytes = 4 * 1024 * 1024;
    private const int MaxRedirects = 5;

    /// <summary>Dove GitHub tiene davvero i file di una release: nessun altro reindirizzamento è accettato.</summary>
    private static readonly string[] DownloadHosts =
        { "github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com" };

    private readonly HttpClient _http;

    public UpdateService(HttpMessageHandler? handler = null)
    {
        // I reindirizzamenti si seguono a mano, solo verso i server di GitHub.
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: true)
        {
            Timeout = TimeSpan.FromMinutes(30),
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"RadioStationControl-update/{Common.AppInfo.Version}");
    }

    /// <summary>«proprietario/archivio», solo con i caratteri ammessi da GitHub.</summary>
    public static bool IsValidRepository(string repository) =>
        Regex.IsMatch(repository ?? "", @"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})/[A-Za-z0-9_.-]{1,100}$") &&
        !repository!.EndsWith("/.", StringComparison.Ordinal) && !repository.EndsWith("/..", StringComparison.Ordinal);

    public static Uri ListUri(string repository) => new($"https://api.github.com/repos/{repository}/releases?per_page=30");

    /// <summary>L'elenco delle etichette (tag) dell'archivio: si aggiorna subito, a differenza dell'elenco delle release.</summary>
    public static Uri TagsUri(string repository) => new($"https://api.github.com/repos/{repository}/tags?per_page=30");

    public static Uri ReleaseByTagUri(string repository, string tag) => new($"https://api.github.com/repos/{repository}/releases/tags/{tag}");

    public static Uri DownloadUri(string repository, string tag, string file) =>
        new($"https://github.com/{repository}/releases/download/{tag}/{file}");

    /// <summary>
    /// Le release utilizzabili di un elenco di GitHub: non bozze, con etichetta «v1.2.3» e con i due file attesi.
    /// Null se il contenuto non è un elenco.
    /// </summary>
    public static IReadOnlyList<ReleaseEntry>? ParseReleases(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return null;
            var found = new List<ReleaseEntry>();
            foreach (var item in document.RootElement.EnumerateArray())
                if (ParseRelease(item) is { } entry) found.Add(entry);
            return found;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Una sola release (come la descrive GitHub), se è utilizzabile: null altrimenti o se il contenuto non è valido.</summary>
    public static ReleaseEntry? ParseSingleRelease(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return ParseRelease(document.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ReleaseEntry? ParseRelease(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || Flag(item, "draft") != false) return null;
        if (Flag(item, "prerelease") is not { } beta) return null;
        if (!item.TryGetProperty("tag_name", out var tagValue) || tagValue.ValueKind != JsonValueKind.String) return null;
        var tag = tagValue.GetString() ?? "";
        var match = Regex.Match(tag, @"^v?(\d{1,4}\.\d{1,4}\.\d{1,4})$");
        if (!match.Success || !Version.TryParse(match.Groups[1].Value, out var version)) return null;
        if (!item.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
        var names = assets.EnumerateArray()
            .Where(a => a.ValueKind == JsonValueKind.Object && a.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
            .Select(a => a.GetProperty("name").GetString()).ToHashSet(StringComparer.Ordinal);
        return names.Contains(UpdateManifest.ManifestName) && names.Contains(UpdateManifest.InstallerName(version))
            ? new ReleaseEntry(version, tag, beta)
            : null;
    }

    private static bool? Flag(JsonElement item, string name) => item.TryGetProperty(name, out var value) &&
        value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;

    /// <summary>
    /// L'elenco delle release di GitHub a volte non mostra per un po' (anche per ore) una release appena pubblicata, mentre
    /// l'elenco delle etichette sì. Qui si cercano le etichette più nuove di quella installata che l'elenco non ha e si
    /// chiede ognuna per conto suo. Qualsiasi problema è ignorato: resta l'elenco normale.
    /// </summary>
    private async Task<List<ReleaseEntry>> MissingFromListAsync(string repository, Version current, IReadOnlyList<ReleaseEntry> known, CancellationToken cancel)
    {
        var extra = new List<ReleaseEntry>();
        try
        {
            using var tagsReply = await _http.GetAsync(TagsUri(repository), HttpCompletionOption.ResponseHeadersRead, cancel);
            if (tagsReply.StatusCode != HttpStatusCode.OK || await ReadTextAsync(tagsReply, MaxListBytes, cancel) is not { } text) return extra;
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return extra;
            var candidates = new List<(Version Version, string Tag)>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String) continue;
                var tag = name.GetString() ?? "";
                var match = Regex.Match(tag, @"^v?(\d{1,4}\.\d{1,4}\.\d{1,4})$");
                if (!match.Success || !Version.TryParse(match.Groups[1].Value, out var version)) continue;
                if (version > Normalize(current) && known.All(k => k.Tag != tag)) candidates.Add((version, tag));
            }
            // Al massimo tre richieste, partendo dalle più nuove.
            foreach (var (_, tag) in candidates.OrderByDescending(c => c.Version).Take(3))
            {
                using var reply = await _http.GetAsync(ReleaseByTagUri(repository, tag), HttpCompletionOption.ResponseHeadersRead, cancel);
                if (reply.StatusCode != HttpStatusCode.OK || await ReadTextAsync(reply, MaxListBytes, cancel) is not { } single) continue;
                if (ParseSingleRelease(single) is { } entry && entry.Tag == tag) extra.Add(entry);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or OperationCanceledException) { }
        return extra;
    }

    public async Task<UpdateCheck> CheckAsync(string repository, Version current, bool includeBeta, CancellationToken cancel = default)
    {
        if (!IsValidRepository(repository))
            return new UpdateCheck(UpdateState.Failed, Problem: L.T("L'archivio va scritto come «proprietario/nome»."));
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            limit.CancelAfter(TimeSpan.FromSeconds(20));
            string json;
            using (var reply = await _http.GetAsync(ListUri(repository), HttpCompletionOption.ResponseHeadersRead, limit.Token))
            {
                if (reply.StatusCode == HttpStatusCode.NotFound) return new UpdateCheck(UpdateState.NotPublished);
                if (reply.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                    return new UpdateCheck(UpdateState.Failed, Problem: L.T("GitHub ha ricevuto troppe richieste da questa rete: riprova fra un'ora."));
                if (reply.StatusCode != HttpStatusCode.OK)
                    return new UpdateCheck(UpdateState.Failed, Problem: L.F($"GitHub ha risposto {(int)reply.StatusCode}."));
                if (await ReadTextAsync(reply, MaxListBytes, limit.Token) is not { } text)
                    return new UpdateCheck(UpdateState.Failed, Problem: L.T("L'elenco delle versioni di GitHub non è valido."));
                json = text;
            }
            if (ParseReleases(json) is not { } releases)
                return new UpdateCheck(UpdateState.Failed, Problem: L.T("L'elenco delle versioni di GitHub non è valido."));
            if (releases.Count == 0) return new UpdateCheck(UpdateState.NotPublished);

            // Se l'elenco non ha nulla di più nuovo si controllano anche le etichette: l'elenco può essere in ritardo.
            if (!releases.Any(r => (includeBeta || !r.IsBeta) && r.Version > Normalize(current)))
            {
                var extra = await MissingFromListAsync(repository, current, releases, limit.Token);
                if (extra.Count > 0) releases = releases.Concat(extra).ToList();
            }
            var mine = releases.FirstOrDefault(r => r.Version == Normalize(current));
            var installed = mine == null ? ReleaseChannel.Unknown : mine.IsBeta ? ReleaseChannel.Beta : ReleaseChannel.Stable;
            var best = releases.Where(r => includeBeta || !r.IsBeta).MaxBy(r => r.Version);
            if (best == null) return new UpdateCheck(UpdateState.NoStable, Installed: installed);
            if (best.Version <= Normalize(current)) return new UpdateCheck(UpdateState.UpToDate, Release: best, Installed: installed);

            using var manifestReply = await GetFileAsync(DownloadUri(repository, best.Tag, UpdateManifest.ManifestName), limit.Token);
            if (manifestReply is not { StatusCode: HttpStatusCode.OK })
                return new UpdateCheck(UpdateState.Failed, Problem: L.T("Il file di versione pubblicato non si scarica."), Installed: installed);
            var body = await ReadTextAsync(manifestReply, UpdateManifest.MaxManifestBytes, limit.Token);
            var manifest = body == null ? null : UpdateManifest.Parse(body);
            // Il file di versione deve parlare proprio della versione scritta nell'etichetta.
            if (manifest == null || manifest.Version != best.Version)
                return new UpdateCheck(UpdateState.Failed, Problem: L.T("Il file di versione pubblicato non è valido."), Installed: installed);
            return new UpdateCheck(UpdateState.Available, manifest, Release: best, Installed: installed);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            return new UpdateCheck(UpdateState.Failed, Problem: L.T("GitHub non risponde."));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return new UpdateCheck(UpdateState.Failed, Problem: L.T("Non riesco a collegarmi a GitHub: ") + ex.Message);
        }
    }

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    /// <summary>Il testo di una risposta, o null se è più grande del limite.</summary>
    private static async Task<string?> ReadTextAsync(HttpResponseMessage reply, int limit, CancellationToken cancel)
    {
        await using var stream = await reply.Content.ReadAsStreamAsync(cancel);
        var buffer = new MemoryStream();
        var chunk = new byte[32 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancel)) > 0)
        {
            if (buffer.Length + read > limit) return null;
            buffer.Write(chunk, 0, read);
        }
        return Encoding.UTF8.GetString(buffer.ToArray()).TrimStart('﻿');
    }

    /// <summary>Un file di una release: segue i reindirizzamenti solo se restano su GitHub e in HTTPS. Null se no.</summary>
    private async Task<HttpResponseMessage?> GetFileAsync(Uri address, CancellationToken cancel)
    {
        for (var step = 0; step <= MaxRedirects; step++)
        {
            if (address.Scheme != Uri.UriSchemeHttps || !address.IsDefaultPort || address.UserInfo.Length > 0 ||
                !DownloadHosts.Contains(address.Host, StringComparer.OrdinalIgnoreCase)) return null;
            var reply = await _http.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, cancel);
            if ((int)reply.StatusCode is not (301 or 302 or 303 or 307 or 308)) return reply;
            var next = reply.Headers.Location;
            reply.Dispose();
            if (next == null) return null;
            address = next.IsAbsoluteUri ? next : new Uri(address, next);
        }
        return null;
    }

    /// <summary>
    /// Scarica l'installer in una cartella di lavoro. Il file prende il nome definitivo solo se dimensione e
    /// impronta SHA-256 sono quelle pubblicate; altrimenti viene eliminato.
    /// </summary>
    public async Task<UpdateDownload> DownloadAsync(string repository, string tag, UpdateManifest manifest, string folder,
        IProgress<int>? progress = null, CancellationToken cancel = default)
    {
        if (!IsValidRepository(repository)) return new UpdateDownload(null, L.T("L'archivio va scritto come «proprietario/nome»."));
        var final = Path.Combine(folder, manifest.FileName);
        var partial = final + ".parziale";
        try
        {
            Directory.CreateDirectory(folder);
            if (File.Exists(final) && await HashAsync(final, cancel) == manifest.Sha256) return new UpdateDownload(final);
            using var reply = await GetFileAsync(DownloadUri(repository, tag, manifest.FileName), cancel);
            if (reply == null) return new UpdateDownload(null, L.T("Installer non scaricabile: GitHub ha indicato un indirizzo non previsto."));
            if (reply.StatusCode != HttpStatusCode.OK)
                return new UpdateDownload(null, L.F($"Installer non scaricabile: GitHub ha risposto {(int)reply.StatusCode}."));
            long total = 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var source = await reply.Content.ReadAsStreamAsync(cancel))
            await using (var target = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[128 * 1024];
                var shown = -1;
                int read;
                while ((read = await source.ReadAsync(buffer, cancel)) > 0)
                {
                    total += read;
                    if (total > manifest.Size) break;
                    hash.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), cancel);
                    var percent = (int)(total * 100 / manifest.Size);
                    if (percent != shown) progress?.Report(shown = percent);
                }
            }
            var digest = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (total != manifest.Size || digest != manifest.Sha256)
            {
                File.Delete(partial);
                return new UpdateDownload(null, L.T("Il file scaricato non corrisponde a quello pubblicato: eliminato."));
            }
            File.Move(partial, final, true);
            return new UpdateDownload(final);
        }
        catch (OperationCanceledException)
        {
            Remove(partial);
            return new UpdateDownload(null, L.T("Scaricamento interrotto."));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException)
        {
            Remove(partial);
            return new UpdateDownload(null, L.T("Scaricamento non riuscito: ") + ex.Message);
        }
    }

    private static void Remove(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public static async Task<string> HashAsync(string path, CancellationToken cancel = default)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream, cancel)).ToLowerInvariant();
    }

    public void Dispose() => _http.Dispose();
}
