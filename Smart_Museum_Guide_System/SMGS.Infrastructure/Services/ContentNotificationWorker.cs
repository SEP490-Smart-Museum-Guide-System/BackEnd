using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SMGS.Application.Interfaces;
using SMGS.Domain.Constants;
using SMGS.Domain.Entities;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Services;

public sealed class ContentNotificationWorker(IServiceScopeFactory scopes, ILogger<ContentNotificationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // A bounded batch and SKIP LOCKED permit multiple API instances safely.
                for (int i = 0; i < 20 && !stoppingToken.IsCancellationRequested; i++)
                    if (!await DispatchOneAsync(stoppingToken)) break;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogError(ex, "Content notification delivery failed; event retained for retry"); }
            try { await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
        }
    }

    public async Task<bool> DispatchOneAsync(CancellationToken token)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var publisher = scope.ServiceProvider.GetRequiredService<INotificationPublisher>();
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var pending = await db.ContentNotificationEvents.FromSqlRaw(
            "SELECT * FROM content_notification_events ORDER BY \"Id\" LIMIT 1 FOR UPDATE SKIP LOCKED").ToListAsync(token);
        var item = pending.SingleOrDefault();
        if (item is null) return false;
        var version = await db.ArtifactContentVersions.Include(v => v.Content).ThenInclude(c => c.Artifact)
            .SingleAsync(v => v.Id == item.VersionId, token);
        // Serialize cleanup with other deliveries and publication for this language.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM artifact_contents WHERE \"Id\" = {version.ArtifactContentId} FOR UPDATE", token);
        var artifact = version.Content.Artifact;
        var lang = version.Content.LanguageCode.ToUpperInvariant();
        if (item.Kind == NotificationTypes.ContentSubmitted)
            await publisher.NotifyArtifactCuratorsAsync(artifact.Id, item.ActorId, item.Kind,
                $"Nội dung hiện vật chờ duyệt: {artifact.Name}",
                $"Phiên bản v{version.VersionNo} ({lang}) của hiện vật \"{artifact.Name}\" đã được gửi chờ thẩm định.",
                NotificationReferenceTypes.ArtifactContent, version.Id.ToString(), $"/artifact-contents/{version.Id}");
        else if (version.CreatedBy != item.ActorId)
        {
            var approved = item.Kind == NotificationTypes.ContentApproved;
            await publisher.NotifyUserAsync(version.CreatedBy, item.Kind,
                $"Nội dung hiện vật {(approved ? "đã được duyệt" : "bị từ chối")}: {artifact.Name}",
                approved ? $"Phiên bản v{version.VersionNo} ({lang}) đã được phê duyệt và xuất bản."
                    : $"Phiên bản v{version.VersionNo} ({lang}) bị từ chối. Lý do: {version.ReviewNote}",
                NotificationReferenceTypes.ArtifactContent, version.Id.ToString(),
                $"/artifacts/{artifact.Id}/contents/versions", artifact.MuseumId);
        }
        // NotificationService uses the same scoped DbContext: notification rows and event
        // removal commit together. Failure or shutdown rolls both back for a later retry.
        db.ContentNotificationEvents.Remove(item);
        await db.SaveChangesAsync(token);
        await db.PruneArtifactHistoryAsync(version.ArtifactContentId, token);
        await transaction.CommitAsync(token);
        return true;
    }
}
