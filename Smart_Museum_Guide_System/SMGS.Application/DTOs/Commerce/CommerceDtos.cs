using System.ComponentModel.DataAnnotations;
using SMGS.Domain.Entities;

namespace SMGS.Application.DTOs.Commerce;

public class ResourceRequest
{
    [Required, StringLength(200, MinimumLength = 1)] public string Name { get; set; } = "";
    [RegularExpression("^digital$")] public string Kind { get; set; } = "digital";
    [RegularExpression("^(free|premium)$")] public string AccessLevel { get; set; } = "free";
    public int? ArtifactId { get; set; }
    [StringLength(200)] public string? ScopeReference { get; set; }
}

public class ProductRequest
{
    [Required, StringLength(200, MinimumLength = 1)] public string Name { get; set; } = "";
    [RegularExpression("^digital$")] public string Kind { get; set; } = "digital";
    [Range(typeof(decimal), "0.01", "999999999999")] public decimal Price { get; set; }
    [Required, RegularExpression("^[A-Z]{3}$")] public string Currency { get; set; } = "VND";
    [Range(1, 1000)] public int Seats { get; set; } = 1;
    [Range(1, 87600)] public int? ValidityHours { get; set; }
    [Required, MinLength(1), MaxLength(200)] public int[] ResourceIds { get; set; } = [];
    public bool IsActive { get; set; }
}

public class OrderRequest
{
    [Range(typeof(long), "1", "9223372036854775807")] public long? VoucherId { get; set; }
    [Required] public Guid? CheckoutRequestId { get; set; }
    [Range(1, int.MaxValue)] public int ProductId { get; set; }
    public DateOnly VisitDate { get; set; }
    // Optional: custom group size when no listed package fits. Price = (product price / product seats) * CustomSeats.
    [Range(1, 1000)] public int? CustomSeats { get; set; }
    [Required, StringLength(200, MinimumLength = 1)] public string BuyerName { get; set; } = "";
    // Business-defined invoice fields, preserved as a snapshot without claiming a legal e-invoice schema.
    public Dictionary<string, string> BuyerDetails { get; set; } = [];
}

public class ConfirmPaymentRequest
{
    public bool Succeeded { get; set; }
    [StringLength(200)] public string? Reference { get; set; }
    [StringLength(2000)] public string? FailureReason { get; set; }
}

public class RedeemKeyRequest
{
    [Required, RegularExpression(@"^(?:[A-Za-z0-9]{10}|[A-F0-9]{64})$")]
    public string Key { get; set; } = "";
}

public record ProductResponse(int Id, int MuseumId, string Name, string Kind, decimal Price,
    string Currency, int Seats, int? ValidityHours, int[] ResourceIds, bool IsActive)
{
    public string? Benefits { get; init; }
}
public record OrderResponse(Guid Id, int MuseumId, string ProductName, string ProductKind, decimal Amount,
    string Currency, int Seats, int ValidityHours, DateOnly VisitDate, int[] ResourceIds, string BuyerName,
    Dictionary<string, string> BuyerDetails, string Status, DateTime CreatedAt, DateTime? PaidAt, DateTime? ExpiresAt)
{
    public decimal VoucherDiscount { get; init; }
    public decimal RefundedAmount { get; init; }
    public DateTime? CancelledAt { get; init; }
    public DateTime? DigitalCancelledAt { get; init; }
}
public record GroupKeyResponse(string Key, int RemainingClaims);
public record RevenueResponse(string Currency, int PaidOrders, decimal Revenue, int FailedAttempts)
{
    public decimal GrossRevenue { get; init; } = Revenue;
    public decimal RefundedAmount { get; init; }
    public decimal NetRevenue { get; init; } = Revenue;
}
public record RevenueSourceOrderDto(
    Guid OrderId,
    string BuyerName,
    string ProductName,
    string ProductKind,
    decimal Amount,
    decimal RefundedAmount,
    decimal NetAmount,
    string Currency,
    string Status,
    DateTime CreatedAt,
    DateTime? PaidAt,
    DateTime? CancelledAt);

