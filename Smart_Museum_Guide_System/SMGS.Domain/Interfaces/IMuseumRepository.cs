using SMGS.Domain.Entities;

namespace SMGS.Domain.Interfaces;

public record MuseumDeactivationResult(
    bool Found,
    bool AlreadyInactive,
    int ActivePaidOrders,
    int InProgressVisits,
    int CancelledPendingOrders);

public interface IMuseumRepository
{
    Task<(IList<MuseumDiscoveryItem> Items, int TotalCount)> DiscoverAsync(MuseumDiscoveryQuery query, CancellationToken cancellationToken = default);
    Task<Museum?> GetByIdAsync(int id, CancellationToken cancellationToken = default);
    Task<(IList<Museum> Items, int TotalCount)> GetPagedAsync(string? keyword, bool? isActive, int page, int pageSize);
    Task<bool> ExistsByNameAsync(string name, int? excludeId = null);
    Task<T> WriteCategoriesAsync<T>(Func<Task<T>> write) => write();
    Task<bool> CategoriesAreActiveAsync(int[] ids) => Task.FromResult(false);
    Task<Museum> CreateAsync(Museum museum);
    Task UpdateAsync(Museum museum);
    async Task<MuseumDeactivationResult> DeactivateAsync(int id, CancellationToken cancellationToken = default)
    {
        var museum = await GetByIdAsync(id, cancellationToken);
        if (museum is null) return new(false, false, 0, 0, 0);
        if (!museum.IsActive) return new(true, true, 0, 0, 0);
        museum.IsActive = false;
        await UpdateAsync(museum);
        return new(true, false, 0, 0, 0);
    }
}
