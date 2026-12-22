using System.Globalization;
using System.Numerics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SMGS.Application.DTOs.IndoorMap;
using SMGS.Application.Services;
using SMGS.Domain.Entities;
using SMGS.Domain.Interfaces;
using SMGS.Infrastructure.Data;
using SMGS.Infrastructure.Services;
using SMGS.Application.DTOs.Experience;

namespace SMGS.Infrastructure.Repositories;

public class ArtifactRepository(ApplicationDbContext db) : IArtifactRepository
{
    private IQueryable<Artifact> DetailedQuery => db.Artifacts
        .Include(a => a.Museum)
        .Include(a => a.Gallery).ThenInclude(g => g!.Floor)
        .Include(a => a.Model3D)
        .Include(a => a.Translations)
        .Include(a => a.Museum).ThenInclude(m => m!.Translations)
        .Include(a => a.MediaItems)
        .Include(a => a.ArtifactTopics)
            .ThenInclude(at => at.Topic);

    public async Task<Artifact?> GetByIdAsync(int id)
    {
        return await DetailedQuery.FirstOrDefaultAsync(a => a.Id == id);
    }

    public Task<(IList<Artifact> Items, int TotalCount)> GetPagedAsync(
        int? museumId, int? galleryId, string? keyword, bool? isActive, int page, int pageSize)
        => GetPagedAsync(museumId, galleryId, null, keyword, isActive, page, pageSize);

    public async Task<(IList<Artifact> Items, int TotalCount)> GetPagedAsync(
        int? museumId, int? galleryId, int? topicId, string? keyword, bool? isActive, int page, int pageSize)
    {
        var query = DetailedQuery.AsNoTracking().AsQueryable();

        if (museumId.HasValue)
            query = query.Where(a => a.MuseumId == museumId.Value);

        if (galleryId.HasValue)
            query = query.Where(a => a.GalleryId == galleryId.Value);

        if (topicId.HasValue)
            query = query.Where(a => a.ArtifactTopics.Any(at => at.TopicId == topicId.Value));

        if (isActive.HasValue)
            query = query.Where(a => a.IsActive == isActive.Value);

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var kw = keyword.Trim().ToLower();
            query = query.Where(a =>
                a.Name.ToLower().Contains(kw) ||
                a.Translations.Any(t => t.Name.ToLower().Contains(kw)) ||
                (a.Code != null && a.Code.ToLower().Contains(kw)) ||
                (a.QrCode != null && a.QrCode.ToLower().Contains(kw)));
        }

        var totalCount = await query.CountAsync();

        var items = await query
            .OrderByDescending(a => a.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        return (items, totalCount);
    }

    public async Task<Dictionary<int, ArtifactIndoorPlacement>> GetIndoorPlacementsAsync(IReadOnlyCollection<int> artifactIds)
    {
        if (artifactIds.Count == 0)
            return [];

        var ids = artifactIds.Distinct().ToArray();
        var rows = await (
            from marker in db.MapMarkers.AsNoTracking()
            join map in db.IndoorMaps.AsNoTracking() on marker.IndoorMapId equals map.Id
            join floor in db.Floors.AsNoTracking() on map.FloorId equals (int?)floor.Id into floorGroup
            from floor in floorGroup.DefaultIfEmpty()
            where marker.ArtifactId != null && ids.Contains(marker.ArtifactId.Value)
            select new
            {
                ArtifactId = marker.ArtifactId!.Value,
                marker.X,
                marker.Y,
                marker.GalleryId,
                marker.IsActive,
                MapId = map.Id,
                MapName = map.Name,
                MapNameEn = map.NameEn,
                map.PublishedAt,
                map.RoomZonesJson,
                FloorName = floor == null ? null : floor.Name,
                FloorNameEn = floor == null ? null : floor.NameEn,
                FloorLevelNo = floor == null ? (int?)null : floor.LevelNo
            }).ToListAsync();

        if (rows.Count == 0)
            return [];

        var bestByArtifact = rows
            .GroupBy(r => r.ArtifactId)
            .Select(g => g
                .OrderByDescending(r => r.IsActive)
                .ThenByDescending(r => r.PublishedAt.HasValue)
                .ThenBy(r => r.MapId)
                .First())
            .ToList();

        var zonesByMap = new Dictionary<int, List<RoomZone>>();
        var resolvedGalleryIds = new HashSet<int>();
        var matchedZonesByArtifact = new Dictionary<int, RoomZone?>();

        foreach (var row in bestByArtifact)
        {
            if (!zonesByMap.TryGetValue(row.MapId, out var zones))
            {
                zones = [];
                if (!string.IsNullOrWhiteSpace(row.RoomZonesJson))
                {
                    try
                    {
                        zones = JsonSerializer.Deserialize<List<RoomZone>>(row.RoomZonesJson) ?? [];
                    }
                    catch (JsonException)
                    {
                        zones = [];
                    }
                }
                zonesByMap[row.MapId] = zones;
            }

            var matchedZone = zones.FirstOrDefault(z =>
                z?.Points is { Count: >= 3 } && RoomBoundaries.Contains(z, new ZonePoint(row.X, row.Y)));
            matchedZonesByArtifact[row.ArtifactId] = matchedZone;

            var galleryId = row.GalleryId ?? matchedZone?.GalleryId;
            if (galleryId.HasValue)
                resolvedGalleryIds.Add(galleryId.Value);
        }

        var galleriesById = resolvedGalleryIds.Count > 0
            ? await db.Galleries.AsNoTracking()
                .Include(g => g.Floor)
                .Where(g => resolvedGalleryIds.Contains(g.Id))
                .ToDictionaryAsync(g => g.Id)
            : new Dictionary<int, Gallery>();

        var result = new Dictionary<int, ArtifactIndoorPlacement>(bestByArtifact.Count);
        foreach (var row in bestByArtifact)
        {
            matchedZonesByArtifact.TryGetValue(row.ArtifactId, out var zone);
            var galleryId = row.GalleryId ?? zone?.GalleryId;
            Gallery? gallery = null;
            if (galleryId.HasValue)
                galleriesById.TryGetValue(galleryId.Value, out gallery);

            result[row.ArtifactId] = new ArtifactIndoorPlacement(
                row.ArtifactId,
                row.MapId,
                row.MapName,
                row.MapNameEn,
                row.PublishedAt.HasValue,
                row.FloorName ?? gallery?.Floor?.Name,
                row.FloorNameEn ?? gallery?.Floor?.NameEn,
                row.FloorLevelNo ?? gallery?.Floor?.LevelNo,
                galleryId,
                gallery?.Name ?? zone?.GalleryName,
                gallery?.NameEn);
        }

        return result;
    }

