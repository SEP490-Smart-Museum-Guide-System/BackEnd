using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SMGS.Domain.Constants;
using SMGS.Infrastructure.Services;

namespace SMGS.API.Controllers;

[Route("api/museums/{museumId:int}/density")]
public sealed class RoomDensityController(MuseumPresenceService service) : ExperienceControllerBase
{
    [HttpGet, Authorize(Roles = RoleNames.Visitor + "," + RoleNames.Admin)]
    public async Task<IActionResult> Read(int museumId, [FromQuery] bool routing = false, [FromQuery] int? visitId = null)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (routing && !Admin)
        {
            var estimates = await service.Density(museumId, UserId, visitId);
            return Result(new { rooms = estimates.Select(r => new {
                r.GalleryId, r.Count, r.Limits.High, r.Level, r.ProjectedLevel, r.Incoming, r.Visited
            }) });
        }
        var rooms = await service.Density(museumId);
        if (Admin) return Result(new { rooms, defaults = await service.DefaultLimits(museumId) });
        return Result(new { rooms = rooms.Select(r => new { r.GalleryId, r.Count, r.Level }) });
    }

    [HttpPost("intent/{galleryId:int}"), Authorize(Roles = RoleNames.Visitor)]
    public async Task<IActionResult> Start(int museumId, int galleryId, [FromQuery] bool suggested = false,
        [FromQuery] int? originalGalleryId = null)
        => Result(new { token = await service.StartIntent(museumId, galleryId, UserId, suggested, originalGalleryId) });

    [HttpDelete("intent/{token:guid}"), Authorize(Roles = RoleNames.Visitor)]
    public async Task<IActionResult> End(int museumId, Guid token)
        => Result(await service.EndIntent(museumId, UserId, token));

    [HttpPut("limits/{galleryId:int?}"), Authorize(Roles = RoleNames.Admin)]
    public async Task<IActionResult> Save(int museumId, int? galleryId, [FromBody] DensityLimits limits)
        => Result(await service.SetLimits(museumId, galleryId, limits));

    [HttpDelete("limits/{galleryId:int}"), Authorize(Roles = RoleNames.Admin)]
    public async Task<IActionResult> Reset(int museumId, int galleryId)
        => Result(await service.SetLimits(museumId, galleryId, null));

    [HttpPost("confirm/{mapId:int}/{galleryId:int}"), Authorize(Roles = RoleNames.Visitor)]
    public async Task<IActionResult> Confirm(int museumId, int mapId, int galleryId)
        => Result(await service.ConfirmRoom(museumId, mapId, galleryId, UserId));
}
