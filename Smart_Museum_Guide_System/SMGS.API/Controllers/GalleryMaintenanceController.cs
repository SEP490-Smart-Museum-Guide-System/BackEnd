using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SMGS.Domain.Constants;
using SMGS.Infrastructure.Services;

namespace SMGS.API.Controllers;

[Route("api/museums/{museumId:int}/gallery-maintenance")]
[Authorize(Roles = RoleNames.MuseumStaff + "," + RoleNames.Admin)]
public sealed class GalleryMaintenanceController(GalleryMaintenance service) : ExperienceControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Read(int museumId)
    {
        Response.Headers.CacheControl = "private, no-store";
        return Result(await service.ReadForManager(museumId, UserId, Admin));
    }

    [HttpPost("{galleryId:int}")]
    public async Task<IActionResult> Close(int museumId, int galleryId, [FromBody] CloseGallery request)
    {
        await service.Change(museumId, galleryId, UserId, Admin, request);
        return await Read(museumId);
    }

    [HttpPut("{galleryId:int}/expected-end")]
    public async Task<IActionResult> Extend(int museumId, int galleryId, [FromBody] ExtendGallery request)
    {
        await service.Extend(museumId, galleryId, UserId, Admin, request);
        return await Read(museumId);
    }

    [HttpDelete("{galleryId:int}")]
    public async Task<IActionResult> Reopen(int museumId, int galleryId)
    {
        await service.Change(museumId, galleryId, UserId, Admin, null);
        return await Read(museumId);
    }
}
