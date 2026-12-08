using Microsoft.EntityFrameworkCore;
using Npgsql;
using SMGS.Domain.Constants;
using SMGS.Domain.Entities;
using SMGS.Domain.Interfaces;
using SMGS.Infrastructure.Data;
namespace SMGS.Infrastructure.Repositories;

public class ArtifactContentRepository(ApplicationDbContext db) : IArtifactContentRepository
{
    public bool DefersNotifications => true;
    private IQueryable<ArtifactContentVersion> Query => db.ArtifactContentVersions.Include(v => v.Content)
        .ThenInclude(c => c.Artifact).ThenInclude(a => a.Translations);
    public async Task<(List<ArtifactContentVersion> Items, int TotalCount)> GetPagedAsync(int? museumId, int? artifactId, string? status, int page, int pageSize, Guid? scopeUserId = null)
    {
        var query = Query.AsNoTracking();
        // Apply assignments before Count/Skip/Take so neither rows nor totals leak across scopes.
        if (scopeUserId.HasValue) query = query.Where(v => db.StaffAssignments.Any(a =>
            a.UserId == scopeUserId.Value && a.MuseumId == v.Content.Artifact.MuseumId &&
            (a.ArtifactId == v.Content.ArtifactId ||
             (a.ArtifactId == null && (a.GalleryId == null || a.GalleryId == v.Content.Artifact.GalleryId)))));
        if (museumId.HasValue) query = query.Where(v => v.Content.Artifact.MuseumId == museumId);
        if (artifactId.HasValue) query = query.Where(v => v.Content.ArtifactId == artifactId);
        if (status is not null) query = query.Where(v => v.Status == status);
        var count = await query.CountAsync();
        return (await query.OrderByDescending(v => v.CreatedAt).ThenByDescending(v => v.Id).Skip((int)Math.Min((long)(page - 1) * pageSize, int.MaxValue)).Take(pageSize).ToListAsync(), count);
    }
    public Task<ArtifactContentVersion?> GetByIdAsync(int id) => Query.FirstOrDefaultAsync(v => v.Id == id);
    public Task<ArtifactContentVersion?> FindSubmissionAsync(Guid userId, Guid submissionId) => Query.AsNoTracking()
        .SingleOrDefaultAsync(v => v.CreatedBy == userId && v.SubmissionId == submissionId);
    public Task<List<ArtifactContentVersion>> GetHistoryAsync(int artifactId, string? languageCode) => Query.AsNoTracking()
        .Where(v => v.Content.ArtifactId == artifactId && (languageCode == null || v.Content.LanguageCode == languageCode))
        .OrderBy(v => v.Content.LanguageCode).ThenByDescending(v => v.VersionNo).ToListAsync();

    public Task<bool> IsValidAudioAsync(int artifactId, string audioUrl) =>
        ContentAudio.TryGetMediaId(audioUrl, artifactId, out var mediaId)
            ? db.ArtifactMedias.AnyAsync(m => m.Id == mediaId && m.ArtifactId == artifactId && m.MediaType == "audio")
            : Task.FromResult(false);

