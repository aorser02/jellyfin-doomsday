using Jellyfin.Plugin.Doomsday.Packs;
using Jellyfin.Plugin.Doomsday.Paths;

namespace Jellyfin.Plugin.Doomsday.Tests;

public sealed class RemoteTitleTests
{
    [Fact]
    public void AMovieFromTmdbIsKeyedLikeALibraryOne()
    {
        var node = LocalFranchises.FromRemote(new RemoteTitle("movie", 603, " The Matrix ", 1999, "tt0133093"), out var error);
        Assert.Null(error);
        Assert.Equal("movie-603", node!.Key);
        Assert.Equal(NodeType.Movie, node.Type);
        Assert.Equal("The Matrix", node.Title);
        Assert.Equal(1999, node.Year);
        Assert.Equal("tt0133093", node.Imdb);
    }

    [Fact]
    public void AShowFromTmdbDropsABadImdbId()
    {
        var node = LocalFranchises.FromRemote(new RemoteTitle("tv", 72710, "Stargate Universe", 2009, "nm123"), out _);
        Assert.Equal("tv-72710", node!.Key);
        Assert.Null(node.Imdb);
    }

    [Theory]
    [InlineData("film", 603, "The Matrix", 1999)]
    [InlineData("movie", 0, "The Matrix", 1999)]
    [InlineData("movie", 603, " ", 1999)]
    [InlineData("movie", 603, "The Matrix", 0)]
    public void RefusesTitlesMissingWhatTheMapNeeds(string type, int tmdb, string title, int year)
    {
        Assert.Null(LocalFranchises.FromRemote(new RemoteTitle(type, tmdb, title, year), out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void ATitleCanBeGivenItsOwnName()
    {
        var show = new PathNode { Key = "tv-121-s7", Tmdb = 121, Type = NodeType.Tv, Seasons = [7], Title = "Doctor Who", Year = 1970 };

        Assert.Equal("Spearhead from Space", LocalFranchises.Named(show, new LocalFranchiseTitle(null, show.Key, Title: "  Spearhead from Space ")).Title);
        Assert.Equal("Doctor Who", LocalFranchises.Named(show, new LocalFranchiseTitle(null, show.Key, Title: " ")).Title);
        Assert.Equal("Doctor Who", LocalFranchises.Named(show, new LocalFranchiseTitle(null, show.Key)).Title);
    }

    [Fact]
    public void ANameTooLongIsRefused()
    {
        var node = new PathNode { Key = "movie-348", Tmdb = 348, Type = NodeType.Movie, Title = new string('A', LocalPackBuilder.MaxTitleLength + 1), Year = 1979 };
        Assert.Null(LocalPackBuilder.Build("local-alien", 1, new LocalPackDraft("Alien", null, "#4a9a6a", null), [node], out var error));
        Assert.StartsWith("Keep title names to 120 characters", error, StringComparison.Ordinal);
    }
}
