using System.ComponentModel.DataAnnotations;
using SMGS.Application.DTOs.IndoorMap;

namespace SMGS.Application.DTOs.Experience;

public record TourRequest([Required, StringLength(200)] string Title, [StringLength(4000)] string Description,
    [Range(1, 1440)] int EstimatedMinutes, [Required, MinLength(1), MaxLength(100)] int[] ArtifactIds,
    [StringLength(200)] string? TitleEn = null, [StringLength(4000)] string? DescriptionEn = null);
public record UpdateTourRequest([Range(1, int.MaxValue)] int Revision, [Required] TourRequest Tour);
public record CreateTourVersionRequest(int? CopyFromVersionId, TourRequest? Content);
public record ApproveTourVersionRequest(DateTime? PublicAt, [StringLength(1000)] string? Note);
public record RejectTourVersionRequest([Required, StringLength(1000)] string Note);
public record WithdrawTourVersionRequest([Required, StringLength(1000)] string Reason, bool StopActiveVisits = false);
public record UpdateTourOperationalStatusRequest([Required, StringLength(20)] string OperationalStatus, [StringLength(1000)] string? Reason = null, bool StopActiveVisits = false);
public record AffectedTourInfoDto(int TourId, string Title, int VersionNo, int ActiveVisitCount);
public record ArtifactTourImpactDto(int ArtifactId, string ArtifactName, int AffectedTourCount, int ActiveVisitCount, IReadOnlyList<AffectedTourInfoDto> AffectedTours);
public record TourVersionStopDetailDto(
    int OrderNo,
    int ArtifactId,
    string ArtifactName,
    string? ArtifactCode,
    string? QrCode,
    int? GalleryId,
    string? GalleryName,
    IReadOnlyList<string> TopicNames,
    bool IsAvailable = true,
    string? UnavailableReason = null);
public record TourVersionReviewItemDto(
    int VersionId,
    int TourId,
    int MuseumId,
    string MuseumName,
    int VersionNo,
    string Title,
    string Description,
    int EstimatedMinutes,
    string Status,
    DateTime? PublicAt,
    Guid CreatedBy,
    DateTime CreatedAt,
    Guid? SubmittedBy,
    DateTime? SubmittedAt,
    Guid? ReviewedBy,
    DateTime? ReviewedAt,
    string? ReviewNote,
    int StopCount,
    IReadOnlyList<TourVersionStopDetailDto> Stops,
    int ActiveVisitorCount = 0,
    int CompletedVisitCount = 0, string? TitleEn = null, string? DescriptionEn = null,
    int UnavailableStopCount = 0, Guid? WithdrawnBy = null, DateTime? WithdrawnAt = null, string? WithdrawReason = null);
public record TourVersionStatusSummaryDto(
    int MuseumId,
    int TotalTours,
    int TotalVersions,
    int DraftCount,
    int SubmittedCount,
    int ApprovedCount,
    int PublicCount,
    int ScheduledApprovalCount,
    int RejectedCount,
    int WithdrawnCount = 0,
    int PausedTourCount = 0,
    int ArchivedTourCount = 0);
public record TourVersionStopReorderDto(
    int ArtifactId,
    string ArtifactName,
    int FromOrderNo,
    int ToOrderNo);
public record TourVersionDiffDto(
    int TourId,
    int FromVersionId,
    int FromVersionNo,
    string FromStatus,
    int ToVersionId,
    int ToVersionNo,
    string ToStatus,
    bool TitleChanged,
    string FromTitle,
    string ToTitle,
    bool DescriptionChanged,
    string FromDescription,
    string ToDescription,
    int FromEstimatedMinutes,
    int ToEstimatedMinutes,
    int EstimatedMinutesDelta,
    IReadOnlyList<TourVersionStopDetailDto> AddedStops,
    IReadOnlyList<TourVersionStopDetailDto> RemovedStops,
    IReadOnlyList<TourVersionStopReorderDto> ReorderedStops,
    int UnchangedStopCount,
    string Summary);
public record TourRecommendRequest(int[]? TopicIds, [Range(1, 1440)] int AvailableMinutes);
public record SaveRouteRequest([Range(1, int.MaxValue)] int TourVersionId, int[]? TopicIds, [Range(1, 1440)] int AvailableMinutes);
public record RecommendedTourDto(
    int TourId,
    int TourVersionId,
    int VersionNo,
    string Title,
    string Description,
    int EstimatedMinutes,
    IReadOnlyList<int> ArtifactIds,
    IReadOnlyList<int> MatchedTopicIds,
    double InterestScore,
    double TimeFitScore,
    double NoveltyScore,
    double TotalScore,
    string Explanation);
