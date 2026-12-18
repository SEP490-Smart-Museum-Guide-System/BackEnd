using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SMGS.Application.DTOs.Guide;

public record StaffAiSourceQuestion(
    string Question,
    string[] Options,
    int CorrectIndex,
    string Explanation,
    string EvidenceQuote);

public class StaffAiRequest
{
    [Required, RegularExpression("^(narration|quiz)$")] public string Mode { get; set; } = "narration";
    [Required, RegularExpression("^(vi|en)$")] public string LanguageCode { get; set; } = "vi";
    [StringLength(6000)] public string SourceText { get; set; } = "";
    [RegularExpression("^(children|general|scholar)$")] public string Audience { get; set; } = "general";
    [RegularExpression("^(vivid|inspiring|academic)$")] public string Tone { get; set; } = "vivid";
    [RegularExpression("^(easy|medium|hard)$")] public string Difficulty { get; set; } = "medium";
    public int Count { get; set; } = 1;
    [MaxLength(5)] public string[] ExcludeQuestions { get; set; } = [];
    [MaxLength(5)] public StaffAiSourceQuestion[]? SourceQuestions { get; set; }
    [StringLength(200)] public string? SourceTitle { get; set; }
    [StringLength(3500)] public string? SourceNarration { get; set; }
}

public record StaffAiSource(int ArtifactId, string ArtifactName, int? ContentVersionId, int? VersionNo, string Text);
public record StaffAiResult(int ArtifactId, string Mode, string LanguageCode, bool IsDraft, StaffAiSource Source, JsonElement Draft);
public record StaffAiModelRequest(
    int ArtifactId,
    string ArtifactName,
    string SourceText,
    string Mode,
    string Audience,
    string Tone,
    string Difficulty,
    string[] ExcludeQuestions,
    string LanguageCode = "vi",
    int Count = 1,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    StaffAiSourceQuestion[]? SourceQuestions = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? SourceTitle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? SourceNarration = null);

public class StartStaffAiDraftJobRequest
{
    [Required, RegularExpression("^(narration|quiz)$")] public string Mode { get; set; } = "quiz";
    [RegularExpression("^(both|vi|en)$")] public string LanguageScope { get; set; } = "both";
    public int Count { get; set; } = 5;
    [RegularExpression("^(easy|medium|hard)$")] public string Difficulty { get; set; } = "medium";
    [RegularExpression("^(children|general|scholar)$")] public string Audience { get; set; } = "general";
    [RegularExpression("^(vivid|inspiring|academic)$")] public string Tone { get; set; } = "vivid";
    [StringLength(6000)] public string SourceText { get; set; } = "";
    [StringLength(200)] public string? SourceTitle { get; set; }
    [StringLength(3500)] public string? SourceNarration { get; set; }
    public Guid? ResumeJobId { get; set; }
    public string[]? RequestedLanguages { get; set; }
    public bool Force { get; set; } = false;
}

public class StaffAiDraftJobDto
{
    public Guid JobId { get; set; }
    public int ArtifactId { get; set; }
    public string Mode { get; set; } = "quiz";
    public string LanguageScope { get; set; } = "both";
    public int RequestedCount { get; set; } = 5;
    public string Difficulty { get; set; } = "medium";
    public string Status { get; set; } = "running";
    public int CurrentStep { get; set; } = 1;
    public string ProgressMessage { get; set; } = "";
    public string ErrorMessage { get; set; } = "";
    public JsonElement Result { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
}
