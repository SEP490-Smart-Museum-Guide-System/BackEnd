namespace SMGS.Application.DTOs.Commerce;

public record VoucherOfferRequest(string Name, string Target, int? MuseumId, string DiscountType,
    int DiscountValue, int PointsCost, bool IsActive = true, DateOnly? RedeemThrough = null, int? ValidDays = null);

public record RedeemVoucherRequest(Guid RequestId);
