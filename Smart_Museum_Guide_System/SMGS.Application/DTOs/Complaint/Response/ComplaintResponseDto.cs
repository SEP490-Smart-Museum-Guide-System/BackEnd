namespace SMGS.Application.DTOs.Complaint.Response;

public record ComplaintStatusHistoryDto(
    int Id,
    int ComplaintId,
    string? FromStatus,
    string ToStatus,
    Guid ChangedBy,
    string? Note,
    DateTime ChangedAt);

public class ComplaintResponseDto
{
    public int Id { get; set; }
    public Guid VisitorId { get; set; }
    public string? VisitorName { get; set; }
    public int? MuseumId { get; set; }
    public string? MuseumName { get; set; }
    public string Subject { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public Guid? AssignedTo { get; set; }
    public string? ResolutionNote { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public IReadOnlyList<ComplaintStatusHistoryDto> StatusHistories { get; set; } = [];
}