public class ExportReportRequest
{
    [Required, RegularExpression("^(revenue|visits)$")]
    public string ReportType { get; set; } = "revenue";

    [Required, RegularExpression("^csv$")]
    public string Format { get; set; } = "csv";

    public DateTime From { get; set; }
    public DateTime To { get; set; }
    public int? TourId { get; set; }
    public string? VisitStatus { get; set; }
    public string? VisitMode { get; set; }
}

public record ReportRequestDto(
    Guid Id,
    int MuseumId,
    string ReportType,
    string Format,
    DateTime FromUtc,
    DateTime ToUtc,
    string Status,
    string? ErrorMessage,
    DateTime CreatedAt,
    DateTime? CompletedAt);

public record ExportReportResult(
    ReportRequestDto Request,
    string FileName,
    string ContentType,
    byte[] Content);
public record PopularArtifactResponse(int ArtifactId, string ArtifactName, int VisitCount);
public record DailyVisitMetric(string Date, int Visits, int CompletedVisits);
public record VisitRouteBreakdownDto(
    string Key,
    string Label,
    string Mode,
    int? TourId,
    int TotalVisits,
    int CompletedVisits,
    int InProgressVisits,
    int AbandonedVisits,
    int ArtifactViews);
public record VisitReportResponse(int TotalVisits, int UniqueVisitors, int GuidedVisits, int CompletedVisits,
    int ArtifactViews, IReadOnlyList<PopularArtifactResponse> PopularArtifacts)
{
    public int StandardTourVisits { get; init; }
    public int PersonalizedTourVisits { get; init; }
    public int InProgressVisits { get; init; }
    public int AbandonedVisits { get; init; }
    public IReadOnlyList<DailyVisitMetric> DailyStats { get; init; } = [];
    public IReadOnlyList<VisitRouteBreakdownDto> RouteBreakdown { get; init; } = [];
}
public record AccessResponse(bool Allowed, string AccessLevel);
public record PassResponse(Guid Id, Guid OrderId, int MuseumId, string ProductName, int[] ResourceIds,
    DateTime ClaimedAt, DateTime? ExpiresAt, bool IsValid);
public record ManagedOrderResponse(OrderResponse Order, IReadOnlyList<PaymentAttemptResponse> Transactions,
    PurchaseInvoice? Invoice);
public record PaymentAttemptResponse(Guid Id, string Status, string? Reference, string? FailureReason, DateTime CreatedAt, DateTime? CompletedAt);
public record WalletBalance(string Currency, decimal Balance);
public record WalletResponse(IReadOnlyList<WalletBalance> Balances, IReadOnlyList<WalletTransaction> Transactions);
public record CancellationResponse(Guid OrderId, string Status, decimal RefundAmount, decimal WalletBalance, string Message);

public class ProcessRefundRequest
{
    public bool Approved { get; set; }

    [Range(0, 100)]
    public decimal? OverridePercentage { get; set; }

    [Required, StringLength(1000, MinimumLength = 3)]
    public string Reason { get; set; } = string.Empty;

    public int? ComplaintId { get; set; }
}

public record RefundExecutionResponse(
    Guid OrderId,
    bool Approved,
    decimal RefundedAmount,
    string Currency,
    string Status,
    decimal WalletBalance,
    string Message,
    DateTime ProcessedAt);

public record RefundListItemDto(
    Guid OrderId,
    int MuseumId,
    string MuseumName,
    string ProductName,
    string ProductKind,
    string BuyerName,
    DateOnly VisitDate,
    decimal OriginalAmount,
    decimal RefundedAmount,
    string Currency,
    string Status,
    DateTime CreatedAt,
    DateTime? PaidAt,
    DateTime? CancelledAt,
    string? LatestReason,
    int? ComplaintId = null,
    DateTime? RequestedAt = null,
    string? RequestReason = null);

public class CommerceException(string message, int statusCode = 400) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