    public async Task<bool> ExistsByQrCodeAsync(string qrCode, int? excludeId = null)
    {
        var normalized = qrCode.Trim();
        var query = db.Artifacts.IgnoreQueryFilters().Where(a => a.QrCode == normalized);

        if (excludeId.HasValue)
            query = query.Where(a => a.Id != excludeId.Value);

        return await query.AnyAsync();
    }

    public async Task<bool> ExistsByNameAsync(int museumId, string name, int? excludeId = null)
    {
        var normalized = name.Trim().ToLower();
        var query = db.Artifacts.Where(a =>
            a.MuseumId == museumId &&
            a.Name.ToLower() == normalized);

        if (excludeId.HasValue)
            query = query.Where(a => a.Id != excludeId.Value);

        return await query.AnyAsync();
    }

    private async Task<bool> ExistsByCodeAsync(int museumId, string code, int? excludeId = null)
    {
        var normalized = code.Trim().ToLower();
        var query = db.Artifacts.IgnoreQueryFilters().Where(a =>
            a.MuseumId == museumId &&
            a.Code != null &&
            a.Code.ToLower() == normalized);

        if (excludeId.HasValue)
            query = query.Where(a => a.Id != excludeId.Value);

        return await query.AnyAsync();
    }

    public async Task<Artifact?> GetByQrCodeAsync(string qrCode)
    {
        var normalized = qrCode.Trim();
        return await DetailedQuery
            .FirstOrDefaultAsync(a => a.QrCode == normalized);
    }

    public async Task<(Artifact? Created, string? Error)> CreateAsync(
        Artifact artifact, IReadOnlyCollection<int> topicIds)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        if (await LockMuseumAsync(artifact.MuseumId) is null)
            return (null, "Không tìm thấy bảo tàng.");

        if (string.IsNullOrWhiteSpace(artifact.Name))
            return (null, "Tên hiện vật không được để trống.");

        if (await ExistsByNameAsync(artifact.MuseumId, artifact.Name))
            return (null, "Tên hiện vật đã tồn tại trong bảo tàng này.");

        if (artifact.GalleryId is int galleryId)
        {
            var gallery = await (from g in db.Galleries.Include(x => x.Floor)
                    join floor in db.Floors on g.FloorId equals floor.Id
                    join building in db.Buildings on floor.BuildingId equals building.Id
                    where g.Id == galleryId && building.MuseumId == artifact.MuseumId
                    select g).FirstOrDefaultAsync();
            if (gallery is null)
                return (null, "Phòng trưng bày không thuộc bảo tàng của hiện vật.");
            artifact.Gallery = gallery;
        }

