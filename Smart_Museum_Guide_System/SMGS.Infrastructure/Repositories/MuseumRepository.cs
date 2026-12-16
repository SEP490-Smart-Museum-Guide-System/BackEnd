using Microsoft.EntityFrameworkCore;
using SMGS.Domain.Entities;
using SMGS.Domain.Interfaces;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Repositories;

public class MuseumRepository(ApplicationDbContext db) : IMuseumRepository
{
    public async Task<(IList<MuseumDiscoveryItem> Items, int TotalCount)> DiscoverAsync(
        MuseumDiscoveryQuery request, CancellationToken cancellationToken = default)
    {
        var museums = db.Museums.AsNoTracking().Include(m => m.Translations).Include(m => m.Categories).ThenInclude(x => x.Category).AsSplitQuery().AsQueryable();
        if (request.CategoryId is int categoryId)
            museums = museums.Where(m => m.Categories.Any(x => x.CategoryId == categoryId && x.Category.IsActive));
        if (request.IsActive.HasValue)
            museums = museums.Where(m => m.IsActive == request.IsActive.Value);
        if (request.CityCode is not null)
            museums = museums.Where(m => m.CityCode == request.CityCode);
        if (!string.IsNullOrWhiteSpace(request.Keyword))
        {
            var keyword = request.Keyword.Trim().ToLower();
            museums = museums.Where(m => m.Name.ToLower().Contains(keyword)
                || (m.Address != null && m.Address.ToLower().Contains(keyword))
                || m.Translations.Any(t => t.Name.ToLower().Contains(keyword)
                    || (t.Address != null && t.Address.ToLower().Contains(keyword))));
        }

        var total = await museums.CountAsync(cancellationToken);
        const double radians = Math.PI / 180;
        var latitude = request.Latitude ?? 0;
        var longitude = request.Longitude ?? 0;
        var hasOrigin = request.Latitude.HasValue;
        // Clamp floating point rounding at identical/antipodal coordinates.
        var query = museums.Select(m => new
        {
            Museum = m,
            DistanceKm = hasOrigin && m.Latitude != null && m.Longitude != null
                && m.Latitude >= -90 && m.Latitude <= 90 && m.Longitude >= -180 && m.Longitude <= 180
                ? (double?)(12742 * Math.Asin(Math.Sqrt(Math.Min(1, Math.Max(0,
                    Math.Pow(Math.Sin(((double)m.Latitude.Value - latitude) * radians / 2), 2)
                    + Math.Cos(latitude * radians) * Math.Cos((double)m.Latitude.Value * radians)
                    * Math.Pow(Math.Sin(((double)m.Longitude.Value - longitude) * radians / 2), 2))))))
                : null
        });
        query = request.SortBy == "distance"
            ? query.OrderBy(m => m.DistanceKm == null).ThenBy(m => m.DistanceKm).ThenBy(m => m.Museum.Id)
            : request.SortBy == "name"
                ? query.OrderBy(m => request.LanguageCode == "en"
                    ? m.Museum.Translations.Where(t => t.LanguageCode == "en").Select(t => t.Name).FirstOrDefault() ?? m.Museum.Name
                    : m.Museum.Name).ThenBy(m => m.Museum.Id)
                : request.SortBy == "default"
                    ? query.OrderBy(m => m.Museum.Id)
                    : query.OrderByDescending(m => m.Museum.CreatedAt).ThenBy(m => m.Museum.Id);
        var items = await query.Skip((request.Page - 1) * request.PageSize).Take(request.PageSize)
            .ToListAsync(cancellationToken);
        return (items.Select(m => new MuseumDiscoveryItem(m.Museum, m.DistanceKm)).ToList(), total);
    }

    public async Task<Museum?> GetByIdAsync(int id, CancellationToken cancellationToken = default)
    {
        return await db.Museums.Include(m => m.Translations).Include(m => m.Categories).ThenInclude(x => x.Category).AsSplitQuery().FirstOrDefaultAsync(m => m.Id == id, cancellationToken);
    }

    public async Task<(IList<Museum> Items, int TotalCount)> GetPagedAsync(
        string? keyword, bool? isActive, int page, int pageSize)
    {
        var query = db.Museums.Include(m => m.Translations).Include(m => m.Categories).ThenInclude(x => x.Category).AsSplitQuery().AsQueryable();

        if (isActive.HasValue)
            query = query.Where(m => m.IsActive == isActive.Value);

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var kw = keyword.Trim().ToLower();
            query = query.Where(m => m.Name.ToLower().Contains(kw)
                                  || (m.Address != null && m.Address.ToLower().Contains(kw))
                                  || m.Translations.Any(t => t.Name.ToLower().Contains(kw)
                                      || (t.Address != null && t.Address.ToLower().Contains(kw))));
        }

        var totalCount = await query.CountAsync();

        var items = await query
            .OrderByDescending(m => m.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        return (items, totalCount);
    }

    public async Task<bool> ExistsByNameAsync(string name, int? excludeId = null)
    {
        var normalized = name.Trim().ToLower();
        var query = db.Museums.Where(m => m.Name.ToLower() == normalized);

        if (excludeId.HasValue)
            query = query.Where(m => m.Id != excludeId.Value);

        return await query.AnyAsync();
    }

    public Task<T> WriteCategoriesAsync<T>(Func<Task<T>> write) => db.WriteMuseumCategoriesAsync(write);

    public async Task<bool> CategoriesAreActiveAsync(int[] ids) =>
        await db.Set<MuseumCategory>().CountAsync(x => x.IsActive && ids.Contains(x.Id)) == ids.Length;

