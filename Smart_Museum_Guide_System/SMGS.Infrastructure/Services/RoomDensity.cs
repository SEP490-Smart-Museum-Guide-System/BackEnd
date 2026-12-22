using Microsoft.EntityFrameworkCore;
using SMGS.Application.DTOs.Experience;
using SMGS.Domain.Entities;
using SMGS.Domain.Constants;

namespace SMGS.Infrastructure.Services;

public record DensityLimits(int Medium, int High);
public record RoomEstimate(int GalleryId, int Count, string Level, DensityLimits Limits, bool Custom,
    int Incoming, string ProjectedLevel, bool Visited);

public sealed partial class MuseumPresenceService
{
    public Task<List<int>> ClosedGalleries(int museumId) => GalleryMaintenance.Closed(db, museumId);

    public Task<List<PublicClosure>> ClosureTimes(int museumId) =>
        db.Database.SqlQuery<PublicClosure>($"""
            SELECT c.gallery_id AS "GalleryId", g."Name" AS "Name", c.expected_end AS "ExpectedEnd"
            FROM gallery_maintenance c JOIN galleries g ON g."Id" = c.gallery_id
            WHERE c.museum_id = {museumId} ORDER BY c.gallery_id
            """).ToListAsync();

    private IQueryable<int> Rooms(int museumId) =>
        from g in db.Galleries join f in db.Floors on g.FloorId equals f.Id
        join b in db.Buildings on f.BuildingId equals b.Id
        where b.MuseumId == museumId select g.Id;

