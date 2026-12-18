using SMGS.Domain.Entities;

namespace SMGS.Domain.Interfaces;

public enum ArtifactDeletionResult { Deleted, NotFound, Active }

public record ArtifactIndoorPlacement(
    int ArtifactId,
    int IndoorMapId,
    string MapName,
    string? MapNameEn,
    bool IsPublished,
    string? FloorName,
    string? FloorNameEn,
    int? FloorLevelNo,
    int? RoomGalleryId,
    string? RoomGalleryName,
    string? RoomGalleryNameEn);

public interface IArtifactRepository
{
    Task<Artifact?> GetByIdAsync(int id);
    Task<(IList<Artifact> Items, int TotalCount)> GetPagedAsync(
        int? museumId, int? galleryId, string? keyword, bool? isActive, int page, int pageSize);
    Task<(IList<Artifact> Items, int TotalCount)> GetPagedAsync(
        int? museumId, int? galleryId, int? topicId, string? keyword, bool? isActive, int page, int pageSize)
        => GetPagedAsync(museumId, galleryId, keyword, isActive, page, pageSize);
    Task<Dictionary<int, ArtifactIndoorPlacement>> GetIndoorPlacementsAsync(IReadOnlyCollection<int> artifactIds)
        => Task.FromResult(new Dictionary<int, ArtifactIndoorPlacement>());
    Task<bool> ExistsByQrCodeAsync(string qrCode, int? excludeId = null);
    Task<bool> ExistsByNameAsync(int museumId, string name, int? excludeId = null) => Task.FromResult(false);
    Task<Artifact?> GetByQrCodeAsync(string qrCode) => Task.FromResult<Artifact?>(null);
    Task<(Artifact? Created, string? Error)> CreateAsync(Artifact artifact, IReadOnlyCollection<int> topicIds);
    Task<bool> UpdateAsync(Artifact artifact, bool checkCode = false);
    Task<ArtifactDeletionResult> DeleteHiddenAsync(int id);
}
