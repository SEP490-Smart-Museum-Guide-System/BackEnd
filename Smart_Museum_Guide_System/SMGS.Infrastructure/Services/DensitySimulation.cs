using Microsoft.EntityFrameworkCore;
using SMGS.Application.DTOs.Experience;
using SMGS.Domain.Constants;

namespace SMGS.Infrastructure.Services;

public record SimulationRequest(string Email, int GalleryId, string Scenario, int? Count);

public record DensitySimulation(Guid Visitor, SimulationRequest Settings, DateTimeOffset Started)
{
    public DateTimeOffset Expires => Started.AddMinutes(10);

    public RoomEstimate Preview(RoomEstimate room, DateTimeOffset now)
    {
        var age = now - Started;
        var high = room.Limits.High;
        var medium = room.Limits.Medium;
        int count = room.GalleryId % 2 == 0 ? medium : Math.Max(1, medium / 2);
        var incoming = 0;
        if (room.GalleryId == Settings.GalleryId && age.TotalMinutes < 2)
        {
            count = Settings.Count ?? (Settings.Scenario == "forecast"
                ? Math.Max(medium, high - 2)
                : (int)Math.Min(int.MaxValue, Math.Ceiling(high * 1.6)));
            if (Settings.Scenario == "forecast") incoming = Math.Max(0, high - count);
        }
        else if (Settings.Scenario == "allBusy" && age.TotalMinutes < 1)
            count = high == int.MaxValue ? high : high + 1;
        string Level(int n) => n == 0 ? "none" : n >= high ? "high" : n >= medium ? "medium" : "low";
        return room with { Count = count, Incoming = incoming, Level = Level(count), ProjectedLevel = Level(count + incoming) };
    }
}

public sealed partial class MuseumPresenceService
{
    public async Task<DensitySimulation> CreateSimulation(int museumId, SimulationRequest request)
    {
        await Museum(museumId);
        var room = (await Density(museumId)).SingleOrDefault(r => r.GalleryId == request.GalleryId)
            ?? throw new ExperienceException("Phòng không thuộc bảo tàng.", 400);
        if (request.Scenario is not ("busy" or "forecast" or "allBusy") ||
            request.Count is int n && (n < 1 || (request.Scenario == "forecast" ? n >= room.Limits.High : n < room.Limits.High)))
            throw new ExperienceException("Số khách không phù hợp với ngưỡng đông của phòng.", 400);
        var email = request.Email.Trim().ToUpperInvariant();
        var visitor = await (from u in db.Users
            join link in db.UserRoles on u.Id equals link.UserId
            join role in db.Roles on link.RoleId equals role.Id
            where u.NormalizedEmail == email && u.IsActive && role.Name == RoleNames.Visitor
            select (Guid?)u.Id).FirstOrDefaultAsync()
            ?? throw new ExperienceException("Không tìm thấy tài khoản Visitor đang hoạt động.", 400);
        return new(visitor, request, clock.GetUtcNow());
    }
}
