using Jellyfin.Plugin.Doomsday.Paths;

namespace Jellyfin.Plugin.Doomsday.Api;

/// <summary>A franchise an admin is saving.</summary>
/// <param name="Name">Full name.</param>
/// <param name="ShortName">Label for tabs and buttons; blank means the name.</param>
/// <param name="Accent">Accent colour, "#rrggbb".</param>
/// <param name="Emblem">Emblem name; blank means Doomsday's mask.</param>
/// <param name="Titles">Titles in order.</param>
public sealed record LocalFranchiseRequest(string? Name, string? ShortName, string? Accent, string? Emblem, IReadOnlyList<LocalFranchiseTitle>? Titles);

/// <summary>A saved franchise.</summary>
/// <param name="Id">Its pack id.</param>
public sealed record LocalFranchiseSaved(string Id);

/// <summary>An uploaded icon.</summary>
/// <param name="Name">Its emblem name, e.g. "upload-0123456789abcdef".</param>
public sealed record EmblemUploaded(string Name);

/// <summary>A pack file to import.</summary>
/// <param name="Url">A link to the file.</param>
/// <param name="Json">Or the file's text, when it's uploaded.</param>
public sealed record PackImportRequest(string? Url, string? Json);
