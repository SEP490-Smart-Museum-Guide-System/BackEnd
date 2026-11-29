using System.ComponentModel.DataAnnotations;
using SMGS.Domain.Entities;

namespace SMGS.Application.DTOs.Monitoring;

public record RecordAiEventRequest(
    string Service,
    string Action,
    string Status,
    int? MuseumId,
    int? ArtifactId,
    Guid? UserId,
    int LatencyMs,
    string Summary,
    string? Detail = null,
    bool AutoCreateIncident = false,
    string? IncidentTitle = null,
    string? IncidentSeverity = null);

public record AiExecutionEventDto(
    long Id,
    string Service,
    string Action,
    string Status,
    int? MuseumId,
    string MuseumName,
    int? ArtifactId,
    string ArtifactName,
    Guid? UserId,
    int LatencyMs,
    string Summary,
    string? Detail,
    DateTime CreatedAt);

public class ReportScanEventRequest
{
    [Range(1, int.MaxValue)]
    public int ArtifactId { get; set; }

    [Required, StringLength(80, MinimumLength = 1)]
    public string Action { get; set; } = "Scan3D";

    [Required, RegularExpression("^(Success|Fallback|Error)$")]
    public string Status { get; set; } = AiEventStatuses.Success;

    [Range(0, 3600000)]
    public int LatencyMs { get; set; }

    [Required, StringLength(500, MinimumLength = 3)]
    public string Summary { get; set; } = string.Empty;

    [StringLength(2000)]
    public string? Detail { get; set; }
}

public record IncidentStatusHistoryDto(
    int Id,
    int IncidentId,
    string? FromStatus,
    string ToStatus,
    Guid ChangedBy,
    string? Note,
    DateTime ChangedAt);

public record OperationalIncidentDto(
    int Id,
    string Category,
    string Severity,
    string Status,
    int? MuseumId,
    string MuseumName,
    int? ArtifactId,
    string ArtifactName,
    long? AiEventId,
    string Title,
    string Description,
    Guid? CreatedBy,
    Guid? AssignedTo,
    string? ResolutionNote,
    DateTime CreatedAt,
    DateTime? UpdatedAt,
    DateTime? ResolvedAt,
    IReadOnlyList<IncidentStatusHistoryDto> StatusHistories);

public class CreateIncidentRequest
{
    [Required, StringLength(40, MinimumLength = 2)]
    public string Category { get; set; } = "AiChatbot";

    [Required, RegularExpression("^(Low|Medium|High|Critical)$")]
    public string Severity { get; set; } = IncidentSeverities.Medium;

    public int? MuseumId { get; set; }
    public int? ArtifactId { get; set; }
    public long? AiEventId { get; set; }

    [Required, StringLength(300, MinimumLength = 3)]
    public string Title { get; set; } = string.Empty;

    [Required, StringLength(4000, MinimumLength = 3)]
    public string Description { get; set; } = string.Empty;
}

public class UpdateIncidentStatusRequest
{
    [Required, RegularExpression("^(Open|Investigating|Resolved)$")]
    public string Status { get; set; } = IncidentStatuses.Investigating;

    [StringLength(2000)]
    public string? Note { get; set; }
}
