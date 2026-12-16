using Microsoft.EntityFrameworkCore;
using SMGS.Application.DTOs.Commerce;
using SMGS.Domain.Entities;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Services;

public class VoucherService(ApplicationDbContext db, TimeProvider? clock = null)
{
    private DateTime UtcNow => (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
    private static DateOnly VietnamDate(DateTime utc) => DateOnly.FromDateTime(utc.AddHours(7));

    public async Task<IReadOnlyList<VoucherOffer>> List(bool includeInactive)
    {
        var today = VietnamDate(UtcNow);
        return await db.Set<VoucherOffer>().AsNoTracking()
            .Where(v => includeInactive || (v.IsActive
                && (v.RedeemThrough == null || v.RedeemThrough >= today)
                && (v.Target != "ticket" || v.MuseumId == null || db.Museums.Any(m => m.Id == v.MuseumId && m.IsActive))))
            .OrderByDescending(v => v.Id).ToListAsync();

    }

    public async Task<IReadOnlyList<RedeemedVoucher>> Mine(Guid user) =>
        await db.Set<RedeemedVoucher>().AsNoTracking().Where(v => v.UserId == user && v.OrderId == null)
            .OrderByDescending(v => v.Id).ToListAsync();

    public async Task<VoucherOffer> Save(int? id, VoucherOfferRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Trim().Length > 120 ||
            request.PointsCost <= 0 || request.DiscountValue <= 0 ||
            request.DiscountType is not ("percent" or "fixed") ||
            (request.DiscountType == "percent" && request.DiscountValue > 100) ||
            request.Target is not ("ticket" or "digital"))
            throw new CommerceException("Tên, số điểm hoặc mức giảm của voucher không hợp lệ.");
        if (request.ValidDays is <= 0 or > 3650)
            throw new CommerceException("Thời hạn sử dụng phải từ 1 đến 3650 ngày.");
        if (request.Target == "ticket")
        {
            if (request.MuseumId is not int museum)
                throw new CommerceException("Hãy chọn bảo tàng áp dụng voucher vé.");
            var targetMuseum = await db.Museums.AsNoTracking().SingleOrDefaultAsync(m => m.Id == museum);
            if (targetMuseum is null)
                throw new CommerceException("Hãy chọn bảo tàng áp dụng voucher vé.");
            if (request.IsActive && !targetMuseum.IsActive)
                throw new CommerceException("Không thể mở voucher vé cho bảo tàng đã ngừng hoạt động.", 409);
        }
        else if (request.MuseumId.HasValue)
            throw new CommerceException("Voucher phí dịch vụ áp dụng cho các gói số của app.");

        var offer = id is int existing
            ? await db.Set<VoucherOffer>().FindAsync(existing) ?? throw new CommerceException("Không tìm thấy voucher.", 404)
            : new VoucherOffer();
        offer.Name = request.Name.Trim();
        offer.Target = request.Target;
        offer.MuseumId = request.MuseumId;
        offer.DiscountType = request.DiscountType;
        offer.DiscountValue = request.DiscountValue;
        offer.PointsCost = request.PointsCost;
        offer.RedeemThrough = request.RedeemThrough ?? offer.RedeemThrough;
        offer.ValidDays = request.ValidDays ?? offer.ValidDays;
        offer.IsActive = request.IsActive;
        if (!id.HasValue) db.Add(offer);
        await db.SaveChangesAsync();
        return offer;
    }

    public async Task<RedeemedVoucher> Redeem(int id, Guid requestId, Guid user)
    {
        if (requestId == Guid.Empty) throw new CommerceException("Mã yêu cầu đổi voucher không hợp lệ.");
        await using var tx = await db.Database.BeginTransactionAsync();
        await ExperienceAccess.LockUser(db, user);
        var previous = await db.Set<RedeemedVoucher>().SingleOrDefaultAsync(v => v.UserId == user && v.RequestId == requestId);
        if (previous is not null)
            return previous.OfferId == id ? previous : throw new CommerceException("Mã yêu cầu đã được dùng cho voucher khác.", 409);
        var offer = await db.Set<VoucherOffer>().AsNoTracking().SingleOrDefaultAsync(v => v.Id == id && v.IsActive)
            ?? throw new CommerceException("Voucher hiện không còn cho phép đổi.", 404);
        if (offer.Target == "ticket" && offer.MuseumId is int museumId
            && !await db.Museums.AsNoTracking().AnyAsync(m => m.Id == museumId && m.IsActive))
            throw new CommerceException("Bảo tàng áp dụng voucher này đã ngừng hoạt động.", 409);
        var now = UtcNow;
        if (offer.RedeemThrough is DateOnly lastDay && VietnamDate(now) > lastDay)
            throw new CommerceException("Voucher đã hết hạn đổi điểm.", 409);
        var balance = await db.Set<PointTransaction>().Where(p => p.UserId == user).SumAsync(p => (long)p.Points);
        if (balance < offer.PointsCost) throw new CommerceException("Bạn chưa đủ điểm để đổi voucher.", 409);
        var voucher = new RedeemedVoucher
        {
            ExpiresAt = offer.ValidDays is int days ? now.AddDays(days) : null,
            OfferId = id, UserId = user, RequestId = requestId, Name = offer.Name, Target = offer.Target,
            MuseumId = offer.MuseumId, DiscountType = offer.DiscountType,
            DiscountValue = offer.DiscountValue, PointsCost = offer.PointsCost
        };
        db.Add(voucher);
        await db.SaveChangesAsync();
        db.Add(new PointTransaction
        {
            UserId = user, Reason = "voucher_redeemed", RefType = "voucher", RefId = voucher.Id,
            Points = -voucher.PointsCost, CreatedAt = now
        });
        await db.SaveChangesAsync();
        await tx.CommitAsync();
        return voucher;
    }

    internal static decimal Discount(RedeemedVoucher voucher, int museumId, string currency, decimal ticket, decimal digital)
    {
        if (currency != "VND") throw new CommerceException("Voucher chỉ áp dụng cho đơn hàng bằng đồng Việt Nam.");
        if (voucher.Target == "ticket" && voucher.MuseumId != museumId)
            throw new CommerceException("Voucher vé thuộc bảo tàng khác.", 409);
        var subtotal = voucher.Target == "ticket" ? ticket : digital;
        if (subtotal <= 0) throw new CommerceException("Đơn hàng không có khoản phí phù hợp với voucher.", 409);
        var amount = voucher.DiscountType == "percent"
            ? decimal.Round(subtotal * voucher.DiscountValue / 100, 0, MidpointRounding.AwayFromZero)
            : voucher.DiscountValue;
        return Math.Min(subtotal, amount);
    }
}
