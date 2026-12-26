using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SMGS.Application.DTOs.Experience;
using SMGS.Application.Interfaces;
using SMGS.Domain.Constants;
using SMGS.Domain.Entities;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Services;

/// <summary>
/// Dịch vụ quản lý Tour, phiên bản TourVersion (F04) và gợi ý lộ trình theo sở thích + thời gian (F05).
/// Giữ tương thích ngược với các lời gọi cũ trong hệ thống đồng thời thực thi đầy đủ quy trình kiểm duyệt phiên bản.
/// </summary>
public class TourService(
    ApplicationDbContext db,
    TimeProvider? clock = null,
    INotificationPublisher? notifications = null) : ITourService
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private DateTime UtcNow => _clock.GetUtcNow().UtcDateTime;

    private async Task Validate(int museumId, TourRequest r)
    {
        if (string.IsNullOrWhiteSpace(r.Title))
        {
            throw new ExperienceException("Vui lòng nhập tên hành trình tham quan.");
        }

        if (r.Title.Trim().Length > 200)
        {
            throw new ExperienceException("Tên hành trình không được vượt quá 200 ký tự.");
        }

        if (r.Description is null || r.Description.Length > 4000)
        {
            throw new ExperienceException("Mô tả hành trình không hợp lệ hoặc vượt quá 4000 ký tự.");
        }

        if (r.EstimatedMinutes is < 1 or > 1440)
        {
            throw new ExperienceException("Thời lượng hành trình phải nằm trong khoảng từ 1 đến 1440 phút.");
        }

        if (r.ArtifactIds is null || r.ArtifactIds.Length is < 1 or > 100)
        {
            throw new ExperienceException("Vui lòng chọn từ 1 đến 100 điểm dừng hiện vật cho hành trình.");
        }

        if (r.ArtifactIds.Distinct().Count() != r.ArtifactIds.Length)
        {
            throw new ExperienceException("Danh sách điểm dừng không được chứa hiện vật trùng lặp.");
        }

        var artifacts = await db.Artifacts
            .AsNoTracking()
            .Where(a => r.ArtifactIds.Contains(a.Id) && a.MuseumId == museumId)
            .Select(a => new { a.Id, a.Name, a.IsActive })
            .ToListAsync();

        if (artifacts.Count != r.ArtifactIds.Length)
        {
            throw new ExperienceException("Danh sách có hiện vật không thuộc bảo tàng này hoặc đã ngừng tồn tại.");
        }

        var inactiveNames = artifacts
            .Where(a => !a.IsActive)
            .Select(a => a.Name)
            .ToList();

        if (inactiveNames.Count > 0)
        {
            throw new ExperienceException($"Không thể lưu hành trình chứa hiện vật đang tạm bảo trì: {string.Join(", ", inactiveNames)}. Vui lòng gỡ hoặc thay thế bằng hiện vật khác.");
        }
    }

    public async Task<Tour> CreateAsync(int museumId, TourRequest request, Guid user, bool admin)
    {
        await ExperienceAccess.Museum(db, museumId, user, admin);
        await Validate(museumId, request);

        var now = UtcNow;
        var title = request.Title.Trim();
        var description = request.Description.Trim();

        var tour = new Tour
        {
            MuseumId = museumId,
            CreatedBy = user,
            Title = title,
            Description = description,
            EstimatedMinutes = request.EstimatedMinutes,
            Status = TourVersionStatuses.Draft,
            CreatedAt = now,
            Items = request.ArtifactIds
                .Select((id, i) => new TourItem { ArtifactId = id, OrderNo = i + 1 })
                .ToList(),
            Versions =
            [
                new TourVersion
                {
                    VersionNo = 1,
                    TitleEn = request.TitleEn?.Trim(),
                    DescriptionEn = request.DescriptionEn?.Trim(),
                    Title = title,
                    Description = description,
                    EstimatedMinutes = request.EstimatedMinutes,
                    Status = TourVersionStatuses.Draft,
                    CreatedBy = user,
                    CreatedAt = now,
                    Items = request.ArtifactIds
                        .Select((id, i) => new TourVersionItem { ArtifactId = id, OrderNo = i + 1 })
                        .ToList()
                }
            ]
        };

        db.Add(tour);
        await db.SaveChangesAsync();
        return tour;
    }

    public async Task<Tour> UpdateStopsAsync(int id, UpdateTourRequest request, Guid user, bool admin)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var tour = await db.Set<Tour>()
            .FromSqlInterpolated($"SELECT * FROM tours WHERE \"Id\" = {id} FOR UPDATE")
            .SingleOrDefaultAsync()
            ?? throw new ExperienceException("Không tìm thấy tour.", 404);

        await ExperienceAccess.Museum(db, tour.MuseumId, user, admin);

        if (tour.Revision != request.Revision)
        {
            throw new ExperienceException("Tour đã thay đổi, hãy tải lại.", 409);
        }

        if (tour.OperationalStatus == TourOperationalStatuses.Archived)
        {
            throw new ExperienceException("Tuyến đang ở trạng thái Đã lưu trữ. Hãy khôi phục tuyến trước khi chỉnh sửa.", 409);
        }

        if (await db.Set<TourVersion>().AnyAsync(v => v.TourId == id && v.Status == TourVersionStatuses.Approved))
        {
            throw new ExperienceException("Tour đã có phiên bản được duyệt; hãy tạo phiên bản bản nháp mới thay vì sửa trực tiếp.", 409);
        }

        if (await db.Set<TourVersion>().AnyAsync(v => v.TourId == id && v.Status == TourVersionStatuses.Submitted))
        {
            throw new ExperienceException("Tour đang có phiên bản chờ Giám tuyển phê duyệt. Hãy đợi kết quả duyệt trước khi chỉnh sửa.", 409);
        }

        if (await db.Visits.AnyAsync(v => v.TourId == id))
        {
            throw new ExperienceException("Tour đã có lượt tham quan; tạo phiên bản mới để giữ nguyên lịch sử.", 409);
        }

        await Validate(tour.MuseumId, request.Tour);
        await db.Entry(tour).Collection(x => x.Items).LoadAsync();
        db.RemoveRange(tour.Items);
        await db.SaveChangesAsync();

        var title = request.Tour.Title.Trim();
        var description = request.Tour.Description.Trim();

        tour.Items = request.Tour.ArtifactIds
            .Select((a, i) => new TourItem { ArtifactId = a, OrderNo = i + 1 })
            .ToList();
        tour.Title = title;
        tour.Description = description;
        tour.EstimatedMinutes = request.Tour.EstimatedMinutes;
        tour.Status = TourVersionStatuses.Draft;
        tour.Revision++;

        var latestDraft = await db.Set<TourVersion>()
            .Include(v => v.Items)
            .OrderByDescending(v => v.VersionNo)
            .FirstOrDefaultAsync(v => v.TourId == id && v.Status == TourVersionStatuses.Draft);

        if (latestDraft is not null)
        {
            db.RemoveRange(latestDraft.Items);
            await db.SaveChangesAsync();
            latestDraft.TitleEn = request.Tour.TitleEn?.Trim() ?? latestDraft.TitleEn;
            latestDraft.DescriptionEn = request.Tour.DescriptionEn?.Trim() ?? latestDraft.DescriptionEn;
            latestDraft.Title = title;
            latestDraft.Description = description;
            latestDraft.EstimatedMinutes = request.Tour.EstimatedMinutes;
            latestDraft.Items = request.Tour.ArtifactIds
                .Select((a, i) => new TourVersionItem { ArtifactId = a, OrderNo = i + 1 })
                .ToList();
        }
        else
        {
            var maxVersionNo = await db.Set<TourVersion>()
                .Where(v => v.TourId == id)
                .Select(v => (int?)v.VersionNo)
                .MaxAsync() ?? 0;

            db.Set<TourVersion>().Add(new TourVersion
            {
                TourId = id,
                TitleEn = request.Tour.TitleEn?.Trim(),
                DescriptionEn = request.Tour.DescriptionEn?.Trim(),
                VersionNo = maxVersionNo + 1,
                Title = title,
                Description = description,
                EstimatedMinutes = request.Tour.EstimatedMinutes,
                Status = TourVersionStatuses.Draft,
                CreatedBy = user,
                CreatedAt = UtcNow,
                Items = request.Tour.ArtifactIds
                    .Select((a, i) => new TourVersionItem { ArtifactId = a, OrderNo = i + 1 })
                    .ToList()
            });
        }

        await db.SaveChangesAsync();
        await db.Entry(tour).Collection(x => x.Versions).Query()
            .OrderByDescending(v => v.VersionNo)
            .Include(v => v.Items.OrderBy(i => i.OrderNo))
            .LoadAsync();
        await tx.CommitAsync();
        return tour;
    }

    public async Task DeleteAsync(int id, Guid user, bool admin, bool curator = false)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var lockedTour = await db.Set<Tour>()
            .FromSqlInterpolated($"SELECT * FROM tours WHERE \"Id\" = {id} FOR UPDATE")
            .SingleOrDefaultAsync()
            ?? throw new ExperienceException("Không tìm thấy tour.", 404);

        var tour = await db.Set<Tour>()
            .Include(t => t.Items)
            .Include(t => t.Versions)
                .ThenInclude(v => v.Items)
            .SingleOrDefaultAsync(t => t.Id == lockedTour.Id)
            ?? throw new ExperienceException("Không tìm thấy tour.", 404);

        await ExperienceAccess.Museum(db, tour.MuseumId, user, admin);

        var hasApprovedVersion = tour.Status == "published" || tour.Versions.Any(v => v.Status == TourVersionStatuses.Approved);
        if (hasApprovedVersion && !curator && !admin)
        {
            throw new ExperienceException("Hành trình này đã được Giám tuyển phê duyệt công bố. Chỉ Giám tuyển mới có quyền gỡ bỏ hành trình đã xuất bản.", 403);
        }

        await VisitProgressService.ExpireStaleVisitsAsync(db, UtcNow, tourId: id);
        var activeVisitors = await db.Visits.CountAsync(v => v.TourId == id && v.Status == VisitStatus.InProgress);
        if (activeVisitors > 0)
        {
            throw new ExperienceException($"Không thể xóa hành trình đang có {activeVisitors} khách tham quan trực tiếp.", 409);
        }

        var completedVisits = await db.Visits.CountAsync(v => v.TourId == id && v.Status == VisitStatus.Completed);
        if (completedVisits > 0)
        {
            throw new ExperienceException($"Hành trình đã có {completedVisits} lượt hoàn thành trong lịch sử. Hãy dùng chức năng Lưu trữ tuyến để giữ nguyên số liệu báo cáo.", 409);
        }

        var tourItemIds = tour.Items.Select(i => i.Id).ToArray();
        var versionIds = tour.Versions.Select(v => v.Id).ToArray();
        var versionItemIds = tour.Versions.SelectMany(v => v.Items.Select(i => i.Id)).ToArray();

        if (tourItemIds.Length > 0)
        {
            await db.Set<VisitItem>()
                .Where(vi => vi.TourItemId != null && tourItemIds.Contains(vi.TourItemId.Value))
                .ExecuteUpdateAsync(s => s.SetProperty(vi => vi.TourItemId, (int?)null));
        }

        if (versionItemIds.Length > 0)
        {
            await db.Set<VisitItem>()
                .Where(vi => vi.TourVersionItemId != null && versionItemIds.Contains(vi.TourVersionItemId.Value))
                .ExecuteUpdateAsync(s => s.SetProperty(vi => vi.TourVersionItemId, (int?)null));
        }

        await db.Visits
            .Where(v => v.TourId == id || (v.TourVersionId != null && versionIds.Contains(v.TourVersionId.Value)))
            .ExecuteUpdateAsync(s => s
                .SetProperty(v => v.TourId, (int?)null)
                .SetProperty(v => v.TourVersionId, (int?)null));

        var savedRoutes = await db.Set<SavedRoute>()
            .Where(r => r.TourId == id || versionIds.Contains(r.TourVersionId))
            .ToListAsync();
        if (savedRoutes.Count > 0)
        {
            db.RemoveRange(savedRoutes);
        }

        db.Remove(tour);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    public async Task DeleteVersionDraftAsync(int versionId, Guid user, bool admin)
    {
        var version = await db.Set<TourVersion>()
            .AsNoTracking()
            .SingleOrDefaultAsync(v => v.Id == versionId)
            ?? throw new ExperienceException("Không tìm thấy phiên bản tour.", 404);

        var tourMeta = await db.Set<Tour>()
            .AsNoTracking()
            .Select(t => new { t.Id, t.MuseumId, t.OperationalStatus, VersionCount = t.Versions.Count })
            .SingleOrDefaultAsync(t => t.Id == version.TourId)
            ?? throw new ExperienceException("Không tìm thấy tour.", 404);

        await ExperienceAccess.Museum(db, tourMeta.MuseumId, user, admin);

        if (tourMeta.OperationalStatus == TourOperationalStatuses.Archived)
        {
            throw new ExperienceException("Tuyến đang ở trạng thái Đã lưu trữ. Hãy khôi phục tuyến trước khi xóa bản nháp.", 409);
        }

        if (version.Status != TourVersionStatuses.Draft)
        {
            throw new ExperienceException("Chỉ được phép xóa phiên bản đang ở trạng thái bản nháp.", 409);
        }

        if (tourMeta.VersionCount <= 1)
        {
            await DeleteAsync(tourMeta.Id, user, admin);
            return;
        }

        await using var tx = await db.Database.BeginTransactionAsync();
        var lockedTour = await db.Set<Tour>()
            .FromSqlInterpolated($"SELECT * FROM tours WHERE \"Id\" = {tourMeta.Id} FOR UPDATE")
            .SingleOrDefaultAsync()
            ?? throw new ExperienceException("Không tìm thấy tour.", 404);

        if (lockedTour.OperationalStatus == TourOperationalStatuses.Archived)
        {
            throw new ExperienceException("Tuyến đang ở trạng thái Đã lưu trữ. Hãy khôi phục tuyến trước khi xóa bản nháp.", 409);
        }

        var trackedVersion = await db.Set<TourVersion>()
            .Include(v => v.Items)
            .SingleOrDefaultAsync(v => v.Id == versionId)
            ?? throw new ExperienceException("Không tìm thấy phiên bản tour.", 404);

        if (trackedVersion.Status != TourVersionStatuses.Draft)
        {
            throw new ExperienceException("Chỉ được phép xóa phiên bản đang ở trạng thái bản nháp.", 409);
        }

        db.Remove(trackedVersion);
        lockedTour.Revision++;
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    public async Task<Tour> PublishAsync(int id, int revision, Guid user, bool admin)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var tour = await db.Set<Tour>()
            .FromSqlInterpolated($"SELECT * FROM tours WHERE \"Id\" = {id} FOR UPDATE")
            .SingleOrDefaultAsync()
            ?? throw new ExperienceException("Không tìm thấy tour.", 404);

        await ExperienceAccess.Museum(db, tour.MuseumId, user, admin);

        if (tour.Revision != revision)
        {
            throw new ExperienceException("Tour đã thay đổi, hãy tải lại.", 409);
        }

        var now = UtcNow;
        var version = await db.Set<TourVersion>()
            .Include(v => v.Items)
            .Where(v => v.Status == TourVersionStatuses.Approved && v.PublicAt != null && v.PublicAt <= now)
            .OrderByDescending(v => v.VersionNo)
            .FirstOrDefaultAsync(v => v.TourId == id);

        if (version is null)
        {
            throw new ExperienceException("Tour cần được Curator duyệt và đến thời điểm công bố trước khi xuất bản.", 409);
        }

        // Compatibility publication must never create approval or change reviewer/schedule.
        var artifactIds = version.Items.OrderBy(x => x.OrderNo).Select(x => x.ArtifactId).ToArray();
        await Validate(tour.MuseumId, new(version.Title, version.Description, version.EstimatedMinutes, artifactIds));
        await SyncTourSummaryFromVersionAsync(tour, version);
        tour.Revision++;

        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return tour;
    }

    public async Task<Tour> GetAsync(int id, Guid? user, bool admin)
    {
        var tour = await db.Set<Tour>()
            .AsNoTracking()
            .Include(x => x.Items.Where(i => db.Artifacts.Any(a => a.Id == i.ArtifactId)).OrderBy(i => i.OrderNo))
            .Include(x => x.Versions.OrderByDescending(v => v.VersionNo))
                .ThenInclude(v => v.Items.Where(i => db.Artifacts.Any(a => a.Id == i.ArtifactId)).OrderBy(i => i.OrderNo))
            .SingleOrDefaultAsync(x => x.Id == id)
            ?? throw new ExperienceException("Không tìm thấy tour.", 404);

        if (!await db.Museums.AnyAsync(x => x.Id == tour.MuseumId && x.IsActive))
        {
            throw new ExperienceException("Không tìm thấy tour.", 404);
        }

        if (user is null && tour.OperationalStatus == TourOperationalStatuses.Archived)
        {
            throw new ExperienceException("Không tìm thấy tour.", 404);
        }

        var now = UtcNow;
        var publicVersion = tour.Versions
            .Where(v => v.IsPublicAt(now))
            .OrderByDescending(v => v.VersionNo)
            .FirstOrDefault();

        if (publicVersion is null && tour.Status != "published")
        {
            if (user is null)
            {
                throw new ExperienceException("Không tìm thấy tour.", 404);
            }

            await ExperienceAccess.Museum(db, tour.MuseumId, user.Value, admin);
            return tour;
        }

        if (publicVersion is not null && user is null)
        {
            ProjectPublicVersionOntoTour(tour, publicVersion);
        }
        else if (user is null)
        {
            tour.Versions = [];
        }

        var rawArtifactIds = publicVersion is not null
            ? await db.Set<TourVersionItem>()
                .AsNoTracking()
                .Where(i => i.TourVersionId == publicVersion.Id)
                .Select(i => i.ArtifactId)
                .ToArrayAsync()
            : await db.Set<TourItem>()
                .AsNoTracking()
                .Where(i => i.TourId == tour.Id)
                .Select(i => i.ArtifactId)
                .ToArrayAsync();

        var artifactLookup = rawArtifactIds.Length == 0
            ? new Dictionary<int, (string Name, bool IsActive, DateTime? DeletedAt, string? UnavailableReason)>()
            : (await db.Artifacts
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(a => rawArtifactIds.Contains(a.Id) && a.MuseumId == tour.MuseumId)
                .Select(a => new { a.Id, a.Name, a.IsActive, a.DeletedAt, a.UnavailableReason })
                .ToListAsync())
                .ToDictionary(a => a.Id, a => (a.Name, a.IsActive, a.DeletedAt, a.UnavailableReason));

        var unavailableCount = 0;
        foreach (var aid in rawArtifactIds)
        {
            if (!artifactLookup.TryGetValue(aid, out var info) || !info.IsActive || info.DeletedAt is not null)
            {
                unavailableCount++;
            }
        }

        tour.UnavailableStopCount = unavailableCount;
        if (publicVersion is not null)
        {
            publicVersion.UnavailableStopCount = unavailableCount;
        }

        foreach (var item in tour.Items)
        {
            if (artifactLookup.TryGetValue(item.ArtifactId, out var info))
            {
                item.ArtifactName = info.Name;
                if (info.IsActive && info.DeletedAt is null)
                {
                    item.IsAvailable = true;
                    item.UnavailableReason = null;
                }
                else
                {
                    item.IsAvailable = false;
                    item.UnavailableReason = info.DeletedAt is not null
                        ? "Hiện vật đã ngừng trưng bày"
                        : (info.UnavailableReason ?? "Tạm bảo trì / ngừng trưng bày");
                }
            }
            else
            {
                item.IsAvailable = false;
                item.UnavailableReason = "Hiện vật không còn trưng bày";
            }
        }

        if (user is null && tour.Items.Count == 0) throw new ExperienceException("Tour không còn điểm dừng.", 404);
        return tour;
    }

    public async Task<IReadOnlyList<Tour>> ListAsync(int museumId, bool drafts, Guid? user, bool admin, int page, int pageSize)
    {
        if (drafts)
        {
            await ExperienceAccess.Museum(
                db,
                museumId,
                user ?? throw new ExperienceException("Vui lòng đăng nhập.", 401),
                admin);
        }

        if (!await db.Museums.AnyAsync(x => x.Id == museumId && x.IsActive))
        {
            throw new ExperienceException("Không tìm thấy bảo tàng.", 404);
        }

        var (skip, take) = ExperienceAccess.Page(page, pageSize);
        var now = UtcNow;

        if (drafts)
        {
            var managedList = await db.Set<Tour>()
                .AsNoTracking()
                .Where(x => x.MuseumId == museumId)
                .OrderBy(x => x.Id)
                .Skip(skip)
                .Take(take)
                .Include(x => x.Items.OrderBy(i => i.OrderNo))
                .Include(x => x.Versions.OrderByDescending(v => v.VersionNo))
                    .ThenInclude(v => v.Items.OrderBy(i => i.OrderNo))
                .ToListAsync();

            if (managedList.Count > 0)
            {
                await VisitProgressService.ExpireStaleVisitsAsync(db, now, museumId: museumId);
                var tourIds = managedList.Select(t => t.Id).ToArray();
                var visitStats = await db.Visits
                    .AsNoTracking()
                    .Where(v => v.TourId != null && tourIds.Contains(v.TourId.Value))
                    .GroupBy(v => new { v.TourId, v.TourVersionId, v.Status })
                    .Select(g => new { g.Key.TourId, g.Key.TourVersionId, g.Key.Status, Count = g.Count() })
                    .ToListAsync();

                var allManagedArtifactIds = managedList
                    .SelectMany(t => t.Versions.SelectMany(v => v.Items.Select(i => i.ArtifactId))
                        .Concat(t.Items.Select(i => i.ArtifactId)))
                    .Distinct()
                    .ToArray();
                var activeArtifactSet = allManagedArtifactIds.Length == 0
                    ? new HashSet<int>()
                    : (await db.Artifacts
                        .AsNoTracking()
                        .Where(a => allManagedArtifactIds.Contains(a.Id) && a.MuseumId == museumId && a.IsActive)
                        .Select(a => a.Id)
                        .ToListAsync())
                        .ToHashSet();

                foreach (var t in managedList)
                {
                    t.ActiveVisitorCount = visitStats
                        .Where(s => s.TourId == t.Id && s.Status == VisitStatus.InProgress)
                        .Sum(s => s.Count);
                    t.CompletedVisitCount = visitStats
                        .Where(s => s.TourId == t.Id && s.Status == VisitStatus.Completed)
                        .Sum(s => s.Count);

                    foreach (var ver in t.Versions)
                    {
                        ver.ActiveVisitorCount = visitStats
                            .Where(s => (s.TourVersionId == ver.Id || (s.TourVersionId == null && ver.VersionNo == 1 && s.TourId == t.Id)) && s.Status == VisitStatus.InProgress)
                            .Sum(s => s.Count);
                        ver.CompletedVisitCount = visitStats
                            .Where(s => (s.TourVersionId == ver.Id || (s.TourVersionId == null && ver.VersionNo == 1 && s.TourId == t.Id)) && s.Status == VisitStatus.Completed)
                            .Sum(s => s.Count);
                        ver.UnavailableStopCount = ver.Items.Count(i => !activeArtifactSet.Contains(i.ArtifactId));
                    }

                    var liveVer = t.Versions
                        .Where(v => v.IsPublicAt(now))
                        .OrderByDescending(v => v.VersionNo)
                        .FirstOrDefault();
                    t.UnavailableStopCount = liveVer is not null
                        ? liveVer.UnavailableStopCount
                        : t.Items.Count(i => !activeArtifactSet.Contains(i.ArtifactId));
                }
            }

            return managedList;
        }

        var tours = await db.Set<Tour>()
            .AsNoTracking()
            .Where(x => x.MuseumId == museumId &&
                        x.OperationalStatus == TourOperationalStatuses.Active &&
                        (x.Versions.Where(v => v.Status == TourVersionStatuses.Approved && v.PublicAt <= now)
                            .OrderByDescending(v => v.VersionNo)
                            .Select(v => (bool?)v.Items.Any())
                            .FirstOrDefault() ?? (x.Status == "published" && x.Items.Any())))
            .OrderBy(x => x.Id)
            .Include(x => x.Items.OrderBy(i => i.OrderNo))
            .Include(x => x.Versions.OrderByDescending(v => v.VersionNo))
                .ThenInclude(v => v.Items.OrderBy(i => i.OrderNo))
            .ToListAsync();

        var visitorArtifactIds = tours
            .SelectMany(t => t.Versions.SelectMany(v => v.Items.Select(i => i.ArtifactId))
                .Concat(t.Items.Select(i => i.ArtifactId)))
            .Distinct()
            .ToArray();
        var visitorActiveSet = visitorArtifactIds.Length == 0
            ? new HashSet<int>()
            : (await db.Artifacts
                .AsNoTracking()
                .Where(a => visitorArtifactIds.Contains(a.Id) && a.MuseumId == museumId && a.IsActive)
                .Select(a => a.Id)
                .ToListAsync())
                .ToHashSet();

        var availableTours = new List<Tour>(tours.Count);
        foreach (var tour in tours)
        {
            var pub = tour.Versions
                .Where(v => v.IsPublicAt(now))
                .OrderByDescending(v => v.VersionNo)
                .FirstOrDefault();

            if (pub is not null)
            {
                pub.UnavailableStopCount = pub.Items.Count(i => !visitorActiveSet.Contains(i.ArtifactId));
                tour.UnavailableStopCount = pub.UnavailableStopCount;
                if (tour.UnavailableStopCount > 0) continue;
                ProjectPublicVersionOntoTour(tour, pub);
                availableTours.Add(tour);
            }
            else
            {
                tour.UnavailableStopCount = tour.Items.Count(i => !visitorActiveSet.Contains(i.ArtifactId));
                if (tour.UnavailableStopCount > 0) continue;
                tour.Versions = [];
                availableTours.Add(tour);
            }
        }

        return availableTours.Skip(skip).Take(take).ToList();
    }

    // =========================================================================
    // WF-02 (F04): Quản lý vòng đời TourVersion (Draft -> Submitted -> Approved/Rejected)
    // =========================================================================

    public async Task<TourVersion> CreateVersionDraftAsync(
        int tourId,
        CreateTourVersionRequest request,
        Guid user,
        bool admin)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var tour = await db.Set<Tour>()
            .FromSqlInterpolated($"SELECT * FROM tours WHERE \"Id\" = {tourId} FOR UPDATE")
            .SingleOrDefaultAsync()
            ?? throw new ExperienceException("Không tìm thấy tour.", 404);

        await ExperienceAccess.Museum(db, tour.MuseumId, user, admin);

        if (tour.OperationalStatus == TourOperationalStatuses.Archived)
        {
            throw new ExperienceException("Tuyến đang ở trạng thái Đã lưu trữ. Hãy khôi phục tuyến trước khi tạo phiên bản mới.", 409);
        }

        if (await db.Set<TourVersion>().AnyAsync(v => v.TourId == tourId &&
                (v.Status == TourVersionStatuses.Draft || v.Status == TourVersionStatuses.Submitted)))
        {
            throw new ExperienceException("Tuyến hiện đang có bản nháp hoặc phiên bản chờ phê duyệt. Hãy hoàn tất hoặc xử lý phiên bản đó trước khi tạo bản mới.", 409);
        }

        TourRequest content;
        if (request.Content is not null)
        {
            content = request.Content;
        }
        else
        {
            var sourceQuery = db.Set<TourVersion>()
                .AsNoTracking()
                .Include(v => v.Items.OrderBy(i => i.OrderNo))
                .Where(v => v.TourId == tourId);

            var source = request.CopyFromVersionId.HasValue
                ? await sourceQuery.SingleOrDefaultAsync(v => v.Id == request.CopyFromVersionId.Value)
                : await sourceQuery.OrderByDescending(v => v.VersionNo).FirstOrDefaultAsync();

            if (source is null)
            {
                throw new ExperienceException("Không tìm thấy phiên bản nguồn để sao chép.", 404);
            }

            var sourceArtifactIds = source.Items
                .OrderBy(i => i.OrderNo)
                .Select(i => i.ArtifactId)
                .ToArray();

            var activeArtifactSet = sourceArtifactIds.Length == 0
                ? new HashSet<int>()
                : (await db.Artifacts
                    .AsNoTracking()
                    .Where(a => sourceArtifactIds.Contains(a.Id) && a.MuseumId == tour.MuseumId && a.IsActive)
                    .Select(a => a.Id)
                    .ToListAsync())
                    .ToHashSet();

            var activeSourceIds = sourceArtifactIds
                .Where(aid => activeArtifactSet.Contains(aid))
                .ToArray();

            if (activeSourceIds.Length == 0)
            {
                throw new ExperienceException("Tất cả hiện vật của phiên bản nguồn đang tạm bảo trì hoặc ngừng trưng bày. Hãy dùng nút Chỉnh sửa để chọn hiện vật thay thế.", 409);
            }

            content = new TourRequest(
                source.Title,
                source.Description,
                source.EstimatedMinutes,
                activeSourceIds, source.TitleEn, source.DescriptionEn);
        }

        await Validate(tour.MuseumId, content);

        var maxVersionNo = await db.Set<TourVersion>()
            .Where(v => v.TourId == tourId)
            .Select(v => (int?)v.VersionNo)
            .MaxAsync() ?? 0;

        var version = new TourVersion
        {
            TourId = tourId,
            VersionNo = maxVersionNo + 1,
            TitleEn = content.TitleEn?.Trim(),
            DescriptionEn = content.DescriptionEn?.Trim(),
            Title = content.Title.Trim(),
            Description = content.Description.Trim(),
            EstimatedMinutes = content.EstimatedMinutes,
            Status = TourVersionStatuses.Draft,
            CreatedBy = user,
            CreatedAt = UtcNow,
            Items = content.ArtifactIds
                .Select((aid, idx) => new TourVersionItem { ArtifactId = aid, OrderNo = idx + 1 })
                .ToList()
        };

        db.Add(version);
        tour.Revision++;
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return version;
    }

    public async Task<TourVersion> UpdateVersionDraftAsync(
        int versionId,
        TourRequest request,
        Guid user,
        bool admin)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var version = await db.Set<TourVersion>()
            .FromSqlInterpolated($"SELECT * FROM tour_versions WHERE \"Id\" = {versionId} FOR UPDATE")
            .SingleOrDefaultAsync()
            ?? throw new ExperienceException("Không tìm thấy phiên bản tour.", 404);

        var tour = await db.Set<Tour>().SingleAsync(t => t.Id == version.TourId);
        await ExperienceAccess.Museum(db, tour.MuseumId, user, admin);

        if (tour.OperationalStatus == TourOperationalStatuses.Archived)
        {
            throw new ExperienceException("Tuyến đang ở trạng thái Đã lưu trữ. Hãy khôi phục tuyến trước khi chỉnh sửa bản nháp.", 409);
        }

        if (version.Status != TourVersionStatuses.Draft)
        {
            throw new ExperienceException("Phiên bản đã gửi duyệt hoặc đã quyết định là bất biến, không thể chỉnh sửa.", 409);
        }

        await Validate(tour.MuseumId, request);
        await db.Entry(version).Collection(v => v.Items).LoadAsync();
        db.RemoveRange(version.Items);
        await db.SaveChangesAsync();

        version.TitleEn = request.TitleEn?.Trim() ?? version.TitleEn;
        version.DescriptionEn = request.DescriptionEn?.Trim() ?? version.DescriptionEn;
        version.Title = request.Title.Trim();
        version.Description = request.Description.Trim();
        version.EstimatedMinutes = request.EstimatedMinutes;
        version.Items = request.ArtifactIds
            .Select((aid, idx) => new TourVersionItem { ArtifactId = aid, OrderNo = idx + 1 })
            .ToList();

        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return version;
    }

    public async Task<TourVersion> SubmitVersionAsync(int versionId, Guid user, bool admin)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var version = await db.Set<TourVersion>()
            .FromSqlInterpolated($"SELECT * FROM tour_versions WHERE \"Id\" = {versionId} FOR UPDATE")
            .SingleOrDefaultAsync()
            ?? throw new ExperienceException("Không tìm thấy phiên bản tour.", 404);

        var tour = await db.Set<Tour>().SingleAsync(t => t.Id == version.TourId);
        await ExperienceAccess.Museum(db, tour.MuseumId, user, admin);

        if (tour.OperationalStatus == TourOperationalStatuses.Archived)
        {
            throw new ExperienceException("Tuyến đang ở trạng thái Đã lưu trữ. Hãy khôi phục tuyến trước khi gửi duyệt.", 409);
        }

        await db.Entry(version).Collection(v => v.Items).LoadAsync();

        var artifactIds = version.Items.OrderBy(i => i.OrderNo).Select(i => i.ArtifactId).ToArray();
        await Validate(tour.MuseumId, new(version.Title, version.Description, version.EstimatedMinutes, artifactIds));

        try
        {
            version.Submit(user, UtcNow);
        }
        catch (InvalidOperationException ex)
        {
            throw new ExperienceException(ex.Message, 409);
        }

        await db.SaveChangesAsync();
        await tx.CommitAsync();

        if (notifications is not null)
        {
            await notifications.NotifyMuseumCuratorsAsync(
                tour.MuseumId,
                user,
                NotificationTypes.TourSubmitted,
                $"Phiên bản Tour chờ duyệt: {version.Title}",
                $"Phiên bản v{version.VersionNo} của tour \"{version.Title}\" vừa được gửi chờ Curator phê duyệt.",
                NotificationReferenceTypes.TourVersion,
                version.Id.ToString(),
                $"/tours/versions/{version.Id}");
        }

        return version;
    }

    public async Task<TourVersion> ApproveVersionAsync(
        int versionId,
        ApproveTourVersionRequest request,
        Guid curator,
        bool admin)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var version = await db.Set<TourVersion>()
            .FromSqlInterpolated($"SELECT * FROM tour_versions WHERE \"Id\" = {versionId} FOR UPDATE")
            .SingleOrDefaultAsync()
            ?? throw new ExperienceException("Không tìm thấy phiên bản tour.", 404);

        var tour = await db.Set<Tour>()
            .FromSqlInterpolated($"SELECT * FROM tours WHERE \"Id\" = {version.TourId} FOR UPDATE")
            .SingleAsync();

        await ExperienceAccess.Museum(db, tour.MuseumId, curator, admin);
        if (tour.OperationalStatus == TourOperationalStatuses.Archived)
        {
            throw new ExperienceException("Tuyến đang ở trạng thái Đã lưu trữ. Hãy khôi phục tuyến trước khi phê duyệt phiên bản.", 409);
        }

        await db.Entry(version).Collection(v => v.Items).LoadAsync();

        var artifactIds = version.Items.OrderBy(i => i.OrderNo).Select(i => i.ArtifactId).ToArray();
        await Validate(tour.MuseumId, new(version.Title, version.Description, version.EstimatedMinutes, artifactIds));

        var now = UtcNow;
        var publicAt = NormalizeUtc(request.PublicAt ?? now);

        try
        {
            version.Approve(curator, publicAt, request.Note, now);
        }
        catch (InvalidOperationException ex)
        {
            throw new ExperienceException(ex.Message, 409);
        }

        // Nếu thời điểm công bố đã đến và không có phiên bản mới hơn đang công khai, đồng bộ thông tin tóm tắt lên bảng Tour.
        if (publicAt <= now)
        {
            var hasNewerPublic = await db.Set<TourVersion>().AnyAsync(v =>
                v.TourId == tour.Id
                && v.Id != version.Id
                && v.VersionNo > version.VersionNo
                && v.Status == TourVersionStatuses.Approved
                && v.PublicAt != null
                && v.PublicAt <= now);
            if (!hasNewerPublic)
            {
                await SyncTourSummaryFromVersionAsync(tour, version);
            }
        }

        tour.Revision++;
        await db.SaveChangesAsync();
        await tx.CommitAsync();

        var recipient = version.SubmittedBy ?? version.CreatedBy;
        if (notifications is not null && recipient != Guid.Empty && recipient != curator)
        {
            await notifications.NotifyUserAsync(
                recipient,
                NotificationTypes.TourApproved,
                $"Phiên bản Tour đã được duyệt: {version.Title}",
                $"Phiên bản v{version.VersionNo} của tour \"{version.Title}\" đã được Curator phê duyệt.",
                NotificationReferenceTypes.TourVersion,
                version.Id.ToString(),
                $"/tours/versions/{version.Id}",
                tour.MuseumId);
        }

        return version;
    }

    public async Task<TourVersion> RejectVersionAsync(
        int versionId,
        RejectTourVersionRequest request,
        Guid curator,
        bool admin)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var version = await db.Set<TourVersion>()
            .FromSqlInterpolated($"SELECT * FROM tour_versions WHERE \"Id\" = {versionId} FOR UPDATE")
            .SingleOrDefaultAsync()
            ?? throw new ExperienceException("Không tìm thấy phiên bản tour.", 404);

        var tour = await db.Set<Tour>().SingleAsync(t => t.Id == version.TourId);
        await ExperienceAccess.Museum(db, tour.MuseumId, curator, admin);
        await db.Entry(version).Collection(v => v.Items).LoadAsync();

        try
        {
            version.Reject(curator, request.Note, UtcNow);
        }
        catch (ArgumentException ex)
        {
            throw new ExperienceException(ex.Message, 400);
        }
        catch (InvalidOperationException ex)
        {
            throw new ExperienceException(ex.Message, 409);
        }

        await db.SaveChangesAsync();
        await tx.CommitAsync();

        var recipient = version.SubmittedBy ?? version.CreatedBy;
        if (notifications is not null && recipient != Guid.Empty && recipient != curator)
        {
            await notifications.NotifyUserAsync(
                recipient,
                NotificationTypes.TourRejected,
                $"Phiên bản Tour bị từ chối: {version.Title}",
                $"Phiên bản v{version.VersionNo} của tour \"{version.Title}\" đã bị từ chối. Lý do: {version.ReviewNote}",
                NotificationReferenceTypes.TourVersion,
                version.Id.ToString(),
                $"/tours/versions/{version.Id}",
                tour.MuseumId);
        }

        return version;
    }

    public async Task<TourVersion> WithdrawVersionAsync(
        int versionId,
        WithdrawTourVersionRequest request,
        Guid curator,
        bool admin)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var version = await db.Set<TourVersion>()
            .FromSqlInterpolated($"SELECT * FROM tour_versions WHERE \"Id\" = {versionId} FOR UPDATE")
            .SingleOrDefaultAsync()
            ?? throw new ExperienceException("Không tìm thấy phiên bản tour.", 404);

        var tour = await db.Set<Tour>()
            .FromSqlInterpolated($"SELECT * FROM tours WHERE \"Id\" = {version.TourId} FOR UPDATE")
            .SingleAsync();

        await ExperienceAccess.Museum(db, tour.MuseumId, curator, admin);
        if (tour.OperationalStatus == TourOperationalStatuses.Archived)
        {
            throw new ExperienceException("Tuyến đang ở trạng thái Đã lưu trữ. Hãy khôi phục tuyến trước khi thu hồi phiên bản.", 409);
        }

        await db.Entry(version).Collection(v => v.Items).LoadAsync();

        var now = UtcNow;
        try
        {
            version.Withdraw(curator, request.Reason, now);
        }
        catch (ArgumentException ex)
        {
            throw new ExperienceException(ex.Message, 400);
        }
        catch (InvalidOperationException ex)
        {
            throw new ExperienceException(ex.Message, 409);
        }

        // Tự động lùi bản công khai về phiên bản đã duyệt hợp lệ gần nhất (nếu có).
        var fallbackPublic = await db.Set<TourVersion>()
            .Include(v => v.Items.OrderBy(i => i.OrderNo))
            .Where(v => v.TourId == tour.Id
                        && v.Id != version.Id
                        && v.Status == TourVersionStatuses.Approved
                        && v.PublicAt != null
                        && v.PublicAt <= now)
            .OrderByDescending(v => v.VersionNo)
            .FirstOrDefaultAsync();

        if (fallbackPublic is not null)
        {
            await SyncTourSummaryFromVersionAsync(tour, fallbackPublic);
        }
        else
        {
            tour.Status = "draft";
        }

        await VisitProgressService.ExpireStaleVisitsAsync(db, now, tourId: tour.Id);
        var activeVisits = await db.Visits
            .Where(v => v.Status == VisitStatus.InProgress &&
                (v.TourVersionId == version.Id || (v.TourVersionId == null && version.VersionNo == 1 && v.TourId == tour.Id)))
            .ToListAsync();

        if (request.StopActiveVisits && activeVisits.Count > 0)
        {
            foreach (var av in activeVisits)
            {
                av.Status = VisitStatus.Abandoned;
                av.EndReason = VisitEndReasons.EndedByMuseum;
                av.CompletedAt = now;
            }
        }

        tour.Revision++;
        await db.SaveChangesAsync();
        await tx.CommitAsync();

        if (notifications is not null)
        {
            var staffRecipient = version.SubmittedBy ?? version.CreatedBy;
            if (staffRecipient != Guid.Empty && staffRecipient != curator)
            {
                await notifications.NotifyUserAsync(
                    staffRecipient,
                    NotificationTypes.TourWithdrawn,
                    $"Phiên bản Tour đã bị thu hồi: {version.Title}",
                    $"Phiên bản v{version.VersionNo} của tuyến \"{version.Title}\" đã được Giám tuyển thu hồi. Lý do: {version.WithdrawReason}",
                    NotificationReferenceTypes.TourVersion,
                    version.Id.ToString(),
                    $"/tours/versions/{version.Id}",
                    tour.MuseumId);
            }

            foreach (var av in activeVisits)
            {
                var body = request.StopActiveVisits
                    ? (fallbackPublic is not null
                        ? $"Hành trình \"{version.Title}\" bạn đang tham quan đã được bảo tàng tạm dừng do thu hồi nội dung ({version.WithdrawReason}). Bạn có thể chuyển sang bản đang công khai hiện tại để tiếp tục khám phá."
                        : $"Hành trình \"{version.Title}\" bạn đang tham quan đã được bảo tàng tạm dừng do thu hồi nội dung ({version.WithdrawReason}). Bạn có thể chọn một hành trình khác tại bảo tàng (vé của bạn vẫn còn hiệu lực).")
                    : $"Hành trình \"{version.Title}\" đã được bảo tàng thu hồi với lượt mới; bạn vẫn có thể hoàn thành lượt tham quan hiện tại.";
                await notifications.NotifyUserAsync(
                    av.VisitorId,
                    NotificationTypes.TourWithdrawn,
                    $"Cập nhật hành trình: {version.Title}",
                    body,
                    NotificationReferenceTypes.TourVersion,
                    version.Id.ToString(),
                    $"/visits/{av.Id}",
                    tour.MuseumId);
            }
        }

        return version;
    }

    public async Task<Tour> UpdateOperationalStatusAsync(
        int tourId,
        UpdateTourOperationalStatusRequest request,
        Guid user,
        bool admin,
        bool curator)
    {
        var normalized = (request.OperationalStatus ?? "").Trim().ToLowerInvariant();
        if (normalized is not (TourOperationalStatuses.Active or TourOperationalStatuses.Paused or TourOperationalStatuses.Archived))
        {
            throw new ExperienceException("Trạng thái vận hành không hợp lệ (chỉ nhận active, paused hoặc archived).", 400);
        }

        await using var tx = await db.Database.BeginTransactionAsync();
        var tour = await db.Set<Tour>()
            .FromSqlInterpolated($"SELECT * FROM tours WHERE \"Id\" = {tourId} FOR UPDATE")
            .SingleOrDefaultAsync()
            ?? throw new ExperienceException("Không tìm thấy tour.", 404);

        await ExperienceAccess.Museum(db, tour.MuseumId, user, admin);
        await db.Entry(tour).Collection(t => t.Versions).LoadAsync();

        var hasApproved = tour.Status == "published" || tour.Versions.Any(v => v.Status == TourVersionStatuses.Approved);
        if (normalized == TourOperationalStatuses.Archived && hasApproved && !curator && !admin)
        {
            throw new ExperienceException("Chỉ Giám tuyển hoặc Quản trị viên mới được lưu trữ tuyến đã xuất bản.", 403);
        }

        if (tour.OperationalStatus == TourOperationalStatuses.Archived && normalized != TourOperationalStatuses.Archived && hasApproved && !curator && !admin)
        {
            throw new ExperienceException("Chỉ Giám tuyển hoặc Quản trị viên mới được khôi phục tuyến đã lưu trữ.", 403);
        }

        if (normalized == TourOperationalStatuses.Paused && request.StopActiveVisits && !curator && !admin)
        {
            throw new ExperienceException("Chỉ Giám tuyển hoặc Quản trị viên mới được dừng trực tiếp lượt khách đang tham quan.", 403);
        }

        var now = UtcNow;
        await VisitProgressService.ExpireStaleVisitsAsync(db, now, tourId: tourId);
        var activeVisits = await db.Visits
            .Where(v => v.TourId == tourId && v.Status == VisitStatus.InProgress)
            .ToListAsync();

        if (normalized == TourOperationalStatuses.Archived && activeVisits.Count > 0)
        {
            throw new ExperienceException($"Không thể lưu trữ tuyến đang có {activeVisits.Count} khách tham quan trực tiếp.", 409);
        }

        if (normalized == TourOperationalStatuses.Archived && tour.Versions.Any(v => v.Status == TourVersionStatuses.Submitted))
        {
            throw new ExperienceException("Tuyến đang có phiên bản chờ Giám tuyển phê duyệt. Hãy xử lý (phê duyệt hoặc từ chối) trước khi lưu trữ tuyến.", 409);
        }

        if (normalized == TourOperationalStatuses.Paused && request.StopActiveVisits && activeVisits.Count > 0)
        {
            foreach (var av in activeVisits)
            {
                av.Status = VisitStatus.Abandoned;
                av.EndReason = VisitEndReasons.EndedByMuseum;
                av.CompletedAt = now;
            }
        }

        tour.OperationalStatus = normalized;
        tour.Revision++;
        await db.SaveChangesAsync();
        await tx.CommitAsync();

        if (notifications is not null && normalized == TourOperationalStatuses.Paused && activeVisits.Count > 0)
        {
            var reasonText = string.IsNullOrWhiteSpace(request.Reason) ? "bảo tàng tạm ngưng khai thác" : request.Reason.Trim();
            foreach (var av in activeVisits)
            {
                var body = request.StopActiveVisits
                    ? $"Hành trình \"{tour.Title}\" bạn đang tham quan đã được bảo tàng tạm dừng ({reasonText})."
                    : $"Tuyến \"{tour.Title}\" vừa được tạm ngưng nhận khách mới ({reasonText}); bạn vẫn có thể tiếp tục hoàn thành lượt đi hiện tại.";
                await notifications.NotifyUserAsync(
                    av.VisitorId,
                    NotificationTypes.TourArtifactMaintenance,
                    $"Cập nhật hành trình: {tour.Title}",
                    body,
                    NotificationReferenceTypes.TourVersion,
                    av.TourVersionId?.ToString() ?? tour.Id.ToString(),
                    $"/visits/{av.Id}",
                    tour.MuseumId);
            }
        }

        return tour;
    }

    public async Task<ArtifactTourImpactDto> GetArtifactImpactAsync(int artifactId, Guid user, bool admin)
    {
        var artifact = await db.Artifacts
            .IgnoreQueryFilters()
            .AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == artifactId)
            ?? throw new ExperienceException("Không tìm thấy hiện vật.", 404);

        await ExperienceAccess.Museum(db, artifact.MuseumId, user, admin);

        var now = UtcNow;
        await VisitProgressService.ExpireStaleVisitsAsync(db, now, museumId: artifact.MuseumId);

        var activeTours = await db.Set<Tour>()
            .AsNoTracking()
            .Where(t => t.MuseumId == artifact.MuseumId && t.OperationalStatus != TourOperationalStatuses.Archived)
            .Include(t => t.Versions)
                .ThenInclude(v => v.Items)
            .ToListAsync();

        var affectedTours = new List<AffectedTourInfoDto>();
        var affectedVersionIds = new HashSet<int>();
        foreach (var t in activeTours)
        {
            var live = t.Versions
                .Where(v => v.IsPublicAt(now))
                .OrderByDescending(v => v.VersionNo)
                .FirstOrDefault();
            var matched = live is not null && live.Items.Any(i => i.ArtifactId == artifactId)
                ? live
                : t.Versions
                    .Where(v => v.Status == TourVersionStatuses.Approved && v.PublicAt != null && v.PublicAt > now && v.Items.Any(i => i.ArtifactId == artifactId))
                    .OrderByDescending(v => v.VersionNo)
                    .FirstOrDefault();
            if (matched is not null)
            {
                affectedVersionIds.Add(matched.Id);
                affectedTours.Add(new AffectedTourInfoDto(t.Id, matched.Title, matched.VersionNo, 0));
            }
        }

        var inProgressVisits = await db.Visits
            .AsNoTracking()
            .Where(v => v.MuseumId == artifact.MuseumId && v.Status == VisitStatus.InProgress)
            .ToListAsync();

        var activeVisitIds = inProgressVisits.Select(v => v.Id).ToArray();
        var visitedVisitIds = activeVisitIds.Length == 0
            ? new HashSet<int>()
            : (await db.Set<VisitItem>()
                .AsNoTracking()
                .Where(vi => activeVisitIds.Contains(vi.VisitId) && vi.ArtifactId == artifactId && vi.Status == VisitItemStatuses.Visited)
                .Select(vi => vi.VisitId)
                .ToListAsync())
                .ToHashSet();

        var versionIdsContaining = (await db.Set<TourVersionItem>()
            .AsNoTracking()
            .Where(i => i.ArtifactId == artifactId)
            .Select(i => i.TourVersionId)
            .Distinct()
            .ToListAsync())
            .ToHashSet();

        var tourIdsContaining = (await db.Set<TourItem>()
            .AsNoTracking()
            .Where(i => i.ArtifactId == artifactId)
            .Select(i => i.TourId)
            .Distinct()
            .ToListAsync())
            .ToHashSet();

        var personalIds = inProgressVisits.Where(v => v.PersonalizedTourId.HasValue).Select(v => v.PersonalizedTourId!.Value).Distinct().ToArray();
        var personalContaining = new HashSet<Guid>();
        if (personalIds.Length > 0)
        {
            var plans = await db.Set<PersonalizedTour>()
                .AsNoTracking()
                .Where(p => personalIds.Contains(p.Id))
                .Select(p => new { p.Id, p.SnapshotJson })
                .ToListAsync();
            foreach (var p in plans)
            {
                if (SnapshotContainsArtifactId(p.SnapshotJson, artifactId))
                {
                    personalContaining.Add(p.Id);
                }
            }
        }

        var impactedVisits = inProgressVisits.Where(v =>
            !visitedVisitIds.Contains(v.Id) &&
            ((v.TourVersionId is int vid && versionIdsContaining.Contains(vid)) ||
             (v.TourVersionId is null && v.TourId is int tid && tourIdsContaining.Contains(tid)) ||
             (v.PersonalizedTourId is Guid pid && personalContaining.Contains(pid))))
            .ToList();

        var enrichedTours = affectedTours
            .Select(at => at with { ActiveVisitCount = impactedVisits.Count(v => v.TourId == at.TourId) })
            .ToList();

        return new ArtifactTourImpactDto(
            ArtifactId: artifact.Id,
            ArtifactName: artifact.Name,
            AffectedTourCount: enrichedTours.Count,
            ActiveVisitCount: impactedVisits.Count,
            AffectedTours: enrichedTours);
    }

    public async Task NotifyVisitorsOnArtifactUnavailableAsync(int artifactId, string? reason)
    {
        if (notifications is null) return;

        var artifact = await db.Artifacts
            .IgnoreQueryFilters()
            .AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == artifactId);
        if (artifact is null) return;

        var reasonText = string.IsNullOrWhiteSpace(reason)
            ? (string.IsNullOrWhiteSpace(artifact.UnavailableReason) ? "tạm bảo trì / ngừng trưng bày" : artifact.UnavailableReason)
            : reason.Trim();

        // Thông báo cho Giám tuyển biết các tuyến đang công khai hoặc hẹn giờ công bố bị ảnh hưởng bởi hiện vật tạm bảo trì.
        var impactedTours = await db.Set<Tour>()
            .AsNoTracking()
            .Where(t => t.MuseumId == artifact.MuseumId && t.OperationalStatus != TourOperationalStatuses.Archived)
            .Include(t => t.Versions)
                .ThenInclude(v => v.Items)
            .ToListAsync();

        var affectedNames = new List<string>();
        int? firstAffectedVersionId = null;
        var notifyNow = UtcNow;
        foreach (var t in impactedTours)
        {
            var live = t.Versions
                .Where(v => v.IsPublicAt(notifyNow))
                .OrderByDescending(v => v.VersionNo)
                .FirstOrDefault();
            var matched = live is not null && live.Items.Any(i => i.ArtifactId == artifactId)
                ? live
                : t.Versions
                    .Where(v => v.Status == TourVersionStatuses.Approved && v.PublicAt != null && v.PublicAt > notifyNow && v.Items.Any(i => i.ArtifactId == artifactId))
                    .OrderByDescending(v => v.VersionNo)
                    .FirstOrDefault();
            if (matched is not null)
            {
                firstAffectedVersionId ??= matched.Id;
                affectedNames.Add($"{matched.Title} (v{matched.VersionNo})");
            }
        }

        if (affectedNames.Count > 0 && firstAffectedVersionId.HasValue)
        {
            await notifications.NotifyMuseumCuratorsAsync(
                artifact.MuseumId,
                Guid.Empty,
                NotificationTypes.TourArtifactMaintenance,
                $"Hiện vật tạm bảo trì ảnh hưởng {affectedNames.Count} tuyến tham quan",
                $"Hiện vật \"{artifact.Name}\" vừa chuyển sang trạng thái tạm ngừng trưng bày ({reasonText}), ảnh hưởng trực tiếp tới: {string.Join(", ", affectedNames)}.",
                NotificationReferenceTypes.TourVersion,
                firstAffectedVersionId.Value.ToString(),
                $"/tours/versions/{firstAffectedVersionId.Value}");
        }

        var inProgressVisits = await db.Visits
            .AsNoTracking()
            .Where(v => v.MuseumId == artifact.MuseumId && v.Status == VisitStatus.InProgress)
            .ToListAsync();
        if (inProgressVisits.Count == 0) return;

        var activeVisitIds = inProgressVisits.Select(v => v.Id).ToArray();
        var visitedVisitIds = (await db.Set<VisitItem>()
            .AsNoTracking()
            .Where(vi => activeVisitIds.Contains(vi.VisitId) && vi.ArtifactId == artifactId && vi.Status == VisitItemStatuses.Visited)
            .Select(vi => vi.VisitId)
            .ToListAsync())
            .ToHashSet();

        var versionIdsContaining = (await db.Set<TourVersionItem>()
            .AsNoTracking()
            .Where(i => i.ArtifactId == artifactId)
            .Select(i => i.TourVersionId)
            .Distinct()
            .ToListAsync())
            .ToHashSet();

        var tourIdsContaining = (await db.Set<TourItem>()
            .AsNoTracking()
            .Where(i => i.ArtifactId == artifactId)
            .Select(i => i.TourId)
            .Distinct()
            .ToListAsync())
            .ToHashSet();

        var personalIds = inProgressVisits.Where(v => v.PersonalizedTourId.HasValue).Select(v => v.PersonalizedTourId!.Value).Distinct().ToArray();
        var personalContaining = new HashSet<Guid>();
        if (personalIds.Length > 0)
        {
            var plans = await db.Set<PersonalizedTour>()
                .AsNoTracking()
                .Where(p => personalIds.Contains(p.Id))
                .Select(p => new { p.Id, p.SnapshotJson })
                .ToListAsync();
            foreach (var p in plans)
            {
                if (SnapshotContainsArtifactId(p.SnapshotJson, artifactId))
                {
                    personalContaining.Add(p.Id);
                }
            }
        }

        foreach (var v in inProgressVisits)
        {
            if (visitedVisitIds.Contains(v.Id)) continue;
            var matched = (v.TourVersionId is int vid && versionIdsContaining.Contains(vid))
                || (v.TourVersionId is null && v.TourId is int tid && tourIdsContaining.Contains(tid))
                || (v.PersonalizedTourId is Guid pid && personalContaining.Contains(pid));
            if (!matched) continue;

            await notifications.NotifyUserAsync(
                v.VisitorId,
                NotificationTypes.TourArtifactMaintenance,
                $"Trạm \"{artifact.Name}\" tạm bảo trì",
                $"Hiện vật \"{artifact.Name}\" hiện đang {reasonText}. Hệ thống đã miễn trạm này và chuyển sang điểm dừng tiếp theo để bạn tiếp tục hoàn thành hành trình.",
                NotificationReferenceTypes.TourVersion,
                v.TourVersionId?.ToString() ?? v.Id.ToString(),
                $"/visits/{v.Id}",
                artifact.MuseumId);
        }
    }

    public async Task<TourVersion> GetPublicTourVersionAsync(int tourId)
    {
        var tour = await db.Set<Tour>()
            .AsNoTracking()
            .SingleOrDefaultAsync(t => t.Id == tourId)
            ?? throw new ExperienceException("Không tìm thấy tour.", 404);

        if (!await db.Museums.AnyAsync(m => m.Id == tour.MuseumId && m.IsActive))
        {
            throw new ExperienceException("Không tìm thấy tour.", 404);
        }

        if (tour.OperationalStatus == TourOperationalStatuses.Archived)
        {
            throw new ExperienceException("Tuyến tham quan đã được lưu trữ.", 409);
        }

        if (tour.OperationalStatus == TourOperationalStatuses.Paused)
        {
            throw new ExperienceException("Tuyến tham quan hiện đang tạm ngưng nhận khách mới.", 409);
        }

        var now = UtcNow;
        var version = await db.Set<TourVersion>()
            .AsNoTracking()
            .Include(v => v.Items.Where(i => db.Artifacts.Any(a => a.Id == i.ArtifactId)).OrderBy(i => i.OrderNo))
            .Where(v => v.TourId == tourId && v.Status == TourVersionStatuses.Approved && v.PublicAt <= now)
            .OrderByDescending(v => v.VersionNo)
            .FirstOrDefaultAsync()
            ?? throw new ExperienceException("Không tìm thấy phiên bản công khai cho tour này.", 404);

        if (version.Items.Count == 0) throw new ExperienceException("Tour không còn điểm dừng.", 404);
        LocalizePublicVersion(version);
        return version;
    }

    public async Task<IReadOnlyList<TourVersion>> ListVersionsAsync(int tourId, Guid user, bool admin)
    {
        var tour = await db.Set<Tour>()
            .AsNoTracking()
            .SingleOrDefaultAsync(t => t.Id == tourId)
            ?? throw new ExperienceException("Không tìm thấy tour.", 404);

        await ExperienceAccess.Museum(db, tour.MuseumId, user, admin);

        return await db.Set<TourVersion>()
            .AsNoTracking()
            .Where(v => v.TourId == tourId)
            .OrderByDescending(v => v.VersionNo)
            .Include(v => v.Items.OrderBy(i => i.OrderNo))
            .ToListAsync();
    }

    public async Task<TourVersionReviewItemDto> GetVersionDetailAsync(int versionId, Guid user, bool admin)
    {
        var version = await db.Set<TourVersion>()
            .AsNoTracking()
            .Include(v => v.Items.OrderBy(i => i.OrderNo))
            .SingleOrDefaultAsync(v => v.Id == versionId)
            ?? throw new ExperienceException("Không tìm thấy phiên bản tour.", 404);

        var tour = await db.Set<Tour>()
            .AsNoTracking()
            .SingleOrDefaultAsync(t => t.Id == version.TourId)
            ?? throw new ExperienceException("Không tìm thấy tour.", 404);

        await ExperienceAccess.Museum(db, tour.MuseumId, user, admin);

        var museumName = await db.Museums
            .AsNoTracking()
            .Where(m => m.Id == tour.MuseumId)
            .Select(m => m.Name)
            .FirstOrDefaultAsync() ?? string.Empty;

        var items = await BuildReviewItemsAsync([version], new Dictionary<int, (int MuseumId, string MuseumName)>
        {
            [tour.Id] = (tour.MuseumId, museumName)
        });

        return items[0];
    }

    public async Task<IReadOnlyList<TourVersionReviewItemDto>> ListReviewQueueAsync(
        int museumId,
        string? status,
        Guid user,
        bool admin,
        int page,
        int pageSize)
    {
        await ExperienceAccess.Museum(db, museumId, user, admin);

        var museum = await db.Museums
            .AsNoTracking()
            .SingleOrDefaultAsync(m => m.Id == museumId && m.IsActive)
            ?? throw new ExperienceException("Không tìm thấy bảo tàng.", 404);

        var normalizedStatus = string.IsNullOrWhiteSpace(status)
            ? TourVersionStatuses.Submitted
            : status.Trim().ToLowerInvariant();

        if (normalizedStatus != "all" &&
            normalizedStatus != TourVersionStatuses.Draft &&
            normalizedStatus != TourVersionStatuses.Submitted &&
            normalizedStatus != TourVersionStatuses.Approved &&
            normalizedStatus != TourVersionStatuses.Rejected &&
            normalizedStatus != TourVersionStatuses.Withdrawn)
        {
            throw new ExperienceException("Trạng thái lọc hồ sơ không hợp lệ.", 400);
        }

        var (skip, take) = ExperienceAccess.Page(page, pageSize);

        var tourIds = await db.Set<Tour>()
            .AsNoTracking()
            .Where(t => t.MuseumId == museumId)
            .Select(t => t.Id)
            .ToArrayAsync();

        if (tourIds.Length == 0)
        {
            return [];
        }

        var query = db.Set<TourVersion>()
            .AsNoTracking()
            .Where(v => tourIds.Contains(v.TourId));

        if (normalizedStatus != "all")
        {
            query = query.Where(v => v.Status == normalizedStatus);
        }

        var versions = await query
            .OrderByDescending(v => v.SubmittedAt ?? v.CreatedAt)
            .ThenByDescending(v => v.Id)
            .Skip(skip)
            .Take(take)
            .Include(v => v.Items.OrderBy(i => i.OrderNo))
            .ToListAsync();

        if (versions.Count == 0)
        {
            return [];
        }

        var tourMap = tourIds.ToDictionary(id => id, _ => (museumId, museum.Name));
        return await BuildReviewItemsAsync(versions, tourMap);
    }

    public async Task<TourVersionStatusSummaryDto> GetStatusSummaryAsync(int museumId, Guid user, bool admin)
    {
        await ExperienceAccess.Museum(db, museumId, user, admin);

        if (!await db.Museums.AnyAsync(m => m.Id == museumId && m.IsActive))
        {
            throw new ExperienceException("Không tìm thấy bảo tàng.", 404);
        }

        var museumTours = await db.Set<Tour>()
            .AsNoTracking()
            .Where(t => t.MuseumId == museumId)
            .Select(t => new { t.Id, t.OperationalStatus })
            .ToListAsync();

        if (museumTours.Count == 0)
        {
            return new TourVersionStatusSummaryDto(
                MuseumId: museumId,
                TotalTours: 0,
                TotalVersions: 0,
                DraftCount: 0,
                SubmittedCount: 0,
                ApprovedCount: 0,
                PublicCount: 0,
                ScheduledApprovalCount: 0,
                RejectedCount: 0,
                WithdrawnCount: 0,
                PausedTourCount: 0,
                ArchivedTourCount: 0);
        }

        var archivedCount = museumTours.Count(t => t.OperationalStatus == TourOperationalStatuses.Archived);
        var pausedCount = museumTours.Count(t => t.OperationalStatus == TourOperationalStatuses.Paused);
        var nonArchivedTourIds = museumTours
            .Where(t => t.OperationalStatus != TourOperationalStatuses.Archived)
            .Select(t => t.Id)
            .ToArray();
        var activeOperationalTourIds = museumTours
            .Where(t => t.OperationalStatus == TourOperationalStatuses.Active)
            .Select(t => t.Id)
            .ToHashSet();

        var versions = nonArchivedTourIds.Length == 0
            ? []
            : await db.Set<TourVersion>()
                .AsNoTracking()
                .Where(v => nonArchivedTourIds.Contains(v.TourId))
                .Select(v => new
                {
                    v.TourId,
                    v.VersionNo,
                    v.Status,
                    v.PublicAt,
                    ArtifactIds = v.Items.Select(i => i.ArtifactId).ToList()
                })
                .ToListAsync();

        var now = UtcNow;
        var liveVersionsByTour = versions
            .Where(v => v.Status == TourVersionStatuses.Approved && v.PublicAt != null && v.PublicAt <= now)
            .GroupBy(v => v.TourId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(v => v.VersionNo).First());

        var liveArtifactIds = liveVersionsByTour.Values
            .SelectMany(v => v.ArtifactIds)
            .Distinct()
            .ToArray();
        var activeArtifactSet = liveArtifactIds.Length == 0
            ? new HashSet<int>()
            : (await db.Artifacts
                .AsNoTracking()
                .Where(a => liveArtifactIds.Contains(a.Id) && a.MuseumId == museumId && a.IsActive)
                .Select(a => a.Id)
                .ToListAsync())
                .ToHashSet();

        var draftCount = versions.Count(v => v.Status == TourVersionStatuses.Draft);
        var submittedCount = versions.Count(v => v.Status == TourVersionStatuses.Submitted);
        var approvedCount = versions.Count(v => v.Status == TourVersionStatuses.Approved);
        var maintenanceAutoPausedCount = 0;
        var publicCount = 0;
        foreach (var (tid, liveVer) in liveVersionsByTour)
        {
            if (!activeOperationalTourIds.Contains(tid)) continue;
            var hasUnavailableStop = liveVer.ArtifactIds.Any(aid => !activeArtifactSet.Contains(aid));
            if (hasUnavailableStop)
            {
                maintenanceAutoPausedCount++;
            }
            else
            {
                publicCount++;
            }
        }
        pausedCount += maintenanceAutoPausedCount;
        var scheduledCount = versions.Count(v => v.Status == TourVersionStatuses.Approved && v.PublicAt != null && v.PublicAt > now);
        var rejectedCount = versions.Count(v => v.Status == TourVersionStatuses.Rejected);
        var withdrawnCount = versions.Count(v => v.Status == TourVersionStatuses.Withdrawn);

        return new TourVersionStatusSummaryDto(
            MuseumId: museumId,
            TotalTours: museumTours.Count,
            TotalVersions: versions.Count,
            DraftCount: draftCount,
            SubmittedCount: submittedCount,
            ApprovedCount: approvedCount,
            PublicCount: publicCount,
            ScheduledApprovalCount: scheduledCount,
            RejectedCount: rejectedCount,
            WithdrawnCount: withdrawnCount,
            PausedTourCount: pausedCount,
            ArchivedTourCount: archivedCount);
    }

    public async Task<TourVersion> CloneVersionToDraftAsync(int versionId, Guid user, bool admin)
    {
        var source = await db.Set<TourVersion>()
            .AsNoTracking()
            .SingleOrDefaultAsync(v => v.Id == versionId)
            ?? throw new ExperienceException("Không tìm thấy phiên bản nguồn để nhân bản.", 404);

        return await CreateVersionDraftAsync(
            source.TourId,
            new CreateTourVersionRequest(CopyFromVersionId: versionId, Content: null),
            user,
            admin);
    }

    public async Task<TourVersionDiffDto> CompareVersionsAsync(
        int tourId,
        int? fromVersionId,
        int toVersionId,
        Guid user,
        bool admin)
    {
        var tour = await db.Set<Tour>()
            .AsNoTracking()
            .SingleOrDefaultAsync(t => t.Id == tourId)
            ?? throw new ExperienceException("Không tìm thấy tour.", 404);

        await ExperienceAccess.Museum(db, tour.MuseumId, user, admin);

        var toVersion = await db.Set<TourVersion>()
            .AsNoTracking()
            .Include(v => v.Items.OrderBy(i => i.OrderNo))
            .SingleOrDefaultAsync(v => v.Id == toVersionId && v.TourId == tourId)
            ?? throw new ExperienceException("Không tìm thấy phiên bản đích thuộc tour này.", 404);

        TourVersion? fromVersion;
        if (fromVersionId.HasValue)
        {
            fromVersion = await db.Set<TourVersion>()
                .AsNoTracking()
                .Include(v => v.Items.OrderBy(i => i.OrderNo))
                .SingleOrDefaultAsync(v => v.Id == fromVersionId.Value && v.TourId == tourId)
                ?? throw new ExperienceException("Không tìm thấy phiên bản gốc thuộc tour này.", 404);
        }
        else
        {
            var now = UtcNow;
            fromVersion = await db.Set<TourVersion>()
                .AsNoTracking()
                .Include(v => v.Items.OrderBy(i => i.OrderNo))
                .Where(v => v.TourId == tourId && v.Id != toVersionId && v.Status == TourVersionStatuses.Approved && v.PublicAt <= now)
                .OrderByDescending(v => v.VersionNo)
                .FirstOrDefaultAsync()
                ?? await db.Set<TourVersion>()
                    .AsNoTracking()
                    .Include(v => v.Items.OrderBy(i => i.OrderNo))
                    .Where(v => v.TourId == tourId && v.Id != toVersionId && v.VersionNo < toVersion.VersionNo)
                    .OrderByDescending(v => v.VersionNo)
                    .FirstOrDefaultAsync()
                ?? throw new ExperienceException("Không tìm thấy phiên bản trước đó để đối chiếu sự thay đổi.", 404);
        }

        var museumName = await db.Museums
            .AsNoTracking()
            .Where(m => m.Id == tour.MuseumId)
            .Select(m => m.Name)
            .FirstOrDefaultAsync() ?? string.Empty;

        var enriched = await BuildReviewItemsAsync(
            [fromVersion, toVersion],
            new Dictionary<int, (int MuseumId, string MuseumName)> { [tour.Id] = (tour.MuseumId, museumName) });

        var fromDetail = enriched[0];
        var toDetail = enriched[1];

        var fromMap = fromDetail.Stops.ToDictionary(s => s.ArtifactId);
        var toMap = toDetail.Stops.ToDictionary(s => s.ArtifactId);

        var addedStops = toDetail.Stops
            .Where(s => !fromMap.ContainsKey(s.ArtifactId))
            .OrderBy(s => s.OrderNo)
            .ToList();

        var removedStops = fromDetail.Stops
            .Where(s => !toMap.ContainsKey(s.ArtifactId))
            .OrderBy(s => s.OrderNo)
            .ToList();

        var reorderedStops = toDetail.Stops
            .Where(s => fromMap.TryGetValue(s.ArtifactId, out var prev) && prev.OrderNo != s.OrderNo)
            .OrderBy(s => s.OrderNo)
            .Select(s => new TourVersionStopReorderDto(
                ArtifactId: s.ArtifactId,
                ArtifactName: s.ArtifactName,
                FromOrderNo: fromMap[s.ArtifactId].OrderNo,
                ToOrderNo: s.OrderNo))
            .ToList();

        var unchangedCount = toDetail.Stops.Count(s =>
            fromMap.TryGetValue(s.ArtifactId, out var prev) && prev.OrderNo == s.OrderNo);

        var titleChanged = !string.Equals(fromVersion.Title, toVersion.Title, StringComparison.Ordinal);
        var descChanged = !string.Equals(fromVersion.Description, toVersion.Description, StringComparison.Ordinal);
        var minutesDelta = toVersion.EstimatedMinutes - fromVersion.EstimatedMinutes;
        var durationText = minutesDelta == 0
            ? $"thời lượng không đổi ({toVersion.EstimatedMinutes} phút)"
            : minutesDelta > 0
                ? $"thời lượng tăng {minutesDelta} phút ({fromVersion.EstimatedMinutes} → {toVersion.EstimatedMinutes} phút)"
                : $"thời lượng giảm {Math.Abs(minutesDelta)} phút ({fromVersion.EstimatedMinutes} → {toVersion.EstimatedMinutes} phút)";

        var parts = new List<string>();
        if (addedStops.Count > 0) parts.Add($"thêm {addedStops.Count} trạm mới");
        if (removedStops.Count > 0) parts.Add($"gỡ {removedStops.Count} trạm");
        if (reorderedStops.Count > 0) parts.Add($"đổi thứ tự {reorderedStops.Count} trạm");
        if (titleChanged) parts.Add("cập nhật tiêu đề");
        if (descChanged) parts.Add("cập nhật mô tả");
        if (parts.Count == 0) parts.Add("không thay đổi trạm dừng");
        parts.Add(durationText);

        var summary = $"Từ v{fromVersion.VersionNo} sang v{toVersion.VersionNo}: {string.Join(", ", parts)}.";

        return new TourVersionDiffDto(
            TourId: tourId,
            FromVersionId: fromVersion.Id,
            FromVersionNo: fromVersion.VersionNo,
            FromStatus: fromVersion.Status,
            ToVersionId: toVersion.Id,
            ToVersionNo: toVersion.VersionNo,
            ToStatus: toVersion.Status,
            TitleChanged: titleChanged,
            FromTitle: fromVersion.Title,
            ToTitle: toVersion.Title,
            DescriptionChanged: descChanged,
            FromDescription: fromVersion.Description,
            ToDescription: toVersion.Description,
            FromEstimatedMinutes: fromVersion.EstimatedMinutes,
            ToEstimatedMinutes: toVersion.EstimatedMinutes,
            EstimatedMinutesDelta: minutesDelta,
            AddedStops: addedStops,
            RemovedStops: removedStops,
            ReorderedStops: reorderedStops,
            UnchangedStopCount: unchangedCount,
            Summary: summary);
    }

    // =========================================================================
    // WF-02 (F05): Gợi ý lộ trình theo sở thích + thời gian & lưu lộ trình (SavedRoute)
    // =========================================================================

    public async Task<TourRecommendationResultDto> RecommendAsync(
        int museumId,
        TourRecommendRequest request,
        Guid? visitor)
    {
        if (!await db.Museums.AnyAsync(m => m.Id == museumId && m.IsActive))
        {
            throw new ExperienceException("Không tìm thấy bảo tàng.", 404);
        }

        var now = UtcNow;

        // Lấy tất cả phiên bản đã duyệt & tới giờ công bố của bảo tàng (chỉ lấy tuyến Đang hoạt động), sau đó chọn bản VersionNo lớn nhất cho mỗi TourId.
        var publicVersions = await db.Set<TourVersion>()
            .AsNoTracking()
            .Include(v => v.Items.OrderBy(i => i.OrderNo))
            .Where(v => v.Status == TourVersionStatuses.Approved &&
                        v.PublicAt <= now &&
                        db.Set<Tour>().Any(t => t.Id == v.TourId && t.MuseumId == museumId && t.OperationalStatus == TourOperationalStatuses.Active))
            .ToListAsync();

        var latestByTour = publicVersions
            .GroupBy(v => v.TourId)
            .Select(g => g.OrderByDescending(v => v.VersionNo).First())
            .OrderBy(v => v.TourId)
            .ToList();

        if (latestByTour.Count == 0)
        {
            return TourRecommender.Recommend([], request.TopicIds ?? [], request.AvailableMinutes);
        }

        var allArtifactIds = latestByTour
            .SelectMany(v => v.Items.Select(i => i.ArtifactId))
            .Distinct()
            .ToArray();

        // Chỉ giữ các phiên bản mà toàn bộ hiện vật vẫn đang hoạt động.
        var activeArtifactIds = (await db.Artifacts
            .AsNoTracking()
            .Where(a => allArtifactIds.Contains(a.Id) && a.MuseumId == museumId && a.IsActive)
            .Select(a => a.Id)
            .ToListAsync())
            .ToHashSet();

        var validVersions = latestByTour
            .Where(v => v.Items.Count > 0 && v.Items.All(i => activeArtifactIds.Contains(i.ArtifactId)))
            .ToList();

        if (validVersions.Count == 0)
        {
            return TourRecommender.Recommend([], request.TopicIds ?? [], request.AvailableMinutes);
        }

        var artifactTopics = await db.ArtifactTopics
            .AsNoTracking()
            .Where(at => allArtifactIds.Contains(at.ArtifactId) && at.Topic.IsActive && at.Topic.MuseumId == museumId)
            .Select(at => new { at.ArtifactId, at.TopicId, TopicName = at.Topic.Name })
            .ToListAsync();

        var topicsByArtifact = artifactTopics
            .GroupBy(x => x.ArtifactId)
            .ToDictionary(g => g.Key, g => g.Select(x => x.TopicId).Distinct().ToArray());

        var topicNames = artifactTopics
            .GroupBy(x => x.TopicId)
            .ToDictionary(g => g.Key, g => g.First().TopicName);

        var tourIds = validVersions.Select(v => v.TourId).ToArray();

        var completedCounts = await db.Visits
            .AsNoTracking()
            .Where(v => v.TourId != null && tourIds.Contains(v.TourId.Value) && v.Status == VisitStatus.Completed)
            .GroupBy(v => v.TourId!.Value)
            .Select(g => new { TourId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.TourId, x => x.Count);

        var visitorCompletedTours = visitor.HasValue
            ? (await db.Visits
                .AsNoTracking()
                .Where(v => v.VisitorId == visitor.Value &&
                            v.TourId != null &&
                            tourIds.Contains(v.TourId.Value) &&
                            v.Status == VisitStatus.Completed)
                .Select(v => v.TourId!.Value)
                .Distinct()
                .ToListAsync())
                .ToHashSet()
            : [];

        var candidates = validVersions
            .Select(v =>
            {
                var orderedArtifacts = v.Items.OrderBy(i => i.OrderNo).Select(i => i.ArtifactId).ToArray();
                var tourTopicIds = orderedArtifacts
                    .SelectMany(aid => topicsByArtifact.TryGetValue(aid, out var tids) ? tids : [])
                    .Distinct()
                    .OrderBy(id => id)
                    .ToArray();

                return new TourRecommender.CandidateTour(
                    TourId: v.TourId,
                    TourVersionId: v.Id,
                    VersionNo: v.VersionNo,
                    Title: VisitorText(v.Title, v.TitleEn),
                    Description: VisitorText(v.Description, v.DescriptionEn),
                    EstimatedMinutes: v.EstimatedMinutes,
                    ArtifactIds: orderedArtifacts,
                    TopicIds: tourTopicIds,
                    TopicNames: topicNames,
                    AlreadyCompletedByVisitor: visitorCompletedTours.Contains(v.TourId),
                    CompletedVisitCount: completedCounts.GetValueOrDefault(v.TourId, 0));
            })
            .ToList();

        return TourRecommender.Recommend(candidates, request.TopicIds ?? [], request.AvailableMinutes);
    }

    public async Task<SavedRouteDto> SaveRouteAsync(Guid visitor, SaveRouteRequest request)
    {
        if (request.AvailableMinutes is < 1 or > 1440)
        {
            throw new ExperienceException("Thời lượng có sẵn không hợp lệ.");
        }

        var now = UtcNow;
        var version = await db.Set<TourVersion>()
            .AsNoTracking()
            .Include(v => v.Items.Where(i => db.Artifacts.Any(a => a.Id == i.ArtifactId)).OrderBy(i => i.OrderNo))
            .SingleOrDefaultAsync(v => v.Id == request.TourVersionId)
            ?? throw new ExperienceException("Không tìm thấy phiên bản tour.", 404);

        if (version.Items.Count == 0) throw new ExperienceException("Tour không còn điểm dừng.", 409);
        if (!version.IsPublicAt(now))
        {
            throw new ExperienceException("Chỉ có thể lưu phiên bản tour đang công khai.", 400);
        }

        var tour = await db.Set<Tour>()
            .AsNoTracking()
            .SingleOrDefaultAsync(t => t.Id == version.TourId)
            ?? throw new ExperienceException("Không tìm thấy tour.", 404);

        if (!await db.Museums.AnyAsync(m => m.Id == tour.MuseumId && m.IsActive))
        {
            throw new ExperienceException("Không tìm thấy bảo tàng.", 404);
        }

        if (tour.OperationalStatus == TourOperationalStatuses.Archived)
        {
            throw new ExperienceException("Tuyến tham quan này đã được lưu trữ, không thể lưu lộ trình.", 409);
        }

        if (tour.OperationalStatus == TourOperationalStatuses.Paused)
        {
            throw new ExperienceException("Tuyến tham quan này đang tạm ngưng nhận khách mới, không thể lưu lộ trình lúc này.", 409);
        }

        var orderedStopIds = version.Items.OrderBy(i => i.OrderNo).Select(i => i.ArtifactId).ToArray();
        var activeStopCount = await db.Artifacts.CountAsync(a => orderedStopIds.Contains(a.Id) && a.MuseumId == tour.MuseumId && a.IsActive);
        if (activeStopCount != orderedStopIds.Length)
        {
            throw new ExperienceException("Tuyến hiện có hiện vật đang tạm bảo trì hoặc ngừng trưng bày, không thể lưu lộ trình lúc này.", 409);
        }

        if (!await CommerceService.HasActiveDigitalPassAsync(db, tour.MuseumId, visitor, now))
        {
            throw new ExperienceException(CommerceService.TourPassRequiredMessage, 403);
        }

        var distinctTopics = (request.TopicIds ?? [])
            .Where(id => id > 0)
            .Distinct()
            .OrderBy(id => id)
            .ToArray();

        var orderedArtifacts = version.Items.OrderBy(i => i.OrderNo).Select(i => i.ArtifactId).ToArray();

        var artifactTopics = await db.ArtifactTopics
            .AsNoTracking()
            .Where(at => orderedArtifacts.Contains(at.ArtifactId) && at.Topic.IsActive)
            .Select(at => new { at.TopicId, TopicName = at.Topic.Name })
            .ToListAsync();

        var topicNames = artifactTopics
            .GroupBy(x => x.TopicId)
            .ToDictionary(g => g.Key, g => g.First().TopicName);

        var candidate = new TourRecommender.CandidateTour(
            TourId: tour.Id,
            TourVersionId: version.Id,
            VersionNo: version.VersionNo,
            Title: VisitorText(version.Title, version.TitleEn),
            Description: VisitorText(version.Description, version.DescriptionEn),
            EstimatedMinutes: version.EstimatedMinutes,
            ArtifactIds: orderedArtifacts,
            TopicIds: topicNames.Keys.OrderBy(id => id).ToArray(),
            TopicNames: topicNames,
            AlreadyCompletedByVisitor: false,
            CompletedVisitCount: 0);

        var scored = TourRecommender.ScoreCandidate(candidate, distinctTopics, request.AvailableMinutes);
        var serializedTopics = JsonSerializer.Serialize(distinctTopics);

        var existingSaved = await db.Set<SavedRoute>()
            .OrderByDescending(r => r.SavedAt)
            .FirstOrDefaultAsync(r => r.VisitorId == visitor && r.TourVersionId == version.Id);

        if (existingSaved is not null)
        {
            existingSaved.TopicIdsJson = serializedTopics;
            existingSaved.AvailableMinutes = request.AvailableMinutes;
            existingSaved.Score = scored.TotalScore;
            existingSaved.Explanation = scored.Explanation;
            existingSaved.SavedAt = now;
            await db.SaveChangesAsync();
            return MapSavedRoute(existingSaved, version, orderedArtifacts, distinctTopics);
        }

        var saved = new SavedRoute
        {
            VisitorId = visitor,
            MuseumId = tour.MuseumId,
            TourId = tour.Id,
            TourVersionId = version.Id,
            TopicIdsJson = serializedTopics,
            AvailableMinutes = request.AvailableMinutes,
            Score = scored.TotalScore,
            Explanation = scored.Explanation,
            SavedAt = now
        };

        db.Add(saved);
        await db.SaveChangesAsync();

        return MapSavedRoute(saved, version, orderedArtifacts, distinctTopics);
    }

    public async Task<IReadOnlyList<SavedRouteDto>> ListSavedRoutesAsync(Guid visitor, int? museumId)
    {
        var query = db.Set<SavedRoute>()
            .AsNoTracking()
            .Where(r => r.VisitorId == visitor);

        if (museumId.HasValue)
        {
            query = query.Where(r => r.MuseumId == museumId.Value);
        }

        var routes = await query
            .OrderByDescending(r => r.SavedAt)
            .ThenByDescending(r => r.Id)
            .ToListAsync();

        if (routes.Count == 0)
        {
            return [];
        }

        var versionIds = routes.Select(r => r.TourVersionId).Distinct().ToArray();
        var versions = await db.Set<TourVersion>()
            .AsNoTracking()
            .Include(v => v.Items.Where(i => db.Artifacts.Any(a => a.Id == i.ArtifactId)).OrderBy(i => i.OrderNo))
            .Where(v => versionIds.Contains(v.Id))
            .ToDictionaryAsync(v => v.Id);

        var tourIds = routes.Select(r => r.TourId).Distinct().ToArray();
        var tourOps = await db.Set<Tour>()
            .AsNoTracking()
            .Where(t => tourIds.Contains(t.Id))
            .Select(t => new { t.Id, t.OperationalStatus })
            .ToDictionaryAsync(t => t.Id, t => t.OperationalStatus);

        var allArtifactIds = versions.Values
            .SelectMany(v => v.Items.Select(i => i.ArtifactId))
            .Distinct()
            .ToArray();
        var activeArtifactIds = allArtifactIds.Length == 0
            ? new HashSet<int>()
            : (await db.Artifacts
                .AsNoTracking()
                .Where(a => allArtifactIds.Contains(a.Id) && a.IsActive)
                .Select(a => a.Id)
                .ToListAsync())
                .ToHashSet();

        return routes
            .Where(r => versions.ContainsKey(r.TourVersionId))
            .Select(r =>
            {
                var v = versions[r.TourVersionId];
                var artifacts = v.Items.OrderBy(i => i.OrderNo).Select(i => i.ArtifactId).ToArray();
                var topics = DeserializeTopicIds(r.TopicIdsJson);
                var opStatus = tourOps.GetValueOrDefault(r.TourId, TourOperationalStatuses.Active);
                var unavailable = artifacts.Count(aid => !activeArtifactIds.Contains(aid));
                return MapSavedRoute(r, v, artifacts, topics, opStatus, unavailable);
            })
            .ToList();
    }

    public async Task<SavedRouteDto> GetSavedRouteAsync(Guid visitor, int savedRouteId)
    {
        var route = await db.Set<SavedRoute>()
            .AsNoTracking()
            .SingleOrDefaultAsync(r => r.Id == savedRouteId && r.VisitorId == visitor)
            ?? throw new ExperienceException("Không tìm thấy lộ trình đã lưu.", 404);

        var version = await db.Set<TourVersion>()
            .AsNoTracking()
            .Include(v => v.Items.Where(i => db.Artifacts.Any(a => a.Id == i.ArtifactId)).OrderBy(i => i.OrderNo))
            .SingleOrDefaultAsync(v => v.Id == route.TourVersionId)
            ?? throw new ExperienceException("Không tìm thấy phiên bản tour đã lưu.", 404);

        var artifacts = version.Items.OrderBy(i => i.OrderNo).Select(i => i.ArtifactId).ToArray();
        var topics = DeserializeTopicIds(route.TopicIdsJson);
        var opStatus = await db.Set<Tour>()
            .AsNoTracking()
            .Where(t => t.Id == route.TourId)
            .Select(t => t.OperationalStatus)
            .SingleOrDefaultAsync() ?? TourOperationalStatuses.Active;
        var activeArtifactIds = artifacts.Length == 0
            ? new HashSet<int>()
            : (await db.Artifacts
                .AsNoTracking()
                .Where(a => artifacts.Contains(a.Id) && a.IsActive)
                .Select(a => a.Id)
                .ToListAsync())
                .ToHashSet();
        var unavailable = artifacts.Count(aid => !activeArtifactIds.Contains(aid));
        return MapSavedRoute(route, version, artifacts, topics, opStatus, unavailable);
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static DateTime NormalizeUtc(DateTime value) =>
        value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };

    private static string VisitorText(string original, string? english) =>
        System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "en" && !string.IsNullOrWhiteSpace(english) ? english : original;

    private static void LocalizePublicVersion(TourVersion version)
    {
        version.Title = VisitorText(version.Title, version.TitleEn);
        version.Description = VisitorText(version.Description, version.DescriptionEn);
    }

    private static void ProjectPublicVersionOntoTour(Tour tour, TourVersion publicVersion)
    {
        // Public responses must not serialize submitted/draft navigation entries.
        tour.Versions = [publicVersion];
        LocalizePublicVersion(publicVersion);
        tour.Title = publicVersion.Title;
        tour.Description = publicVersion.Description;
        tour.EstimatedMinutes = publicVersion.EstimatedMinutes;
        tour.Status = "published";
        tour.Items = publicVersion.Items
            .OrderBy(i => i.OrderNo)
            .Select(i => new TourItem
            {
                Id = i.Id,
                TourId = tour.Id,
                ArtifactId = i.ArtifactId,
                OrderNo = i.OrderNo
            })
            .ToList();
    }

    private async Task SyncTourSummaryFromVersionAsync(Tour tour, TourVersion version)
    {
        tour.Title = version.Title;
        tour.Description = version.Description;
        tour.EstimatedMinutes = version.EstimatedMinutes;
        tour.Status = "published";

        // Nếu đã có lượt tham quan cũ gắn vào tour_items thì không xóa tour_items để bảo toàn khóa ngoại lịch sử.
        if (await db.Visits.AnyAsync(v => v.TourId == tour.Id))
        {
            return;
        }

        await db.Entry(tour).Collection(x => x.Items).LoadAsync();
        db.RemoveRange(tour.Items);
        await db.SaveChangesAsync();

        tour.Items = version.Items
            .OrderBy(i => i.OrderNo)
            .Select(i => new TourItem
            {
                TourId = tour.Id,
                ArtifactId = i.ArtifactId,
                OrderNo = i.OrderNo
            })
            .ToList();
    }

    private static int[] DeserializeTopicIds(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<int[]>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static bool SnapshotContainsArtifactId(string? snapshotJson, int artifactId)
    {
        if (string.IsNullOrWhiteSpace(snapshotJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(snapshotJson);
            if (!doc.RootElement.TryGetProperty("stops", out var stops) || stops.ValueKind != JsonValueKind.Array)
            {
                return false;
            }
            foreach (var stop in stops.EnumerateArray())
            {
                if (stop.ValueKind == JsonValueKind.Object &&
                    stop.TryGetProperty("artifactId", out var prop) &&
                    prop.TryGetInt32(out var stopArtifactId) &&
                    stopArtifactId == artifactId)
                {
                    return true;
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static SavedRouteDto MapSavedRoute(
        SavedRoute route,
        TourVersion version,
        IReadOnlyList<int> artifactIds,
        IReadOnlyList<int> topicIds,
        string? tourOperationalStatus = null,
        int unavailableStopCount = 0) =>
        new(
            Id: route.Id,
            MuseumId: route.MuseumId,
            TourId: route.TourId,
            TourVersionId: route.TourVersionId,
            VersionNo: version.VersionNo,
            Title: VisitorText(version.Title, version.TitleEn),
            Description: VisitorText(version.Description, version.DescriptionEn),
            EstimatedMinutes: version.EstimatedMinutes,
            ArtifactIds: artifactIds,
            TopicIds: topicIds,
            AvailableMinutes: route.AvailableMinutes,
            Score: route.Score,
            Explanation: route.Explanation,
            SavedAt: route.SavedAt)
        {
            VersionStatus = version.Status,
            TourOperationalStatus = tourOperationalStatus,
            UnavailableStopCount = unavailableStopCount
        };

    private async Task<IReadOnlyList<TourVersionReviewItemDto>> BuildReviewItemsAsync(
        IReadOnlyList<TourVersion> versions,
        IReadOnlyDictionary<int, (int MuseumId, string MuseumName)> tourMeta)
    {
        var allArtifactIds = versions
            .SelectMany(v => v.Items.Select(i => i.ArtifactId))
            .Distinct()
            .ToArray();

        var artifacts = allArtifactIds.Length == 0
            ? []
            : await db.Artifacts
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Include(a => a.Gallery)
                .Include(a => a.ArtifactTopics)
                    .ThenInclude(at => at.Topic)
                .Where(a => allArtifactIds.Contains(a.Id))
                .ToDictionaryAsync(a => a.Id);

        var tourIds = versions.Select(v => v.TourId).Distinct().ToArray();
        if (tourIds.Length > 0)
        {
            var distinctMuseums = tourMeta.Values.Select(m => m.MuseumId).Where(id => id > 0).Distinct().ToArray();
            foreach (var mid in distinctMuseums)
            {
                await VisitProgressService.ExpireStaleVisitsAsync(db, UtcNow, museumId: mid);
            }
        }
        var visitStats = tourIds.Length == 0
            ? []
            : await db.Visits
                .AsNoTracking()
                .Where(v => v.TourId != null && tourIds.Contains(v.TourId.Value))
                .GroupBy(v => new { v.TourId, v.TourVersionId, v.Status })
                .Select(g => new { TourId = g.Key.TourId!.Value, g.Key.TourVersionId, g.Key.Status, Count = g.Count() })
                .ToListAsync();

        return versions
            .Select(v =>
            {
                var (museumId, museumName) = tourMeta.TryGetValue(v.TourId, out var meta)
                    ? meta
                    : (0, string.Empty);

                var activeCount = visitStats
                    .Where(s => (s.TourVersionId == v.Id || (s.TourVersionId == null && v.VersionNo == 1 && s.TourId == v.TourId)) && s.Status == VisitStatus.InProgress)
                    .Sum(s => s.Count);
                var completedCount = visitStats
                    .Where(s => (s.TourVersionId == v.Id || (s.TourVersionId == null && v.VersionNo == 1 && s.TourId == v.TourId)) && s.Status == VisitStatus.Completed)
                    .Sum(s => s.Count);

                var stops = v.Items
                    .OrderBy(i => i.OrderNo)
                    .Select(i =>
                    {
                        if (artifacts.TryGetValue(i.ArtifactId, out var art))
                        {
                            var topics = art.ArtifactTopics?
                                .Where(at => at.Topic is { IsActive: true })
                                .OrderBy(at => at.Topic.Name)
                                .Select(at => at.Topic.Name)
                                .ToList() ?? [];

                            var isAvailable = art.IsActive && art.DeletedAt is null;
                            var unavailableReason = isAvailable
                                ? null
                                : (art.DeletedAt is not null ? "Hiện vật đã ngừng trưng bày" : (art.UnavailableReason ?? "Tạm bảo trì / ngừng trưng bày"));

                            return new TourVersionStopDetailDto(
                                OrderNo: i.OrderNo,
                                ArtifactId: i.ArtifactId,
                                ArtifactName: art.Name,
                                ArtifactCode: art.Code,
                                QrCode: art.QrCode,
                                GalleryId: art.GalleryId,
                                GalleryName: art.Gallery?.Name,
                                TopicNames: topics,
                                IsAvailable: isAvailable,
                                UnavailableReason: unavailableReason);
                        }

                        return new TourVersionStopDetailDto(
                            OrderNo: i.OrderNo,
                            ArtifactId: i.ArtifactId,
                            ArtifactName: $"Hiện vật #{i.ArtifactId}",
                            ArtifactCode: null,
                            QrCode: null,
                            GalleryId: null,
                            GalleryName: null,
                            TopicNames: [],
                            IsAvailable: false,
                            UnavailableReason: "Hiện vật không còn tồn tại");
                    })
                    .ToList();

                var unavailableStopCount = stops.Count(s => !s.IsAvailable);

                return new TourVersionReviewItemDto(
                    VersionId: v.Id,
                    TourId: v.TourId,
                    MuseumId: museumId,
                    MuseumName: museumName,
                    VersionNo: v.VersionNo,
                    Title: v.Title,
                    Description: v.Description,
                    EstimatedMinutes: v.EstimatedMinutes,
                    Status: v.Status,
                    PublicAt: v.PublicAt,
                    CreatedBy: v.CreatedBy,
                    CreatedAt: v.CreatedAt,
                    SubmittedBy: v.SubmittedBy,
                    SubmittedAt: v.SubmittedAt,
                    ReviewedBy: v.ReviewedBy,
                    ReviewedAt: v.ReviewedAt,
                    ReviewNote: v.ReviewNote,
                    StopCount: stops.Count,
                    Stops: stops,
                    ActiveVisitorCount: activeCount,
                    CompletedVisitCount: completedCount,
                    TitleEn: v.TitleEn,
                    DescriptionEn: v.DescriptionEn,
                    UnavailableStopCount: unavailableStopCount,
                    WithdrawnBy: v.WithdrawnBy,
                    WithdrawnAt: v.WithdrawnAt,
                    WithdrawReason: v.WithdrawReason);
            })
            .ToList();
    }
}
