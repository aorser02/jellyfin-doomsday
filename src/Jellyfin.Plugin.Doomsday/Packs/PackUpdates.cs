using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Doomsday.Packs;

/// <summary>What a check for new packs found.</summary>
/// <param name="Added">Names of packs this server didn't have.</param>
/// <param name="Updated">Names of packs that changed since this version of the plugin shipped.</param>
/// <param name="Failed">Names of packs that couldn't be fetched or didn't validate.</param>
public sealed record PackUpdateResult(IReadOnlyList<string> Added, IReadOnlyList<string> Updated, IReadOnlyList<string> Failed);

/// <summary>
/// Curated packs fetched from the project's site, so a new or fixed pack reaches a server without a
/// plugin release. The site lists every pack file with its SHA-256; one that differs from the copy
/// the plugin shipped with is downloaded, validated and kept in the plugin's data folder, where it
/// takes the shipped copy's place. A plugin update with a different copy of that pack drops the download.
/// </summary>
public sealed partial class PackUpdates
{
    /// <summary>Where the site is published; it has packs/index.json and emblems/.</summary>
    public const string DefaultSource = "https://raw.githubusercontent.com/tjklint/jellyfin-doomsday/gh-pages/";

    /// <summary>The largest pack file fetched.</summary>
    internal const int MaxPackBytes = 4 * 1024 * 1024;

