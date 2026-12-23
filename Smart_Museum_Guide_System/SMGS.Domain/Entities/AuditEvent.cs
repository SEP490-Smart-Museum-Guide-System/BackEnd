using System.ComponentModel.DataAnnotations.Schema;

namespace SMGS.Domain.Entities;

public class AuditEvent
{
    public long Id { get; set; }
    public DateTime OccurredAt { get; set; }
    public Guid? ActorId { get; set; }
    public string Actor { get; set; } = "";
    public string Roles { get; set; } = "";
    public string Category { get; set; } = "";
    public string Action { get; set; } = "";
    public string Operation { get; set; } = "";
    public string Target { get; set; } = "";
    public int StatusCode { get; set; }
    public string Outcome { get; set; } = "";
    public string? Before { get; set; }
    public string? After { get; set; }

    [NotMapped]
    public string? TargetDisplayName { get; set; }
}
