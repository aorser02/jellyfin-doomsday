using System.Net.Mime;
using Jellyfin.Plugin.Doomsday.Packs;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Doomsday.Api;

/// <summary>Keeping the packs current without a plugin update.</summary>
public partial class DoomsdayController
{
    /// <summary>
    /// Fetches new and changed curated packs from the project's site, and fetches franchises imported
    /// from a link again, replacing any whose link now has something different.
    /// </summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>What was added, updated or failed.</returns>
    [HttpPost("api/admin/packs/check")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<ActionResult<PackUpdateResult>> CheckForPacks(CancellationToken ct)
    {
        if (CurrentUser() is not { } user)
        {
            return Unauthorized();
        }

        PackUpdateResult curated;
        try
        {
            curated = await _updates.CheckAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or System.Text.Json.JsonException or TaskCanceledException)
        {
            return StatusCode(StatusCodes.Status502BadGateway, "Couldn't reach the pack list. Try again later.");
        }

        var updated = curated.Updated.ToList();
        var failed = curated.Failed.ToList();
        foreach (var pack in _packs.All.Where(p => p.Source?.Url is not null).ToList())
        {
            try
            {
                var data = await _updates.FetchAsync(pack.Source!.Url!, ct).ConfigureAwait(false);
                var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));
                if (string.Equals(sha, pack.Source.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (_local.Import(user, data, pack.Source.Url, out _) is { } fresh)
                {
                    updated.Add(fresh.Name);
                }
                else
                {
                    failed.Add(pack.Name);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or TaskCanceledException)
            {
                failed.Add(pack.Name);
            }
        }

        return new PackUpdateResult(curated.Added, updated, failed);
    }

    /// <summary>Imports a pack file from a link or as uploaded text, as a franchise built on this server.</summary>
    /// <param name="request">A link, or the file's text.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The franchise's id.</returns>
    [HttpPost("api/admin/packs/import")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<LocalFranchiseSaved>> ImportPack([FromBody] PackImportRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (CurrentUser() is not { } user)
        {
            return Unauthorized();
        }

        var url = string.IsNullOrWhiteSpace(request.Url) ? null : request.Url.Trim();
        byte[] data;
        if (url is not null)
        {
            try
            {
                data = await _updates.FetchAsync(url, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or TaskCanceledException)
            {
                return BadRequest($"Couldn't fetch that link: {ex.Message}");
            }
        }
        else if (!string.IsNullOrWhiteSpace(request.Json) && request.Json.Length <= PackUpdates.MaxPackBytes)
        {
            data = System.Text.Encoding.UTF8.GetBytes(request.Json);
        }
        else
        {
            return BadRequest("Give a link to a pack file, or the file itself.");
        }

        var pack = _local.Import(user, data, url, out var error);
        return pack is null ? BadRequest(error) : new LocalFranchiseSaved(pack.Id);
    }
}
