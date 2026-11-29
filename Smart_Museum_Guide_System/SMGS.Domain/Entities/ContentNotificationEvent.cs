namespace SMGS.Domain.Entities;

public class ContentNotificationEvent
{
    public long Id { get; set; }
    public int VersionId { get; set; }
    public ArtifactContentVersion Version { get; set; } = null!;
    public string Kind { get; set; } = string.Empty;
    public Guid ActorId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
