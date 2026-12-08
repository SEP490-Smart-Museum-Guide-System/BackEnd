using SMGS.Domain.Entities;
namespace SMGS.Domain.Interfaces;
public interface IArtifactContentRepository
{
    bool DefersNotifications => false;
    Task<(List<ArtifactContentVersion> Items, int TotalCount)> GetPagedAsync(int? museumId, int? artifactId, string? status, int page, int pageSize, Guid? scopeUserId = null);
    Task<ArtifactContentVersion?> GetByIdAsync(int id);
    Task<ArtifactContentVersion?> GetPublishedAsync(int artifactId, string languageCode);
    Task<bool> CreateAsync(int artifactId, string languageCode, ArtifactContentVersion version);
    Task<bool> ReviewAsync(ArtifactContentVersion version, Guid reviewerId, bool approve, string? note);
    Task<bool> IsValidAudioAsync(int artifactId, string audioUrl) => Task.FromResult(false);
    Task<bool> IsValidEvidenceAsync(int artifactId, string evidenceUrl) => Task.FromResult(false);
    Task<ArtifactContentVersion?> FindSubmissionAsync(Guid userId, Guid submissionId) => Task.FromResult<ArtifactContentVersion?>(null);
    async Task<List<ArtifactContentVersion>> GetHistoryAsync(int artifactId, string? languageCode)
    {
        var rows = new List<ArtifactContentVersion>();
        for (var page = 1; ; page++)
        {
            var (items, total) = await GetPagedAsync(null, artifactId, null, page, 100);
            rows.AddRange(items);
            if (items.Count == 0 || rows.Count >= total) break;
        }
        return rows.Where(v => languageCode == null || v.Content.LanguageCode == languageCode).ToList();
    }

    /// <summary>
    /// Lấy tất cả nội dung đã xuất bản cho một hiện vật (tất cả ngôn ngữ).
    /// </summary>
    Task<List<ArtifactContentVersion>> GetAllPublishedByArtifactIdAsync(int artifactId) => Task.FromResult(new List<ArtifactContentVersion>());
}
