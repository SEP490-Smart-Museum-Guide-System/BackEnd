using System.Diagnostics;
using System.Text.Json;
using SMGS.Application.DTOs.Common;
using SMGS.Application.DTOs.Guide;
using SMGS.Application.DTOs.Monitoring;
using SMGS.Application.Interfaces;
using SMGS.Domain.Entities;

namespace SMGS.Application.Services;

public class StaffAiService(IStaffAiSource source, IStaffAiModel model, IAiMonitoringService? monitoring = null) : IStaffAiService
{
    public async Task<ResponseDto<StaffAiResult>> GenerateAsync(int artifactId, Guid user, bool admin, StaffAiRequest r, CancellationToken cancellationToken = default)
    {
        if (user == Guid.Empty) return ResponseDto<StaffAiResult>.Fail("Vui lòng đăng nhập.", 401);
        if (artifactId <= 0 || r.LanguageCode is not ("vi" or "en") || r.Mode is not ("narration" or "quiz") || r.SourceText is null || r.SourceText.Length > 6000
            || r.Audience is not ("children" or "general" or "scholar") || r.Tone is not ("vivid" or "inspiring" or "academic")
            || r.Difficulty is not ("easy" or "medium" or "hard") || r.ExcludeQuestions is null || r.ExcludeQuestions.Length > 5
            || (r.Mode == "quiz" ? r.Count is not (1 or 3 or 5) : r.Count != 1)
            || r.ExcludeQuestions.Any(q => string.IsNullOrWhiteSpace(q) || q.Length > 1000)
            || (r.SourceTitle is not null && r.SourceTitle.Length > 200)
            || (r.SourceNarration is not null && r.SourceNarration.Length > 3500)
            || !AreSourceQuestionsValid(r.SourceQuestions))
            return ResponseDto<StaffAiResult>.Fail("Cấu hình tạo bản nháp không hợp lệ.");
        var sourceQuestions = r.Mode == "quiz" && r.LanguageCode == "en" && r.SourceQuestions is { Length: > 0 }
            ? r.SourceQuestions
            : null;
        var sourceTitle = r.Mode == "narration" && r.LanguageCode == "en" && !string.IsNullOrWhiteSpace(r.SourceTitle)
            ? r.SourceTitle.Trim()
            : null;
        var sourceNarration = r.Mode == "narration" && r.LanguageCode == "en" && !string.IsNullOrWhiteSpace(r.SourceNarration)
            ? r.SourceNarration.Trim()
            : null;
        cancellationToken.ThrowIfCancellationRequested();
        // Access is checked before reading any unpublished/private source or contacting the model.
        var saved = await source.GetAsync(artifactId, user, admin, cancellationToken);
        if (saved.ArtifactId != artifactId) return ResponseDto<StaffAiResult>.Fail("Không tìm thấy hiện vật.", 404);
        var text = string.Join("\n\n", new[] { saved.Text, r.SourceText.Trim() }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (text.Length < 20 && !string.IsNullOrWhiteSpace(sourceNarration))
            text = sourceNarration;
        if (text.Length < 20) return ResponseDto<StaffAiResult>.Fail("Cần nội dung đã xuất bản hoặc tư liệu nguồn ít nhất 20 ký tự. Ảnh và tên hiện vật chưa đủ để viết lịch sử.", 422);
        if (text.Length > 12000) return ResponseDto<StaffAiResult>.Fail("Tổng tư liệu đã xuất bản và tư liệu bổ sung vượt 12.000 ký tự. Hãy rút gọn phần tư liệu bổ sung hoặc cập nhật bản đã xuất bản.", 422);
        var used = saved with { Text = text };
        var sw = Stopwatch.StartNew();
        try
        {
            var draft = await model.GenerateAsync(new(artifactId, saved.ArtifactName, text, r.Mode, r.Audience, r.Tone, r.Difficulty, r.ExcludeQuestions, r.LanguageCode, r.Count, sourceQuestions, sourceTitle, sourceNarration), cancellationToken);
            ValidateDraft(draft, r.Mode, r.Count);
            if (monitoring is not null)
                await monitoring.RecordEventAsync(new RecordAiEventRequest(
                    AiServiceNames.StaffAi,
                    r.Mode == "quiz" ? "GenerateQuiz" : "GenerateNarration",
                    AiEventStatuses.Success,
                    null,
                    artifactId,
                    user,
                    (int)sw.ElapsedMilliseconds,
                    r.Mode == "quiz"
                        ? $"Tạo bộ {r.Count} câu hỏi quiz ({r.LanguageCode}) cho \"{saved.ArtifactName}\""
                        : $"Tạo bản nháp thuyết minh ({r.LanguageCode}) cho \"{saved.ArtifactName}\""), cancellationToken);
            return ResponseDto<StaffAiResult>.Success(new(artifactId, r.Mode, r.LanguageCode, true, used, draft), "Đã tạo bản nháp AI. Cần kiểm tra và thẩm định trước khi xuất bản.");
        }
        catch (GuideException e)
        {
            if (monitoring is not null)
                await monitoring.RecordEventAsync(new RecordAiEventRequest(
                    AiServiceNames.StaffAi, r.Mode, AiEventStatuses.Error, null, artifactId, user, (int)sw.ElapsedMilliseconds,
                    $"Lỗi AI Studio ({r.Mode}) cho \"{saved.ArtifactName}\": {e.Message}", null, AutoCreateIncident: true,
                    IncidentTitle: $"Lỗi AI Studio ({r.Mode}) tại {saved.ArtifactName}"), cancellationToken);
            return ResponseDto<StaffAiResult>.Fail(e.Message, e.StatusCode);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            if (monitoring is not null)
                await monitoring.RecordEventAsync(new RecordAiEventRequest(
                    AiServiceNames.StaffAi, r.Mode, AiEventStatuses.Error, null, artifactId, user, (int)sw.ElapsedMilliseconds,
                    $"Bản nháp AI Studio ({r.Mode}) cho \"{saved.ArtifactName}\" sai định dạng JSON", e.Message, AutoCreateIncident: true,
                    IncidentTitle: $"AI Studio trả định dạng sai tại {saved.ArtifactName}"), cancellationToken);
            return ResponseDto<StaffAiResult>.Fail("Bản nháp AI không hợp lệ. Hãy kiểm tra tư liệu và tạo lại.", 502);
        }
    }

    public static void ValidateDraft(JsonElement draft, string mode, int count = 1)
    {
        if (mode == "quiz" && count > 1)
        {
            ValidateQuizSet(draft, count);
            return;
        }
        var expected = mode == "narration" ? new[] { "title", "narrationText", "evidenceQuotes" }
            : new[] { "question", "options", "correctIndex", "explanation", "evidenceQuote" };
        var keys = draft.EnumerateObject().Select(p => p.Name).ToArray();
        if (keys.Length != expected.Length || !new HashSet<string>(keys).SetEquals(expected)) throw new JsonException();
        static string Text(JsonElement parent, string key, int min, int max)
        {
            var value = parent.GetProperty(key).GetString();
            if (value is null || value.Trim().Length < min || value.Length > max) throw new JsonException();
            return value;
        }
        if (mode == "narration")
        {
            Text(draft, "title", 1, 200); Text(draft, "narrationText", 20, 3000);
            var quotes = draft.GetProperty("evidenceQuotes");
            if (quotes.GetArrayLength() is < 1 or > 3 || quotes.EnumerateArray().Any(q => q.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(q.GetString()))) throw new JsonException();
        }
        else
        {
            Text(draft, "question", 5, 1000); Text(draft, "explanation", 5, 1500); Text(draft, "evidenceQuote", 6, 1000);
            var options = draft.GetProperty("options"); var index = draft.GetProperty("correctIndex").GetInt32();
            if (options.GetArrayLength() is < 2 or > 4 || index < 0 || index >= options.GetArrayLength()) throw new JsonException();
            var values = options.EnumerateArray().Select(o => o.GetString()?.Trim()).ToArray();
            if (values.Any(o => string.IsNullOrWhiteSpace(o) || o.Length > 300) || values.Distinct(StringComparer.OrdinalIgnoreCase).Count() != values.Length) throw new JsonException();
        }
    }

    private static void ValidateQuizSet(JsonElement draft, int requestedCount)
    {
        var expected = new[] { "requestedCount", "generatedCount", "complete", "isDraft", "reviewRequired", "distinctEvidenceCount", "questions", "warnings" };
        if (draft.ValueKind != JsonValueKind.Object || !draft.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal).SetEquals(expected))
            throw new JsonException();
        var requested = draft.GetProperty("requestedCount").GetInt32();
        var generated = draft.GetProperty("generatedCount").GetInt32();
        var complete = draft.GetProperty("complete").GetBoolean();
        if (requested != requestedCount || generated < 1 || generated > requestedCount || complete != (generated == requestedCount)
            || !draft.GetProperty("isDraft").GetBoolean() || !draft.GetProperty("reviewRequired").GetBoolean())
            throw new JsonException();
        var questions = draft.GetProperty("questions");
        if (questions.ValueKind != JsonValueKind.Array || questions.GetArrayLength() != generated)
            throw new JsonException();
        var distinctEvidenceCount = draft.GetProperty("distinctEvidenceCount").GetInt32();
        if (distinctEvidenceCount < 1 || distinctEvidenceCount > generated)
            throw new JsonException();
        foreach (var question in questions.EnumerateArray()) ValidateDraft(question, "quiz");
        var warnings = draft.GetProperty("warnings");
        if (warnings.ValueKind != JsonValueKind.Array || warnings.EnumerateArray().Any(w => w.ValueKind != JsonValueKind.String || w.GetString()!.Length > 1000))
            throw new JsonException();
    }

    private static bool AreSourceQuestionsValid(StaffAiSourceQuestion[]? items)
    {
        if (items is null || items.Length == 0) return true;
        if (items.Length > 5) return false;
        foreach (var item in items)
        {
            if (item is null
                || string.IsNullOrWhiteSpace(item.Question) || item.Question.Length > 1000
                || item.Options is null || item.Options.Length is < 2 or > 4
                || item.Options.Any(o => string.IsNullOrWhiteSpace(o) || o.Length > 300)
                || item.CorrectIndex < 0 || item.CorrectIndex >= item.Options.Length
                || string.IsNullOrWhiteSpace(item.EvidenceQuote) || item.EvidenceQuote.Length > 1000
                || (item.Explanation is not null && item.Explanation.Length > 1500))
                return false;
        }
        return true;
    }
}
