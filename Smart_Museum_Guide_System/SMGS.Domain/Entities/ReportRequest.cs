namespace SMGS.Domain.Entities;

public static class ReportRequestStatuses
{
    public const string Requested = "Requested";
    public const string Ready = "Ready";
    public const string Failed = "Failed";
}

public class ReportRequest
{
    public Guid Id { get; set; }
    public int MuseumId { get; set; }
    public string ReportType { get; set; } = "revenue";
    public string Format { get; set; } = "csv";
    public DateTime FromUtc { get; set; }
    public DateTime ToUtc { get; set; }
    public string? FiltersJson { get; set; }
    public string Status { get; set; } = ReportRequestStatuses.Requested;
    public Guid RequestedBy { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAt { get; set; }
}