    public Task<bool> IsValidEvidenceAsync(int artifactId, string evidenceUrl) =>
        ContentAudio.TryGetMediaId(evidenceUrl, artifactId, out var mediaId)
            ? db.ArtifactMedias.AnyAsync(m => m.Id == mediaId && m.ArtifactId == artifactId && (m.MediaType == "document" || m.MediaType == "image"))
            : Task.FromResult(false);
    public Task<ArtifactContentVersion?> GetPublishedAsync(int artifactId, string languageCode) => Query.AsNoTracking()
        .FirstOrDefaultAsync(v => v.Content.ArtifactId == artifactId && v.Content.LanguageCode == languageCode
            && v.IsCurrent && v.Status == ContentStatuses.Published && v.Content.Artifact.IsActive);
    public async Task<bool> CreateAsync(int artifactId, string languageCode, ArtifactContentVersion version)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        // Serialize attaching and deleting audio/evidence records so references cannot become dangling.
        if (version.AudioUrl is not null)
        {
            if (!ContentAudio.TryGetMediaId(version.AudioUrl, artifactId, out var mediaId)) return false;
            var audio = await db.ArtifactMedias.FromSqlInterpolated($"SELECT * FROM artifact_medias WHERE \"Id\" = {mediaId} FOR UPDATE").SingleOrDefaultAsync();
            if (audio is null || audio.ArtifactId != artifactId || audio.MediaType != "audio") return false;
        }
        if (version.EvidenceFileUrl is not null)
        {
            if (!ContentAudio.TryGetMediaId(version.EvidenceFileUrl, artifactId, out var evidenceMediaId)) return false;
            var evidenceMedia = await db.ArtifactMedias.FromSqlInterpolated($"SELECT * FROM artifact_medias WHERE \"Id\" = {evidenceMediaId} FOR UPDATE").SingleOrDefaultAsync();
            if (evidenceMedia is null || evidenceMedia.ArtifactId != artifactId || (evidenceMedia.MediaType != "document" && evidenceMedia.MediaType != "image")) return false;
            if (string.IsNullOrWhiteSpace(version.EvidenceFileName)) version.EvidenceFileName = evidenceMedia.FileName;
        }
        var content = await db.ArtifactContents.Include(c => c.Artifact).Include(c => c.Versions)
            .FirstOrDefaultAsync(c => c.ArtifactId == artifactId && c.LanguageCode == languageCode);
        if (content is null)
        {
            content = new ArtifactContent { ArtifactId = artifactId, LanguageCode = languageCode,
                Artifact = await db.Artifacts.SingleAsync(a => a.Id == artifactId) };
            db.ArtifactContents.Add(content);
        }
        version.VersionNo = content.Versions.Select(v => v.VersionNo).DefaultIfEmpty(0).Max() + 1;
        version.Content = content;
        content.Revision = Guid.NewGuid();
        db.ArtifactContentVersions.Add(version);
        db.ContentNotificationEvents.Add(new() { Version = version, Kind = NotificationTypes.ContentSubmitted, ActorId = version.CreatedBy });
        if (!await SaveAsync()) return false;
        await transaction.CommitAsync();
        return true;
    }
    public async Task<bool> ReviewAsync(ArtifactContentVersion version, Guid reviewerId, bool approve, string? note)
    {
        if (version.Status != ContentStatuses.PendingReview) return false;
        await using var transaction = await db.Database.BeginTransactionAsync();
        try
        {
            version.Content.Revision = Guid.NewGuid();
            if (approve)
            {
                var current = await db.ArtifactContentVersions.Where(v => v.ArtifactContentId == version.ArtifactContentId && v.IsCurrent).ToListAsync();
                foreach (var old in current) { old.IsCurrent = false; old.Status = ContentStatuses.Archived; }
            }
            // Release the unique current-version slot before publishing the replacement.
            // Both saves are atomic, and the parent revision detects concurrent reviews.
            await db.SaveChangesAsync();
            if (approve)
                await db.PruneArtifactHistoryAsync(version.ArtifactContentId);
            version.Status = approve ? ContentStatuses.Published : ContentStatuses.Rejected;
            version.IsCurrent = approve;
            version.ReviewedBy = reviewerId;
            version.ReviewedAt = DateTime.UtcNow;
            version.ReviewNote = note;
            version.PublishedAt = approve ? version.ReviewedAt : null;
            db.ContentNotificationEvents.Add(new() { Version = version,
                Kind = approve ? NotificationTypes.ContentApproved : NotificationTypes.ContentRejected, ActorId = reviewerId });
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            return true;
        }
        catch (DbUpdateConcurrencyException) { db.ChangeTracker.Clear(); return false; }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        { db.ChangeTracker.Clear(); return false; }
    }
    public async Task<List<ArtifactContentVersion>> GetAllPublishedByArtifactIdAsync(int artifactId)
    {
        return await Query.AsNoTracking()
            .Where(v => v.Content.ArtifactId == artifactId
                && v.IsCurrent
                && v.Status == ContentStatuses.Published
                && v.Content.Artifact.IsActive)
            .OrderBy(v => v.Content.LanguageCode)
            .ToListAsync();
    }

    private async Task<bool> SaveAsync()
    {
        try { await db.SaveChangesAsync(); return true; }
        catch (DbUpdateConcurrencyException) { db.ChangeTracker.Clear(); return false; }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        { db.ChangeTracker.Clear(); return false; }
    }
}
