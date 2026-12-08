using System.ComponentModel.DataAnnotations;
namespace SMGS.Application.DTOs.ArtifactContent.Request;
public class SubmitArtifactContentRequestDto
{
    public Guid? SubmissionId { get; set; }
    [Required, RegularExpression(@"^[a-zA-Z]{2,3}(-[a-zA-Z0-9]{2,8})*$"), MaxLength(35)]
    public string LanguageCode { get; set; } = "vi";
    [Required, MaxLength(300)]
    public string Title { get; set; } = string.Empty;
    [Required, MaxLength(100000)]
    public string Description { get; set; } = string.Empty;
    [MaxLength(100000)]
    public string? NarrationText { get; set; }
    [MaxLength(1000)]
    public string? AudioUrl { get; set; }
    [MaxLength(1000)]
    public string? EvidenceFileUrl { get; set; }
    [MaxLength(255)]
    public string? EvidenceFileName { get; set; }
    [MaxLength(500)]
    public string? EvidenceLocation { get; set; }
    [MaxLength(10000)]
    public string? EvidenceExcerpt { get; set; }
    public bool IsAiGenerated { get; set; } = true;
}
