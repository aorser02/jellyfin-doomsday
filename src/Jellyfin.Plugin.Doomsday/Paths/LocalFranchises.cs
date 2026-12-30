using System.Globalization;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Doomsday.Packs;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Doomsday.Paths;

/// <summary>One title in a franchise an admin is building: a library item, a title it already has, or one not in the library.</summary>
/// <param name="ItemId">A movie, show or collection in the library. A collection adds its movies and shows by release.</param>
/// <param name="Key">The key of a title the franchise already has (it may have left the library).</param>
/// <param name="Group">The chapter it's in, e.g. "Phase One"; blank for none.</param>
/// <param name="Seasons">For a show, the seasons this entry covers; empty or null for all of it.</param>
/// <param name="EpisodeRange">For one season, the episodes this entry covers; null for all of it.</param>
/// <param name="Remote">A title that isn't in the library, from a TMDB search; it shows as missing and can be requested.</param>
/// <param name="Title">The name to show for it, say a serial's own name for a part of a show; blank keeps its own.</param>
public sealed record LocalFranchiseTitle(Guid? ItemId, string? Key, string? Group = null, IReadOnlyList<int>? Seasons = null, EpisodeRange? EpisodeRange = null, RemoteTitle? Remote = null, string? Title = null);

/// <summary>A movie or show found on TMDB rather than in the library.</summary>
/// <param name="Type">"movie" or "tv".</param>
/// <param name="Tmdb">TMDB id.</param>
/// <param name="Title">Its name.</param>
/// <param name="Year">The year it came out.</param>
/// <param name="Imdb">IMDb id, if known.</param>
public sealed record RemoteTitle(string Type, int Tmdb, string Title, int Year, string? Imdb = null);

/// <summary>Builds franchises from the library and keeps them (see <see cref="LocalPacks"/>).</summary>
public sealed class LocalFranchises
{
    private static readonly System.Text.Json.JsonSerializerOptions ImportJson = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly ILibraryManager _libraryManager;
    private readonly LocalPacks _local;
    private readonly PackRegistry _packs;
    private readonly PackChoices _choices;
    private readonly ILogger<LocalFranchises> _logger;

    public LocalFranchises(ILibraryManager libraryManager, LocalPacks local, PackRegistry packs, PackChoices choices, ILogger<LocalFranchises> logger)
    {
        _libraryManager = libraryManager;
        _local = local;
        _packs = packs;
        _choices = choices;
        _logger = logger;
    }

    /// <summary>Creates a franchise, or replaces one built earlier.</summary>
    /// <param name="user">The admin building it; their library access decides which items they can add.</param>
    /// <param name="id">The franchise to replace, or null for a new one.</param>
    /// <param name="draft">Name and look.</param>
    /// <param name="titles">Titles in order.</param>
    /// <param name="error">Why it was refused.</param>
    /// <returns>The saved pack, or null with <paramref name="error"/> set.</returns>
    public PathPack? Save(JellyfinUser user, string? id, LocalPackDraft draft, IReadOnlyList<LocalFranchiseTitle> titles, out string? error)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(titles);
        var existing = id is null ? null : _local.Get(id);
        if (id is not null && existing is null)
        {
            error = "That franchise doesn't exist.";
            return null;
        }

        var nodes = Resolve(user, existing, titles, out error);
        if (nodes is null)
        {
            return null;
        }

        var packId = existing?.Id ?? LocalPackBuilder.NewId(draft.Name ?? string.Empty, i => _packs.Get(i) is not null);
        var pack = LocalPackBuilder.Build(packId, (existing?.Version ?? 0) + 1, draft, nodes, out error, existing);
        if (pack is null)
        {
            return null;
        }

        _local.Set(pack);
        if (existing is null && _choices.Get(user.Id) is { } chosen)
        {
            // The admin who made it wants to see it; everyone else finds it in the picker.
            _choices.Set(user.Id, [.. chosen, pack.Id]);
        }