    public async Task<Museum> CreateAsync(Museum museum)
    {
        // The multipart controller owns the transaction when saving a cover image.
        await using var transaction = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync()
            : null;
        db.Museums.Add(museum);
        await db.SaveChangesAsync();
        var building = new Building { MuseumId = museum.Id, Name = "Tòa nhà chính" };
        db.Buildings.Add(building);
        await db.SaveChangesAsync();
        db.Floors.Add(new Floor { BuildingId = building.Id, LevelNo = 0, Name = "Tầng trệt" });
        await db.SaveChangesAsync();
        if (transaction is not null) await transaction.CommitAsync();
        return museum;
    }

    public async Task UpdateAsync(Museum museum)
    {
        if (db.Entry(museum).State == EntityState.Detached) db.Museums.Update(museum);
        await db.SaveChangesAsync();
    }

    private static TimeZoneInfo VisitTimeZone => TimeZoneInfo.FindSystemTimeZoneById(
        OperatingSystem.IsWindows() ? "SE Asia Standard Time" : "Asia/Ho_Chi_Minh");

    public async Task<MuseumDeactivationResult> DeactivateAsync(int id, CancellationToken cancellationToken = default)
    {
        var useTx = db.Database.IsNpgsql() || !string.Equals(db.Database.ProviderName, "Microsoft.EntityFrameworkCore.InMemory", StringComparison.Ordinal);
        await using var transaction = useTx && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        var museum = db.Database.IsNpgsql()
            ? await db.Museums
                .FromSqlInterpolated($"SELECT * FROM museums WHERE \"Id\" = {id} FOR UPDATE")
                .SingleOrDefaultAsync(cancellationToken)
            : await db.Museums.SingleOrDefaultAsync(m => m.Id == id, cancellationToken);

        if (museum is null)
            return new(false, false, 0, 0, 0);

        if (!museum.IsActive)
            return new(true, true, 0, 0, 0);

        var utcNow = DateTime.UtcNow;
        var localToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utcNow, VisitTimeZone));

        var activePaidOrders = await db.PurchaseOrders.AsNoTracking()
            .CountAsync(o => o.MuseumId == id
                && o.Status == "paid"
                && o.CancelledAt == null
                && (o.VisitDate >= localToday || (o.ExpiresAt != null && o.ExpiresAt > utcNow)),
                cancellationToken);

        var inProgressVisits = await db.Visits.AsNoTracking()
            .CountAsync(v => v.MuseumId == id && v.Status == VisitStatus.InProgress, cancellationToken);

        if (activePaidOrders > 0 || inProgressVisits > 0)
        {
            if (transaction is not null) await transaction.RollbackAsync(cancellationToken);
            return new(true, false, activePaidOrders, inProgressVisits, 0);
        }

        museum.IsActive = false;

        var activeProducts = await db.CommerceProducts
            .Where(p => p.MuseumId == id && p.IsActive)
            .ToListAsync(cancellationToken);
        foreach (var product in activeProducts)
            product.IsActive = false;

        var activeTicketVouchers = await db.Set<VoucherOffer>()
            .Where(v => v.Target == "ticket" && v.MuseumId == id && v.IsActive)
            .ToListAsync(cancellationToken);
        foreach (var offer in activeTicketVouchers)
            offer.IsActive = false;

        var pendingOrders = await db.PurchaseOrders
            .Where(o => o.MuseumId == id && o.Status == "pending" && o.CancelledAt == null)
            .ToListAsync(cancellationToken);

        if (pendingOrders.Count > 0)
        {
            var pendingOrderIds = pendingOrders.Select(o => o.Id).ToArray();
            var walletPaymentsByOrder = (await db.WalletTransactions
                .Where(t => t.OrderId != null && pendingOrderIds.Contains(t.OrderId.Value) && t.Type == "payment")
                .GroupBy(t => t.OrderId!.Value)
                .Select(g => new { OrderId = g.Key, Paid = -g.Sum(t => t.Amount) })
                .ToListAsync(cancellationToken))
                .ToDictionary(x => x.OrderId, x => x.Paid);

            var vouchersByOrder = (await db.Set<RedeemedVoucher>()
                .Where(v => v.OrderId != null && pendingOrderIds.Contains(v.OrderId.Value))
                .ToListAsync(cancellationToken))
                .GroupBy(v => v.OrderId!.Value)
                .ToDictionary(g => g.Key, g => g.ToList());

            var pendingAttempts = await db.PaymentAttempts
                .Where(a => pendingOrderIds.Contains(a.OrderId) && a.Status == "pending")
                .ToListAsync(cancellationToken);

            foreach (var order in pendingOrders)
            {
                var walletPaid = walletPaymentsByOrder.GetValueOrDefault(order.Id, 0m);
                var refund = Math.Min(order.Amount, Math.Max(0m, walletPaid));
                order.RefundedAmount = refund;
                if (refund > 0m)
                {
                    db.WalletTransactions.Add(new WalletTransaction
                    {
                        UserId = order.BuyerId,
                        OrderId = order.Id,
                        Amount = refund,
                        Currency = order.Currency,
                        Type = "refund",
                        Description = $"Hoàn tiền ví do bảo tàng ngừng hoạt động (đơn {order.Id:N})",
                        CreatedAt = utcNow
                    });
                }

                if (vouchersByOrder.TryGetValue(order.Id, out var vouchers))
                {
                    foreach (var voucher in vouchers)
                    {
                        voucher.OrderId = null;
                        voucher.CheckoutRequestId = null;
                        voucher.DiscountAmount = 0m;
                    }
                }

                order.Status = "cancelled";
                order.CancelledAt = utcNow;
            }

            foreach (var attempt in pendingAttempts)
            {
                attempt.Status = "failed";
                attempt.FailureReason = "Bảo tàng ngừng hoạt động.";
                attempt.CompletedAt = utcNow;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return new(true, false, 0, 0, pendingOrders.Count);
    }
}
