namespace SMGS.Application.DTOs.Commerce;

public record VoucherOfferRequest(string Name, string Target, int? MuseumId, string DiscountType,
    int DiscountValue, int PointsCost, bool IsActive = true);

public record RedeemVoucherRequest(Guid RequestId);
