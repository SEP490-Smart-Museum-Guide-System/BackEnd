using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SMGS.Application.DTOs.Common;
using SMGS.Application.DTOs.Guide;
using SMGS.Application.Interfaces;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Services;

public class StaffAiDraftJobService(
    IServiceScopeFactory scopeFactory,
    ILogger<StaffAiDraftJobService> logger) : IStaffAiDraftJobService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _activeJobs = new();
    private readonly ConcurrentDictionary<(int ArtifactId, string Mode), Guid> _activeByArtifactMode = new();
    private readonly SemaphoreSlim _schemaGate = new(1, 1);
    private volatile bool _tableEnsured;

    private sealed class StoredResultState
    {
        public List<string> RequestedLanguages { get; set; } = ["vi", "en"];
        public Dictionary<string, string> Outputs { get; set; } = new() { ["vi"] = "", ["en"] = "" };
        public Dictionary<string, string> Titles { get; set; } = new() { ["vi"] = "", ["en"] = "" };
        public Dictionary<string, JsonElement?> Sources { get; set; } = new() { ["vi"] = null, ["en"] = null };
        public Dictionary<string, List<string>> EvidenceByLanguage { get; set; } = new() { ["vi"] = [], ["en"] = [] };
        public List<StaffAiSourceQuestion> ViQuizSources { get; set; } = [];
    }

    private sealed class StoredQuizItem
    {
        public string Question { get; set; } = "";
        public string[] Options { get; set; } = [];
        public int CorrectIndex { get; set; }
        public string Explanation { get; set; } = "";
    }

    public async Task<ResponseDto<StaffAiDraftJobDto>> StartAsync(
        int artifactId, Guid user, bool admin, StartStaffAiDraftJobRequest request, CancellationToken cancellationToken = default)
    {
        if (user == Guid.Empty) return ResponseDto<StaffAiDraftJobDto>.Fail("Vui lòng đăng nhập.", 401);
        if (artifactId <= 0 || request.Mode is not ("narration" or "quiz")
            || request.LanguageScope is not ("both" or "vi" or "en")
            || request.Audience is not ("children" or "general" or "scholar")
            || request.Tone is not ("vivid" or "inspiring" or "academic")
            || request.Difficulty is not ("easy" or "medium" or "hard")
            || (request.Mode == "quiz" && request.Count is not (1 or 3 or 5))
            || request.SourceText is null || request.SourceText.Length > 6000
            || (request.SourceTitle is not null && request.SourceTitle.Length > 200)
            || (request.SourceNarration is not null && request.SourceNarration.Length > 3500))
            return ResponseDto<StaffAiDraftJobDto>.Fail("Cấu hình tác vụ AI không hợp lệ.", 400);

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var artifact = await ExperienceAccess.Artifact(db, artifactId, user, admin);

        // Reuse an already-running job for the same artifact + mode to prevent duplicate work.
        if (_activeByArtifactMode.TryGetValue((artifactId, request.Mode), out var runningJobId)
            && _activeJobs.ContainsKey(runningJobId))
        {
            var existing = await LoadJobAsync(db, artifactId, runningJobId, cancellationToken);
            if (existing is not null && existing.Status == "running")
                return ResponseDto<StaffAiDraftJobDto>.Success(existing, "Đang có tác vụ AI chạy cho hiện vật này.");
        }

        var languages = ResolveRequestedLanguages(request);
        var state = new StoredResultState { RequestedLanguages = languages };
        var resume = false;

        if (request.ResumeJobId is Guid resumeId)
        {
            var previous = await LoadJobAsync(db, artifactId, resumeId, cancellationToken);
            if (previous is not null && previous.Mode == request.Mode)
            {
                state = ParseResultState(previous.Result.GetRawText(), languages);
                if (state.RequestedLanguages.Count == 0) state.RequestedLanguages = languages;
                else languages = state.RequestedLanguages;
                resume = true;
            }
        }

        var now = DateTime.UtcNow;
        var jobId = Guid.NewGuid();
        var dto = new StaffAiDraftJobDto
        {
            JobId = jobId,
            ArtifactId = artifactId,
            Mode = request.Mode,
            LanguageScope = request.LanguageScope,
            RequestedCount = request.Mode == "quiz" ? request.Count : 1,
            Difficulty = request.Difficulty,
            Status = "running",
            CurrentStep = resume ? 3 : 1,
            ProgressMessage = resume ? "Đang tiếp tục tạo phần còn thiếu trên máy chủ…" : "Đã tiếp nhận tác vụ; đang chuẩn bị tư liệu…",
            ErrorMessage = "",
            Result = SerializeToElement(state),
            CreatedAt = now,
            UpdatedAt = now,
        };

        await InsertJobAsync(db, dto, user, request.Audience, request.Tone, request.SourceText, cancellationToken);

        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        _activeJobs[jobId] = cts;
        _activeByArtifactMode[(artifactId, request.Mode)] = jobId;

        _ = Task.Run(() => RunJobInBackgroundAsync(
            jobId, artifactId, artifact.Name, user, admin, request, languages, state, resume, cts));

        return ResponseDto<StaffAiDraftJobDto>.Success(dto, "Đã khởi chạy tác vụ AI trên máy chủ.", 202);
    }

    public async Task<ResponseDto<StaffAiDraftJobDto?>> GetLatestAsync(
        int artifactId, Guid user, bool admin, string? mode = null, CancellationToken cancellationToken = default)
    {
        if (user == Guid.Empty) return ResponseDto<StaffAiDraftJobDto?>.Fail("Vui lòng đăng nhập.", 401);
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await ExperienceAccess.Artifact(db, artifactId, user, admin);

        var job = await LoadLatestJobAsync(db, artifactId, mode, cancellationToken);
        if (job is not null)
            job = await ReconcileOrphanedJobAsync(db, job, cancellationToken);
        return ResponseDto<StaffAiDraftJobDto?>.Success(job);
    }

    public async Task<ResponseDto<StaffAiDraftJobDto>> GetByIdAsync(
        int artifactId, Guid jobId, Guid user, bool admin, CancellationToken cancellationToken = default)
    {
        if (user == Guid.Empty) return ResponseDto<StaffAiDraftJobDto>.Fail("Vui lòng đăng nhập.", 401);
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await ExperienceAccess.Artifact(db, artifactId, user, admin);

        var job = await LoadJobAsync(db, artifactId, jobId, cancellationToken);
        if (job is null) return ResponseDto<StaffAiDraftJobDto>.Fail("Không tìm thấy tác vụ AI.", 404);
        job = await ReconcileOrphanedJobAsync(db, job, cancellationToken);
        return ResponseDto<StaffAiDraftJobDto>.Success(job);
    }

    public async Task<ResponseDto<StaffAiDraftJobDto>> CancelAsync(
        int artifactId, Guid jobId, Guid user, bool admin, CancellationToken cancellationToken = default)
    {
        if (user == Guid.Empty) return ResponseDto<StaffAiDraftJobDto>.Fail("Vui lòng đăng nhập.", 401);
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await ExperienceAccess.Artifact(db, artifactId, user, admin);

        var job = await LoadJobAsync(db, artifactId, jobId, cancellationToken);
        if (job is null) return ResponseDto<StaffAiDraftJobDto>.Fail("Không tìm thấy tác vụ AI.", 404);

        if (_activeJobs.TryGetValue(jobId, out var cts))
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        if (job.Status == "running")
        {
            var parsed = ParseResultState(job.Result.GetRawText(), ["vi", "en"]);
            var nextStatus = HasAnyOutput(parsed) ? "partial" : "cancelled";
            await UpdateJobAsync(db, jobId, nextStatus, 4, "Đã dừng tác vụ theo yêu cầu.", job.ErrorMessage, parsed, DateTime.UtcNow, cancellationToken);
            job = await LoadJobAsync(db, artifactId, jobId, cancellationToken) ?? job;
        }
        return ResponseDto<StaffAiDraftJobDto>.Success(job, "Đã dừng tác vụ AI.");
    }

    public async Task<ResponseDto<bool>> DismissAsync(
        int artifactId, Guid jobId, Guid user, bool admin, CancellationToken cancellationToken = default)
    {
        if (user == Guid.Empty) return ResponseDto<bool>.Fail("Vui lòng đăng nhập.", 401);
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await ExperienceAccess.Artifact(db, artifactId, user, admin);

        if (_activeJobs.TryGetValue(jobId, out var cts))
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        await MarkDismissedAsync(db, artifactId, jobId, cancellationToken);
        return ResponseDto<bool>.Success(true, "Đã xóa bản nháp tác vụ.");
    }

    private async Task RunJobInBackgroundAsync(
        Guid jobId,
        int artifactId,
        string artifactName,
        Guid user,
        bool admin,
        StartStaffAiDraftJobRequest request,
        List<string> languages,
        StoredResultState state,
        bool resume,
        CancellationTokenSource cts)
    {
        var token = cts.Token;
        var failures = new List<string>();
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var staffAi = scope.ServiceProvider.GetRequiredService<IStaffAiService>();

            foreach (var code in languages)
            {
                token.ThrowIfCancellationRequested();
                var label = code == "en" ? "English" : "Tiếng Việt";
                var shortLabel = code == "en" ? "EN" : "VI";

                if (request.Mode == "quiz")
                {
                    var drafts = ParseStoredQuizItems(state.Outputs.GetValueOrDefault(code, ""));
                    if (drafts.Count >= request.Count) continue;
                    var viDraftCount = code == "en"
                        ? ParseStoredQuizItems(state.Outputs.GetValueOrDefault("vi", "")).Count
                        : drafts.Count;
                    if (code == "en" && languages.Contains("vi") && viDraftCount == 0 && state.ViQuizSources.Count == 0)
                    {
                        failures.Add($"{shortLabel}: Chưa dịch được bộ câu hỏi tiếng Anh vì chưa tạo xong bộ tiếng Việt.");
                        continue;
                    }

                    var round = 0;
                    while (drafts.Count < request.Count && round < 3)
                    {
                        token.ThrowIfCancellationRequested();
                        round++;
                        var remaining = request.Count - drafts.Count;
                        var batchCount = NextValidQuizCount(remaining);
                        StaffAiSourceQuestion[]? sourceBatch = null;
                        if (code == "en" && state.ViQuizSources.Count > 0)
                        {
                            var usedQuoteCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                            foreach (var q in state.EvidenceByLanguage.GetValueOrDefault("en", []))
                            {
                                var trimmed = q?.Trim();
                                if (string.IsNullOrWhiteSpace(trimmed)) continue;
                                usedQuoteCounts[trimmed] = usedQuoteCounts.GetValueOrDefault(trimmed) + 1;
                            }
                            var untranslatedList = new List<StaffAiSourceQuestion>();
                            foreach (var q in state.ViQuizSources)
                            {
                                var trimmed = q.EvidenceQuote?.Trim();
                                if (!string.IsNullOrWhiteSpace(trimmed) && usedQuoteCounts.GetValueOrDefault(trimmed) > 0)
                                {
                                    usedQuoteCounts[trimmed]--;
                                    continue;
                                }
                                untranslatedList.Add(q);
                                if (untranslatedList.Count >= batchCount) break;
                            }
                            if (untranslatedList.Count > 0) sourceBatch = untranslatedList.ToArray();
                        }
                        if (code == "en" && languages.Contains("vi") && sourceBatch is null && viDraftCount < request.Count)
                            break;

                        var progressMsg = sourceBatch is { Length: > 0 }
                            ? $"Đang dịch {label} từ {sourceBatch.Length} câu tiếng Việt ({drafts.Count}/{request.Count} đã có)…"
                            : $"{(resume || round > 1 ? "Đang tạo tiếp" : "Đang tạo")} {label}: {remaining} câu còn thiếu ({drafts.Count}/{request.Count} đã có)…";
                        await UpdateJobAsync(db, jobId, "running", 3, progressMsg, "", state, null, token);

                        var aiRequest = new StaffAiRequest
                        {
                            Mode = "quiz",
                            LanguageCode = code,
                            SourceText = request.SourceText,
                            Audience = request.Audience,
                            Tone = request.Tone,
                            Difficulty = request.Difficulty,
                            Count = batchCount,
                            ExcludeQuestions = drafts.Select(d => d.Question).Take(5).ToArray(),
                            SourceQuestions = sourceBatch,
                        };

                        var response = await CallWithRetryAsync(staffAi, db, jobId, artifactId, user, admin, aiRequest, label, state, token);
                        if (response.StatusCode is < 200 or >= 300 || response.Data is null)
                        {
                            failures.Add($"{shortLabel}: {response.Message ?? "Chưa tạo được câu hỏi."}");
                            break;
                        }

                        var responseData = response.Data;
                        var received = ExtractQuizQuestions(responseData.Draft, batchCount);
                        if (received.Count == 0) break;

                        foreach (var q in received)
                        {
                            drafts.Add(new StoredQuizItem
                            {
                                Question = q.Question,
                                Options = q.Options,
                                CorrectIndex = q.CorrectIndex,
                                Explanation = q.Explanation,
                            });
                            if (!string.IsNullOrWhiteSpace(q.EvidenceQuote))
                                state.EvidenceByLanguage[code].Add(q.EvidenceQuote);
                        }

                        if (code == "vi")
                            state.ViQuizSources.AddRange(received);

                        state.Outputs[code] = JsonSerializer.Serialize(drafts, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
                        state.Titles[code] = $"Câu hỏi về {artifactName}";
                        state.Sources[code] = SerializeToElement(responseData.Source);

                        await UpdateJobAsync(db, jobId, "running", 3,
                            $"Đã nhận {drafts.Count}/{request.Count} câu {label}…", "", state, null, token);

                        if (received.Count < batchCount && HasInsufficientSourceWarning(responseData.Draft)) break;
                    }

                    if (drafts.Count < request.Count && !failures.Any(f => f.StartsWith(shortLabel + ":")))
                        failures.Add($"{shortLabel}: mới có {drafts.Count}/{request.Count} câu.");
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(state.Outputs.GetValueOrDefault(code)) && !request.Force)
                        continue;

                    var viNarration = code == "en"
                        ? (state.Outputs.GetValueOrDefault("vi")?.Trim() is { Length: > 0 } generatedVi ? generatedVi : request.SourceNarration?.Trim())
                        : null;
                    if (code == "en" && string.IsNullOrWhiteSpace(viNarration) && languages.Contains("vi"))
                    {
                        failures.Add($"{shortLabel}: Chưa dịch được sang tiếng Anh vì chưa tạo xong bản tiếng Việt.");
                        continue;
                    }
                    var viTitle = code == "en"
                        ? (state.Titles.GetValueOrDefault("vi")?.Trim() is { Length: > 0 } generatedViTitle ? generatedViTitle : request.SourceTitle?.Trim())
                        : null;
                    var hasViSourceNarration = !string.IsNullOrWhiteSpace(viNarration) && viNarration.Length <= 3500;
                    var narrationProgress = code == "en" && hasViSourceNarration
                        ? "Đang dịch sang tiếng Anh từ bản tiếng Việt…"
                        : $"{(resume ? "Đang tạo tiếp" : "Đang soạn")} bản {label}…";

                    await UpdateJobAsync(db, jobId, "running", 3, narrationProgress, "", state, null, token);

                    var aiRequest = new StaffAiRequest
                    {
                        Mode = "narration",
                        LanguageCode = code,
                        SourceText = request.SourceText,
                        Audience = request.Audience,
                        Tone = request.Tone,
                        Difficulty = request.Difficulty,
                        Count = 1,
                        ExcludeQuestions = [],
                        SourceTitle = hasViSourceNarration && !string.IsNullOrWhiteSpace(viTitle) && viTitle.Length <= 200 ? viTitle : null,
                        SourceNarration = hasViSourceNarration ? viNarration : null,
                    };

                    var response = await CallWithRetryAsync(staffAi, db, jobId, artifactId, user, admin, aiRequest, label, state, token);
                    if (response.StatusCode is < 200 or >= 300 || response.Data is null)
                    {
                        failures.Add($"{shortLabel}: {response.Message ?? "Chưa tạo được bản thuyết minh."}");
                        continue;
                    }

                    var narrationData = response.Data;
                    var draft = narrationData.Draft;
                    var narrationText = draft.TryGetProperty("narrationText", out var nt) ? nt.GetString() ?? "" : "";
                    var draftTitle = draft.TryGetProperty("title", out var tt) ? tt.GetString() ?? artifactName : artifactName;
                    var quotes = draft.TryGetProperty("evidenceQuotes", out var eq) && eq.ValueKind == JsonValueKind.Array
                        ? eq.EnumerateArray().Select(e => e.GetString() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
                        : [];

                    state.Outputs[code] = narrationText;
                    state.Titles[code] = draftTitle;
                    state.Sources[code] = SerializeToElement(narrationData.Source);
                    state.EvidenceByLanguage[code] = quotes;

                    await UpdateJobAsync(db, jobId, "running", 3, $"Đã soạn xong bản {label}…", "", state, null, token);
                }
            }

            var hasOutput = HasAnyOutput(state);
            var finalStatus = failures.Count == 0 ? "completed" : hasOutput ? "partial" : "failed";
            var errorMessage = failures.Count == 0
                ? ""
                : $"{(languages.Count == 1 ? "Chưa tạo đủ bản nháp." : "Chưa tạo đủ nội dung hai ngôn ngữ.")} {string.Join(" ", failures)} {(hasOutput ? "Nội dung đã tạo được giữ lại; bấm “Tạo tiếp” để thử phần còn thiếu." : "")}".Trim();
            var finalProgress = finalStatus == "completed"
                ? "Hoàn tất tạo bản nháp AI."
                : finalStatus == "partial"
                    ? "Đã tạo một phần kết quả; có thể tiếp tục phần còn thiếu."
                    : "Tác vụ tạo bản nháp không thành công.";

            await UpdateJobAsync(db, jobId, finalStatus, 4, finalProgress, errorMessage, state, DateTime.UtcNow, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            using var cancelScope = scopeFactory.CreateScope();
            var db = cancelScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var status = HasAnyOutput(state) ? "partial" : "cancelled";
            await UpdateJobAsync(db, jobId, status, 4, "Đã dừng tác vụ theo yêu cầu.", "", state, DateTime.UtcNow, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Staff AI draft background job {JobId} crashed for artifact {ArtifactId}", jobId, artifactId);
            try
            {
                using var errScope = scopeFactory.CreateScope();
                var db = errScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var status = HasAnyOutput(state) ? "partial" : "failed";
                await UpdateJobAsync(db, jobId, status, 4, "Tác vụ gặp sự cố khi xử lý.",
                    "Không hoàn tất được tác vụ AI. Vui lòng thử lại.", state, DateTime.UtcNow, CancellationToken.None);
            }
            catch (Exception inner)
            {
                logger.LogError(inner, "Failed to persist failure state for Staff AI draft job {JobId}", jobId);
            }
        }
        finally
        {
            _activeJobs.TryRemove(jobId, out _);
            if (_activeByArtifactMode.TryGetValue((artifactId, request.Mode), out var current) && current == jobId)
                _activeByArtifactMode.TryRemove((artifactId, request.Mode), out _);
            cts.Dispose();
        }
    }

    private async Task<ResponseDto<StaffAiResult>> CallWithRetryAsync(
        IStaffAiService staffAi,
        ApplicationDbContext db,
        Guid jobId,
        int artifactId,
        Guid user,
        bool admin,
        StaffAiRequest aiRequest,
        string label,
        StoredResultState state,
        CancellationToken token)
    {
        var busyRetries = 0;
        var transientRetries = 0;
        while (true)
        {
            var result = await staffAi.GenerateAsync(artifactId, user, admin, aiRequest, token);
            if (result.StatusCode is >= 200 and < 300) return result;

            var status = result.StatusCode;
            var msg = result.Message ?? "";
            var isBusy = status == 503 && msg.Contains("đang bận", StringComparison.OrdinalIgnoreCase);
            var isTransient = status == 502;
            if (isBusy && busyRetries < 3)
            {
                busyRetries++;
                var waitSeconds = busyRetries * 3;
                await UpdateJobAsync(db, jobId, "running", 3,
                    $"Space đang bận khi tạo {label}; thử lại sau {waitSeconds}s…", "", state, null, token);
                await Task.Delay(TimeSpan.FromSeconds(waitSeconds), token);
                continue;
            }
            if (isTransient && transientRetries < 1)
            {
                transientRetries++;
                await UpdateJobAsync(db, jobId, "running", 3,
                    $"Kết nối tạo {label} gặp lỗi tạm thời; thử lại lần {transientRetries}/1…", "", state, null, token);
                await Task.Delay(TimeSpan.FromMilliseconds(transientRetries * 1200), token);
                continue;
            }
            return result;
        }
    }

    private async Task<StaffAiDraftJobDto> ReconcileOrphanedJobAsync(
        ApplicationDbContext db, StaffAiDraftJobDto job, CancellationToken cancellationToken)
    {
        if (job.Status != "running" || _activeJobs.ContainsKey(job.JobId))
            return job;

        var parsed = ParseResultState(job.Result.GetRawText(), ["vi", "en"]);
        var nextStatus = HasAnyOutput(parsed) ? "partial" : "failed";
        var errorMessage = "Máy chủ vừa khởi động lại trong lúc xử lý. Kết quả đã tạo được giữ lại; bạn có thể bấm Tạo tiếp.";
        await UpdateJobAsync(db, job.JobId, nextStatus, 4, "Tác vụ bị gián đoạn do máy chủ khởi động lại.", errorMessage, parsed, DateTime.UtcNow, cancellationToken);
        return await LoadJobAsync(db, job.ArtifactId, job.JobId, cancellationToken) ?? job;
    }

    private static List<string> ResolveRequestedLanguages(StartStaffAiDraftJobRequest request)
    {
        if (request.RequestedLanguages is { Length: > 0 })
        {
            var filtered = request.RequestedLanguages
                .Where(c => c is "vi" or "en")
                .Distinct()
                .ToList();
            if (filtered.Count > 0) return filtered;
        }
        return request.LanguageScope switch
        {
            "vi" => ["vi"],
            "en" => ["en"],
            _ => ["vi", "en"],
        };
    }

    private static int NextValidQuizCount(int remaining) => remaining >= 5 ? 5 : remaining >= 3 ? 3 : 1;

    private static bool HasAnyOutput(StoredResultState state)
        => state.Outputs.Values.Any(v => !string.IsNullOrWhiteSpace(v));

    private static StoredResultState ParseResultState(string json, List<string> fallbackLanguages)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize<StoredResultState>(json, JsonOptions);
            if (parsed is not null)
            {
                parsed.Outputs ??= new();
                parsed.Outputs.TryAdd("vi", "");
                parsed.Outputs.TryAdd("en", "");
                parsed.Titles ??= new();
                parsed.Titles.TryAdd("vi", "");
                parsed.Titles.TryAdd("en", "");
                parsed.Sources ??= new();
                parsed.Sources.TryAdd("vi", null);
                parsed.Sources.TryAdd("en", null);
                parsed.EvidenceByLanguage ??= new();
                parsed.EvidenceByLanguage.TryAdd("vi", []);
                parsed.EvidenceByLanguage.TryAdd("en", []);
                parsed.ViQuizSources ??= [];
                if (parsed.RequestedLanguages is null || parsed.RequestedLanguages.Count == 0)
                    parsed.RequestedLanguages = fallbackLanguages;
                return parsed;
            }
        }
        catch { }
        return new StoredResultState { RequestedLanguages = fallbackLanguages };
    }

    private static List<StoredQuizItem> ParseStoredQuizItems(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<StoredQuizItem>>(rawJson, JsonOptions)?
                .Where(q => !string.IsNullOrWhiteSpace(q.Question))
                .ToList() ?? [];
        }
        catch { return []; }
    }

    private static bool HasInsufficientSourceWarning(JsonElement draft)
    {
        if (draft.ValueKind != JsonValueKind.Object
            || !draft.TryGetProperty("warnings", out var warnings)
            || warnings.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var item in warnings.EnumerateArray())
        {
            var text = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
            if (!string.IsNullOrWhiteSpace(text)
                && text.Contains("Chưa đủ đoạn tư liệu", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static List<StaffAiSourceQuestion> ExtractQuizQuestions(JsonElement draft, int batchCount)
    {
        var items = new List<StaffAiSourceQuestion>();
        if (batchCount > 1)
        {
            if (draft.ValueKind == JsonValueKind.Object
                && draft.TryGetProperty("questions", out var arr)
                && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                    if (TryParseSourceQuestion(el) is { } parsed) items.Add(parsed);
            }
        }
        else if (TryParseSourceQuestion(draft) is { } single)
        {
            items.Add(single);
        }
        return items;
    }

    private static StaffAiSourceQuestion? TryParseSourceQuestion(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        var question = el.TryGetProperty("question", out var q) ? q.GetString() ?? "" : "";
        var options = el.TryGetProperty("options", out var opts) && opts.ValueKind == JsonValueKind.Array
            ? opts.EnumerateArray().Select(o => o.GetString() ?? "").ToArray()
            : [];
        var correctIndex = el.TryGetProperty("correctIndex", out var ci) && ci.ValueKind == JsonValueKind.Number
            ? ci.GetInt32()
            : 0;
        var explanation = el.TryGetProperty("explanation", out var ex) ? ex.GetString() ?? "" : "";
        var quote = el.TryGetProperty("evidenceQuote", out var eq) ? eq.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(question) || options.Length < 2) return null;
        return new StaffAiSourceQuestion(question, options, correctIndex, explanation, quote);
    }

    private static JsonElement SerializeToElement<T>(T value)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(value, JsonOptions));
        return doc.RootElement.Clone();
    }

    private async Task EnsureTableAsync(ApplicationDbContext db, CancellationToken ct)
    {
        if (_tableEnsured) return;
        await _schemaGate.WaitAsync(ct);
        try
        {
            if (_tableEnsured) return;
            await db.Database.ExecuteSqlRawAsync(NotificationSchemaBootstrapper.CreateStaffAiDraftJobsSql, ct);
            _tableEnsured = true;
        }
        finally
        {
            _schemaGate.Release();
        }
    }

    private static async Task<DbConnection> OpenConnectionAsync(ApplicationDbContext db, CancellationToken ct)
    {
        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(ct);
        return conn;
    }

    private static void AddParam(DbCommand cmd, string name, object? value, DbType? dbType = null)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        if (dbType.HasValue) p.DbType = dbType.Value;
        p.Value = value ?? DBNull.Value;
        cmd.Parameters.Add(p);
    }

    private async Task InsertJobAsync(
        ApplicationDbContext db, StaffAiDraftJobDto dto, Guid userId, string audience, string tone, string sourceText, CancellationToken ct)
    {
        await EnsureTableAsync(db, ct);
        var conn = await OpenConnectionAsync(db, ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO "staff_ai_draft_jobs"
                ("Id", "ArtifactId", "CreatedByUserId", "Mode", "LanguageScope", "RequestedCount",
                 "Difficulty", "Audience", "Tone", "SourceText", "Status", "CurrentStep",
                 "ProgressMessage", "ErrorMessage", "ResultJson", "CreatedAt", "UpdatedAt", "CompletedAt")
            VALUES
                (@id, @artifactId, @userId, @mode, @langScope, @count,
                 @difficulty, @audience, @tone, @sourceText, @status, @step,
                 @progress, @error, @resultJson, @createdAt, @updatedAt, NULL);
            """;
        AddParam(cmd, "@id", dto.JobId);
        AddParam(cmd, "@artifactId", dto.ArtifactId);
        AddParam(cmd, "@userId", userId);
        AddParam(cmd, "@mode", dto.Mode);
        AddParam(cmd, "@langScope", dto.LanguageScope);
        AddParam(cmd, "@count", dto.RequestedCount);
        AddParam(cmd, "@difficulty", dto.Difficulty);
        AddParam(cmd, "@audience", audience);
        AddParam(cmd, "@tone", tone);
        AddParam(cmd, "@sourceText", sourceText);
        AddParam(cmd, "@status", dto.Status);
        AddParam(cmd, "@step", dto.CurrentStep);
        AddParam(cmd, "@progress", dto.ProgressMessage);
        AddParam(cmd, "@error", dto.ErrorMessage);
        AddParam(cmd, "@resultJson", dto.Result.GetRawText());
        AddParam(cmd, "@createdAt", dto.CreatedAt);
        AddParam(cmd, "@updatedAt", dto.UpdatedAt);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task UpdateJobAsync(
        ApplicationDbContext db,
        Guid jobId,
        string status,
        int step,
        string progress,
        string error,
        StoredResultState state,
        DateTime? completedAt,
        CancellationToken ct)
    {
        await EnsureTableAsync(db, ct);
        var conn = await OpenConnectionAsync(db, ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = completedAt.HasValue
            ? """
              UPDATE "staff_ai_draft_jobs"
              SET "Status" = @status,
                  "CurrentStep" = @step,
                  "ProgressMessage" = @progress,
                  "ErrorMessage" = @error,
                  "ResultJson" = @resultJson,
                  "UpdatedAt" = @updatedAt,
                  "CompletedAt" = @completedAt
              WHERE "Id" = @id AND "Status" <> 'dismissed';
              """
            : """
              UPDATE "staff_ai_draft_jobs"
              SET "Status" = @status,
                  "CurrentStep" = @step,
                  "ProgressMessage" = @progress,
                  "ErrorMessage" = @error,
                  "ResultJson" = @resultJson,
                  "UpdatedAt" = @updatedAt
              WHERE "Id" = @id AND "Status" <> 'dismissed';
              """;
        AddParam(cmd, "@id", jobId);
        AddParam(cmd, "@status", status);
        AddParam(cmd, "@step", step);
        AddParam(cmd, "@progress", progress);
        AddParam(cmd, "@error", error);
        AddParam(cmd, "@resultJson", JsonSerializer.Serialize(state, JsonOptions));
        AddParam(cmd, "@updatedAt", DateTime.UtcNow);
        if (completedAt.HasValue)
            AddParam(cmd, "@completedAt", completedAt.Value);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task MarkDismissedAsync(ApplicationDbContext db, int artifactId, Guid jobId, CancellationToken ct)
    {
        await EnsureTableAsync(db, ct);
        var conn = await OpenConnectionAsync(db, ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE "staff_ai_draft_jobs"
            SET "Status" = 'dismissed', "UpdatedAt" = @updatedAt
            WHERE "Id" = @id AND "ArtifactId" = @artifactId;
            """;
        AddParam(cmd, "@id", jobId);
        AddParam(cmd, "@artifactId", artifactId);
        AddParam(cmd, "@updatedAt", DateTime.UtcNow);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<StaffAiDraftJobDto?> LoadJobAsync(ApplicationDbContext db, int artifactId, Guid jobId, CancellationToken ct)
    {
        await EnsureTableAsync(db, ct);
        var conn = await OpenConnectionAsync(db, ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT "Id", "ArtifactId", "Mode", "LanguageScope", "RequestedCount", "Difficulty",
                   "Status", "CurrentStep", "ProgressMessage", "ErrorMessage", "ResultJson",
                   "CreatedAt", "UpdatedAt", "CompletedAt"
            FROM "staff_ai_draft_jobs"
            WHERE "Id" = @id AND "ArtifactId" = @artifactId AND "Status" <> 'dismissed'
            LIMIT 1;
            """;
        AddParam(cmd, "@id", jobId);
        AddParam(cmd, "@artifactId", artifactId);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadDto(reader) : null;
    }

    private async Task<StaffAiDraftJobDto?> LoadLatestJobAsync(ApplicationDbContext db, int artifactId, string? mode, CancellationToken ct)
    {
        await EnsureTableAsync(db, ct);
        var conn = await OpenConnectionAsync(db, ct);
        await using var cmd = conn.CreateCommand();
        var hasMode = mode is "quiz" or "narration";
        cmd.CommandText = hasMode
            ? """
              SELECT "Id", "ArtifactId", "Mode", "LanguageScope", "RequestedCount", "Difficulty",
                     "Status", "CurrentStep", "ProgressMessage", "ErrorMessage", "ResultJson",
                     "CreatedAt", "UpdatedAt", "CompletedAt"
              FROM "staff_ai_draft_jobs"
              WHERE "ArtifactId" = @artifactId AND "Mode" = @mode AND "Status" <> 'dismissed'
              ORDER BY "CreatedAt" DESC
              LIMIT 1;
              """
            : """
              SELECT "Id", "ArtifactId", "Mode", "LanguageScope", "RequestedCount", "Difficulty",
                     "Status", "CurrentStep", "ProgressMessage", "ErrorMessage", "ResultJson",
                     "CreatedAt", "UpdatedAt", "CompletedAt"
              FROM "staff_ai_draft_jobs"
              WHERE "ArtifactId" = @artifactId AND "Status" <> 'dismissed'
              ORDER BY "CreatedAt" DESC
              LIMIT 1;
              """;
        AddParam(cmd, "@artifactId", artifactId);
        if (hasMode) AddParam(cmd, "@mode", mode);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadDto(reader) : null;
    }

    private static StaffAiDraftJobDto ReadDto(DbDataReader r)
    {
        var rawJson = r.IsDBNull(10) ? "{}" : r.GetString(10);
        JsonElement result;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(rawJson) ? "{}" : rawJson);
            result = doc.RootElement.Clone();
        }
        catch
        {
            using var doc = JsonDocument.Parse("{}");
            result = doc.RootElement.Clone();
        }
        return new StaffAiDraftJobDto
        {
            JobId = r.GetGuid(0),
            ArtifactId = r.GetInt32(1),
            Mode = r.GetString(2),
            LanguageScope = r.GetString(3),
            RequestedCount = r.GetInt32(4),
            Difficulty = r.GetString(5),
            Status = r.GetString(6),
            CurrentStep = r.GetInt32(7),
            ProgressMessage = r.IsDBNull(8) ? "" : r.GetString(8),
            ErrorMessage = r.IsDBNull(9) ? "" : r.GetString(9),
            Result = result,
            CreatedAt = r.GetDateTime(11),
            UpdatedAt = r.GetDateTime(12),
            CompletedAt = r.IsDBNull(13) ? null : r.GetDateTime(13),
        };
    }
}
