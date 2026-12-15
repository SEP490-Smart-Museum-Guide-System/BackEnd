using SMGS.Application.DTOs.ArtifactContent.Request;
using SMGS.Application.DTOs.ArtifactContent.Response;
using SMGS.Application.DTOs.Common;
using SMGS.Application.Interfaces;
using SMGS.Domain.Constants;
using SMGS.Domain.Entities;
using SMGS.Domain.Interfaces;
using Microsoft.Extensions.Logging;
namespace SMGS.Application.Services;

public class ArtifactContentService(
    IArtifactContentRepository repository,
    IArtifactRepository artifacts,
    ICommerceService? commerce = null,
    INotificationPublisher? notifications = null,
    ILogger<ArtifactContentService>? logger = null) : IArtifactContentService
{
    public async Task<ResponseDto<PaginatedResponseDto<ArtifactContentResponseDto>>> GetAllAsync(
        int? museumId, int? artifactId, string? status, int page, int pageSize, Guid? scopeUserId = null)
    {
        if (status is not null && status is not (ContentStatuses.PendingReview or ContentStatuses.Published or ContentStatuses.Rejected or ContentStatuses.Archived))
            return ResponseDto<PaginatedResponseDto<ArtifactContentResponseDto>>.Fail("Trạng thái không hợp lệ.");
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var (items, count) = await repository.GetPagedAsync(museumId, artifactId, status, page, pageSize, scopeUserId);
        return ResponseDto<PaginatedResponseDto<ArtifactContentResponseDto>>.Success(new()
        {
            Items = items.Select(Map).ToList(), Page = page, PageSize = pageSize, TotalCount = count
        });
    }
    public async Task<ResponseDto<ArtifactContentResponseDto>> GetByIdAsync(int id)
    {
        var version = await repository.GetByIdAsync(id);
        return version is null ? Missing() : ResponseDto<ArtifactContentResponseDto>.Success(Map(version));
    }
    public async Task<ResponseDto<ArtifactContentResponseDto>> GetPublishedAsync(int artifactId, string languageCode, Guid? userId = null)
    {
        if (string.IsNullOrWhiteSpace(languageCode)) return ResponseDto<ArtifactContentResponseDto>.Fail("Mã ngôn ngữ không hợp lệ.");
        var artifact = await artifacts.GetByIdAsync(artifactId);
        if (artifact == null || !artifact.IsActive || artifact.Museum?.IsActive == false) return Missing();
        var hasPremiumFeatures = commerce is not null
            && await commerce.CanUsePremiumArtifactFeatures(artifactId, userId);
        var version = await repository.GetPublishedAsync(artifactId, languageCode.Trim().ToLowerInvariant());
        if (version is null && languageCode.StartsWith("en", StringComparison.OrdinalIgnoreCase))
            version = await repository.GetPublishedAsync(artifactId, "vi");
        if (version is null) return Missing();
        var content = Map(version);
        if (!hasPremiumFeatures) content.AudioUrl = null;
        StripInternalEvidence(content);
        return ResponseDto<ArtifactContentResponseDto>.Success(content);
    }
    public async Task<ResponseDto<List<ArtifactContentResponseDto>>> GetAllPublishedByArtifactAsync(int artifactId, Guid? userId = null)
    {
        var artifact = await artifacts.GetByIdAsync(artifactId);
        if (artifact == null || !artifact.IsActive || artifact.Museum?.IsActive == false)
            return ResponseDto<List<ArtifactContentResponseDto>>.Fail("Không tìm thấy hiện vật.", 404);
        var hasPremiumFeatures = commerce is not null
            && await commerce.CanUsePremiumArtifactFeatures(artifactId, userId);
        var versions = await repository.GetAllPublishedByArtifactIdAsync(artifactId);
        return ResponseDto<List<ArtifactContentResponseDto>>.Success(versions.Select(v =>
        {
            var content = Map(v);
            if (!hasPremiumFeatures) content.AudioUrl = null;
            StripInternalEvidence(content);
            return content;
        }).ToList());
    }
    public async Task<ResponseDto<List<ArtifactContentResponseDto>>> GetVersionHistoryAsync(int artifactId, string? languageCode = null)
    {
        var artifact = await artifacts.GetByIdAsync(artifactId);
        if (artifact == null)
            return ResponseDto<List<ArtifactContentResponseDto>>.Fail("Không tìm thấy hiện vật.", 404);
        var items = await repository.GetHistoryAsync(artifactId,
            string.IsNullOrWhiteSpace(languageCode) ? null : languageCode.Trim().ToLowerInvariant());
        var ordered = items
            .GroupBy(v => v.Content.LanguageCode)
            .OrderBy(group => group.Key)
            .SelectMany(group => group.Where(v => v.Status != ContentStatuses.Archived)
                .Concat(group.Where(v => v.Status == ContentStatuses.Archived).OrderByDescending(v => v.VersionNo).Take(1))
                .OrderByDescending(v => v.VersionNo))
            .Select(Map)
            .ToList();
        return ResponseDto<List<ArtifactContentResponseDto>>.Success(ordered);
    }
    public async Task<ResponseDto<ArtifactContentResponseDto>> SubmitAsync(int artifactId, SubmitArtifactContentRequestDto dto, Guid userId)
    {
        if (userId == Guid.Empty) return ResponseDto<ArtifactContentResponseDto>.Fail("Tài khoản không hợp lệ.", 401);
        if (dto.SubmissionId == Guid.Empty) return ResponseDto<ArtifactContentResponseDto>.Fail("Mã lần gửi không hợp lệ. Vui lòng mở lại bản nháp.");
        if (string.IsNullOrWhiteSpace(dto.Title) || string.IsNullOrWhiteSpace(dto.Description) || string.IsNullOrWhiteSpace(dto.LanguageCode))
            return ResponseDto<ArtifactContentResponseDto>.Fail("Ngôn ngữ, tiêu đề và nội dung là bắt buộc.");
        var artifact = await artifacts.GetByIdAsync(artifactId);
        if (artifact is null) return ResponseDto<ArtifactContentResponseDto>.Fail("Không tìm thấy hiện vật.", 404);
        if (!artifact.IsActive) return ResponseDto<ArtifactContentResponseDto>.Fail("Hiện vật đã bị vô hiệu hóa.", 409);
        if (dto.SubmissionId is Guid submissionId && await repository.FindSubmissionAsync(userId, submissionId) is { } existing)
            return Replay(existing, artifactId, dto);
        var audioUrl = string.IsNullOrWhiteSpace(dto.AudioUrl) ? null : dto.AudioUrl.Trim();
        if (audioUrl is not null && !await repository.IsValidAudioAsync(artifactId, audioUrl))
            return ResponseDto<ArtifactContentResponseDto>.Fail("Vui lòng chọn tệp âm thanh đã tải lên cho hiện vật này.");
        var evidenceFileUrl = string.IsNullOrWhiteSpace(dto.EvidenceFileUrl) ? null : dto.EvidenceFileUrl.Trim();
        var evidenceLocation = string.IsNullOrWhiteSpace(dto.EvidenceLocation) ? null : dto.EvidenceLocation.Trim();
        var evidenceExcerpt = string.IsNullOrWhiteSpace(dto.EvidenceExcerpt) ? null : dto.EvidenceExcerpt.Trim();
        if (dto.IsAiGenerated && !HasSourceEvidence(evidenceFileUrl, evidenceLocation, evidenceExcerpt))
            return ResponseDto<ArtifactContentResponseDto>.Fail(
                "Nội dung do AI tạo bắt buộc phải đính kèm tệp tài liệu nguồn, vị trí tài liệu hoặc đoạn trích gốc để Giám tuyển đối chiếu.");
        if (evidenceFileUrl is not null && !await repository.IsValidEvidenceAsync(artifactId, evidenceFileUrl))
            return ResponseDto<ArtifactContentResponseDto>.Fail("Vui lòng chọn tệp tài liệu chứng minh đã tải lên cho hiện vật này.");
        var version = new ArtifactContentVersion
        {
            Title = dto.Title.Trim(),
            Description = dto.Description.Trim(),
            NarrationText = string.IsNullOrWhiteSpace(dto.NarrationText) ? null : dto.NarrationText.Trim(),
            AudioUrl = audioUrl,
            EvidenceFileUrl = evidenceFileUrl,
            EvidenceFileName = string.IsNullOrWhiteSpace(dto.EvidenceFileName) ? null : dto.EvidenceFileName.Trim(),
            EvidenceLocation = evidenceLocation,
            EvidenceExcerpt = evidenceExcerpt,
            IsAiGenerated = dto.IsAiGenerated,
            CreatedBy = userId,
            SubmissionId = dto.SubmissionId
        };
        if (!await repository.CreateAsync(artifactId, dto.LanguageCode.Trim().ToLowerInvariant(), version))
        {
            if (dto.SubmissionId is Guid retryId && await repository.FindSubmissionAsync(userId, retryId) is { } saved)
                return Replay(saved, artifactId, dto);
            return Conflict();
        }
        if (notifications is not null && !repository.DefersNotifications)
        {
            await NotifySafelyAsync(() => notifications.NotifyArtifactCuratorsAsync(
                artifactId,
                userId,
                NotificationTypes.ContentSubmitted,
                $"Nội dung hiện vật chờ duyệt: {artifact.Name}",
                $"Phiên bản v{version.VersionNo} ({version.Content.LanguageCode.ToUpperInvariant()}) của hiện vật \"{artifact.Name}\" vừa được gửi chờ Curator phê duyệt.",
                NotificationReferenceTypes.ArtifactContent,
                version.Id.ToString(),
                $"/artifact-contents/{version.Id}"), version.Id);
        }
        var message = dto.IsAiGenerated
            ? "Đã gửi nội dung AI chờ Curator duyệt."
            : "Đã lưu phiên bản nội dung & narration thủ công chờ Curator duyệt.";
        return ResponseDto<ArtifactContentResponseDto>.Success(Map(version), message, 201);
    }
    public async Task<ResponseDto<ArtifactContentResponseDto>> ReviewAsync(int id, ReviewArtifactContentRequestDto dto, Guid userId, bool approve)
    {
        if (userId == Guid.Empty) return ResponseDto<ArtifactContentResponseDto>.Fail("Tài khoản không hợp lệ.", 401);
        var version = await repository.GetByIdAsync(id);
        if (version is null) return Missing();
        if (version.Status != ContentStatuses.PendingReview) return Conflict();
        if (!version.Content.Artifact.IsActive) return ResponseDto<ArtifactContentResponseDto>.Fail("Hiện vật đã bị vô hiệu hóa.", 409);
        if (!approve && string.IsNullOrWhiteSpace(dto.Note)) return ResponseDto<ArtifactContentResponseDto>.Fail("Vui lòng nhập lý do từ chối.");
        if (approve && version.IsAiGenerated && !HasSourceEvidence(version.EvidenceFileUrl, version.EvidenceLocation, version.EvidenceExcerpt))
            return ResponseDto<ArtifactContentResponseDto>.Fail(
                "Không thể phê duyệt nội dung do AI tạo khi chưa có tài liệu chứng minh nguồn gốc (tệp nguồn, vị trí hoặc đoạn trích gốc). Vui lòng từ chối để nhân viên bổ sung.");
        if (!await repository.ReviewAsync(version, userId, approve, dto.Note?.Trim())) return Conflict();
        if (notifications is not null && !repository.DefersNotifications && version.CreatedBy != Guid.Empty && version.CreatedBy != userId)
        {
            var artifactName = version.Content.Artifact.Name;
            var lang = version.Content.LanguageCode.ToUpperInvariant();
            var type = approve ? NotificationTypes.ContentApproved : NotificationTypes.ContentRejected;
            var title = approve
                ? $"Nội dung hiện vật đã được duyệt: {artifactName}"
                : $"Nội dung hiện vật bị từ chối: {artifactName}";
            var body = approve
                ? $"Phiên bản v{version.VersionNo} ({lang}) của hiện vật \"{artifactName}\" đã được phê duyệt và xuất bản."
                : $"Phiên bản v{version.VersionNo} ({lang}) của hiện vật \"{artifactName}\" đã bị từ chối. Lý do: {version.ReviewNote}";
            await NotifySafelyAsync(() => notifications.NotifyUserAsync(
                version.CreatedBy,
                type,
                title,
                body,
                NotificationReferenceTypes.ArtifactContent,
                version.Id.ToString(),
                $"/artifacts/{version.Content.ArtifactId}/contents/versions",
                version.Content.Artifact.MuseumId), version.Id);
        }
        return ResponseDto<ArtifactContentResponseDto>.Success(Map(version), approve ? "Đã duyệt và xuất bản nội dung." : "Đã từ chối nội dung.");
    }
    private async Task NotifySafelyAsync(Func<Task> send, int versionId)
    {
        try { await send(); }
        catch (Exception ex)
        {
            // The content transaction is already committed. Never report a failed submission
            // or invite cleanup of audio that is now referenced by a saved version.
            logger?.LogError(ex, "Content version {VersionId} committed but notification delivery failed", versionId);
        }
    }
    private static ResponseDto<ArtifactContentResponseDto> Replay(ArtifactContentVersion existing, int artifactId, SubmitArtifactContentRequestDto dto)
    {
        static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        if (existing.Content.ArtifactId != artifactId || existing.Content.LanguageCode != dto.LanguageCode.Trim().ToLowerInvariant()
            || existing.Title != dto.Title.Trim() || existing.Description != dto.Description.Trim()
            || existing.NarrationText != Clean(dto.NarrationText) || existing.AudioUrl != Clean(dto.AudioUrl)
            || existing.EvidenceFileUrl != Clean(dto.EvidenceFileUrl)
            || existing.EvidenceLocation != Clean(dto.EvidenceLocation)
            || existing.EvidenceExcerpt != Clean(dto.EvidenceExcerpt)
            || existing.IsAiGenerated != dto.IsAiGenerated)
            return ResponseDto<ArtifactContentResponseDto>.Fail("Lần gửi này đã lưu nội dung khác. Vui lòng kiểm tra lịch sử hoặc tạo lần gửi mới.", 409);
        return ResponseDto<ArtifactContentResponseDto>.Success(Map(existing), "Bản thảo đã được lưu trước đó.");
    }
    private static bool HasSourceEvidence(string? fileUrl, string? location, string? excerpt) =>
        !string.IsNullOrWhiteSpace(fileUrl)
        || !string.IsNullOrWhiteSpace(location)
        || !string.IsNullOrWhiteSpace(excerpt);

    private static void StripInternalEvidence(ArtifactContentResponseDto dto)
    {
        dto.EvidenceFileUrl = null;
        dto.EvidenceFileName = null;
        dto.EvidenceLocation = null;
        dto.EvidenceExcerpt = null;
    }
    private static ResponseDto<ArtifactContentResponseDto> Missing() => ResponseDto<ArtifactContentResponseDto>.Fail("Không tìm thấy nội dung.", 404);
    private static ResponseDto<ArtifactContentResponseDto> Conflict() => ResponseDto<ArtifactContentResponseDto>.Fail("Nội dung đã thay đổi hoặc không còn chờ duyệt. Vui lòng tải lại.", 409);
    private static ArtifactContentResponseDto Map(ArtifactContentVersion v) => new()
    {
        Id = v.Id, ArtifactId = v.Content.ArtifactId, MuseumId = v.Content.Artifact.MuseumId,
        ArtifactName = v.Content.LanguageCode == "en"
            ? v.Content.Artifact.Translations.FirstOrDefault(t => t.LanguageCode == "en")?.Name ?? v.Content.Artifact.Name
            : v.Content.Artifact.Name,
        LanguageCode = v.Content.LanguageCode,
        VersionNo = v.VersionNo, Title = v.Title, Description = v.Description,
        NarrationText = v.NarrationText, AudioUrl = v.AudioUrl,
        EvidenceFileUrl = v.EvidenceFileUrl, EvidenceFileName = v.EvidenceFileName,
        EvidenceLocation = v.EvidenceLocation, EvidenceExcerpt = v.EvidenceExcerpt,
        IsAiGenerated = v.IsAiGenerated, Status = v.Status, IsCurrent = v.IsCurrent,
        CreatedBy = v.CreatedBy, ReviewedBy = v.ReviewedBy, ReviewedAt = v.ReviewedAt,
        ReviewNote = v.ReviewNote, PublishedAt = v.PublishedAt, CreatedAt = v.CreatedAt
    };
}