    public async Task<bool> ConfirmRoom(int museumId, int mapId, int galleryId, Guid user)
    {
        await Museum(museumId);
        var map = await Map(museumId, mapId);
        if (map.ClosedGalleryIds.Contains(galleryId)) throw new ExperienceException("Phòng đang bảo trì.", 409);
        if (map.RoomZones?.Any(z => z.GalleryId == galleryId) != true ||
            !await Rooms(museumId).ContainsAsync(galleryId))
            throw new ExperienceException("Phòng chưa có trên sơ đồ.", 400);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO room_confirmations (user_id,museum_id,gallery_id,observed_at)
            VALUES ({user},{museumId},{galleryId},{Now})
            ON CONFLICT (user_id) DO UPDATE SET museum_id=excluded.museum_id,
                gallery_id=excluded.gallery_id, observed_at=excluded.observed_at
            WHERE room_confirmations.observed_at <= excluded.observed_at
            """);
        return true;
    }

    public async Task<bool> SetLimits(int museumId, int? galleryId, DensityLimits? limits)
    {
        if (!await db.Museums.AnyAsync(m => m.Id == museumId) ||
            galleryId is int id && !await Rooms(museumId).ContainsAsync(id))
            throw new ExperienceException("Phòng hoặc bảo tàng không hợp lệ.", 400);
        if (limits == null)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                DELETE FROM room_density_limits WHERE museum_id={museumId} AND gallery_id={galleryId}
                """);
            return true;
        }
        if (limits.Medium < 1 || limits.High <= limits.Medium)
            throw new ExperienceException("Ngưỡng vừa phải dương và nhỏ hơn ngưỡng đông.", 400);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO room_density_limits (museum_id,gallery_id,medium,high)
            VALUES ({museumId},{galleryId},{limits.Medium},{limits.High})
            ON CONFLICT (museum_id,gallery_id) DO UPDATE SET medium=excluded.medium, high=excluded.high
            """);
        return true;
    }

    private sealed record Rule(int? GalleryId, int Medium, int High);
    private sealed record Observation(Guid UserId, DateTime At, int? GalleryId, int? MapId, int? Revision, Guid? MarkerId);

    private async Task<Dictionary<int,DensityLimits>> Rules(int museumId) =>
        await db.Database.SqlQuery<Rule>($"""
            SELECT gallery_id AS "GalleryId", medium AS "Medium", high AS "High"
            FROM room_density_limits WHERE museum_id={museumId}
            """).ToDictionaryAsync(r => r.GalleryId ?? 0, r => new DensityLimits(r.Medium,r.High));

    public async Task<DensityLimits> DefaultLimits(int museumId) =>
        (await Rules(museumId)).GetValueOrDefault(0, new DensityLimits(6,11));

    private static double Weight(TimeSpan age) => age.TotalMinutes switch
    {
        < 5 => 1,
        < 7 => 0.75,
        < 9 => 0.5,
        < 10 => 0.25,
        _ => 0
    };

    public static bool LessCrowded(RoomEstimate original, RoomEstimate alternative) =>
        original.ProjectedLevel == "high" && alternative.ProjectedLevel == "high" &&
        ((decimal)original.Count + original.Incoming) / original.Limits.High -
        ((decimal)alternative.Count + alternative.Incoming) / alternative.Limits.High >= 0.20m;

    public async Task<Guid?> StartIntent(int museumId, int galleryId, Guid user, bool suggested, int? originalGalleryId = null)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        // Recheck simultaneous choices against the last committed route.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(71402, {museumId})");
        if (!await Rooms(museumId).ContainsAsync(galleryId))
            throw new ExperienceException("Phòng không thuộc bảo tàng.", 400);
        if ((await GalleryMaintenance.Closed(db, museumId)).Contains(galleryId))
            throw new ExperienceException("Phòng đang bảo trì.", 409);
        if (suggested)
        {
            var rooms = await Density(museumId, user);
            var destination = rooms.Single(r => r.GalleryId == galleryId);
            var original = rooms.FirstOrDefault(r => r.GalleryId == originalGalleryId);
            if (destination.ProjectedLevel is not ("low" or "medium") &&
                (original == null || !LessCrowded(original, destination))) return null;
        }
        var token = Guid.NewGuid();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO room_intents(user_id,museum_id,gallery_id,token,started_at)
            VALUES ({user},{museumId},{galleryId},{token},{Now})
            ON CONFLICT (user_id) DO UPDATE SET museum_id=excluded.museum_id,
                gallery_id=excluded.gallery_id, token=excluded.token, started_at=excluded.started_at
            """);
        await transaction.CommitAsync();
        return token;
    }

    public Task<int> EndIntent(int museumId, Guid user, Guid token) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM room_intents WHERE museum_id={museumId} AND user_id={user} AND token={token}
            """);

    private sealed record IncomingRoom(Guid UserId, int GalleryId, DateTime StartedAt);

    public async Task<List<RoomEstimate>> Density(int museumId, Guid? viewer = null, int? visitId = null)
    {
        var now = Now;
        var since = now.AddMinutes(-10);
        var latest = await db.Database.SqlQuery<Observation>($"""
            SELECT DISTINCT ON ("UserId") "UserId","At","GalleryId","MapId","Revision","MarkerId"
            FROM (
                SELECT r."UserId", r."RecognizedAt" AS "At", a."GalleryId", NULL::int AS "MapId",
                       NULL::int AS "Revision", NULL::uuid AS "MarkerId", 1 AS priority, r."Id" AS seq
                FROM recognition_history r JOIN artifacts a ON a."Id"=r."ArtifactId"
                WHERE a."MuseumId"={museumId} AND r."ConfirmedQrScan" AND r."IsSuccess"
                  AND r."RecognizedAt">{since} AND r."RecognizedAt"<={now}
                UNION ALL
                SELECT "UserId","ObservedAt",NULL,"MapId","MapRevision","MarkerId",2,"Id"
                FROM museum_presence WHERE "MuseumId"={museumId} AND "ObservedAt">{since} AND "ObservedAt"<={now}
                UNION ALL
                SELECT user_id,observed_at,gallery_id,NULL,NULL,NULL,3,0 FROM room_confirmations
                WHERE museum_id={museumId} AND observed_at>{since} AND observed_at<={now}
            ) signals ORDER BY "UserId","At" DESC,priority DESC,seq DESC
            """).ToListAsync();
        var weights = new Dictionary<int, double>();
        var occupied = new Dictionary<Guid,int>();
        foreach (var group in latest.GroupBy(x => x.MapId))
        {
            var map = group.Key is int id && await db.IndoorMaps.AnyAsync(m => m.Id == id && m.MuseumId == museumId && m.PublishedJson != null)
                ? await Map(museumId,id) : null;
            foreach (var signal in group)
            {
                var room = signal.GalleryId;
                if (map != null && map.Revision == signal.Revision)
                    room = map.Markers.FirstOrDefault(m => m.Id == signal.MarkerId && m.IsActive)?.GalleryId;
                if (room is int key) {
                    occupied[signal.UserId] = key;
                    weights[key] = weights.GetValueOrDefault(key) + Weight(now - signal.At);
                }
            }
        }
        var incoming = new Dictionary<int,int>();
        var visited = new HashSet<int>();
        if (viewer is Guid user)
        {
            if (visitId is int visit)
            {
                await CheckVisit(user, museumId, visit);
                visited = (await (from item in db.Set<VisitItem>()
                    join a in db.Artifacts on item.ArtifactId equals a.Id
                    where item.VisitId == visit && item.Status == VisitItemStatuses.Visited && a.MuseumId == museumId && a.GalleryId != null
                    select a.GalleryId!.Value).ToListAsync()).ToHashSet();
            }
            var active = await db.Database.SqlQuery<IncomingRoom>($"""
                SELECT user_id AS "UserId", gallery_id AS "GalleryId", started_at AS "StartedAt"
                FROM room_intents WHERE museum_id={museumId} AND user_id<>{user}
                  AND started_at>{now - LocationLifetime}
                """).ToListAsync();
            var observed = latest.ToDictionary(o => o.UserId, o => o.At);
            foreach (var intent in active)
            {
                if (occupied.GetValueOrDefault(intent.UserId) == intent.GalleryId ||
                    observed.GetValueOrDefault(intent.UserId) > intent.StartedAt) continue;
                incoming[intent.GalleryId] = incoming.GetValueOrDefault(intent.GalleryId) + 1;
            }
        }
        var rules = await Rules(museumId);
        var defaults = rules.GetValueOrDefault(0, new DensityLimits(6,11));
        return (await Rooms(museumId).ToListAsync()).Select(id => {
            var limits = rules.GetValueOrDefault(id, defaults);
            var count = (int)Math.Round(weights.GetValueOrDefault(id), MidpointRounding.AwayFromZero);
            var level = count == 0 ? "none" : count >= limits.High ? "high" : count >= limits.Medium ? "medium" : "low";
            var pending = incoming.GetValueOrDefault(id);
            var projected = count == 0 ? "none" : count + pending >= limits.High ? "high"
                : count + pending >= limits.Medium ? "medium" : "low";
            return new RoomEstimate(id, count, level, limits, rules.ContainsKey(id),
                pending, projected, visited.Contains(id));
        }).ToList();
    }
}
