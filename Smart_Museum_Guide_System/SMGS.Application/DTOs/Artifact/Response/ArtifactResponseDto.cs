using SMGS.Application.DTOs.Topic;

namespace SMGS.Application.DTOs.Artifact.Response;

public class ArtifactResponseDto
{
    public int Id { get; set; }
    public int MuseumId { get; set; }
    public int? GalleryId { get; set; }
    public string? GalleryName { get; set; }
    public string? FloorName { get; set; }
    public string? IndoorMapName { get; set; }
    public string? Code { get; set; }
    public string LanguageCode { get; set; } = "vi";
    public string Name { get; set; } = string.Empty;
    public string? QrCode { get; set; }
    public int? MapNodeId { get; set; }
    public float? MapX { get; set; }
    public float? MapY { get; set; }
    public string? MapIcon { get; set; }
    public string AccessLevel { get; set; } = "free";
    public bool IsActive { get; set; }
    public string? UnavailableReason { get; set; }
    public DateTime? ExpectedReturnAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public List<ArtifactTopicTagDto> Topics { get; set; } = [];
    public Artifact3DModelResponseDto? Model3D { get; set; }
    public List<ArtifactMediaResponseDto> Media { get; set; } = [];
}
