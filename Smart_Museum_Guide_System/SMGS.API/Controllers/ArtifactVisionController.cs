using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SMGS.Application.DTOs.Common;
using SMGS.Application.DTOs.Experience;
using SMGS.Application.DTOs.Monitoring;
using SMGS.Application.Interfaces;
using SMGS.Domain.Constants;
using SMGS.Domain.Entities;
using SMGS.Infrastructure.Data;

namespace SMGS.API.Controllers;

[ApiController]
[Authorize]
public class ArtifactVisionController(IAccountAdminService scopes, ApplicationDbContext db,
    IHttpClientFactory clients, IConfiguration config, IRecognitionService? recognition = null,
    ILogger<ArtifactVisionController>? logger = null, IAiMonitoringService? monitoring = null) : ControllerBase
{
    private Guid UserId => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : Guid.Empty;
    private bool Admin => User.IsInRole(RoleNames.Admin);
    private sealed class VisionError(int status, string message) : Exception(message) { public int Status => status; }

    private async Task<IActionResult> Run(Func<Task<IActionResult>> action, CancellationToken ct)
    {
        if (UserId == Guid.Empty) return Unauthorized();
        try { return await action(); }
        catch (VisionError e) { return StatusCode(e.Status, ResponseDto<object>.Fail(e.Message, e.Status)); }
        catch (HttpRequestException) { return StatusCode(503, ResponseDto<object>.Fail("Chưa kết nối được dịch vụ nhận diện.", 503)); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return StatusCode(504, ResponseDto<object>.Fail("Nhận diện phản hồi quá thời gian. Vui lòng thử lại.", 504)); }
        catch (JsonException) { return StatusCode(502, ResponseDto<object>.Fail("Dịch vụ nhận diện trả dữ liệu không hợp lệ.", 502)); }
    }

    private async Task<JsonObject> Send(HttpMethod method, string path, CancellationToken ct, HttpContent? body = null)
    {
        var key = config["AiVision:ServiceKey"];
        if (string.IsNullOrWhiteSpace(key) || !Uri.TryCreate(config["AiVision:BaseUrl"], UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            logger?.LogError("Vision service URL or credentials are missing or invalid.");
            throw new VisionError(503, "Dịch vụ nhận diện đang tạm gián đoạn. Vui lòng thử lại sau.");
        }
        using var request = new HttpRequestMessage(method, uri.ToString().TrimEnd('/') + path) { Content = body };
        request.Headers.Add("X-Service-Key", key);
        using var response = await clients.CreateClient("artifact-vision").SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            var message = "Không thể xử lý yêu cầu nhận diện.";
            if (status == 413) message = "Ảnh vượt quá dung lượng cho phép.";
            if (status == 415) message = "Ảnh bị lỗi hoặc có định dạng không được hỗ trợ.";
            if (status >= 500) message = "Dịch vụ nhận diện đang tạm gián đoạn. Vui lòng thử lại sau.";
            if (status is 401 or 403)
            {
                logger?.LogWarning("Vision service rejected service authentication with status {Status}.", status);
                status = 503;
                message = "Dịch vụ nhận diện đang tạm gián đoạn. Vui lòng thử lại sau.";
            }
            throw new VisionError(status, message);
        }
        return await response.Content.ReadFromJsonAsync<JsonObject>(ct) ?? throw new JsonException();
    }

    private static MultipartFormDataContent ImageForm(IFormFile image)
    {
        if (image.Length <= 0) throw new VisionError(422, "Ảnh không được rỗng.");
        if (image.Length > 10L * 1024 * 1024) throw new VisionError(413, "Ảnh nhận diện tối đa 10 MiB.");
        var form = new MultipartFormDataContent();
        var part = new StreamContent(image.OpenReadStream());
        part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(part, "image", Path.GetFileName(image.FileName.Replace('\\', '/')));
        return form;
    }

    [HttpGet("api/vision/health")]
    public Task<IActionResult> Health(CancellationToken ct) => Run(async () =>
        Ok(ResponseDto<JsonObject>.Success(await Send(HttpMethod.Get, "/health", ct))), ct);

    [Authorize(Roles = RoleNames.Admin + "," + RoleNames.MuseumStaff)]
    [HttpPost("api/artifacts/{artifactId:int}/vision/references")]
    [RequestSizeLimit(12L * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 12L * 1024 * 1024)]
    public Task<IActionResult> Index(int artifactId, IFormFile image, CancellationToken ct) => Run(async () =>
    {
        if (!await scopes.CanManageArtifactAsync(UserId, Admin, artifactId))
            throw new VisionError(403, "Bạn không được phân công quản lý hiện vật này.");
        using var form = ImageForm(image);
        return Ok(ResponseDto<JsonObject>.Success(await Send(HttpMethod.Post, $"/api/v1/references?artifact_id={artifactId}", ct, form)));
    }, ct);

    [Authorize(Roles = RoleNames.Admin + "," + RoleNames.MuseumStaff)]
    [HttpDelete("api/artifacts/{artifactId:int}/vision/references")]
    public Task<IActionResult> Delete(int artifactId, CancellationToken ct) => Run(async () =>
    {
        if (!await scopes.CanManageArtifactAsync(UserId, Admin, artifactId))
            throw new VisionError(403, "Bạn không được phân công quản lý hiện vật này.");
        return Ok(ResponseDto<JsonObject>.Success(await Send(HttpMethod.Delete, $"/api/v1/references/{artifactId}", ct)));
    }, ct);

    [HttpPost("api/vision/recognitions")]
    [RequestSizeLimit(12L * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 12L * 1024 * 1024)]
    public Task<IActionResult> Recognize(IFormFile image, [FromQuery(Name = "top_k")] int topK = 3,
        [FromQuery(Name = "museum_id")] int? museumId = null, CancellationToken ct = default,
        [FromQuery] Guid? requestId = null) => Run(async () =>
    {
        var sw = Stopwatch.StartNew();
        if (topK is < 1 or > 10 || museumId is <= 0 || requestId == Guid.Empty)
            throw new VisionError(422, "Tham số nhận diện không hợp lệ.");
        if (requestId.HasValue && !User.IsInRole(RoleNames.Visitor)) return Forbid();
        using var form = ImageForm(image);
        // Recognition exposes only active artifacts with current published content,
        // even when the derived index still contains draft/deactivated references.
        var ids = await db.Artifacts.AsNoTracking()
            .Where(a => a.IsActive && a.Museum!.IsActive && (!museumId.HasValue || a.MuseumId == museumId))
            .Where(a => db.Set<ArtifactContentVersion>().Any(v => v.Content.ArtifactId == a.Id && v.IsCurrent && v.Status == ContentStatuses.Published))
            .OrderBy(a => a.Id).Select(a => a.Id).Take(5001).ToListAsync(ct);
        if (ids.Count > 5000) throw new VisionError(422, "Vui lòng chọn bảo tàng trước khi nhận diện.");
        if (ids.Count == 0)
            return Ok(ResponseDto<object>.Success(new { matched = false, artifactId = (int?)null, similarity = 0,
                margin = 0, requiresConfirmation = true, candidates = Array.Empty<object>(), message = "Chưa có hiện vật đã xuất bản để nhận diện." }));
        form.Add(new StringContent(JsonSerializer.Serialize(ids)), "artifact_ids");
        JsonObject result;
        try
        {
            result = await Send(HttpMethod.Post, $"/api/v1/recognitions?top_k={topK}", ct, form);
        }
        catch (Exception ex) when (ex is VisionError or HttpRequestException or OperationCanceledException or JsonException)
        {
            if (monitoring is not null && !ct.IsCancellationRequested)
                await monitoring.RecordEventAsync(new RecordAiEventRequest(
                    AiServiceNames.Vision, "Recognize", AiEventStatuses.Error, museumId, null, UserId, (int)sw.ElapsedMilliseconds,
                    $"Lỗi AI Vision khi nhận diện ảnh: {ex.Message}", null, AutoCreateIncident: true,
                    IncidentTitle: "Sự cố dịch vụ AI Vision"), CancellationToken.None);
            throw;
        }
        // Also defend against an older AI service that ignores artifact_ids.
        var candidates = result["candidates"] as JsonArray ?? throw new JsonException();
        var allowed = ids.ToHashSet();
        var filtered = new JsonArray();
        foreach (var candidate in candidates)
        {
            if (candidate is not JsonObject row || row["artifactId"] is not JsonValue value || !value.TryGetValue<int>(out var id))
                throw new JsonException();
            if (allowed.Contains(id)) filtered.Add(candidate.DeepClone());
        }
        int? winner = null;
        if (result["artifactId"] is { } winnerNode)
        {
            if (winnerNode is not JsonValue value || !value.TryGetValue<int>(out var id))
                throw new JsonException();
            winner = id;
        }
        if (result["matched"] is not JsonValue matchNode || !matchNode.TryGetValue<bool>(out var matched))
            throw new JsonException();
        result.Remove("recording");
        result.Remove("recordingFailed");
        if (filtered.Count != candidates.Count || (winner.HasValue && !allowed.Contains(winner.Value)))
        {
            result["matched"] = false; result["artifactId"] = null; result["requiresConfirmation"] = true; result["margin"] = 0;
            result["similarity"] = filtered.FirstOrDefault()?["similarity"]?.DeepClone() ?? JsonValue.Create(0);
        }
        result["candidates"] = filtered;
        var requiresConfirmation = result["requiresConfirmation"] is JsonValue confirmation
            && confirmation.TryGetValue<bool>(out var required) && required;
        if (requiresConfirmation) result["matched"] = false;
        if (requestId is Guid scanId && matched && !requiresConfirmation && winner is int artifactId &&
            filtered.Count == candidates.Count && allowed.Contains(artifactId))
        {
            if (recognition is null) throw new VisionError(503, "Chưa thể lưu lần nhận diện. Vui lòng thử lại sau.");
            try
            {
                result["recording"] = JsonSerializer.SerializeToNode(
                    await recognition.RecordImageAsync(artifactId, scanId, UserId), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            }
            catch (Exception e) when (e is ExperienceException or DbUpdateException or NpgsqlException)
            {
                logger?.LogWarning(e, "Unable to record Vision match {ArtifactId}.", artifactId);
                result["recordingFailed"] = true;
            }
        }
        if (monitoring is not null)
        {
            var finalMatched = result["matched"] is JsonValue fm && fm.TryGetValue<bool>(out var mVal) && mVal;
            var simText = result["similarity"]?.ToJsonString() ?? "0";
            await monitoring.RecordEventAsync(new RecordAiEventRequest(
                AiServiceNames.Vision,
                "Recognize",
                finalMatched ? AiEventStatuses.Success : AiEventStatuses.Fallback,
                museumId,
                winner,
                UserId,
                (int)sw.ElapsedMilliseconds,
                finalMatched
                    ? $"Nhận diện thành công hiện vật #{winner} (similarity={simText})"
                    : $"Nhận diện chưa chắc chắn ({filtered.Count} ứng viên, similarity={simText})",
                null,
                AutoCreateIncident: !finalMatched && filtered.Count == 0,
                IncidentTitle: !finalMatched && filtered.Count == 0 ? "AI Vision không tìm thấy ứng viên phù hợp" : null), ct);
        }
        return Ok(ResponseDto<JsonObject>.Success(result));
    }, ct);
}
