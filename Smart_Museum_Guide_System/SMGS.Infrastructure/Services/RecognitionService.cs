using Microsoft.EntityFrameworkCore;
using SMGS.Application.DTOs.Experience;
using SMGS.Application.Interfaces;
using SMGS.Domain.Entities;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Services;

public class RecognitionService(ApplicationDbContext db, IVisitProgressService progress, IDailyQuizService daily,
    IGamificationService rewards, TimeProvider clock, IPersonalizedTourService personalizedTours) : IRecognitionService
{
    public async Task<ArtifactCollectionDto> GetCollectionAsync(Guid user, int? museumId, int page, int pageSize)
    {
        var (skip, take) = ExperienceAccess.Page(page, pageSize);
        // Group verified history so repeat/concurrent scans always produce one collection entry.
        var discoveries = db.Set<RecognitionHistory>().AsNoTracking()
            .Where(h => h.UserId == user && h.IsSuccess && (h.Method == "qr" || h.Method == "image") && h.ArtifactId != null)
            .GroupBy(h => h.ArtifactId)
            .Select(g => new { ArtifactId = g.Key, FirstDiscoveredAt = g.Min(h => h.RecognizedAt) });
        var english = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "en";
        var collection = from discovery in discoveries
                         join artifact in db.Artifacts.AsNoTracking() on discovery.ArtifactId equals artifact.Id
                         select new {
                             Artifact = artifact, discovery.FirstDiscoveredAt,
                             Name = english ? artifact.Translations.Where(t => t.LanguageCode == "en")
                                 .Select(t => t.Name).FirstOrDefault() ?? artifact.Name : artifact.Name,
                             MuseumName = english ? artifact.Museum!.Translations.Where(t => t.LanguageCode == "en")
                                 .Select(t => t.Name).FirstOrDefault() ?? artifact.Museum.Name : artifact.Museum!.Name
                         };
        var totalCollected = await collection.CountAsync();
        var museumRows = await collection.Select(x => new { Id = x.Artifact.MuseumId, Name = x.MuseumName })
            .Distinct().OrderBy(m => m.Name).ThenBy(m => m.Id).ToListAsync();
        var museums = museumRows.Select(m => new CollectionMuseum(m.Id, m.Name)).ToList();
        if (museumId.HasValue) collection = collection.Where(x => x.Artifact.MuseumId == museumId.Value);
        var totalCount = await collection.CountAsync();
        var rows = await collection.OrderByDescending(x => x.FirstDiscoveredAt).ThenBy(x => x.Artifact.Id)
            .Skip(skip).Take(take).Select(x => new {
                x.Artifact.Id, x.Name, x.Artifact.MuseumId, x.MuseumName,
                Available = x.Artifact.IsActive && x.Artifact.Museum!.IsActive, x.FirstDiscoveredAt,
                ImageId = x.Artifact.MediaItems.Where(m => m.MediaType == "image")
                    .OrderBy(m => m.SortOrder).ThenBy(m => m.Id).Select(m => (int?)m.Id).FirstOrDefault()
            }).ToListAsync();
        var items = rows.Select(x => new CollectedArtifact(x.Id, x.Name, x.MuseumId, x.MuseumName,
            x.Available, x.Available && x.ImageId.HasValue ? $"/api/artifacts/{x.Id}/media/{x.ImageId}/file" : null,
            x.FirstDiscoveredAt)).ToList();
        return new(items, totalCount, totalCollected, museums, page, (int)Math.Ceiling(totalCount / (double)take));
    }

    public Task<ScanResult> RecordQrAsync(ScanQrRequest request, Guid user)
    {
        if (request.Method is not (null or "qr"))
            throw new ExperienceException("Phương thức nhận diện không hợp lệ.");
        if (request.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(request.QrCode) || request.QrCode.Length > 200)
            throw new ExperienceException("Mã QR không hợp lệ. Vui lòng thử quét lại.");
        return RecordAsync(request.RequestId, user, request.VisitId, request.QrCode.Trim(), null, request.Method == "qr");
    }

    public Task<ScanResult> RecordImageAsync(int artifactId, Guid requestId, Guid user) =>
        RecordAsync(requestId, user, null, null, artifactId, false);

    private async Task<ScanResult> RecordAsync(Guid requestId, Guid user, int? visitId, string? qrCode, int? artifactId, bool confirmedQr)
    {
        var method = artifactId.HasValue ? "image" : "qr";
        await using var tx = await db.Database.BeginTransactionAsync();
        await ExperienceAccess.LockUser(db, user);
        var old = await db.Set<RecognitionHistory>().SingleOrDefaultAsync(x => x.UserId == user && x.RequestId == requestId);
        if (old is not null) {
            var sameArtifact = artifactId.HasValue
                ? old.ArtifactId == artifactId
                : await db.Artifacts.AnyAsync(a => a.Id == old.ArtifactId && a.QrCode == qrCode);
            if (old.Method != method || (visitId.HasValue && old.VisitId != visitId) || !sameArtifact)
                throw new ExperienceException("Yêu cầu đã được dùng cho lần nhận diện khác.", 409);
            return new(old.Id, old.ArtifactId!.Value, old.VisitId, old.RecognizedAt);
        }
        var artifactQuery = db.Artifacts.IgnoreQueryFilters().Include(a => a.Museum);
        var artifact = await (artifactId.HasValue
            ? artifactQuery.SingleOrDefaultAsync(a => a.Id == artifactId)
            : artifactQuery.SingleOrDefaultAsync(a => a.QrCode == qrCode));

        if (artifact is null || artifact.Museum is not { IsActive: true })
        {
            throw new ExperienceException("Không tìm thấy hiện vật khả dụng cho lần nhận diện này.", 404);
        }

        if (artifact.DeletedAt is not null || !artifact.IsActive)
        {
            var reason = string.IsNullOrWhiteSpace(artifact.UnavailableReason) ? "tạm bảo trì" : artifact.UnavailableReason;
            throw new ExperienceException($"Hiện vật \"{artifact.Name}\" đang tạm ngừng trưng bày ({reason}), không thể quét ghi nhận.", 409);
        }
        var now = clock.GetUtcNow().UtcDateTime;
        var effectiveVisitId = visitId ?? await db.Visits
            .Where(v => v.VisitorId == user && v.MuseumId == artifact.MuseumId && v.Status == VisitStatus.InProgress)
            .OrderByDescending(v => v.StartedAt)
            .Select(v => (int?)v.Id)
            .FirstOrDefaultAsync();

        var isTourStop = false;
        if (effectiveVisitId is int vid)
        {
            await progress.RecordQrVisitAsync(user, vid, artifact.Id, now);
            var activeVisit = await db.Visits.AsNoTracking().SingleOrDefaultAsync(v => v.Id == vid);
            if (activeVisit is not null)
            {
                if (activeVisit.TourVersionId is int tvId)
                {
                    isTourStop = await db.Set<TourVersionItem>().AnyAsync(x => x.TourVersionId == tvId && x.ArtifactId == artifact.Id);
                }
                else if (activeVisit.TourId is int tId)
                {
                    isTourStop = await db.Set<TourItem>().AnyAsync(x => x.TourId == tId && x.ArtifactId == artifact.Id);
                }
                else if (activeVisit.PersonalizedTourId is Guid personalId)
                {
                    var plan = await personalizedTours.Get(personalId, user, default);
                    isTourStop = plan.Stops.Any(stop => stop.ArtifactId == artifact.Id);
                }
            }
        }

        var history = new RecognitionHistory { UserId = user, VisitId = effectiveVisitId, ArtifactId = artifact.Id, RecognizedAt = now,
            Method = method, ConfirmedQrScan = confirmedQr,
            IsSuccess = true, RequestId = requestId };
        db.Add(history); await db.SaveChangesAsync();
        await daily.UnlockAsync(history);
        var points = isTourStop ? await rewards.AwardScanPointsAsync(user, artifact.Id) : 0;
        await db.SaveChangesAsync(); var badges = await rewards.EvaluateBadgesAsync(user); await db.SaveChangesAsync(); await tx.CommitAsync();
        return new(history.Id, artifact.Id, history.VisitId, now) { IsTourStop = isTourStop, PointsAwarded = points, NewBadges = badges.Select(b => new EarnedBadge(b.Id, b.Name)).ToList() };
    }
    public async Task<IReadOnlyList<RecognitionHistory>> GetHistoryAsync(Guid user, int page, int pageSize)
    {
        var (skip, take) = ExperienceAccess.Page(page, pageSize);
        return await db.Set<RecognitionHistory>().AsNoTracking().Where(x => x.UserId == user).OrderByDescending(x => x.Id).Skip(skip).Take(take).ToListAsync();
    }
}