        var ids = topicIds.Distinct().ToArray();
        if (ids.Length > 0)
        {
            var topics = await db.Topics
                .Where(t => ids.Contains(t.Id) && t.MuseumId == artifact.MuseumId && t.IsActive)
                .ToListAsync();
            if (topics.Count != ids.Length)
                return (null, "Một hoặc nhiều chủ đề không thuộc bảo tàng của hiện vật hoặc đã ngừng hoạt động.");

            foreach (var topic in topics)
                artifact.ArtifactTopics.Add(new ArtifactTopic { Topic = topic, AssignedAt = artifact.CreatedAt });
        }

        if (string.IsNullOrWhiteSpace(artifact.Code))
        {
            var codes = await db.Artifacts.IgnoreQueryFilters()
                .Where(a => a.MuseumId == artifact.MuseumId && a.Code != null && a.Code.ToUpper().StartsWith("HV"))
                .Select(a => a.Code!)
                .ToListAsync();

            var largest = BigInteger.Zero;
            foreach (var code in codes)
                if (BigInteger.TryParse(code.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                    largest = BigInteger.Max(largest, number);

            artifact.Code = "HV" + (largest + 1).ToString("D3", CultureInfo.InvariantCulture);
            if (artifact.Code.Length > 100)
                return (null, "Đã hết mã hiện vật tự động cho bảo tàng này.");
        }
        else if (await ExistsByCodeAsync(artifact.MuseumId, artifact.Code))
        {
            return (null, "Mã hiện vật đã tồn tại trong bảo tàng này.");
        }

        if (artifact.GalleryId is int roomId && (await GalleryMaintenance.Closed(db, artifact.MuseumId)).Contains(roomId))
            return (null, "Phòng đang bảo trì. Vui lòng chọn phòng khác.");
        db.Artifacts.Add(artifact);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return (artifact, null);
    }

    public async Task<bool> UpdateAsync(Artifact artifact, bool checkCode = false)
    {
        await using var transaction = db.Database.CurrentTransaction == null ? await db.Database.BeginTransactionAsync() : null;
        await LockMuseumAsync(artifact.MuseumId);
        var closed = await GalleryMaintenance.Closed(db, artifact.MuseumId);
        if (closed.Count > 0)
        {
            var original = await db.Artifacts.AsNoTracking().Where(a => a.Id == artifact.Id).Select(a => a.GalleryId).SingleOrDefaultAsync();
            if (closed.Contains(original ?? 0) || closed.Contains(artifact.GalleryId ?? 0))
                throw new ExperienceException("Phòng đang bảo trì. Hãy mở lại phòng trước khi thay đổi hiện vật.", 409);
        }
        if (checkCode)
        {
            if (await ExistsByNameAsync(artifact.MuseumId, artifact.Name, artifact.Id))
                return false;
            if (!string.IsNullOrWhiteSpace(artifact.Code) &&
                await ExistsByCodeAsync(artifact.MuseumId, artifact.Code, artifact.Id))
                return false;
        }

        if (db.Entry(artifact).State == EntityState.Detached)
            db.Artifacts.Update(artifact);
        await db.SaveChangesAsync();
        if (artifact.GalleryId != artifact.Gallery?.Id)
        {
            artifact.Gallery = artifact.GalleryId is int updatedGalleryId
                ? await db.Galleries.AsNoTracking().Include(g => g.Floor).FirstOrDefaultAsync(g => g.Id == updatedGalleryId)
                : null;
        }
        if (transaction is not null)
            await transaction.CommitAsync();
        return true;
    }

    public async Task<ArtifactDeletionResult> DeleteHiddenAsync(int id)
    {
        await using var tx = db.Database.CurrentTransaction == null ? await db.Database.BeginTransactionAsync() : null;
        var museumId = await db.Artifacts.Where(a => a.Id == id).Select(a => a.MuseumId).SingleOrDefaultAsync();
        await LockMuseumAsync(museumId);
        var closed = await GalleryMaintenance.Closed(db, museumId);
        if (closed.Count > 0 && await db.Artifacts.AnyAsync(a => a.Id == id && closed.Contains(a.GalleryId ?? 0)))
            throw new ExperienceException("Không thể xóa hiện vật khi phòng đang bảo trì.", 409);
        var archived = await db.Artifacts.Where(a => a.Id == id && !a.IsActive)
            .ExecuteUpdateAsync(update => update.SetProperty(a => a.DeletedAt, DateTime.UtcNow));
        if (tx != null) await tx.CommitAsync();
        if (archived != 0) return ArtifactDeletionResult.Deleted;
        return await db.Artifacts.AnyAsync(a => a.Id == id)
            ? ArtifactDeletionResult.Active : ArtifactDeletionResult.NotFound;
    }

    private Task<Museum?> LockMuseumAsync(int id) => db.Museums
        .FromSqlInterpolated($"SELECT * FROM museums WHERE \"Id\" = {id} FOR UPDATE")
        .AsNoTracking().SingleOrDefaultAsync();
}
