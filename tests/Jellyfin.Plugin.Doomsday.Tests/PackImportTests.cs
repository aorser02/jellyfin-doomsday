using System.Text;
using Jellyfin.Plugin.Doomsday.Packs;
using Jellyfin.Plugin.Doomsday.Paths;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jellyfin.Plugin.Doomsday.Tests;

public sealed class PackImportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "doomsday-import-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    private static byte[] Shipped(string id)
    {
        using var stream = typeof(PackRegistry).Assembly.GetManifestResourceStream($"packs/{id}.json")!;
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    [Fact]
    public void ACuratedPackFileImports()
    {
        var read = LocalFranchises.ReadImport(Shipped("starwars"), out var error);
        Assert.Null(error);

        var pack = LocalPackBuilder.Copy(read!, "local-star-wars", read!.Name, out error);
        Assert.Null(error);
        Assert.Equal(["chronological", "machete", "release"], pack!.Routes.Keys.Order());
    }

    [Fact]
    public void AnExportedFranchiseImportsOnAnotherServer()
    {
        var built = LocalPackBuilder.Build("local-alien", 3, new LocalPackDraft("Alien", null, "#4a9a6a", "skull-crack"),
            [new PathNode { Key = "x", Tmdb = 348, Type = NodeType.Movie, Title = "Alien", Year = 1979 }], out _)!;
        var file = Encoding.UTF8.GetBytes(PackExport.ToJson(built));

        var read = LocalFranchises.ReadImport(file, out var error);

        Assert.Null(error);
        Assert.Equal("Alien", read!.Name);
        Assert.Equal("skull-crack", read.Theme!.Emblem);
        Assert.NotNull(LocalPackBuilder.Copy(read, "local-alien-2", read.Name, out error));
        Assert.Null(error);
    }

    [Fact]
    public void AnEmblemThisServerLacksBecomesTheMask()
    {
        var file = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Shipped("rocky")).Replace("\"emblem\": \"", "\"emblem\": \"zz-", StringComparison.Ordinal));
        Assert.Equal(PackTheme.DefaultEmblem, LocalFranchises.ReadImport(file, out _)!.Theme!.Emblem);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"id\":\"x\",\"name\":\"X\",\"version\":1,\"nodes\":[],\"routes\":{}}")]
    public void RefusesWhatIsntAPack(string text)
    {
        Assert.Null(LocalFranchises.ReadImport(Encoding.UTF8.GetBytes(text), out var error));
        Assert.StartsWith("That isn't a pack file", error, StringComparison.Ordinal);
    }

    [Fact]
    public void WhereAFranchiseCameFromIsKept()
    {
        var file = Path.Combine(_dir, "local-franchises.json");
        var pack = LocalPacksTests.Pack() with { Source = new PackSource("https://example.test/alien.json", new string('a', 64)) };
        new LocalPacks(NullLogger<LocalPacks>.Instance, file).Set(pack);

        var read = new LocalPacks(NullLogger<LocalPacks>.Instance, file).Get("local-alien")!;
        Assert.Equal("https://example.test/alien.json", read.Source!.Url);
        Assert.Null(PackExport.ToCurated(read).Source);
    }
}
