using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using SMGS.Application.DTOs.Common;
using SMGS.Application.DTOs.Guide;
using SMGS.Application.DTOs.Monitoring;
using SMGS.Application.Interfaces;
using SMGS.Domain.Constants;
using SMGS.Domain.Entities;

namespace SMGS.Application.Services;

public class ArtifactGuideService(
    IArtifactContentService contents,
    IArtifactGuideModel model,
    IGuideHistoryStore? historyStore = null,
    IAiMonitoringService? monitoring = null) : IArtifactGuideService
{
    public const string InsufficientEvidence = "Nội dung đã xuất bản của hiện vật chưa có thông tin để trả lời câu hỏi này. Bạn có thể hỏi thêm nhân viên bảo tàng.";

    public async Task<ResponseDto<GuideAnswer>> AskAsync(int artifactId, Guid userId, GuideMessageRequest request,
        CancellationToken cancellationToken = default)
    {
        if (userId == Guid.Empty) return ResponseDto<GuideAnswer>.Fail("Vui lòng đăng nhập để hỏi trợ lý.", 401);
        if (artifactId <= 0 || request is null || string.IsNullOrWhiteSpace(request.Question) || request.Question.Length > 1000
            || request.History is null || request.History.Length > 8
            || request.History.Any(t => t is null || t.Role is not ("user" or "assistant") || string.IsNullOrWhiteSpace(t.Text) || t.Text.Length > 4000)
            || request.History.Select((t, i) => t.Role != (i % 2 == 0 ? "user" : "assistant")).Any(invalid => invalid)
            || request.History.Length % 2 != 0)
            return ResponseDto<GuideAnswer>.Fail("Câu hỏi hoặc lịch sử hội thoại không hợp lệ.");

        cancellationToken.ThrowIfCancellationRequested();
        // The same service checks free/premium access for the current authenticated visitor on EVERY turn.
        // Never accept content, language, museum IDs or claimed permissions supplied by the client.
        var published = await contents.GetPublishedAsync(artifactId, "vi", userId);
        if (published.StatusCode != 200)
            return ResponseDto<GuideAnswer>.Fail(published.Message, published.StatusCode);
        var c = published.Data;
        if (c is null || c.ArtifactId != artifactId || c.Status != ContentStatuses.Published || !c.IsCurrent || c.LanguageCode != "vi")
            return ResponseDto<GuideAnswer>.Fail("Hiện vật chưa có nội dung tiếng Việt đã xuất bản.", 404);
        if (string.IsNullOrWhiteSpace(c.Description) && string.IsNullOrWhiteSpace(c.NarrationText))
            return ResponseDto<GuideAnswer>.Fail("Hiện vật chưa có nội dung để hỏi đáp.", 404);
        // Fail explicitly instead of silently cutting facts out of an oversized source.
        if ((long)c.ArtifactName.Length + c.Title.Length + c.Description.Length + (c.NarrationText?.Length ?? 0) > 24000)
            return ResponseDto<GuideAnswer>.Fail("Nội dung hiện vật quá dài để hỏi đáp lúc này. Vui lòng xem bản thuyết minh.", 422);
        var sw = Stopwatch.StartNew();
        var trimmedQuestion = request.Question.Trim();
        try
        {
            IReadOnlyList<GuideTurn> effectiveHistory = request.History;
            if (effectiveHistory.Count == 0 && request.UseSavedHistory && historyStore is not null)
            {
                effectiveHistory = await historyStore.GetRecentTurnsAsync(userId, artifactId, 4, cancellationToken);
            }

            var context = new GuideContext(artifactId, c.ArtifactName, c.Title, c.Description, c.NarrationText ?? "");
            var answer = await model.AnswerAsync(context, trimmedQuestion, effectiveHistory, cancellationToken);
            if (answer.Supported && !IsGrounded(answer, context))
                answer = new("", false);
            if (answer.Supported && (string.IsNullOrWhiteSpace(answer.Answer) || answer.Answer.Length > 4000))
            {
                if (monitoring is not null)
                    await monitoring.RecordEventAsync(new RecordAiEventRequest(
                        AiServiceNames.Chatbot, "Ask", AiEventStatuses.Error, c.MuseumId, artifactId, userId, (int)sw.ElapsedMilliseconds,
                        $"Chatbot trả về phản hồi không hợp lệ cho \"{c.ArtifactName}\"", trimmedQuestion, AutoCreateIncident: true,
                        IncidentTitle: $"Chatbot lỗi định dạng tại hiện vật {c.ArtifactName}"), cancellationToken);
                return ResponseDto<GuideAnswer>.Fail("Trợ lý trả về nội dung không hợp lệ. Vui lòng thử lại.", 502);
            }

            var finalAnswerText = answer.Supported ? answer.Answer.Trim() : InsufficientEvidence;
            var source = new GuideSource(c.Id, c.VersionNo, c.Title, c.LanguageCode);

            if (historyStore is not null)
            {
                await historyStore.RecordExchangeAsync(
                    userId,
                    artifactId,
                    c.MuseumId,
                    trimmedQuestion,
                    finalAnswerText,
                    answer.Supported,
                    source,
                    cancellationToken);
            }

            if (monitoring is not null)
            {
                await monitoring.RecordEventAsync(new RecordAiEventRequest(
                    AiServiceNames.Chatbot,
                    "Ask",
                    answer.Supported ? AiEventStatuses.Success : AiEventStatuses.Fallback,
                    c.MuseumId,
                    artifactId,
                    userId,
                    (int)sw.ElapsedMilliseconds,
                    answer.Supported
                        ? $"Giải đáp câu hỏi về \"{c.ArtifactName}\" ({c.LanguageCode})"
                        : $"Chưa có nguồn trả lời cho \"{c.ArtifactName}\": {trimmedQuestion}",
                    $"Câu hỏi: {trimmedQuestion}",
                    AutoCreateIncident: !answer.Supported,
                    IncidentTitle: !answer.Supported ? $"Câu hỏi AI chưa có tài liệu: {c.ArtifactName}" : null,
                    IncidentSeverity: IncidentSeverities.Medium), cancellationToken);
            }

            // Source identity is built from authorized DB content, never a model-invented link or ID.
            return ResponseDto<GuideAnswer>.Success(new(artifactId,
                finalAnswerText, answer.Supported,
                answer.Supported ? [source] : []));
        }
        catch (GuideException e)
        {
            if (monitoring is not null)
                await monitoring.RecordEventAsync(new RecordAiEventRequest(
                    AiServiceNames.Chatbot, "Ask", AiEventStatuses.Error, c.MuseumId, artifactId, userId, (int)sw.ElapsedMilliseconds,
                    $"Lỗi Chatbot tại \"{c.ArtifactName}\": {e.Message}", trimmedQuestion, AutoCreateIncident: true,
                    IncidentTitle: $"Sự cố dịch vụ Chatbot ({e.StatusCode})"), cancellationToken);
            return ResponseDto<GuideAnswer>.Fail(e.Message, e.StatusCode);
        }
    }

    private static bool IsGrounded(GuideModelAnswer answer, GuideContext context)
    {
        if (string.IsNullOrWhiteSpace(answer.Answer)) return false;
        // Legacy extractive adapters return the quoted source as the answer itself.
        var evidence = string.IsNullOrWhiteSpace(answer.Evidence) ? answer.Answer : answer.Evidence;
        var normalizedEvidence = Normalize(evidence);
        var sourceFields = new[] { context.ArtifactName, context.Title, context.Description, context.NarrationText };
        if (normalizedEvidence.Length == 0 || !sourceFields.Any(field => Normalize(field).Contains(normalizedEvidence, StringComparison.Ordinal)))
            return false;

        // A natural-language answer may paraphrase the evidence, but it may not introduce
        // a year, century, measurement, or other numeric/Roman-numeral value absent from it.
        var numericPattern = new Regex(@"(?<!\w)(?:\d+(?:[.,]\d+)*|[ivxlcdm]{1,8})(?!\w)", RegexOptions.IgnoreCase);
        var evidenceNumbers = numericPattern.Matches(evidence).Select(match => Normalize(match.Value)).ToHashSet(StringComparer.Ordinal);
        return numericPattern.Matches(answer.Answer)
            .Select(match => Normalize(match.Value))
            .All(evidenceNumbers.Contains);
    }

    private static string Normalize(string value) => string.Join(" ", value.Normalize(NormalizationForm.FormC)
        .ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
