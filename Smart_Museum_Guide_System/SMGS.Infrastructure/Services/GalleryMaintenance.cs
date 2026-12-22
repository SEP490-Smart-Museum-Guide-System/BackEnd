using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SMGS.Application.DTOs.Experience;
using SMGS.Application.Interfaces;
using SMGS.Domain.Constants;
using SMGS.Domain.Entities;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Services;

public record CloseGallery(string Mode, string Reason, bool Confirmed, DateTimeOffset? ExpectedEnd = null);
public record ExtendGallery(DateTimeOffset StartedAt, DateTimeOffset ExpectedEnd);
public record Closure(int GalleryId, bool Emergency, string Reason, DateTime StartedAt, DateTime? ExpectedEnd);
public record PublicClosure(int GalleryId, string Name, DateTime? ExpectedEnd);
public record GalleryStatus(string? OpeningHours, bool? OpenNow, List<Closure> Closures);

public class GalleryMaintenance(ApplicationDbContext db, TimeProvider clock, INotificationPublisher? notifications = null)
{
    private static readonly string[] Days = ["thứ hai", "thứ ba", "thứ tư", "thứ năm", "thứ sáu", "thứ bảy", "chủ nhật"];
    private static int Day(string value)
    {
        var name = value.Trim().ToLowerInvariant();
        return name.Length == 5 && name.StartsWith("thứ ") && name[4] is >= '2' and <= '7'
            ? name[4] - '2' : Array.IndexOf(Days, name);
    }

