using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.Doomsday.Packs;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.Doomsday.Tests;

public sealed class PackUpdatesTests : IDisposable
{
    private const string Site = "https://example.test/site/";

    private static readonly IReadOnlyDictionary<string, string> Shipped = PackUpdates.HashResources(typeof(PackRegistry).Assembly);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "doomsday-updates-" + Guid.NewGuid().ToString("N"));

    /// <summary>The fake site: path → body.</summary>
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private PackUpdates Updates(IReadOnlyDictionary<string, string>? shipped = null) =>
        new(() => new HttpClient(new Fake(_files)), NullLogger.Instance, _dir, Site, shipped ?? Shipped);

    private static string ShippedText(string id)
    {
        using var stream = typeof(PackRegistry).Assembly.GetManifestResourceStream($"packs/{id}.json")!;
        return new StreamReader(stream).ReadToEnd();
    }

    /// <summary>Puts pack files on the fake site with an index listing them.</summary>
    private void Publish(params (string Id, string Json)[] packs)
    {
        var index = new JsonArray();
        foreach (var (id, json) in packs)
        {
            var data = Encoding.UTF8.GetBytes(json);
            _files[$"packs/{id}.json"] = data;
            index.Add(new JsonObject { ["id"] = id, ["name"] = id, ["sha256"] = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(), ["file"] = $"{id}.json" });
        }

        _files["packs/index.json"] = Encoding.UTF8.GetBytes(new JsonObject { ["packs"] = index }.ToJsonString());
    }

    private static string Renamed(string id, string name)
    {
        var pack = JsonNode.Parse(ShippedText(id))!.AsObject();
        pack["name"] = name;
        return pack.ToJsonString();
    }

    private static string NewPack(string emblem = "mask") => """
        {"id":"dragon-ball","name":"Dragon Ball","version":1,"theme":{"accent":"#f5a623","emblem":"EMBLEM"},
         "nodes":[{"key":"db","tmdb":12609,"type":"tv","title":"Dragon Ball","year":1986}],
         "routes":{"release":{"name":"Release order","keys":["db"]}}}
        """.Replace("EMBLEM", emblem, StringComparison.Ordinal);

    [Fact]
    public async Task OnlyPacksThatChangedAreFetched()
    {
        Publish(("mcu", ShippedText("mcu")), ("starwars", Renamed("starwars", "Star Wars (fixed)")), ("dragon-ball", NewPack()));
        var updates = Updates();

        var result = await updates.CheckAsync(CancellationToken.None);

        Assert.Equal(["Dragon Ball"], result.Added);
        Assert.Equal(["Star Wars (fixed)"], result.Updated);
        Assert.Empty(result.Failed);

        var registry = new PackRegistry(typeof(PackRegistry).Assembly, null, updates);
        Assert.Equal("Star Wars (fixed)", registry.Get("starwars")!.Name);
        Assert.Equal("Dragon Ball", registry.Get("dragon-ball")!.Name);
        Assert.Single(registry.All, p => p.Id == "starwars");
        Assert.Equal("Marvel Cinematic Universe", registry.Get("mcu")!.Name);

        // Nothing changed since, so a second check fetches nothing.
        var again = await Updates().CheckAsync(CancellationToken.None);
        Assert.Empty(again.Added.Concat(again.Updated));
    }

    [Fact]
    public async Task AFileThatDoesntMatchItsHashIsRefused()
    {
        Publish(("dragon-ball", NewPack()));
        _files["packs/dragon-ball.json"] = Encoding.UTF8.GetBytes(NewPack().Replace("Dragon Ball", "Tampered", StringComparison.Ordinal));

        var result = await Updates().CheckAsync(CancellationToken.None);

        Assert.Equal(["dragon-ball"], result.Failed);
        Assert.Empty(Updates().All);
    }

    [Fact]
    public async Task AnInvalidPackIsRefused()
    {
        Publish(("dragon-ball", NewPack().Replace("\"keys\":[\"db\"]", "\"keys\":[\"nope\"]", StringComparison.Ordinal)));

        var result = await Updates().CheckAsync(CancellationToken.None);

        Assert.Single(result.Failed);
        Assert.Empty(Updates().All);
    }

    [Fact]
    public async Task AnUnknownEmblemFallsBackToTheMask()
    {
        Publish(("dragon-ball", NewPack(emblem: "not-an-emblem")));

        await Updates().CheckAsync(CancellationToken.None);

        Assert.Equal(PackTheme.DefaultEmblem, Updates().All["dragon-ball"].Theme!.Emblem);
    }

    [Fact]
    public async Task APluginUpdateDropsTheDownload()
    {
        Publish(("starwars", Renamed("starwars", "Star Wars (fixed)")));
        await Updates().CheckAsync(CancellationToken.None);
        Assert.True(Updates().All.ContainsKey("starwars"));

        // The next release ships its own, different, copy of the pack.
        var newer = new Dictionary<string, string>(Shipped) { ["starwars"] = new string('0', 64) };
        Assert.False(Updates(newer).All.ContainsKey("starwars"));
        Assert.False(File.Exists(Path.Combine(_dir, "starwars.json")));
    }

    [Fact]
    public async Task ASiteBackToTheShippedCopyDropsTheDownload()
    {
        Publish(("starwars", Renamed("starwars", "Star Wars (fixed)")));
        await Updates().CheckAsync(CancellationToken.None);

        Publish(("starwars", ShippedText("starwars")));
        await Updates().CheckAsync(CancellationToken.None);

        Assert.Empty(Updates().All);
    }

    [Fact]
    public async Task LocalIdsAndOddFileNamesAreIgnored()
    {
        Publish(("dragon-ball", NewPack()));
        var index = JsonNode.Parse(_files["packs/index.json"])!;
        index["packs"]!.AsArray().Add(new JsonObject { ["id"] = "local-x", ["sha256"] = new string('a', 64), ["file"] = "local-x.json" });
        index["packs"]!.AsArray().Add(new JsonObject { ["id"] = "evil", ["sha256"] = new string('a', 64), ["file"] = "../../etc/passwd" });
        _files["packs/index.json"] = Encoding.UTF8.GetBytes(index.ToJsonString());

        var result = await Updates().CheckAsync(CancellationToken.None);

        Assert.Equal(["Dragon Ball"], result.Added);
        Assert.Empty(result.Failed);
    }

    private sealed class Fake(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsoluteUri[Site.Length..];
            return Task.FromResult(files.TryGetValue(path, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
