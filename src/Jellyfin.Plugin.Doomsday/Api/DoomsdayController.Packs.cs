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
    /// <summary>Fetches new and changed curated packs from the project's site.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>What was added, updated or failed.</returns>
    [HttpPost("api/admin/packs/check")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [Produces(MediaTypeNames.Application.Json)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<ActionResult<PackUpdateResult>> CheckForPacks(CancellationToken ct)
    {
        try
        {
            return await _updates.CheckAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or System.Text.Json.JsonException or TaskCanceledException)
        {
            return StatusCode(StatusCodes.Status502BadGateway, "Couldn't reach the pack list. Try again later.");
        }
    }
}