    // Same format as the museum editor. Unknown hours never authorize routine closure.
    public static bool? Open(string? hours, DateTimeOffset instant)
    {
        var match = Regex.Match(hours?.Trim() ?? "", @"^(\d{2}:\d{2})\s*[-–]\s*(\d{2}:\d{2})(?:\s*\(([^)]+)\))?$");
        if (!match.Success ||
            !TimeOnly.TryParseExact(match.Groups[1].Value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
            !TimeOnly.TryParseExact(match.Groups[2].Value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) ||
            start >= end) return null;
        var local = instant.ToOffset(TimeSpan.FromHours(7));
        var today = ((int)local.DayOfWeek + 6) % 7;
        if (match.Groups[3].Success)
        {
            var value = match.Groups[3].Value;
            var range = value.Split('-', '–');
            if (range.Length > 1)
            {
                if (range.Length != 2 || Day(range[0]) < 0 || Day(range[1]) < Day(range[0])) return null;
                if (today < Day(range[0]) || today > Day(range[1])) return false;
            }
            else
            {
                var days = value.Split(',').Select(Day).ToArray();
                if (days.Contains(-1)) return null;
                if (!days.Contains(today)) return false;
            }
        }
        return TimeOnly.FromDateTime(local.DateTime).IsBetween(start, end);
    }

    public static Task<List<int>> Closed(ApplicationDbContext db, int museumId) =>
        db.Database.SqlQuery<int>($"SELECT gallery_id AS \"Value\" FROM gallery_maintenance WHERE museum_id={museumId}").ToListAsync();

    public async Task<GalleryStatus> ReadForManager(int museumId, Guid actor, bool admin)
    {
        if (!admin && !await db.StaffAssignments.AnyAsync(a => a.MuseumId == museumId && a.UserId == actor && a.ArtifactId == null))
            throw new ExperienceException("Bạn không được phân công tại bảo tàng này.", 403);
        return await Read(museumId);
    }

    public async Task<GalleryStatus> Read(int museumId)
    {
        var museum = await db.Museums.AsNoTracking().SingleOrDefaultAsync(m => m.Id == museumId)
            ?? throw new ExperienceException("Không tìm thấy bảo tàng.", 404);
        var closed = await db.Database.SqlQuery<Closure>($"""
            SELECT gallery_id AS "GalleryId", emergency AS "Emergency", reason AS "Reason", started_at AS "StartedAt", expected_end AS "ExpectedEnd"
            FROM gallery_maintenance WHERE museum_id={museumId}
            """).ToListAsync();
        return new(museum.OpeningHours, Open(museum.OpeningHours, clock.GetUtcNow()), closed);
    }

    private async Task CheckPermission(int museumId, int galleryId, Guid actor, bool admin)
    {
        if (!admin && !await db.StaffAssignments.AnyAsync(a => a.MuseumId == museumId && a.UserId == actor &&
                a.ArtifactId == null && (a.GalleryId == null || a.GalleryId == galleryId)))
            throw new ExperienceException("Bạn không được phân công quản lý phòng này.", 403);
    }

    public async Task Extend(int museumId, int galleryId, Guid actor, bool admin, ExtendGallery request)
    {
        await CheckPermission(museumId, galleryId, actor, admin);
        var end = request.ExpectedEnd.UtcDateTime;
        if (end <= clock.GetUtcNow().UtcDateTime)
            throw new ExperienceException("Thời gian hoàn thành dự kiến phải ở tương lai.");
        var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE gallery_maintenance SET expected_end={end}
            WHERE museum_id={museumId} AND gallery_id={galleryId} AND started_at={request.StartedAt.UtcDateTime}
                AND (expected_end IS NULL OR expected_end < {end})
            """);
        if (changed != 1)
            throw new ExperienceException("Chọn thời gian muộn hơn dự kiến hiện tại và kiểm tra lại phiên bảo trì.", 409);
    }

    public async Task Change(int museumId, int galleryId, Guid actor, bool admin, CloseGallery? request)
    {
        await CheckPermission(museumId, galleryId, actor, admin);
        await using var tx = await db.Database.BeginTransactionAsync();
        var museum = await db.Museums.FromSqlInterpolated($"SELECT * FROM museums WHERE \"Id\"={museumId} FOR UPDATE")
            .AsNoTracking().SingleOrDefaultAsync() ?? throw new ExperienceException("Không tìm thấy bảo tàng.", 404);
        var name = await (from g in db.Galleries join f in db.Floors on g.FloorId equals f.Id
                          join b in db.Buildings on f.BuildingId equals b.Id
                          where b.MuseumId == museumId && g.Id == galleryId select g.Name).SingleOrDefaultAsync()
            ?? throw new ExperienceException("Phòng không thuộc bảo tàng.", 404);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(71402, {museumId})");
        var closed = (await Closed(db, museumId)).Contains(galleryId);
        if (closed == (request != null)) throw new ExperienceException(closed ? "Phòng đã đóng." : "Phòng đã mở.", 409);
        var now = clock.GetUtcNow();
        if (request != null)
        {
            if (request.ExpectedEnd <= now)
                throw new ExperienceException("Thời gian hoàn thành dự kiến phải ở tương lai.");
            var emergency = request.Mode == "emergency";
            var reason = request.Reason?.Trim();
            if (!request.Confirmed || request.Mode is not ("emergency" or "routine") || string.IsNullOrEmpty(reason) || reason.Length > 300)
                throw new ExperienceException("Chọn chế độ, nhập lý do và xác nhận đóng phòng.");
            if (!emergency && Open(museum.OpeningHours, now) != false)
                throw new ExperienceException("Chỉ bắt đầu bảo trì thường ngoài giờ đón khách. Hãy kiểm tra giờ hoạt động.", 409);
            var ids = await db.Artifacts.Where(a => a.MuseumId == museumId && a.GalleryId == galleryId && a.IsActive)
                .Select(a => a.Id).ToArrayAsync();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO gallery_maintenance(gallery_id,museum_id,emergency,reason,started_at,started_by,restore_ids,expected_end)
                VALUES ({galleryId},{museumId},{emergency},{reason},{now.UtcDateTime},{actor},{ids},{request.ExpectedEnd?.UtcDateTime})
                """);
            await db.Artifacts.Where(a => ids.Contains(a.Id)).ExecuteUpdateAsync(s => s
                .SetProperty(a => a.IsActive, false).SetProperty(a => a.UnavailableReason, "Phòng đang bảo trì"));
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM room_intents WHERE gallery_id={galleryId}");
        }
        else
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE artifacts a SET "IsActive"=true, "UnavailableReason"=NULL
                FROM gallery_maintenance m WHERE m.gallery_id={galleryId} AND a."GalleryId"=m.gallery_id
                    AND a."Id"=ANY(m.restore_ids) AND a."DeletedAt" IS NULL
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM gallery_maintenance WHERE gallery_id={galleryId}");
        }
        await tx.CommitAsync();
        if (notifications == null) return;
        var snapshots = await db.IndoorMaps.AsNoTracking().Where(m => m.MuseumId == museumId && m.PublishedJson != null)
            .Select(m => m.PublishedJson!).ToListAsync();
        var number = snapshots.Select(json => System.Text.Json.JsonSerializer.Deserialize<SMGS.Application.DTOs.IndoorMap.MapDocument>(json))
            .SelectMany(m => m?.RoomZones ?? []).FirstOrDefault(z => z.GalleryId == galleryId)?.RoomNumber;
        var label = number.HasValue ? $"phòng {number} · {name}" : $"phòng {name}";
        var visitors = await db.Visits.Where(v => v.MuseumId == museumId && v.Status == VisitStatus.InProgress)
            .Select(v => v.VisitorId).Distinct().ToListAsync();
        foreach (var visitor in visitors)
            await notifications.NotifyUserAsync(visitor, request == null ? "GALLERY_REOPENED" : "GALLERY_CLOSED",
                request == null ? $"Mở lại {label}" : $"Tạm đóng {label}",
                request == null ? "Phòng đã mở lại. Bạn có thể tiếp tục tham quan."
                    : "Phòng đang bảo trì. Nếu đang ở trong phòng, vui lòng làm theo hướng dẫn của nhân viên.",
                "Gallery", galleryId.ToString(), museumId: museumId);
    }
}
