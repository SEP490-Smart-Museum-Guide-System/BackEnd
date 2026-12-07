namespace SMGS.Domain.Entities;

public class VoucherOffer
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Target { get; set; } = "";
    public int? MuseumId { get; set; }
    public string DiscountType { get; set; } = "";
    public int DiscountValue { get; set; }
    public int PointsCost { get; set; }
    public DateOnly? RedeemThrough { get; set; }
    public int? ValidDays { get; set; }
    public bool IsActive { get; set; }
}

public class RedeemedVoucher
{
    public long Id { get; set; }
    public int OfferId { get; set; }
    public Guid UserId { get; set; }
    public Guid RequestId { get; set; }
    public string Name { get; set; } = "";
    public string Target { get; set; } = "";
    public int? MuseumId { get; set; }
    public string DiscountType { get; set; } = "";
    public int DiscountValue { get; set; }
    public int PointsCost { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public Guid? OrderId { get; set; }
    public Guid? CheckoutRequestId { get; set; }
    public decimal DiscountAmount { get; set; }
}
