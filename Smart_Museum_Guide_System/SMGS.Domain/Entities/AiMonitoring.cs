namespace SMGS.Domain.Entities;

public static class AiServiceNames
{
    public const string Chatbot = "Chatbot";
    public const string Vision = "Vision";
    public const string Tts = "TTS";
    public const string Tour = "Tour";
    public const string StaffAi = "StaffAi";
    public const string Scan3D = "Scan3D";
}

public static class AiEventStatuses
{
    public const string Success = "Success";
    public const string Fallback = "Fallback";
    public const string Error = "Error";
}

public static class IncidentStatuses
{
    public const string Open = "Open";
    public const string Investigating = "Investigating";
    public const string Resolved = "Resolved";
}

public static class IncidentSeverities
{
    public const string Low = "Low";
    public const string Medium = "Medium";
    public const string High = "High";
    public const string Critical = "Critical";
}

public class AiExecutionEvent
{
    public long Id { get; set; }
    public string Service { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string Status { get; set; } = AiEventStatuses.Success;
    public int? MuseumId { get; set; }
    public int? ArtifactId { get; set; }
    public Guid? UserId { get; set; }
    public int LatencyMs { get; set; }
    public string Summary { get; set; } = string.Empty;
    public string? Detail { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class OperationalIncident
{
    public int Id { get; set; }
    public string Category { get; set; } = "AiChatbot";
    public string Severity { get; set; } = IncidentSeverities.Medium;
    public string Status { get; set; } = IncidentStatuses.Open;
    public int? MuseumId { get; set; }
    public int? ArtifactId { get; set; }
    public long? AiEventId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public Guid? CreatedBy { get; set; }
    public Guid? AssignedTo { get; set; }
    public string? ResolutionNote { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
    public DateTime? ResolvedAt { get; set; }

    public virtual ICollection<IncidentStatusHistory> StatusHistories { get; set; } = new List<IncidentStatusHistory>();
}

public class IncidentStatusHistory
{
    public int Id { get; set; }
    public int IncidentId { get; set; }
    public string? FromStatus { get; set; }
    public string ToStatus { get; set; } = string.Empty;
    public Guid ChangedBy { get; set; }
    public string? Note { get; set; }
    public DateTime ChangedAt { get; set; } = DateTime.UtcNow;

    public virtual OperationalIncident? Incident { get; set; }
}
