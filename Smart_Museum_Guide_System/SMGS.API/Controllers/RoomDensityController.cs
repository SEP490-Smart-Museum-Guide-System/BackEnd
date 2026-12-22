using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.AspNetCore.Mvc;
using SMGS.Domain.Constants;
using SMGS.Infrastructure.Services;

namespace SMGS.API.Controllers;

[Route("api/museums/{museumId:int}/density")]
public sealed class RoomDensityController(MuseumPresenceService service, IMemoryCache cache, TimeProvider clock) : ExperienceControllerBase
{
    private static string Key(int id) => $"density-demo:{id}";

    private DensitySimulation? Active(int id)
    {
        var demo = cache.Get<DensitySimulation>(Key(id));
        return demo?.Expires > clock.GetUtcNow() ? demo : null;
    }

    [HttpPut("simulation"), Authorize(Roles = RoleNames.Admin)]
    public async Task<IActionResult> Enable(int museumId, [FromBody] SimulationRequest request)
    {
        var simulation = await service.CreateSimulation(museumId, request);
        cache.Set(Key(museumId), simulation, TimeSpan.FromMinutes(10));
        return Result(new { simulation.Expires });
    }

    [HttpDelete("simulation"), Authorize(Roles = RoleNames.Admin)]
    public IActionResult Disable(int museumId)
    {
        cache.Remove(Key(museumId));
        return Result(true);
    }

    [HttpGet("closed-galleries"), Authorize(Roles = RoleNames.Visitor + "," + RoleNames.Admin)]
    public async Task<IActionResult> Closed(int museumId)
    {
        Response.Headers.CacheControl = "private, no-store";
        var closures = await service.ClosureTimes(museumId);
        return Result(new { closedGalleryIds = closures.Select(c => c.GalleryId), closures, now = clock.GetUtcNow() });
    }

    [HttpGet, Authorize(Roles = RoleNames.Visitor + "," + RoleNames.Admin)]
    public async Task<IActionResult> Read(int museumId, [FromQuery] bool routing = false, [FromQuery] int? visitId = null)
    {
        Response.Headers.CacheControl = "private, no-store";
        var demo = Active(museumId);
        var now = clock.GetUtcNow();
        if (Admin)
        {
            var real = await service.Density(museumId);
            return Result(new { rooms = real, defaults = await service.DefaultLimits(museumId),
                simulation = demo == null ? null : new { demo.Settings, demo.Expires, now,
                    rooms = real.Select(r => demo.Preview(r, now)) } });
        }
        var rooms = await service.Density(museumId, routing ? UserId : null, routing ? visitId : null);
        var closed = await service.ClosedGalleries(museumId);
        rooms.RemoveAll(r => closed.Contains(r.GalleryId));
        if (demo?.Visitor == UserId) rooms = rooms.Select(r => demo.Preview(r, now)).ToList();
        if (routing)
        {
            return Result(new { rooms = rooms.Select(r => new {
                r.GalleryId, r.Count, r.Limits.High, r.Level, r.ProjectedLevel, r.Incoming, r.Visited
            }) });
        }
        return Result(new { rooms = rooms.Select(r => new { r.GalleryId, r.Count, r.Level }) });
    }

    [HttpPost("intent/{galleryId:int}"), Authorize(Roles = RoleNames.Visitor)]
    public async Task<IActionResult> Start(int museumId, int galleryId, [FromQuery] bool suggested = false,
        [FromQuery] int? originalGalleryId = null)
    {
        var demo = Active(museumId);
        if (demo?.Visitor != UserId)
            return Result(new { token = await service.StartIntent(museumId, galleryId, UserId, suggested, originalGalleryId) });
        if ((await service.ClosedGalleries(museumId)).Contains(galleryId)) return Conflict();
        // Keep simulated routes out of other visitors' forecasts.
        var now = clock.GetUtcNow();
        var rooms = (await service.Density(museumId)).Select(r => demo.Preview(r, now)).ToList();
        var target = rooms.SingleOrDefault(r => r.GalleryId == galleryId);
        if (target == null) return BadRequest();
        var original = rooms.FirstOrDefault(r => r.GalleryId == originalGalleryId);
        var allowed = !suggested || target.ProjectedLevel is "low" or "medium" ||
            original != null && MuseumPresenceService.LessCrowded(original, target);
        return Result(new { token = allowed ? Guid.NewGuid() : (Guid?)null });
    }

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