        _logger.LogInformation("{User} saved the franchise {Name} ({Id}) with {Count} titles", user.Username, pack.Name, pack.Id, pack.Nodes.Count);
        return pack;
    }

    /// <summary>Copies any franchise into one built on this server, for the admin to change as they like.</summary>
    /// <param name="user">The admin copying it.</param>
    /// <param name="id">The franchise to copy.</param>
    /// <param name="error">Why it was refused.</param>
    /// <returns>The copy, or null with <paramref name="error"/> set.</returns>
    public PathPack? Copy(JellyfinUser user, string id, out string? error)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (_packs.Get(id) is not { } source)
        {
            error = "That franchise doesn't exist.";
            return null;
        }

        const string Suffix = " (copy)";
        var name = source.Name.Length + Suffix.Length > LocalPackBuilder.MaxNameLength
            ? source.Name[..(LocalPackBuilder.MaxNameLength - Suffix.Length)].TrimEnd() + Suffix
            : source.Name + Suffix;
        var packId = LocalPackBuilder.NewId(name, i => _packs.Get(i) is not null);
        if (LocalPackBuilder.Copy(source, packId, name, out error) is not { } pack)
        {
            return null;
        }

        _local.Set(pack);
        if (_choices.Get(user.Id) is { } chosen)
        {
            _choices.Set(user.Id, [.. chosen, pack.Id]);
        }

        _logger.LogInformation("{User} copied the franchise {Source} to {Id}", user.Username, source.Id, pack.Id);
        return pack;
    }

    /// <summary>
    /// Adds a pack file, say one shared by someone else or exported from another server, as a
    /// franchise built on this server. Imported again from the same link, it replaces the earlier
    /// import. An emblem this server doesn't have becomes Doomsday's mask.
    /// </summary>
    /// <param name="user">The admin importing it.</param>
    /// <param name="data">The pack file.</param>
    /// <param name="url">The link it came from, or null for an uploaded file.</param>
    /// <param name="error">Why it was refused.</param>
    /// <returns>The franchise, or null with <paramref name="error"/> set.</returns>
    public PathPack? Import(JellyfinUser user, byte[] data, string? url, out string? error)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(data);
        if (ReadImport(data, out error) is not { } source)
        {
            return null;
        }

        var existing = url is null ? null : _local.All.FirstOrDefault(p => p.Source?.Url == url);
        var name = source.Name.Trim() is var n && n.Length > LocalPackBuilder.MaxNameLength ? n[..LocalPackBuilder.MaxNameLength].TrimEnd() : source.Name.Trim();
        var packId = existing?.Id ?? LocalPackBuilder.NewId(name, i => _packs.Get(i) is not null);
        if (LocalPackBuilder.Copy(source, packId, name, out error) is not { } pack)
        {
            error = $"That pack has a problem: {error}";
            return null;
        }

        pack = pack with
        {
            Version = (existing?.Version ?? 0) + 1,
            Source = new PackSource(url, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant()),
        };
        _local.Set(pack);
        if (existing is null && _choices.Get(user.Id) is { } chosen)
        {
            _choices.Set(user.Id, [.. chosen, pack.Id]);
        }

        _logger.LogInformation("{User} imported the franchise {Name} ({Id}) from {Source}", user.Username, pack.Name, pack.Id, url ?? "a file");
        return pack;
    }

    /// <summary>Reads a pack file being imported; an emblem this server doesn't have becomes the mask.</summary>
    /// <param name="data">The file.</param>
    /// <param name="error">Why it isn't a pack.</param>
    /// <returns>The pack as written, not yet checked, or null with <paramref name="error"/> set.</returns>
    internal static PathPack? ReadImport(byte[] data, out string? error)
    {
        PathPack? source;
        try
        {
            source = System.Text.Json.JsonSerializer.Deserialize<PathPack>(data, ImportJson);
        }
        catch (System.Text.Json.JsonException ex)
        {
            error = $"That isn't a pack file: {ex.Message}";
            return null;
        }

        if (source is null || string.IsNullOrWhiteSpace(source.Name) || source.Nodes is not { Count: > 0 } || source.Routes is not { Count: > 0 })
        {
            error = "That isn't a pack file: it needs a name, titles and routes.";
            return null;
        }

        if (source.Theme is { } theme && !PackTheme.EmblemExists(theme.Emblem))
        {
            source = source with { Theme = theme with { Emblem = PackTheme.DefaultEmblem } };
        }

        error = null;
        return source with { Source = null };
    }

    /// <summary>Deletes a franchise built on this server.</summary>
    /// <param name="id">Pack id.</param>
    /// <returns>True if there was one.</returns>
    public bool Delete(string id) => _local.Remove(id);

    /// <summary>The emblems a franchise can use, by name.</summary>
    /// <returns>Emblem names, e.g. "skull-crack".</returns>
    public static IReadOnlyList<string> Emblems() => typeof(LocalFranchises).Assembly
        .GetManifestResourceNames()
        .Where(n => n.StartsWith("web/emblems/", StringComparison.Ordinal) && n.EndsWith(".svg", StringComparison.Ordinal))
        .Select(n => n["web/emblems/".Length..^".svg".Length])
        .Order(StringComparer.Ordinal)
        .ToList();

    /// <summary>Turns a library movie or show into a title, or explains why it can't be one.</summary>
    /// <param name="item">The item.</param>
    /// <param name="error">Why not.</param>
    /// <returns>The title, or null.</returns>
    internal static PathNode? ToNode(BaseItem item, out string? error)
    {
        var type = item switch
        {
            Movie => NodeType.Movie,
            Series => NodeType.Tv,
            _ => (NodeType?)null,
        };
        if (type is null)
        {
            error = $"'{item.Name}' isn't a movie or a show.";
            return null;
        }

        if (!int.TryParse(item.GetProviderId(MetadataProvider.Tmdb), NumberStyles.None, CultureInfo.InvariantCulture, out var tmdb) || tmdb <= 0)
        {
            error = $"'{item.Name}' has no TMDB id. Identify it in Jellyfin first.";
            return null;
        }

        var imdb = item.GetProviderId(MetadataProvider.Imdb);
        var tvdb = type == NodeType.Tv && int.TryParse(item.GetProviderId(MetadataProvider.Tvdb), NumberStyles.None, CultureInfo.InvariantCulture, out var t) && t > 0 ? t : (int?)null;
        error = null;
        return new PathNode
        {
            Key = LocalPackBuilder.Key(type.Value, tmdb),
            Tmdb = tmdb,
            Type = type.Value,
            Title = item.Name,
            Year = item.ProductionYear ?? item.PremiereDate?.Year ?? 0,
            Imdb = imdb is not null && imdb.StartsWith("tt", StringComparison.Ordinal) && imdb.Length > 2 && imdb[2..].All(char.IsAsciiDigit) ? imdb : null,
            Tvdb = tvdb,
        };
    }

    /// <summary>Turns a title found on TMDB into a pack title, or explains why it can't be one.</summary>
    /// <param name="remote">The title.</param>
    /// <param name="error">Why not.</param>
    /// <returns>The title, or null.</returns>
    public static PathNode? FromRemote(RemoteTitle remote, out string? error)
    {
        ArgumentNullException.ThrowIfNull(remote);
        NodeType? type = remote.Type switch
        {
            "movie" => NodeType.Movie,
            "tv" => NodeType.Tv,
            _ => null,
        };
        var title = remote.Title?.Trim() ?? string.Empty;
        if (type is null || remote.Tmdb <= 0 || title.Length is 0 or > 200 || remote.Year is < 1870 or > 2100)
        {
            error = "One of the titles not in the library is missing its TMDB id, name or year.";
            return null;
        }

        error = null;
        return new PathNode
        {
            Key = LocalPackBuilder.Key(type.Value, remote.Tmdb),
            Tmdb = remote.Tmdb,
            Type = type.Value,
            Title = title,
            Year = remote.Year,
            Imdb = remote.Imdb is { Length: > 2 } imdb && imdb.StartsWith("tt", StringComparison.Ordinal) && imdb[2..].All(char.IsAsciiDigit) ? imdb : null,
        };
    }

    private List<PathNode>? Resolve(JellyfinUser user, PathPack? existing, IReadOnlyList<LocalFranchiseTitle> titles, out string? error)
    {
        var kept = existing?.Nodes.ToDictionary(n => n.Key, StringComparer.Ordinal) ?? [];
        var nodes = new List<PathNode>();
        foreach (var title in titles)
        {
            if (title.Key is { } key)
            {
                if (!kept.TryGetValue(key, out var node))
                {
                    error = $"'{key}' isn't in this franchise.";
                    return null;
                }

                // The chapter, seasons and episodes come from the request, so moving a title or changing them sticks.
                nodes.Add(Named(Dated(user, node with { Group = title.Group, Seasons = title.Seasons, EpisodeRange = title.EpisodeRange }, title.ItemId), title));
                continue;
            }

            if (title.ItemId is null && title.Remote is { } remote)
            {
                if (FromRemote(remote, out error) is not { } found)
                {
                    return null;
                }

                nodes.Add(Named(found with { Group = title.Group, Seasons = title.Seasons, EpisodeRange = title.EpisodeRange }, title));
                continue;
            }

            var item = title.ItemId is { } itemId ? _libraryManager.GetItemById(itemId) : null;
            if (item is null || !item.IsVisible(user))
            {
                error = "One of the titles is no longer in the library.";
                return null;
            }

            // A collection adds what's in it, oldest first; anything without a TMDB id is left out.
            if (item is BoxSet set)
            {
                var added = set.GetLinkedChildren()
                    .Where(c => c is Movie or Series && c.IsVisible(user))
                    .OrderBy(c => c.PremiereDate ?? DateTime.MaxValue)
                    .ThenBy(c => c.ProductionYear)
                    .Select(c => ToNode(c, out _))
                    .OfType<PathNode>()
                    .ToList();
                if (added.Count == 0)
                {
                    error = $"The collection '{set.Name}' has no movies or shows with a TMDB id.";
                    return null;
                }

                nodes.AddRange(added.Select(n => n with { Group = title.Group }));
                continue;
            }

            if (ToNode(item, out error) is not { } one)
            {
                return null;
            }

            nodes.Add(Named(Dated(user, one with { Group = title.Group, Seasons = title.Seasons, EpisodeRange = title.EpisodeRange }, item.Id), title));
        }

        error = null;
        return nodes;
    }

    /// <summary>The name the admin gave a title, if any; otherwise the one it has.</summary>
    internal static PathNode Named(PathNode node, LocalFranchiseTitle title) =>
        string.IsNullOrWhiteSpace(title.Title) ? node : node with { Title = title.Title.Trim() };

    /// <summary>
    /// A show's entry is as old as its first season, so Arrow season 3 sits in 2014 rather than 2012,
    /// and release order puts it there. The whole show is as old as the show.
    /// </summary>
    private PathNode Dated(JellyfinUser user, PathNode node, Guid? itemId)
    {
        if (node.Type != NodeType.Tv || itemId is not { } id || _libraryManager.GetItemById(id) is not Series series)
        {
            return node;
        }

        var year = series.ProductionYear ?? series.PremiereDate?.Year;
        if (node.Seasons is { Count: > 0 } seasons)
        {
            var first = seasons.Min();
            var season = _libraryManager.GetItemList(new InternalItemsQuery(user)
            {
                AncestorIds = [series.Id],
                IncludeItemTypes = [BaseItemKind.Season],
                Recursive = true,
            }).OfType<Season>().FirstOrDefault(s => s.IndexNumber == first);
            year = season?.ProductionYear ?? season?.PremiereDate?.Year ?? year;
        }

        return year is int y and > 0 ? node with { Year = y } : node;
    }
}