public record TourRecommendationResultDto(
    IReadOnlyList<RecommendedTourDto> Recommendations,
    string? FallbackCode,
    string? FallbackExplanation,
    RecommendedTourDto? FallbackSuggestion);
public record SavedRouteDto(
    int Id,
    int MuseumId,
    int TourId,
    int TourVersionId,
    int VersionNo,
    string Title,
    string Description,
    int EstimatedMinutes,
    IReadOnlyList<int> ArtifactIds,
    IReadOnlyList<int> TopicIds,
    int AvailableMinutes,
    double Score,
    string Explanation,
    DateTime SavedAt)
{
    public string? VersionStatus { get; init; }
    public string? TourOperationalStatus { get; init; }
    public int UnavailableStopCount { get; init; }
}
public record ScanQrRequest([Required, StringLength(200)] string QrCode, int? VisitId, Guid RequestId, string? Method = null);
public record EarnedBadge(int Id, string Name);
public record ScanResult(long RecognitionId, int ArtifactId, int? VisitId, DateTime RecognizedAt)
{
    public bool IsTourStop { get; init; }
    public int PointsAwarded { get; init; }
    public IReadOnlyList<EarnedBadge> NewBadges { get; init; } = [];
}
public record ProgressStop(
    int ArtifactId,
    int OrderNo,
    DateTime? LastVisitedAt,
    string? ArtifactName = null,
    bool IsAvailable = true,
    string? UnavailableReason = null,
    string StopStatus = "pending");
public record VisitProgress(int VisitId, int? TourId, string Status, IReadOnlyList<ProgressStop> Stops, int? NextArtifactId, int? TourVersionId = null, int? TourVersionNo = null)
{
    public Guid? PersonalizedTourId { get; init; }
    public string? TourTitle { get; init; }
    public string? CompletionType { get; init; }
    public string? EndReason { get; init; }
    public int UnavailableStopCount { get; init; }
}
public record VisitorLocation(long RecognitionId, int ArtifactId, DateTime RecognizedAt);
public record VisitorRoute(int MapId, int Revision, int FromArtifactId, int ToArtifactId, RouteResult Route);
public record QuestionOptionRequest([Required, StringLength(1000)] string Content, bool IsCorrect);
public record QuestionRequest([Required, StringLength(4000)] string Content, [StringLength(4000)] string Explanation,
    [Required, StringLength(35)] string LanguageCode, [Required, MinLength(2), MaxLength(6)] QuestionOptionRequest[] Options);
public record ReviewQuestionRequest(bool Approve, [StringLength(1000)] string? Note);
public record QuizRequest([Required, StringLength(200)] string Title,
    [Required, MinLength(1), MaxLength(100)] int[] QuestionIds, [Range(1, 20)] int QuestionsPerAttempt);
public record StartAttemptRequest([Range(1, long.MaxValue)] long DailyEntryId, [RegularExpression("^(immediate|later)$")] string Mode = "later");
public record AnswerRequest([Range(1, int.MaxValue)] int QuestionId, [Range(1, int.MaxValue)] int OptionId);
public record PublicOption(int Id, string Content);
public record AttemptQuestion(int Id, string Content, IReadOnlyList<PublicOption> Options, int? SelectedOptionId,
    bool? IsCorrect, string? Explanation);
public record AttemptResult(long Id, long DailyEntryId, string Status, int TotalQuestions, int CorrectCount, int Score,
    DateTime StartedAt, DateTime? CompletedAt, IReadOnlyList<AttemptQuestion> Questions)
{
    public int PointsEarned { get; init; }
    public IReadOnlyList<EarnedBadge> NewBadges { get; init; } = [];
    public string LanguageCode { get; init; } = "vi";
    public string? QuizTitle { get; init; }
}
public record BadgeRequest([Required, StringLength(50)] string Code, [Required, StringLength(200)] string Name,
    int? MuseumId, [RegularExpression("^(scan_artifacts|quiz_correct|tours_completed)$")] string Metric, [Range(1, 100000)] int Threshold);
public record RewardRates([Range(0, 10000)] int ScanPoints, [Range(0, 10000)] int CorrectAnswerPoints, [Range(0, 10000)] int TourPoints);
public record BadgeRule(string Metric, int Threshold);
public class ExperienceException(string message, int statusCode = 400) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
public class ExperienceOptions
{
    [Range(0, 10000)] public int ScanPoints { get; set; } = 5;
    [Range(0, 10000)] public int CorrectAnswerPoints { get; set; } = 10;
    [Range(1, 168)] public int StaleVisitTimeoutHours { get; set; } = 24;
    public string TimeZoneId { get; set; } = "Asia/Ho_Chi_Minh";
}