    private const string StateFile = "state.json";

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip };

    private static readonly Lazy<IReadOnlyDictionary<string, string>> Shipped = new(() => HashResources(typeof(PackUpdates).Assembly));

    private readonly Func<HttpClient> _http;
    private readonly ILogger _logger;
    private readonly string? _dir;
    private readonly string _source;
    private readonly IReadOnlyDictionary<string, string> _shipped;
    private readonly object _lock = new();
    private Dictionary<string, PathPack>? _packs;

    public PackUpdates(IHttpClientFactory http, ILogger<PackUpdates> logger)
        : this(() => http.CreateClient(), logger, Plugin.Instance is { } plugin ? Path.Combine(plugin.DataFolderPath, "pack-updates") : null, DefaultSource, Shipped.Value)
    {
    }

    internal PackUpdates(Func<HttpClient> http, ILogger logger, string? dir, string source, IReadOnlyDictionary<string, string> shipped)
    {
        _http = http;
        _logger = logger;
        _dir = dir;
        _source = source.EndsWith('/') ? source : source + "/";
        _shipped = shipped;
    }

    /// <summary>Gets the downloaded packs that take the place of (or add to) the shipped ones, by id.</summary>
    public IReadOnlyDictionary<string, PathPack> All
    {
        get
        {
            lock (_lock)
            {
                return Load();
            }
        }
    }

    /// <summary>Fetches the site's pack index and downloads every pack that differs from what this server has.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>What was added, updated or failed.</returns>
    public async Task<PackUpdateResult> CheckAsync(CancellationToken ct)
    {
        if (_dir is null)
        {
            return new PackUpdateResult([], [], []);
        }

        using var client = _http();
        client.Timeout = TimeSpan.FromSeconds(30);
        var index = JsonSerializer.Deserialize<SiteIndex>(await GetBytesAsync(client, _source + "packs/index.json", 1024 * 1024, ct).ConfigureAwait(false), JsonOptions)
            ?? throw new InvalidDataException("The pack index is empty.");

        var added = new List<string>();
        var updated = new List<string>();
        var failed = new List<string>();
        var state = ReadState();
        foreach (var entry in index.Packs ?? [])
        {
            if (entry.Id is null || !PackId().IsMatch(entry.Id) || LocalPacks.IsLocalId(entry.Id) || entry.Sha256 is not { Length: 64 } sha || entry.File is null || !FileName().IsMatch(entry.File))
            {
                continue;
            }

            var shipped = _shipped.GetValueOrDefault(entry.Id);
            var have = state.GetValueOrDefault(entry.Id)?.Sha256 ?? shipped;
            if (string.Equals(have, sha, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(shipped, sha, StringComparison.OrdinalIgnoreCase))
            {
                // The site is back to what shipped: drop the download.
                Forget(state, entry.Id);
                continue;
            }

            try
            {
                var data = await GetBytesAsync(client, _source + "packs/" + entry.File, MaxPackBytes, ct).ConfigureAwait(false);
                if (!string.Equals(Convert.ToHexString(SHA256.HashData(data)), sha, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException("its file doesn't match the index");
                }

                var pack = await ReadAsync(client, data, ct).ConfigureAwait(false);
                if (!string.Equals(pack.Id, entry.Id, StringComparison.Ordinal))
                {
                    throw new InvalidDataException($"its id is '{pack.Id}'");
                }

                Directory.CreateDirectory(_dir);
                WriteAtomic(Path.Combine(_dir, entry.Id + ".json"), JsonSerializer.SerializeToUtf8Bytes(pack));
                state[entry.Id] = new Downloaded(sha, shipped);
                (shipped is null ? added : updated).Add(pack.Name);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or JsonException or TaskCanceledException or IOException)
            {
                _logger.LogWarning("Couldn't update the pack {Id}: {Message}", entry.Id, ex.Message);
                failed.Add(entry.Name ?? entry.Id);
            }
        }

        lock (_lock)
        {
            WriteState(state);
            _packs = null;
        }

        if (added.Count + updated.Count > 0)
        {
            _logger.LogInformation("Pack check: added {Added}, updated {Updated}", string.Join(", ", added), string.Join(", ", updated));
        }

        return new PackUpdateResult(added, updated, failed);
    }

    /// <summary>Fetches a pack file someone links to, for an import.</summary>
    /// <param name="url">An http or https link.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The file.</returns>
    public async Task<byte[]> FetchAsync(string url, CancellationToken ct)
    {
        using var client = _http();
        client.Timeout = TimeSpan.FromSeconds(30);
        return await GetBytesAsync(client, url, MaxPackBytes, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads a pack file and checks it. An emblem this version of the plugin doesn't ship is fetched
    /// from the site and stored like an uploaded one; failing that, the pack gets Doomsday's mask.
    /// </summary>
    private async Task<PathPack> ReadAsync(HttpClient client, byte[] data, CancellationToken ct)
    {
        var pack = JsonSerializer.Deserialize<PathPack>(data, JsonOptions) ?? throw new InvalidDataException("it's empty");
        if (pack.Theme is { } theme && !PackTheme.EmblemExists(theme.Emblem))
        {
            string? name = null;
            if (EmblemName().IsMatch(theme.Emblem))
            {
                try
                {
                    var svg = await GetBytesAsync(client, $"{_source}emblems/{theme.Emblem}.svg", LocalEmblems.MaxBytes, ct).ConfigureAwait(false);
                    name = LocalEmblems.Save(svg, out _);
                }
                catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or TaskCanceledException)
                {
                    _logger.LogInformation("Couldn't fetch the emblem {Emblem}: {Message}", theme.Emblem, ex.Message);
                }
            }

            pack = pack with { Theme = theme with { Emblem = name ?? PackTheme.DefaultEmblem } };
        }

        var errors = PackValidator.Validate(pack);
        return errors.Count == 0 ? pack : throw new InvalidDataException(string.Join("; ", errors));
    }

    /// <summary>Fetches a URL, refusing a response bigger than <paramref name="max"/> bytes.</summary>
    /// <param name="client">The client.</param>
    /// <param name="url">An http or https URL.</param>
    /// <param name="max">The most bytes to read.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The body.</returns>
    internal static async Task<byte[]> GetBytesAsync(HttpClient client, string url, int max, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            throw new InvalidDataException("Use an http or https link.");
        }

        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > max)
        {
            throw new InvalidDataException("That file is too big.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > max)
            {
                throw new InvalidDataException("That file is too big.");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>The SHA-256 of each pack file shipped in the plugin, by pack id.</summary>
    /// <param name="assembly">The plugin assembly.</param>
    /// <returns>Lowercase hex hashes.</returns>
    internal static IReadOnlyDictionary<string, string> HashResources(Assembly assembly)
    {
        var hashes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in assembly.GetManifestResourceNames())
        {
            if (name.StartsWith("packs/", StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal) && !name.EndsWith("schema.json", StringComparison.Ordinal))
            {
                using var stream = assembly.GetManifestResourceStream(name)!;
                hashes[name["packs/".Length..^".json".Length]] = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            }
        }

        return hashes;
    }

    private Dictionary<string, PathPack> Load()
    {
        if (_packs is not null)
        {
            return _packs;
        }

        _packs = new Dictionary<string, PathPack>(StringComparer.OrdinalIgnoreCase);
        if (_dir is null)
        {
            return _packs;
        }

        var state = ReadState();
        var changed = false;
        foreach (var (id, downloaded) in state.ToList())
        {
            // A plugin update shipped a different copy of this pack, at least as new as the download.
            if (!string.Equals(_shipped.GetValueOrDefault(id), downloaded.Shipped, StringComparison.OrdinalIgnoreCase))
            {
                Forget(state, id);
                changed = true;
                continue;
            }

            try
            {
                using var stream = File.OpenRead(Path.Combine(_dir, id + ".json"));
                var pack = JsonSerializer.Deserialize<PathPack>(stream, JsonOptions);
                if (pack is not null && pack.Id == id && PackValidator.Validate(pack) is { Count: 0 })
                {
                    _packs[id] = pack;
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Skipping the downloaded pack {Id}", id);
            }
        }

        if (changed)
        {
            WriteState(state);
        }

        return _packs;
    }

    private void Forget(Dictionary<string, Downloaded> state, string id)
    {
        state.Remove(id);
        if (_dir is not null)
        {
            File.Delete(Path.Combine(_dir, id + ".json"));
        }
    }

    private Dictionary<string, Downloaded> ReadState()
    {
        var path = _dir is null ? null : Path.Combine(_dir, StateFile);
        if (path is null || !File.Exists(path))
        {
            return new Dictionary<string, Downloaded>(StringComparer.Ordinal);
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, Downloaded>>(File.ReadAllBytes(path), JsonOptions) ?? [];
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            _logger.LogWarning(ex, "Couldn't read {Path}; downloaded packs will be fetched again", path);
            return new Dictionary<string, Downloaded>(StringComparer.Ordinal);
        }
    }

    private void WriteState(Dictionary<string, Downloaded> state)
    {
        if (_dir is null)
        {
            return;
        }

        Directory.CreateDirectory(_dir);
        WriteAtomic(Path.Combine(_dir, StateFile), JsonSerializer.SerializeToUtf8Bytes(state));
    }

    private static void WriteAtomic(string path, byte[] data)
    {
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, data);
        File.Move(temp, path, overwrite: true);
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$")]
    private static partial Regex PackId();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}\\.json$")]
    private static partial Regex FileName();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$")]
    private static partial Regex EmblemName();

    /// <summary>A downloaded pack: its file's hash, and the hash of the copy the plugin shipped then.</summary>
    /// <param name="Sha256">The downloaded file's SHA-256, as the site listed it.</param>
    /// <param name="Shipped">The shipped copy's SHA-256, or null for a pack the plugin didn't ship.</param>
    internal sealed record Downloaded(string Sha256, string? Shipped);

    private sealed record SiteIndex(IReadOnlyList<SiteEntry>? Packs);

    private sealed record SiteEntry(string? Id, string? Name, string? Sha256, string? File);
}
