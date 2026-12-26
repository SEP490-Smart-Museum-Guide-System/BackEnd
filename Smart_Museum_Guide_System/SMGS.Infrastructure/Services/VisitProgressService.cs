using Microsoft.EntityFrameworkCore;
using SMGS.Application.DTOs.Experience;
using SMGS.Application.DTOs.Visit;
using SMGS.Application.Interfaces;
using SMGS.Domain.Constants;
using SMGS.Domain.Entities;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Services;

/// <summary>
/// Quản lý bắt đầu lượt tham quan (Visit), ghi nhận quét QR điểm dừng và hoàn thành tour (WF-02: F06).
/// Khi khách bắt đầu tham quan theo tour, hệ thống gắn cố định <see cref="Visit.TourVersionId"/>
/// vào phiên bản công khai hiện tại (hoặc phiên bản của SavedRoute).
/// Việc xuất bản phiên bản mới (v2) tuyệt đối không làm thay đổi tiến độ hay lịch sử của lượt tham quan ở v1.
/// </summary>
public class VisitProgressService(ApplicationDbContext db, TimeProvider clock, IGamificationService rewards, IPersonalizedTourService? personal = null) : IVisitProgressService
{
    public const int DefaultStaleVisitTimeoutHours = 24;
    private static readonly TimeZoneInfo VisitTimeZone = TimeZoneInfo.FindSystemTimeZoneById(
        OperatingSystem.IsWindows() ? "SE Asia Standard Time" : "Asia/Ho_Chi_Minh");

