using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SMGS.Application.DTOs.Commerce;
using SMGS.Application.Interfaces;
using SMGS.Domain.Entities;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Services;

public partial class CommerceService(ApplicationDbContext db,
    Microsoft.Extensions.Options.IOptions<SePayOptions>? sepayOptions = null,
    TimeProvider? timeProvider = null,
    INotificationPublisher? notifications = null) : ICommerceService
{
    public Task EnsureMuseumManagement(int museumId, Guid staff, bool admin) => StaffAccess(museumId, staff, admin);
    private async Task StaffAccess(int museum, Guid user, bool admin)
    {
        if (!admin && !await db.StaffAssignments.AnyAsync(a => a.UserId == user && a.MuseumId == museum
            && a.GalleryId == null && a.ArtifactId == null))
            throw new CommerceException("Bạn không được phân công quản lý bảo tàng này.", 403);
        if (!await db.Museums.AnyAsync(m => m.Id == museum)) throw new CommerceException("Không tìm thấy bảo tàng.", 404);
    }

    private static int[] ResourceIds(string json) => JsonSerializer.Deserialize<int[]>(json)!;
    private static ProductResponse Map(CommerceProduct p) => new(p.Id, p.MuseumId, p.Name, p.Kind, p.Price,
        p.Currency, p.Seats, p.ValidityHours, ResourceIds(p.ResourceIdsJson), p.IsActive);
    private static OrderResponse Map(PurchaseOrder o) => new(o.Id, o.MuseumId, o.ProductName, o.ProductKind,
        o.Amount, o.Currency, o.Seats, o.ValidityHours, o.VisitDate, ResourceIds(o.ResourceIdsJson), o.BuyerName,
        JsonSerializer.Deserialize<Dictionary<string, string>>(o.BuyerDetailsJson)!, o.Status, o.CreatedAt, o.PaidAt, o.ExpiresAt)
    {
        RefundedAmount = o.RefundedAmount,
        CancelledAt = o.CancelledAt,
        DigitalCancelledAt = o.DigitalCancelledAt
    };
    private async Task<PurchaseOrder> LockOrder(Guid id) => await db.PurchaseOrders
        .FromSqlInterpolated($"SELECT * FROM purchase_orders WHERE \"Id\" = {id} FOR UPDATE")
        .SingleOrDefaultAsync() ?? throw new CommerceException("Không tìm thấy đơn hàng.", 404);
    private static void Owner(PurchaseOrder order, Guid buyer)
    {
        if (order.BuyerId != buyer) throw new CommerceException("Không tìm thấy đơn hàng.", 404);
    }
    private static void Paid(PurchaseOrder order)
    {
        if (order.Status != "paid" || order.ExpiresAt == null || order.ExpiresAt <= DateTime.UtcNow)
            throw new CommerceException("Gói chưa thanh toán hoặc đã hết hạn.", 409);
    }
    private static DateTime ScheduledExpiry(DateOnly date, int validityHours) => VisitDateStartUtc(date).AddHours(validityHours);
    private static int PaymentValidityHours(PurchaseOrder order) =>
        order.ProductKind == CombinedKind ? Math.Min(24, order.ValidityHours) : order.ValidityHours;
    private static void EnsureBookingUsable(DateOnly date, int validityHours)
    {
        if (ScheduledExpiry(date, validityHours) <= DateTime.UtcNow)
            throw new CommerceException("Thời hạn sử dụng của gói cho ngày đã chọn đã hết.", 409);
    }

    public async Task<IReadOnlyList<CommerceResource>> Resources(int museumId) => await db.CommerceResources
        .AsNoTracking().Where(r => r.MuseumId == museumId).OrderBy(r => r.Id).ToListAsync();

    public async Task<CommerceResource> ConfigureResource(int museumId, int? id, ResourceRequest r, Guid staff, bool admin)
    {
        await StaffAccess(museumId, staff, admin);
        if (r.Kind != "digital") throw new CommerceException("Chỉ hỗ trợ dịch vụ số.");
        if (r.ArtifactId != null && (r.Kind != "digital" || !await db.Artifacts.AnyAsync(a => a.Id == r.ArtifactId && a.MuseumId == museumId)))
            throw new CommerceException("Hiện vật phải thuộc bảo tàng và là nội dung số.");
        if (r.ArtifactId != null && await db.CommerceResources.AnyAsync(x => x.ArtifactId == r.ArtifactId && x.Id != id))
            throw new CommerceException("Hiện vật đã có cấu hình quyền truy cập.", 409);
        var resource = id == null ? new CommerceResource { MuseumId = museumId } :
            await db.CommerceResources.SingleOrDefaultAsync(x => x.Id == id && x.MuseumId == museumId)
                ?? throw new CommerceException("Không tìm thấy dịch vụ.", 404);
        // Resource identity/scope is immutable: existing purchases retain the same entitlement.
        if (id != null && (resource.Kind != r.Kind || resource.ArtifactId != r.ArtifactId || resource.ScopeReference != r.ScopeReference))
            throw new CommerceException("Không đổi phạm vi dịch vụ đã tạo. Hãy tạo dịch vụ mới.", 409);
        resource.Name = r.Name.Trim(); resource.Kind = r.Kind; resource.AccessLevel = r.AccessLevel;
        resource.ArtifactId = r.ArtifactId; resource.ScopeReference = r.ScopeReference;
        if (id == null) db.CommerceResources.Add(resource);
        if (r.ArtifactId != null)
            (await db.Artifacts.SingleAsync(a => a.Id == r.ArtifactId)).AccessLevel = r.AccessLevel;
        await db.SaveChangesAsync(); return resource;
    }

    private async Task EnsureMuseumActive(int museumId)
    {
        if (!await db.Museums.AsNoTracking().AnyAsync(m => m.Id == museumId && m.IsActive))
            throw new CommerceException("Bảo tàng ngừng hoạt động.", 409);
    }

    public async Task<IReadOnlyList<ProductResponse>> Products(int museumId, bool includeInactive, Guid? staff, bool admin)
    {
        if (includeInactive) await StaffAccess(museumId, staff ?? Guid.Empty, admin);
        else if (!await db.Museums.AsNoTracking().AnyAsync(m => m.Id == museumId && m.IsActive)) return [];
        return (await db.CommerceProducts.AsNoTracking().Where(p => p.MuseumId == museumId && p.Kind == "digital" && (includeInactive || p.IsActive))
            .OrderBy(p => p.Id).ToListAsync()).Select(p => !includeInactive && System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "en"
                ? Map(p) with { Name = p.NameEn ?? p.Name, Benefits = p.BenefitsEn ?? p.BenefitsVi } : Map(p) with { Benefits = p.BenefitsVi }).ToList();
    }

    public async Task<ProductResponse> ConfigureProduct(int museumId, int? id, ProductRequest r, Guid staff, bool admin)
    {
        await StaffAccess(museumId, staff, admin);
        if (r.IsActive) await EnsureMuseumActive(museumId);
        if (r.IsActive && r.ValidityHours == null)
            throw new CommerceException("Gói đang mở bán cần cấu hình thời hạn sử dụng.");
        var ids = r.ResourceIds.Distinct().Order().ToArray();
        var resources = await db.CommerceResources.Where(x => ids.Contains(x.Id) && x.MuseumId == museumId).ToListAsync();
        if (ids.Length == 0 || resources.Count != ids.Length) throw new CommerceException("Danh sách dịch vụ phải thuộc bảo tàng.");
        if (r.Kind != "digital" || resources.Any(x => x.Kind != "digital"))
            throw new CommerceException("Gói chỉ được chứa dịch vụ số.");
        var p = id == null ? new CommerceProduct { MuseumId = museumId } :
            await db.CommerceProducts.SingleOrDefaultAsync(x => x.Id == id && x.MuseumId == museumId && x.Kind == "digital")
                ?? throw new CommerceException("Không tìm thấy sản phẩm.", 404);
        p.Name = r.Name.Trim(); p.Kind = r.Kind; p.Price = r.Price; p.Currency = r.Currency;
        p.Seats = r.Seats; p.ValidityHours = r.ValidityHours;
        p.IsActive = r.IsActive; p.ResourceIdsJson = JsonSerializer.Serialize(ids);
        if (id == null) db.CommerceProducts.Add(p);
        await db.SaveChangesAsync(); return Map(p);
    }

    public Task<OrderResponse> CreateOrder(OrderRequest r, Guid buyer) => CreateOrderCore(r, buyer, null, null, null);

    private static string CheckoutRequestHash(OrderRequest r, Guid buyer, int? museumId, int? quantity, int? digitalProductId)
    {
        var canonical = JsonSerializer.Serialize(new
        {
            BuyerId = buyer,
            MuseumId = museumId,
            ProductId = r.ProductId,
            Quantity = quantity,
            DigitalProductId = digitalProductId,
            r.VisitDate,
            r.CustomSeats,
            r.VoucherId,
            BuyerName = r.BuyerName?.Trim(),
            BuyerDetails = r.BuyerDetails?.OrderBy(x => x.Key, StringComparer.Ordinal)
                .Select(x => new { x.Key, x.Value }).ToArray()
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private async Task<OrderResponse?> ReplayCheckout(Guid buyer, Guid requestId, string requestHash)
    {
        var existing = await db.PurchaseOrders.AsNoTracking()
            .SingleOrDefaultAsync(o => o.BuyerId == buyer && o.CheckoutRequestId == requestId);
        if (existing is null) return null;
        if (!string.Equals(existing.CheckoutRequestHash, requestHash, StringComparison.Ordinal))
            throw new CommerceException("Mã checkout này đã được dùng cho nội dung đơn hàng khác.", 409);

        var discount = await db.Set<RedeemedVoucher>().AsNoTracking()
            .Where(v => v.OrderId == existing.Id).Select(v => (decimal?)v.DiscountAmount).SingleOrDefaultAsync();
        return Map(existing) with { VoucherDiscount = discount ?? 0m };
    }

    private async Task<OrderResponse> CreateOrderCore(OrderRequest r, Guid buyer, int? museumId, int? quantity, int? digitalProductId)
    {
        if (r.CheckoutRequestId is not Guid checkoutRequestId || checkoutRequestId == Guid.Empty)
            throw new CommerceException("CheckoutRequestId là bắt buộc và không được để trống.");
        var requestHash = CheckoutRequestHash(r, buyer, museumId, quantity, digitalProductId);
        if (await ReplayCheckout(buyer, checkoutRequestId, requestHash) is { } replay) return replay;

        if (r.BuyerDetails == null || r.BuyerDetails.Count > 30 || r.BuyerDetails.Any(k => k.Key.Length > 100 || k.Value == null || k.Value.Length > 2000))
            throw new CommerceException("Thông tin người mua quá dài hoặc không hợp lệ.");
        var kind = quantity.HasValue ? AdmissionKind : "digital";
        var p = await db.CommerceProducts.AsNoTracking().SingleOrDefaultAsync(p => p.Id == r.ProductId && p.IsActive
            && p.Kind == kind && (!museumId.HasValue || p.MuseumId == museumId.Value))
            ?? throw new CommerceException("Sản phẩm không được mở bán.", 404);
        var ticketAmount = quantity.HasValue ? p.Price * quantity.Value : 0m;
        var admissionSeats = quantity.HasValue ? Math.Max(1, p.Seats) : 0;
        var totalAdmissionPeople = quantity.HasValue ? quantity.Value * admissionSeats : 0;
        if (totalAdmissionPeople > 1000)
            throw new CommerceException("Tổng số người vào cổng cho mỗi đơn tối đa là 1000.");
        if (digitalProductId.HasValue)
        {
            var museum = p.MuseumId;
            p = await db.CommerceProducts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == digitalProductId.Value
                && x.MuseumId == museum && x.Kind == "digital" && x.IsActive && x.Currency == "VND")
                ?? throw new CommerceException("Gói số không được mở bán cùng vé này.", 404);
        }
        if (p.ValidityHours == null) throw new CommerceException("Gói chưa được cấu hình thời hạn sử dụng.", 409);
        if (r.VisitDate < LocalToday() || r.VisitDate > LocalToday().AddYears(1)) throw new CommerceException("Ngày tham quan phải từ hôm nay đến tối đa 1 năm tới.");
        EnsureBookingUsable(r.VisitDate, quantity.HasValue ? Math.Min(24, p.ValidityHours.Value) : p.ValidityHours.Value);
        if (!await db.Museums.AnyAsync(m => m.Id == p.MuseumId && m.IsActive)) throw new CommerceException("Bảo tàng ngừng hoạt động.", 409);
        var seats = p.Kind == "digital" ? p.Seats : totalAdmissionPeople;
        var digitalAmount = p.Kind == "digital" ? p.Price : 0m;
        if (r.CustomSeats is int customSeats)
        {
            if ((quantity.HasValue && !digitalProductId.HasValue) || p.Kind != "digital" || p.Seats < 1)
                throw new CommerceException("Không hỗ trợ số lượng tùy chỉnh cho đơn này.");
            seats = customSeats;
            digitalAmount = Math.Round(p.Price / p.Seats * customSeats, 0, MidpointRounding.AwayFromZero);
        }
        // A transaction plus the database unique index makes concurrent retries converge on one order.
        await using var checkoutTransaction = await db.Database.BeginTransactionAsync();
        if (await ReplayCheckout(buyer, checkoutRequestId, requestHash) is { } transactionReplay)
        {
            await checkoutTransaction.RollbackAsync();
            return transactionReplay;
        }
        if (await db.PurchaseOrders.AsNoTracking().AnyAsync(x => x.BuyerId == buyer && x.ProductId == p.Id
                && x.VisitDate == r.VisitDate && x.Status == "paid" && x.CancelledAt == null && x.DigitalCancelledAt == null))
        {
            await checkoutTransaction.RollbackAsync();
            throw new CommerceException("Bạn đã đặt và thanh toán gói này cho ngày tham quan đã chọn.", 409);
        }
        RedeemedVoucher? voucher = null;
        if (r.VoucherId is long voucherId)
        {
            await ExperienceAccess.LockUser(db, buyer);
            voucher = await db.Set<RedeemedVoucher>().SingleOrDefaultAsync(v => v.Id == voucherId && v.UserId == buyer)
                ?? throw new CommerceException("Không tìm thấy voucher của bạn.", 404);
            if (voucher.OrderId is Guid existingOrderId)
            {
                if (voucher.CheckoutRequestId == checkoutRequestId)
                {
                    var existing = await db.PurchaseOrders.AsNoTracking().SingleAsync(x => x.Id == existingOrderId);
                    if (existing.CheckoutRequestHash != requestHash)
                        throw new CommerceException("Mã checkout này đã được dùng cho nội dung đơn hàng khác.", 409);
                    await checkoutTransaction.RollbackAsync();
                    return Map(existing) with { VoucherDiscount = voucher.DiscountAmount };
                }
                throw new CommerceException("Voucher đã được dùng cho một đơn hàng.", 409);
            }
            if (voucher.ExpiresAt <= (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime)
                throw new CommerceException("Voucher đã hết hạn sử dụng.", 409);
            voucher.DiscountAmount = VoucherService.Discount(voucher, p.MuseumId, p.Currency, ticketAmount, digitalAmount);
            if (voucher.Target == "ticket") ticketAmount -= voucher.DiscountAmount;
            else digitalAmount -= voucher.DiscountAmount;
        }
        var o = new PurchaseOrder { BuyerId = buyer, MuseumId = p.MuseumId, ProductId = p.Id, ProductName = p.Name,
            ProductKind = digitalProductId.HasValue ? CombinedKind : p.Kind,
            Amount = ticketAmount + digitalAmount, Currency = p.Currency,
            Seats = seats, ValidityHours = p.ValidityHours.Value,
            VisitDate = r.VisitDate, ResourceIdsJson = p.ResourceIdsJson,
            BuyerName = r.BuyerName.Trim(), BuyerDetailsJson = JsonSerializer.Serialize(r.BuyerDetails),
            CheckoutRequestId = checkoutRequestId, CheckoutRequestHash = requestHash };
        db.PurchaseOrders.Add(o);
        if (voucher is not null)
        {
            voucher.OrderId = o.Id;
            voucher.CheckoutRequestId = checkoutRequestId;
        }
        if (quantity.HasValue)
            db.Set<AdmissionTicket>().Add(new AdmissionTicket { OrderId = o.Id, Quantity = totalAdmissionPeople,
                Amount = ticketAmount, Code = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)) });
        try
        {
            await db.SaveChangesAsync();
            await checkoutTransaction.CommitAsync();
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: "23505", ConstraintName: "IX_purchase_orders_BuyerId_CheckoutRequestId" })
        {
            await checkoutTransaction.RollbackAsync();
            if (await ReplayCheckout(buyer, checkoutRequestId, requestHash) is { } concurrentReplay) return concurrentReplay;
            throw;
        }
        return Map(o) with { VoucherDiscount = voucher?.DiscountAmount ?? 0 };
    }

    public async Task<IReadOnlyList<OrderResponse>> Orders(Guid buyer, int page, int pageSize) =>
        (await db.PurchaseOrders.AsNoTracking().Where(o => o.BuyerId == buyer).OrderByDescending(o => o.CreatedAt).ThenBy(o => o.Id)
            .Skip((Math.Max(1, page) - 1) * Math.Clamp(pageSize, 1, 100)).Take(Math.Clamp(pageSize, 1, 100)).ToListAsync()).Select(Map).ToList();

    public async Task<WalletResponse> Wallet(Guid user)
    {
        var transactions = await db.WalletTransactions.AsNoTracking().Where(t => t.UserId == user)
            .OrderByDescending(t => t.CreatedAt).Take(100).ToListAsync();
        var balances = await db.WalletTransactions.AsNoTracking().Where(t => t.UserId == user)
            .GroupBy(t => t.Currency).Select(g => new { Currency = g.Key, Balance = g.Sum(t => t.Amount) })
            .OrderBy(x => x.Currency).ToListAsync();
        return new(balances.Select(x => new WalletBalance(x.Currency, x.Balance)).ToList(), transactions);
    }

    public async Task<PaymentAttempt> PayWithWallet(Guid orderId, Guid buyer)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({buyer.ToString()}, 0))");
        var order = await LockOrder(orderId); Owner(order, buyer);
        if (order.Status == "paid")
            return await db.PaymentAttempts.SingleAsync(a => a.OrderId == order.Id && a.Status == "succeeded");
        if (order.Status != "pending") throw new CommerceException("Đơn hàng đã đóng hoặc đã hủy.", 409);
        await EnsureMuseumActive(order.MuseumId);
        if (order.VisitDate < LocalToday()) throw new CommerceException("Ngày tham quan đã qua; không thể thanh toán đơn này.", 409);
        EnsureBookingUsable(order.VisitDate, PaymentValidityHours(order));
        var alreadyPaidByWallet = -(await db.WalletTransactions.Where(t => t.OrderId == order.Id && t.Type == "payment")
            .SumAsync(t => (decimal?)t.Amount) ?? 0m);
        var remaining = Math.Max(0, order.Amount - alreadyPaidByWallet);
        var balance = await db.WalletTransactions.Where(t => t.UserId == buyer && t.Currency == order.Currency)
            .SumAsync(t => (decimal?)t.Amount) ?? 0m;
        if (balance < remaining) throw new CommerceException("Số dư ví không đủ để thanh toán phần còn lại.", 409);
        if (remaining > 0) db.WalletTransactions.Add(new WalletTransaction
        {
            UserId = buyer, OrderId = order.Id, Amount = -remaining, Currency = order.Currency,
            Type = "payment", Description = $"Thanh toán đơn {order.Id:N}"
        });
        var paidAt = DateTime.UtcNow;
        var attempt = await db.PaymentAttempts.SingleOrDefaultAsync(a => a.OrderId == order.Id && a.Status == "pending");
        if (attempt == null)
        {
            attempt = new PaymentAttempt { OrderId = order.Id };
            db.PaymentAttempts.Add(attempt);
        }
        attempt.Status = "succeeded"; attempt.Reference = $"WALLET:{Guid.NewGuid():N}"; attempt.CompletedAt = paidAt;
        CompleteOrder(order, paidAt);
        await db.SaveChangesAsync(); await tx.CommitAsync();
        await NotifyOrderPaidAsync(order);
        return attempt;
    }

    public async Task<CancellationResponse> CancelOrder(Guid orderId, Guid buyer)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({buyer.ToString()}, 0))");
        var order = await LockOrder(orderId); Owner(order, buyer);
        if (order.CancelledAt != null || order.Status == "cancelled") throw new CommerceException("Đơn hàng đã được hủy.", 409);
        if (order.Status is not ("pending" or "paid")) throw new CommerceException("Trạng thái đơn không thể hủy.", 409);

        var walletPaid = -(await db.WalletTransactions.Where(t => t.OrderId == order.Id && t.Type == "payment")
            .SumAsync(t => (decimal?)t.Amount) ?? 0m);
        decimal refund = 0;
        if (order.Status == "paid")
        {
            if (order.ProductKind == CombinedKind)
                throw new CommerceException("Hãy chọn món cần hủy trong đơn mua chung.", 409);
            if (order.ProductKind == AdmissionKind && await db.Set<AdmissionCheckIn>().AnyAsync(c => c.OrderId == order.Id))
                throw new CommerceException("Vé đã được sử dụng và không thể hủy.", 409);
            var museumActive = await db.Museums.AsNoTracking().AnyAsync(m => m.Id == order.MuseumId && m.IsActive);
            var daysBefore = order.VisitDate.DayNumber - LocalToday().DayNumber;
            var rate = !museumActive || daysBefore >= 3 ? 1m : daysBefore == 2 ? 0.5m : 0m;
            refund = decimal.Round(order.Amount * rate, 2, MidpointRounding.AwayFromZero);
            order.RefundedAmount = refund;
        }
        else
        {
            refund = Math.Min(order.Amount, Math.Max(0, walletPaid));
            order.RefundedAmount = refund;
            var voucher = await db.Set<RedeemedVoucher>().SingleOrDefaultAsync(v => v.OrderId == order.Id);
            if (voucher is not null)
            {
                voucher.OrderId = null;
                voucher.CheckoutRequestId = null;
                voucher.DiscountAmount = 0;
            }
        }
        if (refund > 0)
            db.WalletTransactions.Add(new WalletTransaction
            {
                UserId = buyer, OrderId = order.Id, Amount = refund, Currency = order.Currency,
                Type = "refund", Description = $"Hoàn tiền ví khi hủy đơn {order.Id:N}"
            });
        order.Status = "cancelled"; order.CancelledAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        var balance = await db.WalletTransactions.Where(t => t.UserId == buyer && t.Currency == order.Currency)
            .SumAsync(t => (decimal?)t.Amount) ?? 0m;
        await tx.CommitAsync();
        return new(order.Id, order.Status, refund, balance,
            refund > 0 ? "Đã hủy đơn và cộng tiền hoàn vào ví." : "Đã hủy đơn; theo chính sách không có khoản hoàn ví.");
    }

    public async Task<PaymentAttempt> StartPayment(Guid orderId, Guid buyer)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var o = await LockOrder(orderId); Owner(o, buyer);
        if (o.Status != "pending") throw new CommerceException("Đơn hàng đã thanh toán.", 409);
        await EnsureMuseumActive(o.MuseumId);
        if (o.VisitDate < LocalToday()) throw new CommerceException("Ngày tham quan đã qua; không thể thanh toán đơn này.", 409);
        EnsureBookingUsable(o.VisitDate, PaymentValidityHours(o));
        // Repeating a request returns the same pending attempt. Retry after failure creates a new record.
        var attempt = await db.PaymentAttempts.SingleOrDefaultAsync(a => a.OrderId == orderId && a.Status == "pending");
        if (attempt == null) { attempt = new PaymentAttempt { OrderId = orderId }; db.PaymentAttempts.Add(attempt); }
        await db.SaveChangesAsync(); await tx.CommitAsync(); return attempt;
    }

    public async Task<IReadOnlyList<PaymentAttempt>> Transactions(Guid orderId, Guid buyer)
    {
        var o = await db.PurchaseOrders.AsNoTracking().SingleOrDefaultAsync(o => o.Id == orderId)
            ?? throw new CommerceException("Không tìm thấy đơn hàng.", 404);
        Owner(o, buyer);
        return await db.PaymentAttempts.AsNoTracking().Where(a => a.OrderId == orderId).OrderBy(a => a.CreatedAt).ToListAsync();
    }

    public async Task<PaymentAttempt> ConfirmPayment(Guid attemptId, ConfirmPaymentRequest r, Guid staff, bool admin)
    {
        if (!SePay.EnableManualConfirmation)
            throw new CommerceException("Xác nhận thanh toán thủ công đã tắt. Quyền truy cập chỉ được cấp sau xác nhận từ cổng thanh toán.", 403);
        var found = await db.PaymentAttempts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == attemptId)
            ?? throw new CommerceException("Không tìm thấy giao dịch.", 404);
        await using var tx = await db.Database.BeginTransactionAsync();
        var o = await LockOrder(found.OrderId); await StaffAccess(o.MuseumId, staff, admin);
        var a = await db.PaymentAttempts.SingleAsync(a => a.Id == attemptId);
        var status = r.Succeeded ? "succeeded" : "failed";
        var reference = string.IsNullOrWhiteSpace(r.Reference) ? null : r.Reference.Trim();
        if (a.Status != "pending")
        {
            if (a.Status != status || a.Reference != reference) throw new CommerceException("Giao dịch đã được xác nhận với kết quả khác.", 409);
            return a;
        }
        if (o.Status != "pending") throw new CommerceException("Đơn hàng đã thanh toán.", 409);
        if (r.Succeeded)
        {
            await EnsureMuseumActive(o.MuseumId);
            EnsureBookingUsable(o.VisitDate, PaymentValidityHours(o));
        }
        if (r.Succeeded && reference == null) throw new CommerceException("Cần mã tham chiếu xác nhận thanh toán.");
        if (!r.Succeeded && string.IsNullOrWhiteSpace(r.FailureReason)) throw new CommerceException("Cần lý do giao dịch thất bại.");
        if (reference != null && await db.PaymentAttempts.AnyAsync(x => x.Id != a.Id && x.Reference == reference))
            throw new CommerceException("Mã tham chiếu đã được sử dụng.", 409);
        a.Status = status; a.Reference = reference; a.FailureReason = r.Succeeded ? null : r.FailureReason?.Trim();
        a.ConfirmedBy = staff; a.CompletedAt = DateTime.UtcNow;
        if (r.Succeeded)
        {
            CompleteOrder(o, a.CompletedAt.Value);
        }
        await db.SaveChangesAsync(); await tx.CommitAsync();
        if (r.Succeeded)
        {
            await NotifyOrderPaidAsync(o);
        }
        return a;
    }

    private async Task NotifyOrderPaidAsync(PurchaseOrder o)
    {
        if (notifications is null || o.BuyerId == Guid.Empty) return;
        await notifications.NotifyUserAsync(
            o.BuyerId,
            NotificationTypes.PaymentSucceeded,
            $"Thanh toán thành công: {o.ProductName}",
            $"Đơn hàng \"{o.ProductName}\" ({o.Amount:N0} {o.Currency}) cho ngày tham quan {o.VisitDate:dd/MM/yyyy} đã thanh toán thành công. Vé / Pass của bạn đã sẵn sàng!",
            NotificationReferenceTypes.PurchaseOrder,
            o.Id.ToString(),
            $"/commerce/orders/{o.Id}/invoice",
            o.MuseumId);
    }

    private void CompleteOrder(PurchaseOrder o, DateTime paidAt)
    {
        var scheduledAt = VisitDateStartUtc(o.VisitDate);
        var validUntil = ScheduledExpiry(o.VisitDate, o.ValidityHours);
        if (ScheduledExpiry(o.VisitDate, PaymentValidityHours(o)) <= paidAt)
            throw new CommerceException("Thời hạn sử dụng của gói đã hết.", 409);
        o.Status = "paid"; o.PaidAt = paidAt; o.ExpiresAt = validUntil;
        if (o.ProductKind != AdmissionKind)
            db.MuseumPasses.Add(new MuseumPass { OrderId = o.Id, UserId = o.BuyerId, ClaimedAt = scheduledAt, RevokedAt = validUntil });
        db.PurchaseInvoices.Add(new PurchaseInvoice { OrderId = o.Id, Number = $"SMGS-{o.Id:N}", BuyerName = o.BuyerName,
            BuyerDetailsJson = o.BuyerDetailsJson, ProductName = o.ProductName, ProductKind = o.ProductKind, Seats = o.Seats,
            Amount = o.Amount, Currency = o.Currency });
    }

    private static TimeZoneInfo VisitTimeZone => TimeZoneInfo.FindSystemTimeZoneById(
        OperatingSystem.IsWindows() ? "SE Asia Standard Time" : "Asia/Ho_Chi_Minh");
    private static DateOnly LocalToday() => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, VisitTimeZone));
    private static DateTime VisitDateStartUtc(DateOnly date) => TimeZoneInfo.ConvertTimeToUtc(
        date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), VisitTimeZone);

    private static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
    private static string NewGroupKey()
    {
        const string chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        while (true)
        {
            var k = RandomNumberGenerator.GetString(chars, 10);
            if (k.Any(char.IsUpper) && k.Any(char.IsLower) && k.Any(char.IsDigit)) return k;
        }
    }

    public async Task<GroupKeyResponse> IssueGroupKey(Guid orderId, Guid buyer)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        var o = await LockOrder(orderId); Owner(o, buyer); Paid(o);
        await EnsureMuseumActive(o.MuseumId);
        if (o.ProductKind == AdmissionKind || o.DigitalCancelledAt.HasValue)
            throw new CommerceException("Đơn không có gói số còn hiệu lực.", 409);
        if (o.Seats <= 1) throw new CommerceException("Chỉ gói nhiều người có key.");
        var remaining = o.Seats - await db.MuseumPasses.CountAsync(p => p.OrderId == orderId);
        if (remaining <= 0) throw new CommerceException("Gói đã đủ người nhận.", 409);
        var key = NewGroupKey(); o.GroupKeyHash = Hash(key);
        await db.SaveChangesAsync(); await tx.CommitAsync(); return new(key, remaining);
    }

    public async Task<MuseumPass> Redeem(string key, Guid user)
    {
        var hash = Hash(key);
        var id = await db.PurchaseOrders.Where(o => o.GroupKeyHash == hash).Select(o => (Guid?)o.Id).SingleOrDefaultAsync()
            ?? throw new CommerceException("Key không hợp lệ.", 404);
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({user.ToString()}, 0))");
        var o = await LockOrder(id);
        await EnsureMuseumActive(o.MuseumId);
        if (o.DigitalCancelledAt.HasValue) throw new CommerceException("Gói số đã hủy.", 409);
        if (o.GroupKeyHash != hash) throw new CommerceException("Key đã được thay đổi.", 409);
        if (o.Status != "paid" || o.ExpiresAt == null || LocalToday() > o.VisitDate || o.CancelledAt != null)
            throw new CommerceException("Gói chưa thanh toán, đã hủy hoặc đã hết hạn.", 409);
        var scheduledAt = VisitDateStartUtc(o.VisitDate);
        var validUntil = ScheduledExpiry(o.VisitDate, o.ValidityHours);
        if (validUntil <= DateTime.UtcNow) throw new CommerceException("Thời hạn sử dụng của gói đã hết.", 409);
        var existing = await db.MuseumPasses.SingleOrDefaultAsync(p => p.OrderId == id && p.UserId == user);
        if (existing != null)
        {
            if (!existing.RevokedAt.HasValue || existing.RevokedAt.Value <= DateTime.UtcNow)
                throw new CommerceException("Pass đã hết hạn.", 403);
            return existing;
        }
        var hasSameDayPass = await (
            from p in db.MuseumPasses.AsNoTracking()
            join otherOrder in db.PurchaseOrders.AsNoTracking() on p.OrderId equals otherOrder.Id
            where p.UserId == user
                && p.OrderId != id
                && p.RevokedAt.HasValue && p.RevokedAt.Value > DateTime.UtcNow
                && otherOrder.MuseumId == o.MuseumId
                && otherOrder.VisitDate == o.VisitDate
                && otherOrder.Status == "paid"
                && otherOrder.CancelledAt == null
                && otherOrder.DigitalCancelledAt == null
            select p.Id
        ).AnyAsync();
        if (hasSameDayPass)
            throw new CommerceException("Bạn đã có gói dịch vụ số tại bảo tàng này cho ngày tham quan đã chọn.", 409);
        if (await db.MuseumPasses.CountAsync(p => p.OrderId == id) >= o.Seats) throw new CommerceException("Key đã hết lượt nhận.", 409);
        var pass = new MuseumPass { OrderId = id, UserId = user, ClaimedAt = scheduledAt, RevokedAt = validUntil }; db.MuseumPasses.Add(pass);
        await db.SaveChangesAsync(); await tx.CommitAsync(); return pass;
    }

    public async Task<IReadOnlyList<PassResponse>> Passes(Guid user, int page, int pageSize)
    {
        var items = await (from p in db.MuseumPasses.AsNoTracking()
            join o in db.PurchaseOrders.AsNoTracking() on p.OrderId equals o.Id
            join m in db.Museums.AsNoTracking() on o.MuseumId equals m.Id
            where p.UserId == user orderby p.ClaimedAt descending, p.Id select new { Pass = p, Order = o, MuseumActive = m.IsActive })
            .Skip((Math.Max(1, page) - 1) * Math.Clamp(pageSize, 1, 100)).Take(Math.Clamp(pageSize, 1, 100)).ToListAsync();
        return items.Select(x => new PassResponse(x.Pass.Id, x.Order.Id, x.Order.MuseumId, x.Order.ProductName,
            ResourceIds(x.Order.ResourceIdsJson), x.Pass.ClaimedAt, x.Pass.RevokedAt,
            x.MuseumActive
                && x.Pass.RevokedAt.HasValue && x.Pass.RevokedAt.Value > DateTime.UtcNow
                && x.Order.Status == "paid" && x.Order.CancelledAt == null && x.Order.DigitalCancelledAt == null)).ToList();
    }

    public async Task<IReadOnlyList<OrderResponse>> MuseumOrders(int museumId, Guid staff, bool admin, int page, int pageSize)
    {
        await StaffAccess(museumId, staff, admin);
        return (await db.PurchaseOrders.AsNoTracking().Where(o => o.MuseumId == museumId).OrderByDescending(o => o.CreatedAt).ThenBy(o => o.Id)
            .Skip((Math.Max(1, page) - 1) * Math.Clamp(pageSize, 1, 100)).Take(Math.Clamp(pageSize, 1, 100)).ToListAsync()).Select(Map).ToList();
    }

    public async Task<ManagedOrderResponse> ManageOrder(Guid orderId, Guid staff, bool admin)
    {
        var o = await db.PurchaseOrders.AsNoTracking().SingleOrDefaultAsync(o => o.Id == orderId)
            ?? throw new CommerceException("Không tìm thấy đơn hàng.", 404);
        await StaffAccess(o.MuseumId, staff, admin);
        var attempts = await db.PaymentAttempts.AsNoTracking().Where(a => a.OrderId == orderId).OrderBy(a => a.CreatedAt)
            .Select(a => new PaymentAttemptResponse(a.Id, a.Status, a.Reference, a.FailureReason, a.CreatedAt, a.CompletedAt)).ToListAsync();
        var invoice = await db.PurchaseInvoices.AsNoTracking().SingleOrDefaultAsync(i => i.OrderId == orderId);
        return new(Map(o), attempts, invoice);
    }

    public async Task<PurchaseInvoice> Invoice(Guid orderId, Guid buyer)
    {
        var o = await db.PurchaseOrders.AsNoTracking().SingleOrDefaultAsync(o => o.Id == orderId)
            ?? throw new CommerceException("Không tìm thấy đơn hàng.", 404);
        Owner(o, buyer);
        return await db.PurchaseInvoices.AsNoTracking().SingleOrDefaultAsync(i => i.OrderId == orderId)
            ?? throw new CommerceException("Chưa có hóa đơn.", 404);
    }

    public async Task<IReadOnlyList<RevenueResponse>> Revenue(int museumId, DateTime fromUtc, DateTime toUtc, Guid staff, bool admin)
    {
        await StaffAccess(museumId, staff, admin);
        fromUtc = NormalizeUtc((DateTime?)fromUtc)!.Value;
        toUtc = NormalizeUtc((DateTime?)toUtc)!.Value;
        if (toUtc <= fromUtc || toUtc - fromUtc > TimeSpan.FromDays(366))
            throw new CommerceException("Chọn khoảng thời gian hợp lệ, tối đa 366 ngày (từ bao gồm, đến không bao gồm).");
        var settledOrders = await db.PurchaseOrders.AsNoTracking()
            .Where(o => o.MuseumId == museumId && o.PaidAt != null && o.PaidAt >= fromUtc && o.PaidAt < toUtc && (o.Status == "paid" || o.Status == "cancelled"))
            .ToListAsync();
        var totals = settledOrders
            .GroupBy(o => o.Currency)
            .Select(g => new
            {
                Currency = g.Key,
                PaidOrders = g.Count(o => o.Status == "paid"),
                Gross = g.Sum(o => o.Amount),
                Refunded = g.Sum(o => o.RefundedAmount)
            })
            .ToList();
        var failures = await (from a in db.PaymentAttempts join o in db.PurchaseOrders on a.OrderId equals o.Id
            where o.MuseumId == museumId && a.Status == "failed" && a.CompletedAt >= fromUtc && a.CompletedAt < toUtc
            group a by o.Currency into g select new { Currency = g.Key, Count = g.Count() }).ToListAsync();
        return totals.Select(x => x.Currency).Union(failures.Select(x => x.Currency)).Order()
            .Select(c =>
            {
                var row = totals.FirstOrDefault(x => x.Currency == c);
                var gross = row?.Gross ?? 0m;
                var refunded = row?.Refunded ?? 0m;
                var net = gross - refunded;
                return new RevenueResponse(c, row?.PaidOrders ?? 0, net, failures.FirstOrDefault(x => x.Currency == c)?.Count ?? 0)
                {
                    GrossRevenue = gross,
                    RefundedAmount = refunded,
                    NetRevenue = net
                };
            }).ToList();
    }

    public async Task<VisitReportResponse> VisitReport(int museumId, DateTime fromUtc, DateTime toUtc, Guid staff, bool admin, int? tourId = null, string? visitStatus = null, string? visitMode = null)
    {
        await StaffAccess(museumId, staff, admin);
        fromUtc = NormalizeUtc((DateTime?)fromUtc)!.Value;
        toUtc = NormalizeUtc((DateTime?)toUtc)!.Value;
        if (toUtc <= fromUtc || toUtc - fromUtc > TimeSpan.FromDays(366))
            throw new CommerceException("Chọn khoảng thời gian hợp lệ, tối đa 366 ngày (từ bao gồm, đến không bao gồm).");

        if (tourId.HasValue)
        {
            var tour = await db.Tours.AsNoTracking().SingleOrDefaultAsync(t => t.Id == tourId.Value)
                ?? throw new CommerceException("Không tìm thấy tuyến tham quan.", 404);
            if (tour.MuseumId != museumId)
                throw new CommerceException("Tuyến tham quan không thuộc bảo tàng này.", 400);
        }

        string? normalizedStatus = null;
        if (!string.IsNullOrWhiteSpace(visitStatus))
        {
            normalizedStatus = visitStatus.Trim();
            if (normalizedStatus != VisitStatus.InProgress
                && normalizedStatus != VisitStatus.Completed
                && normalizedStatus != VisitStatus.Abandoned)
                throw new CommerceException("Trạng thái lượt tham quan không hợp lệ.");
        }

        string? normalizedMode = null;
        if (!string.IsNullOrWhiteSpace(visitMode))
        {
            normalizedMode = visitMode.Trim().ToLowerInvariant();
            if (normalizedMode is not ("guided" or "standard" or "personalized" or "free"))
                throw new CommerceException("Loại hành trình không hợp lệ.");
        }

        // Cohort by visit start time: all metrics share the same set of visits.
        var visits = db.Visits.AsNoTracking().Where(v => v.MuseumId == museumId && v.StartedAt >= fromUtc && v.StartedAt < toUtc);
        if (tourId.HasValue)
            visits = visits.Where(v => v.TourId == tourId.Value);
        if (normalizedMode == "guided")
            visits = visits.Where(v => v.TourId != null || v.TourVersionId != null || v.PersonalizedTourId != null);
        else if (normalizedMode == "standard")
            visits = visits.Where(v => v.PersonalizedTourId == null && (v.TourId != null || v.TourVersionId != null));
        else if (normalizedMode == "personalized")
            visits = visits.Where(v => v.PersonalizedTourId != null);
        else if (normalizedMode == "free")
            visits = visits.Where(v => v.PersonalizedTourId == null && v.TourId == null && v.TourVersionId == null);
        if (normalizedStatus != null)
            visits = visits.Where(v => v.Status == normalizedStatus);
        var totals = await visits.GroupBy(_ => 1).Select(g => new {
            Total = g.Count(), Visitors = g.Select(v => v.VisitorId).Distinct().Count(),
            Guided = g.Count(v => v.TourId != null || v.TourVersionId != null || v.PersonalizedTourId != null),
            StandardGuided = g.Count(v => v.PersonalizedTourId == null && (v.TourId != null || v.TourVersionId != null)),
            PersonalizedGuided = g.Count(v => v.PersonalizedTourId != null),
            Completed = g.Count(v => v.Status == VisitStatus.Completed),
            InProgress = g.Count(v => v.Status == VisitStatus.InProgress),
            Abandoned = g.Count(v => v.Status == VisitStatus.Abandoned)
        }).SingleOrDefaultAsync();
        var views = await (from item in db.Set<VisitItem>().AsNoTracking()
                           join visit in visits on item.VisitId equals visit.Id
                           group item by new { item.ArtifactId, item.VisitId } into perVisit
                           select perVisit.Key).CountAsync();
        var popular = await (from item in db.Set<VisitItem>().AsNoTracking()
                             join visit in visits on item.VisitId equals visit.Id
                             join artifact in db.Artifacts.AsNoTracking() on item.ArtifactId equals artifact.Id
                             group item by new { item.ArtifactId, artifact.Name } into g
                             orderby g.Count() descending, g.Key.ArtifactId
                             select new PopularArtifactResponse(g.Key.ArtifactId, g.Key.Name, g.Count()))
                            .Take(10).ToListAsync();
        var visitTimeline = await visits
            .Select(v => new { v.Id, v.TourId, v.TourVersionId, v.PersonalizedTourId, v.StartedAt, v.Status })
            .ToListAsync();

        var distinctVisitArtifacts = await (
            from item in db.Set<VisitItem>().AsNoTracking()
            join visit in visits on item.VisitId equals visit.Id
            select new { item.VisitId, item.ArtifactId }
        ).Distinct().ToListAsync();
        var viewCountsByVisit = distinctVisitArtifacts
            .GroupBy(x => x.VisitId)
            .ToDictionary(g => g.Key, g => g.Count());

        var museumTours = await db.Tours.AsNoTracking()
            .Where(t => t.MuseumId == museumId)
            .OrderBy(t => t.Id)
            .Select(t => new { t.Id, t.Title })
            .ToListAsync();
        var tourTitleMap = museumTours.ToDictionary(t => t.Id, t => t.Title);

        static string BucketKey(int? tid, int? tvid, Guid? pid)
        {
            if (pid.HasValue) return "personalized";
            if (tid.HasValue) return $"tour-{tid.Value}";
            if (tvid.HasValue) return "tour-legacy";
            return "free";
        }

        var groupedRoutes = visitTimeline
            .GroupBy(v => BucketKey(v.TourId, v.TourVersionId, v.PersonalizedTourId))
            .ToDictionary(g => g.Key, g => g.ToList());

        VisitRouteBreakdownDto BuildRouteRow(string key, string label, string mode, int? rowTourId)
        {
            var list = groupedRoutes.GetValueOrDefault(key);
            if (list == null || list.Count == 0)
                return new VisitRouteBreakdownDto(key, label, mode, rowTourId, 0, 0, 0, 0, 0);
            var done = 0;
            var active = 0;
            var abandoned = 0;
            var rowViews = 0;
            foreach (var r in list)
            {
                if (r.Status == VisitStatus.Completed) done++;
                else if (r.Status == VisitStatus.InProgress) active++;
                else if (r.Status == VisitStatus.Abandoned) abandoned++;
                rowViews += viewCountsByVisit.GetValueOrDefault(r.Id);
            }
            return new VisitRouteBreakdownDto(key, label, mode, rowTourId, list.Count, done, active, abandoned, rowViews);
        }

        var breakdown = new List<VisitRouteBreakdownDto>();
        if (normalizedMode is null or "guided" or "standard")
        {
            var toursToShow = tourId.HasValue
                ? museumTours.Where(t => t.Id == tourId.Value)
                : museumTours;
            foreach (var t in toursToShow)
                breakdown.Add(BuildRouteRow($"tour-{t.Id}", t.Title, "standard", t.Id));

            foreach (var extraKey in groupedRoutes.Keys.Where(k => k.StartsWith("tour-", StringComparison.Ordinal) && k != "tour-legacy"))
            {
                if (int.TryParse(extraKey["tour-".Length..], out var tid) && !tourTitleMap.ContainsKey(tid))
                    breakdown.Add(BuildRouteRow(extraKey, $"Tuyến #{tid}", "standard", tid));
            }
            if (groupedRoutes.ContainsKey("tour-legacy"))
                breakdown.Add(BuildRouteRow("tour-legacy", "Tuyến theo phiên bản lưu trữ", "standard", null));
        }

        if (!tourId.HasValue && normalizedMode is null or "guided" or "personalized")
            breakdown.Add(BuildRouteRow("personalized", "Lộ trình AI cá nhân hóa", "personalized", null));

        if (!tourId.HasValue && normalizedMode is null or "free")
            breakdown.Add(BuildRouteRow("free", "Tham quan tự do", "free", null));

        var dailyStats = visitTimeline
            .GroupBy(v =>
            {
                var utc = v.StartedAt.Kind == DateTimeKind.Utc
                    ? v.StartedAt
                    : DateTime.SpecifyKind(v.StartedAt, DateTimeKind.Utc);
                return DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, VisitTimeZone))
                    .ToString("yyyy-MM-dd");
            })
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => new DailyVisitMetric(
                g.Key,
                g.Count(),
                g.Count(x => x.Status == VisitStatus.Completed)))
            .ToList();

        return new VisitReportResponse(totals?.Total ?? 0, totals?.Visitors ?? 0, totals?.Guided ?? 0,
            totals?.Completed ?? 0, views, popular)
        {
            StandardTourVisits = totals?.StandardGuided ?? 0,
            PersonalizedTourVisits = totals?.PersonalizedGuided ?? 0,
            InProgressVisits = totals?.InProgress ?? 0,
            AbandonedVisits = totals?.Abandoned ?? 0,
            DailyStats = dailyStats,
            RouteBreakdown = breakdown
        };
    }

    public async Task<AccessResponse> Access(int resourceId, Guid? user)
    {
        var r = await db.CommerceResources.AsNoTracking().SingleOrDefaultAsync(r => r.Id == resourceId)
            ?? throw new CommerceException("Không tìm thấy dịch vụ.", 404);
        if (!await db.Museums.AsNoTracking().AnyAsync(m => m.Id == r.MuseumId && m.IsActive))
            return new(false, r.AccessLevel);
        if (r.AccessLevel == "free") return new(true, "free");
        var ids = await GrantedResourceIds(db, r.MuseumId, user);
        return new(ids.Contains(resourceId), "premium");
    }

    public const string TourPassRequiredMessage =
        "Bạn cần mua Gói dịch vụ số còn hiệu lực tại bảo tàng này để sử dụng tính năng Hành trình tham quan.";

    public static async Task<bool> RequiresDigitalPassAsync(
        ApplicationDbContext db,
        int museumId,
        CancellationToken ct = default) =>
        await db.CommerceProducts.AsNoTracking()
            .AnyAsync(p => p.MuseumId == museumId && p.Kind == "digital" && p.IsActive, ct);

    public static async Task<bool> HasActiveDigitalPassAsync(
        ApplicationDbContext db,
        int museumId,
        Guid? user,
        DateTime? utcNow = null,
        CancellationToken ct = default)
    {
        if (!await RequiresDigitalPassAsync(db, museumId, ct))
            return true;
        if (user is null || user == Guid.Empty)
            return false;

        var now = utcNow ?? DateTime.UtcNow;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(now, VisitTimeZone));
        return await (
            from p in db.MuseumPasses.AsNoTracking()
            join o in db.PurchaseOrders.AsNoTracking() on p.OrderId equals o.Id
            where p.UserId == user.Value
                && p.RevokedAt != null && p.RevokedAt > now
                && o.MuseumId == museumId
                && o.Status == "paid"
                && o.CancelledAt == null
                && o.DigitalCancelledAt == null
                && o.VisitDate <= today
                && o.ExpiresAt != null && o.ExpiresAt > now
            select p.Id
        ).AnyAsync(ct);
    }

    public static async Task<int[]> GrantedResourceIds(ApplicationDbContext db, int museumId, Guid? user)
    {
        if (user == null) return [];
        var today = LocalToday();
        var scopes = await (from p in db.MuseumPasses join o in db.PurchaseOrders on p.OrderId equals o.Id
            where p.UserId == user && p.RevokedAt > DateTime.UtcNow && o.MuseumId == museumId && o.Status == "paid"
                && o.CancelledAt == null && o.DigitalCancelledAt == null && o.VisitDate <= today && o.ExpiresAt > DateTime.UtcNow
            select o.ResourceIdsJson).ToListAsync();
        return scopes.SelectMany(ResourceIds).Distinct().ToArray();
    }

    public async Task<bool> CanReadArtifact(int artifactId, Guid? user)
    {
        var a = await db.Artifacts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == artifactId && a.IsActive && a.Museum!.IsActive);
        if (a == null) return false;
        var r = await db.CommerceResources.AsNoTracking().OrderBy(r => r.Id).FirstOrDefaultAsync(r => r.ArtifactId == artifactId);
        if (r == null) return a.AccessLevel == "free";
        return (await Access(r.Id, user)).Allowed;
    }

    public async Task<bool> CanUsePremiumArtifactFeatures(int artifactId, Guid? user)
    {
        var artifact = await db.Artifacts.AsNoTracking()
            .SingleOrDefaultAsync(a => a.Id == artifactId && a.IsActive && a.Museum!.IsActive);
        if (artifact is null) return false;
        // Free artifacts: full content (info, images, audio, 3D) for everyone, no package needed.
        if (string.Equals(artifact.AccessLevel, "free", StringComparison.OrdinalIgnoreCase)) return true;
        var resource = await db.CommerceResources.AsNoTracking()
            .OrderBy(r => r.Id).FirstOrDefaultAsync(r => r.ArtifactId == artifactId);
        if (resource is null) return artifact.AccessLevel == "free";
        return (await Access(resource.Id, user)).Allowed;
    }
}