    private static DateTime LocalDayStartUtc(DateTime utcNow)
    {
        var localDate = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), VisitTimeZone).Date;
        return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(localDate, DateTimeKind.Unspecified), VisitTimeZone);
    }

    /// <summary>
    /// Tự động chuyển các lượt tham quan đang InProgress nhưng bị khách bỏ dở (quá hạn 1 ngày không quét QR
    /// hoặc Gói dịch vụ số 1 ngày tại bảo tàng đã hết hạn) sang trạng thái Abandoned.
    /// </summary>
    public static async Task<int> ExpireStaleVisitsAsync(
        ApplicationDbContext db,
        DateTime utcNow,
        int staleTimeoutHours = DefaultStaleVisitTimeoutHours,
        Guid? visitorId = null,
        int? museumId = null,
        int? tourId = null,
        CancellationToken ct = default)
    {
        var timeoutHours = staleTimeoutHours > 0 ? staleTimeoutHours : DefaultStaleVisitTimeoutHours;
        var cutoffUtc = utcNow.AddHours(-timeoutHours);

        var query = db.Visits.Where(v => v.Status == VisitStatus.InProgress);
        if (visitorId.HasValue) query = query.Where(v => v.VisitorId == visitorId.Value);
        if (museumId.HasValue) query = query.Where(v => v.MuseumId == museumId.Value);
        if (tourId.HasValue) query = query.Where(v => v.TourId == tourId.Value);

        var activeVisits = await query.ToListAsync(ct);
        if (activeVisits.Count == 0) return 0;

        var visitIds = activeVisits.Select(v => v.Id).ToArray();
        var lastItemTimes = await db.Set<VisitItem>()
            .AsNoTracking()
            .Where(vi => visitIds.Contains(vi.VisitId))
            .GroupBy(vi => vi.VisitId)
            .Select(g => new { VisitId = g.Key, LastAt = g.Max(vi => vi.LastVisitedAt) })
            .ToDictionaryAsync(x => x.VisitId, x => x.LastAt, ct);

        var museumIds = activeVisits.Select(v => v.MuseumId).Distinct().ToArray();
        var paidMuseumIds = (await db.CommerceProducts
            .AsNoTracking()
            .Where(p => museumIds.Contains(p.MuseumId) && p.Kind == "digital" && p.IsActive)
            .Select(p => p.MuseumId)
            .Distinct()
            .ToListAsync(ct))
            .ToHashSet();

        var expiredCount = 0;
        foreach (var v in activeVisits)
        {
            var lastActivity = lastItemTimes.TryGetValue(v.Id, out var lastScan) && lastScan > v.StartedAt
                ? lastScan
                : v.StartedAt;

            var isIdleExpired = lastActivity <= cutoffUtc;
            var isPassExpired = false;

            if (!isIdleExpired
                && (v.TourId.HasValue || v.PersonalizedTourId.HasValue)
                && paidMuseumIds.Contains(v.MuseumId))
            {
                var hasAnyPassRecord = await (
                    from p in db.MuseumPasses.AsNoTracking()
                    join o in db.PurchaseOrders.AsNoTracking() on p.OrderId equals o.Id
                    where p.UserId == v.VisitorId && o.MuseumId == v.MuseumId
                    select p.Id
                ).AnyAsync(ct);

                if (hasAnyPassRecord && !await CommerceService.HasActiveDigitalPassAsync(db, v.MuseumId, v.VisitorId, utcNow, ct))
                {
                    isPassExpired = true;
                }
            }

            if (isIdleExpired || isPassExpired)
            {
                v.Status = VisitStatus.Abandoned;
                v.EndReason = isPassExpired ? VisitEndReasons.PassExpired : VisitEndReasons.IdleTimeout;
                v.CompletedAt = utcNow;
                expiredCount++;
            }
        }

        if (expiredCount > 0)
        {
            await db.SaveChangesAsync(ct);
        }

        return expiredCount;
    }

    public async Task<VisitResponseDto> StartVisitAsync(Guid user, StartVisitRequestDto request)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await ExperienceAccess.LockUser(db, user);

        if (request.PersonalizedTourId is not null && (request.TourId is not null || request.SavedRouteId is not null))
            throw new ExperienceException("Chỉ chọn một hành trình cho mỗi lượt tham quan.");

        if (!await db.Museums.AnyAsync(m => m.Id == request.MuseumId && m.IsActive))
        {
            throw new ExperienceException("Không tìm thấy bảo tàng.", 404);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        await ExpireStaleVisitsAsync(db, now, visitorId: user, museumId: request.MuseumId);

        if (await db.Visits.AnyAsync(v => v.VisitorId == user && v.MuseumId == request.MuseumId && v.Status == VisitStatus.InProgress))
        {
            throw new ExperienceException("Bạn đang có lượt tham quan tại bảo tàng này.", 409);
        }
        var isGuidedTour = request.TourId is not null
            || request.SavedRouteId is not null
            || request.PersonalizedTourId is not null;
        if (isGuidedTour && !await CommerceService.HasActiveDigitalPassAsync(db, request.MuseumId, user, now))
        {
            throw new ExperienceException(CommerceService.TourPassRequiredMessage, 403);
        }

        int? resolvedTourId = request.TourId;
        int? pinnedVersionId = null;
        int? pinnedVersionNo = null;

        if (request.PersonalizedTourId is Guid personalId)
        {
            if (personal is null) throw new ExperienceException("Dịch vụ hành trình cá nhân chưa sẵn sàng.", 503);
            await personal.ValidateForStart(personalId, request.MuseumId, user, default);
        }
        else if (request.SavedRouteId is int savedRouteId)
        {
            var saved = await db.Set<SavedRoute>()
                .AsNoTracking()
                .SingleOrDefaultAsync(r => r.Id == savedRouteId && r.VisitorId == user)
                ?? throw new ExperienceException("Không tìm thấy lộ trình đã lưu.", 404);

            if (saved.MuseumId != request.MuseumId || (request.TourId.HasValue && request.TourId.Value != saved.TourId))
            {
                throw new ExperienceException("Lộ trình đã lưu không thuộc bảo tàng hoặc tour đã chọn.", 400);
            }

            var savedTour = await db.Set<Tour>()
                .AsNoTracking()
                .SingleOrDefaultAsync(t => t.Id == saved.TourId);
            if (savedTour is not null && savedTour.OperationalStatus == TourOperationalStatuses.Archived)
            {
                throw new ExperienceException("Tuyến tham quan này đã được lưu trữ, không thể bắt đầu lượt mới.", 409);
            }
            if (savedTour is not null && savedTour.OperationalStatus == TourOperationalStatuses.Paused)
            {
                throw new ExperienceException("Tuyến tham quan này đang tạm ngưng nhận khách mới.", 409);
            }

            var savedVersion = await db.Set<TourVersion>()
                .FromSqlInterpolated($"SELECT * FROM tour_versions WHERE \"Id\" = {saved.TourVersionId} FOR UPDATE")
                .SingleOrDefaultAsync()
                ?? throw new ExperienceException("Phiên bản tour đã lưu không tồn tại.", 404);

            if (savedVersion.Status == TourVersionStatuses.Withdrawn)
            {
                throw new ExperienceException("Phiên bản tour đã lưu đã bị thu hồi. Vui lòng chuyển sang phiên bản công khai mới nhất của tuyến.", 409);
            }

            if (!savedVersion.IsPublicAt(now))
            {
                throw new ExperienceException("Phiên bản tour đã lưu hiện không còn ở trạng thái công khai.", 400);
            }

            await ValidateActiveArtifactsForVersionAsync(request.MuseumId, savedVersion.Id);
            resolvedTourId = saved.TourId;
            pinnedVersionId = savedVersion.Id;
            pinnedVersionNo = savedVersion.VersionNo;
        }
        else if (request.TourId is int tourId)
        {
            var tour = await db.Set<Tour>()
                .FromSqlInterpolated($"SELECT * FROM tours WHERE \"Id\" = {tourId} FOR UPDATE")
                .SingleOrDefaultAsync();

            if (tour is null || tour.MuseumId != request.MuseumId)
            {
                throw new ExperienceException("Tour chưa xuất bản hoặc không thuộc bảo tàng.", 400);
            }

            if (tour.OperationalStatus == TourOperationalStatuses.Archived)
            {
                throw new ExperienceException("Tuyến tham quan này đã được lưu trữ, không thể bắt đầu lượt mới.", 409);
            }

            if (tour.OperationalStatus == TourOperationalStatuses.Paused)
            {
                throw new ExperienceException("Tuyến tham quan này đang tạm ngưng nhận khách mới.", 409);
            }

            // Tìm phiên bản công khai mới nhất (Approved và PublicAt <= now).
            var publicVersion = await db.Set<TourVersion>()
                .Where(v => v.TourId == tourId && v.Status == TourVersionStatuses.Approved && v.PublicAt <= now)
                .OrderByDescending(v => v.VersionNo)
                .FirstOrDefaultAsync();

            if (publicVersion is not null)
            {
                await ValidateActiveArtifactsForVersionAsync(request.MuseumId, publicVersion.Id);
                pinnedVersionId = publicVersion.Id;
                pinnedVersionNo = publicVersion.VersionNo;
            }
            else if (tour.Status == "published")
            {
                // Tương thích ngược với dữ liệu cũ chỉ có bảng Tour/TourItem.
                var ids = await db.Set<TourItem>().Where(i => i.TourId == tourId && db.Artifacts.Any(a => a.Id == i.ArtifactId)).Select(i => i.ArtifactId).ToListAsync();
                if (ids.Count == 0 || await db.Artifacts.CountAsync(a => ids.Contains(a.Id) && a.IsActive && a.MuseumId == request.MuseumId) != ids.Count)
                {
                    throw new ExperienceException("Tour có hiện vật không còn khả dụng.", 409);
                }
            }
            else
            {
                throw new ExperienceException("Tour chưa xuất bản hoặc không thuộc bảo tàng.", 400);
            }
        }

        var visit = new Visit
        {
            VisitorId = user,
            MuseumId = request.MuseumId,
            TourId = resolvedTourId,
            TourVersionId = pinnedVersionId,
            PersonalizedTourId = request.PersonalizedTourId,
            Status = VisitStatus.InProgress,
            StartedAt = now
        };

        db.Visits.Add(visit);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Map(visit, pinnedVersionNo);
    }

    // Called by RecognitionService inside its user-locked transaction; never exposed as a client-supplied visit mark.
    public async Task RecordQrVisitAsync(Guid user, int visitId, int artifactId, DateTime at)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("QR progress requires the recognition transaction.");
        }

        var visit = await ExperienceAccess.Visit(db, visitId, user, true);

        var artifact = await db.Artifacts
            .IgnoreQueryFilters()
            .AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == artifactId && a.MuseumId == visit.MuseumId);

        if (artifact is null)
        {
            throw new ExperienceException("Hiện vật không thuộc lượt tham quan.");
        }

        if (artifact.DeletedAt is not null || !artifact.IsActive)
        {
            var reason = string.IsNullOrWhiteSpace(artifact.UnavailableReason) ? "tạm bảo trì" : artifact.UnavailableReason;
            throw new ExperienceException($"Hiện vật đang tạm ngừng trưng bày ({reason}), không thể quét ghi nhận.", 409);
        }

        var item = await db.Set<VisitItem>().SingleOrDefaultAsync(x => x.VisitId == visitId && x.ArtifactId == artifactId);
        if (item is null)
        {
            var versionItem = visit.TourVersionId is int vid
                ? await db.Set<TourVersionItem>().SingleOrDefaultAsync(x => x.TourVersionId == vid && x.ArtifactId == artifactId)
                : null;

            var tourItem = visit.TourVersionId is null && visit.TourId is int tid
                ? await db.Set<TourItem>().SingleOrDefaultAsync(x => x.TourId == tid && x.ArtifactId == artifactId)
                : null;

            item = new VisitItem
            {
                VisitId = visitId,
                ArtifactId = artifactId,
                TourItemId = tourItem?.Id,
                TourVersionItemId = versionItem?.Id,
                Status = VisitItemStatuses.Visited
            };
            db.Add(item);
        }

        item.Status = VisitItemStatuses.Visited;
        item.ExemptReason = null;
        item.LastVisitedAt = at;
    }

    public async Task<VisitProgress> GetProgressAsync(Guid user, int visitId)
    {
        var visit = await ExperienceAccess.Visit(db, visitId, user);
        var visited = await db.Set<VisitItem>().Where(x => x.VisitId == visitId).ToListAsync();
        var english = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "en";
        List<ProgressStop> stops;
        int? versionNo = null;
        string? tourTitle = null;

        if (visit.TourVersionId is int vid)
        {
            var pinnedVersion = await db.Set<TourVersion>()
                .AsNoTracking()
                .Where(v => v.Id == vid)
                .Select(v => new { v.VersionNo, v.Title, v.TitleEn })
                .SingleOrDefaultAsync();
            versionNo = pinnedVersion?.VersionNo;
            tourTitle = pinnedVersion is null
                ? null
                : (english && !string.IsNullOrWhiteSpace(pinnedVersion.TitleEn) ? pinnedVersion.TitleEn : pinnedVersion.Title);

            var items = await db.Set<TourVersionItem>()
                .AsNoTracking()
                .Where(x => x.TourVersionId == vid)
                .OrderBy(x => x.OrderNo)
                .ToListAsync();

            stops = items
                .Select(i => new ProgressStop(
                    i.ArtifactId,
                    i.OrderNo,
                    visited.SingleOrDefault(v => v.ArtifactId == i.ArtifactId)?.LastVisitedAt))
                .ToList();
        }
        else if (visit.TourId is int tid)
        {
            tourTitle = await db.Set<Tour>()
                .AsNoTracking()
                .Where(t => t.Id == tid)
                .Select(t => t.Title)
                .SingleOrDefaultAsync();

            var items = await db.Set<TourItem>()
                .AsNoTracking()
                .Where(x => x.TourId == tid)
                .OrderBy(x => x.OrderNo)
                .ToListAsync();

            stops = items
                .Select(i => new ProgressStop(
                    i.ArtifactId,
                    i.OrderNo,
                    visited.SingleOrDefault(v => v.ArtifactId == i.ArtifactId)?.LastVisitedAt))
                .ToList();
        }
        else if (visit.PersonalizedTourId is Guid personalId)
        {
            if (personal is null) throw new ExperienceException("Dịch vụ hành trình cá nhân chưa sẵn sàng.", 503);
            var plan = await personal.Get(personalId, user, default, historical: true);
            stops = plan.Stops.Select(s => new ProgressStop(s.ArtifactId, s.OrderNo,
                visited.SingleOrDefault(v => v.ArtifactId == s.ArtifactId)?.LastVisitedAt)).ToList();
        }
        else
        {
            stops = visited
                .OrderBy(v => v.LastVisitedAt)
                .Select((v, i) => new ProgressStop(v.ArtifactId, i + 1, v.LastVisitedAt))
                .ToList();
        }

        var visitedByArtifact = visited.ToDictionary(v => v.ArtifactId);
        var ids = stops.Select(s => s.ArtifactId).Distinct().ToArray();
        var historical = visit.Status != VisitStatus.InProgress;
        var artifactMap = await db.Artifacts
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(a => ids.Contains(a.Id))
            .Select(a => new
            {
                a.Id,
                Name = english
                    ? a.Translations.Where(t => t.LanguageCode == "en").Select(t => t.Name).FirstOrDefault() ?? a.Name
                    : a.Name,
                a.IsActive,
                a.DeletedAt,
                a.UnavailableReason
            })
            .ToDictionaryAsync(a => a.Id);

        stops = stops.Select(stop =>
        {
            artifactMap.TryGetValue(stop.ArtifactId, out var art);
            visitedByArtifact.TryGetValue(stop.ArtifactId, out var vi);
            var displayName = art?.Name ?? $"Hiện vật #{stop.ArtifactId}";

            if (vi is not null && vi.Status == VisitItemStatuses.Visited)
            {
                return stop with
                {
                    ArtifactName = displayName,
                    LastVisitedAt = vi.LastVisitedAt,
                    IsAvailable = true,
                    UnavailableReason = null,
                    StopStatus = VisitItemStatuses.Visited
                };
            }

            if (vi is not null && vi.Status == VisitItemStatuses.Exempted)
            {
                return stop with
                {
                    ArtifactName = displayName,
                    LastVisitedAt = null,
                    IsAvailable = false,
                    UnavailableReason = vi.ExemptReason ?? art?.UnavailableReason ?? "Tạm bảo trì / ngừng trưng bày",
                    StopStatus = VisitItemStatuses.Exempted
                };
            }

            var unavailableNow = !historical && (art is null || !art.IsActive || art.DeletedAt is not null);
            if (unavailableNow)
            {
                return stop with
                {
                    ArtifactName = displayName,
                    LastVisitedAt = null,
                    IsAvailable = false,
                    UnavailableReason = art?.UnavailableReason ?? (art?.DeletedAt is not null ? "Hiện vật đã ngừng trưng bày" : "Tạm bảo trì / ngừng trưng bày"),
                    StopStatus = "unavailable"
                };
            }

            return stop with
            {
                ArtifactName = displayName,
                LastVisitedAt = null,
                IsAvailable = true,
                UnavailableReason = null,
                StopStatus = "pending"
            };
        }).ToList();

        var nextStop = visit.TourId is null && visit.TourVersionId is null && visit.PersonalizedTourId is null
            ? null
            : stops.FirstOrDefault(x => x.StopStatus == "pending" && x.IsAvailable)?.ArtifactId;

        var unavailableCount = stops.Count(x => x.StopStatus is "unavailable" or VisitItemStatuses.Exempted);

        return new VisitProgress(
            visitId,
            visit.TourId,
            visit.Status,
            stops,
            nextStop,
            visit.TourVersionId,
            versionNo)
        {
            PersonalizedTourId = visit.PersonalizedTourId,
            TourTitle = tourTitle,
            CompletionType = visit.CompletionType,
            EndReason = visit.EndReason,
            UnavailableStopCount = unavailableCount
        };
    }

    public async Task<VisitResponseDto> CompleteTourAsync(Guid user, int visitId)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await ExperienceAccess.LockUser(db, user);
        var visit = await ExperienceAccess.Visit(db, visitId, user);

        if (visit.Status == VisitStatus.Completed)
        {
            var version = visit.TourVersionId is int versionId
                ? await db.Set<TourVersion>().Where(v => v.Id == versionId).Select(v => (int?)v.VersionNo).SingleOrDefaultAsync()
                : null;
            var completed = Map(visit, version);
            completed.HasFeedback = await db.VisitFeedbacks.AnyAsync(f => f.VisitId == visitId);
            return completed;
        }

        if (visit.Status != VisitStatus.InProgress)
        {
            throw new ExperienceException("Lượt tham quan không ở trạng thái đang diễn ra.");
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var hasExemptions = false;
        int? versionNo = null;
        if (visit.TourVersionId is int vid)
        {
            versionNo = await db.Set<TourVersion>()
                .AsNoTracking()
                .Where(v => v.Id == vid)
                .Select(v => (int?)v.VersionNo)
                .SingleOrDefaultAsync();

            var versionItems = await db.Set<TourVersionItem>()
                .AsNoTracking()
                .Where(i => i.TourVersionId == vid)
                .ToListAsync();
            hasExemptions = await ValidateAndExemptStopsAsync(
                visit,
                versionItems.Select(i => i.ArtifactId),
                versionItems.ToDictionary(i => i.ArtifactId, i => (int?)i.Id),
                null,
                now);
        }
        else if (visit.TourId is int tid)
        {
            var tourItems = await db.Set<TourItem>()
                .AsNoTracking()
                .Where(i => i.TourId == tid)
                .ToListAsync();
            hasExemptions = await ValidateAndExemptStopsAsync(
                visit,
                tourItems.Select(i => i.ArtifactId),
                null,
                tourItems.ToDictionary(i => i.ArtifactId, i => (int?)i.Id),
                now);
        }

        if (visit.PersonalizedTourId is Guid personalId)
        {
            if (personal is null) throw new ExperienceException("Dịch vụ hành trình cá nhân chưa sẵn sàng.", 503);
            var plan = await personal.Get(personalId, user, default, historical: true);
            hasExemptions = await ValidateAndExemptStopsAsync(
                visit,
                plan.Stops.Select(s => s.ArtifactId),
                null,
                null,
                now);
        }
        visit.Status = VisitStatus.Completed;
        visit.CompletionType = hasExemptions ? VisitCompletionTypes.WithExemptions : VisitCompletionTypes.Full;
        visit.CompletedAt = now;
        await db.SaveChangesAsync();
        var result = Map(visit, versionNo);
        if (visit.TourId.HasValue || visit.PersonalizedTourId.HasValue)
        {
            bool alreadyRewarded;
            if (visit.TourId.HasValue)
            {
                alreadyRewarded = await db.Set<Visit>().AnyAsync(v =>
                    v.VisitorId == user &&
                    v.Id != visitId &&
                    v.Status == VisitStatus.Completed &&
                    v.TourId == visit.TourId);
            }
            else
            {
                // Chống cày điểm vô hạn qua Tour AI 1 điểm: tối đa 1 lần nhận thưởng Tour AI / bảo tàng / ngày
                // và không thưởng lặp lại cho cùng một kế hoạch cá nhân hóa.
                var dayStartUtc = LocalDayStartUtc(now);
                alreadyRewarded = await db.Set<Visit>().AnyAsync(v =>
                    v.VisitorId == user &&
                    v.Id != visitId &&
                    v.Status == VisitStatus.Completed &&
                    v.PersonalizedTourId != null &&
                    (v.PersonalizedTourId == visit.PersonalizedTourId ||
                     (v.MuseumId == visit.MuseumId && v.CompletedAt >= dayStartUtc)));
            }
            if (!alreadyRewarded) result.PointsAwarded = await rewards.AwardTourAsync(user, visitId);
            var badges = await rewards.EvaluateBadgesAsync(user);
            result.NewBadges = badges.Select(b => new EarnedBadge(b.Id, b.Name)).ToList();
            await db.SaveChangesAsync();
        }
        await tx.CommitAsync();
        return result;
    }

    public async Task<VisitResponseDto> AbandonTourAsync(Guid user, int visitId)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await ExperienceAccess.LockUser(db, user);
        var visit = await ExperienceAccess.Visit(db, visitId, user);

        if (visit.Status != VisitStatus.InProgress)
        {
            throw new ExperienceException("Lượt tham quan không ở trạng thái đang diễn ra.");
        }

        int? versionNo = null;
        if (visit.TourVersionId is int vid)
        {
            versionNo = await db.Set<TourVersion>()
                .AsNoTracking()
                .Where(v => v.Id == vid)
                .Select(v => (int?)v.VersionNo)
                .SingleOrDefaultAsync();
        }

        visit.Status = VisitStatus.Abandoned;
        visit.EndReason = VisitEndReasons.VisitorCancelled;
        visit.CompletedAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return Map(visit, versionNo);
    }

    private async Task<bool> ValidateAndExemptStopsAsync(
        Visit visit,
        IEnumerable<int> required,
        Dictionary<int, int?>? versionItemIds,
        Dictionary<int, int?>? tourItemIds,
        DateTime nowUtc)
    {
        var requiredList = required.Distinct().ToArray();
        if (requiredList.Length == 0) return false;

        var existingItems = await db.Set<VisitItem>()
            .Where(v => v.VisitId == visit.Id)
            .ToListAsync();
        var visitedIds = existingItems
            .Where(v => v.Status == VisitItemStatuses.Visited)
            .Select(v => v.ArtifactId)
            .ToHashSet();

        var unvisitedIds = requiredList.Where(id => !visitedIds.Contains(id)).ToArray();
        if (unvisitedIds.Length == 0) return false;

        var unvisitedArtifacts = await db.Artifacts
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Include(a => a.Museum)
            .Where(a => unvisitedIds.Contains(a.Id))
            .ToDictionaryAsync(a => a.Id);

        var availableMissing = unvisitedIds.Where(id =>
            unvisitedArtifacts.TryGetValue(id, out var a)
            && a.MuseumId == visit.MuseumId
            && a.IsActive
            && a.DeletedAt is null
            && a.Museum is { IsActive: true }).ToArray();

        if (availableMissing.Length > 0)
        {
            throw new ExperienceException("Hãy nhận diện đủ các điểm dừng khả dụng trước khi hoàn thành tour.", 409);
        }

        // Tất cả các trạm chưa quét đều đang bảo trì / không khả dụng.
        // Chống gian lận: nếu khách chưa quét được trạm nào (0 trạm), không cho bấm Hoàn thành để ăn điểm miễn phí.
        if (visitedIds.Count == 0)
        {
            throw new ExperienceException("Toàn bộ điểm dừng của hành trình hiện đang tạm bảo trì. Vui lòng hủy lượt tham quan và chọn hành trình khác.", 409);
        }

        // Chốt cứng các trạm được miễn vào bảng visit_items để lịch sử bất biến kể cả khi hiện vật mở trưng bày lại sau này.
        var existingByArtifact = existingItems.ToDictionary(v => v.ArtifactId);
        foreach (var aid in unvisitedIds)
        {
            unvisitedArtifacts.TryGetValue(aid, out var art);
            var exemptReason = art?.UnavailableReason
                ?? (art?.DeletedAt is not null ? "Hiện vật đã ngừng trưng bày" : "Tạm bảo trì / ngừng trưng bày");

            if (existingByArtifact.TryGetValue(aid, out var existing))
            {
                existing.Status = VisitItemStatuses.Exempted;
                existing.ExemptReason = exemptReason;
                existing.LastVisitedAt = nowUtc;
            }
            else
            {
                db.Add(new VisitItem
                {
                    VisitId = visit.Id,
                    ArtifactId = aid,
                    TourVersionItemId = versionItemIds is not null && versionItemIds.TryGetValue(aid, out var vid) ? vid : null,
                    TourItemId = tourItemIds is not null && tourItemIds.TryGetValue(aid, out var tid) ? tid : null,
                    Status = VisitItemStatuses.Exempted,
                    ExemptReason = exemptReason,
                    LastVisitedAt = nowUtc
                });
            }
        }

        return true;
    }

    private async Task ValidateActiveArtifactsForVersionAsync(int museumId, int tourVersionId)
    {
        var ids = await db.Set<TourVersionItem>()
            .Where(i => i.TourVersionId == tourVersionId)
            .Select(i => i.ArtifactId)
            .ToListAsync();

        var activeCount = await db.Artifacts.CountAsync(
            a => ids.Contains(a.Id) && a.IsActive && a.MuseumId == museumId);

        if (ids.Count == 0 || activeCount != ids.Count)
        {
            throw new ExperienceException("Tuyến hiện có hiện vật đang tạm bảo trì hoặc ngừng trưng bày.", 409);
        }
    }

    private static VisitResponseDto Map(Visit v, int? versionNo = null) => new()
    {
        Id = v.Id,
        VisitorId = v.VisitorId,
        MuseumId = v.MuseumId,
        TourId = v.TourId,
        TourVersionId = v.TourVersionId,
        TourVersionNo = versionNo,
        PersonalizedTourId = v.PersonalizedTourId,
        Status = v.Status,
        CompletionType = v.CompletionType,
        EndReason = v.EndReason,
        StartedAt = v.StartedAt,
        CompletedAt = v.CompletedAt,
        HasFeedback = v.Feedback is not null
    };
}
