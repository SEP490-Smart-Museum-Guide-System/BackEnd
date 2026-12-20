using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SMGS.Application.DTOs.Artifact;
using SMGS.Application.DTOs.Common;
using SMGS.Application.DTOs.Monitoring;
using SMGS.Application.Interfaces;
using SMGS.Domain.Constants;
using SMGS.Domain.Entities;

namespace SMGS.API.Controllers;

[ApiController]
[Route("api/artifacts/{artifactId:int}/scans")]
[Authorize(Roles = RoleNames.Admin + "," + RoleNames.MuseumStaff)]
public class ArtifactScanController(IAccountAdminService scopes, IArtifactAssetService assets,
    IHttpClientFactory clients, IConfiguration config, ILogger<ArtifactScanController> logger,
    IAiMonitoringService? monitoring = null) : ControllerBase
{
    private Guid UserId => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : Guid.Empty;
    private bool Admin => User.IsInRole(RoleNames.Admin);
    private sealed class ScanError(int status, string message) : Exception(message) { public int Status => status; }

    private async Task RecordScanEventAsync(int artifactId, string action, string status, long latencyMs,
        string summary, string? detail = null, bool autoIncident = false, string? incidentTitle = null)
    {
        if (monitoring is null) return;
        try
        {
            await monitoring.RecordEventAsync(new RecordAiEventRequest(
                AiServiceNames.Scan3D,
                action,
                status,
                null,
                artifactId,
                UserId == Guid.Empty ? null : UserId,
                (int)Math.Max(0, latencyMs),
                summary,
                detail,
                AutoCreateIncident: autoIncident,
                IncidentTitle: incidentTitle), CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Không thể ghi sự kiện giám sát 3D Scan cho hiện vật {ArtifactId}.", artifactId);
        }
    }

    private async Task RecordTerminalJobStatusIfNewAsync(int artifactId, JsonObject? job, long latencyMs)
    {
        if (monitoring is null || job is null) return;
        if (job["artifactId"] is JsonValue aidVal && aidVal.TryGetValue<int>(out var jobArtifactId) && jobArtifactId != artifactId)
            return;

        var jobStatus = job["status"] is JsonValue stVal && stVal.TryGetValue<string>(out var st) ? st : null;
        if (jobStatus is not ("REVIEW_REQUIRED" or "COMPLETED" or "FAILED")) return;

        var jobId = job["scanJobId"] is JsonValue jidVal && jidVal.TryGetValue<string>(out var jid) ? jid
            : (job["id"] is JsonValue idVal && idVal.TryGetValue<string>(out var rawId) ? rawId : string.Empty);
        if (string.IsNullOrWhiteSpace(jobId)) return;

        var marker = $"[scan-job:{jobId}:{jobStatus}]";
        if (await monitoring.HasEventMarkerAsync(AiServiceNames.Scan3D, artifactId, marker, CancellationToken.None))
            return;

        var errorMsg = job["error"] is JsonValue errVal && errVal.TryGetValue<string>(out var e1) ? e1
            : (job["errorMessage"] is JsonValue err2Val && err2Val.TryGetValue<string>(out var e2) ? e2 : null);

        var (eventStatus, summary, autoIncident, incidentTitle) = jobStatus switch
        {
            "FAILED" => (
                AiEventStatuses.Error,
                $"Dựng mô hình 3D thất bại cho hiện vật #{artifactId} (job {jobId})",
                true,
                $"Lỗi dựng 3D hiện vật #{artifactId}"),
            "COMPLETED" => (
                AiEventStatuses.Success,
                $"Hoàn tất dựng mô hình 3D cho hiện vật #{artifactId} (job {jobId})",
                false,
                (string?)null),
            _ => (
                AiEventStatuses.Success,
                $"Đã dựng xong mô hình 3D chờ duyệt cho hiện vật #{artifactId} (job {jobId})",
                false,
                (string?)null)
        };

        var detail = string.IsNullOrWhiteSpace(errorMsg) ? marker : $"{marker} {errorMsg}";
        await RecordScanEventAsync(artifactId, "Scan3DStatus", eventStatus, latencyMs, summary, detail, autoIncident, incidentTitle);
    }

    private async Task<IActionResult> Authorized(int artifactId, Func<Task<IActionResult>> action, CancellationToken ct, string? monitoredAction = null)
    {
        if (UserId == Guid.Empty) return Unauthorized();
        if (!await scopes.CanManageArtifactAsync(UserId, Admin, artifactId))
            return StatusCode(403, ResponseDto<object>.Fail("Bạn không được phân công quản lý hiện vật này.", 403));
        var sw = Stopwatch.StartNew();
        try { return await action(); }
        catch (ScanError e)
        {
            if (monitoredAction is not null && e.Status >= 500)
            {
                await RecordScanEventAsync(artifactId, monitoredAction, AiEventStatuses.Error, sw.ElapsedMilliseconds,
                    $"Lỗi dịch vụ quét 3D cho hiện vật #{artifactId}: {e.Message}", null, autoIncident: true,
                    incidentTitle: $"Sự cố dịch vụ 3D Scan (hiện vật #{artifactId})");
            }
            return StatusCode(e.Status, ResponseDto<object>.Fail(e.Message, e.Status));
        }
        catch (HttpRequestException)
        {
            if (monitoredAction is not null)
            {
                await RecordScanEventAsync(artifactId, monitoredAction, AiEventStatuses.Error, sw.ElapsedMilliseconds,
                    $"Không kết nối được dịch vụ quét 3D cho hiện vật #{artifactId}", null, autoIncident: true,
                    incidentTitle: $"Mất kết nối dịch vụ 3D Scan (hiện vật #{artifactId})");
            }
            return StatusCode(503, ResponseDto<object>.Fail("AI Scan chưa kết nối được. Kiểm tra cấu hình server.", 503));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (monitoredAction is not null)
            {
                await RecordScanEventAsync(artifactId, monitoredAction, AiEventStatuses.Error, sw.ElapsedMilliseconds,
                    $"Dịch vụ quét 3D phản hồi quá thời gian cho hiện vật #{artifactId}", null, autoIncident: true,
                    incidentTitle: $"Timeout dịch vụ 3D Scan (hiện vật #{artifactId})");
            }
            return StatusCode(504, ResponseDto<object>.Fail("AI Scan phản hồi quá thời gian. Kiểm tra danh sách job trước khi gửi lại.", 504));
        }
        catch (JsonException)
        {
            if (monitoredAction is not null)
            {
                await RecordScanEventAsync(artifactId, monitoredAction, AiEventStatuses.Error, sw.ElapsedMilliseconds,
                    $"Dịch vụ quét 3D trả dữ liệu không hợp lệ cho hiện vật #{artifactId}", null, autoIncident: true,
                    incidentTitle: $"Dữ liệu 3D Scan không hợp lệ (hiện vật #{artifactId})");
            }
            return StatusCode(502, ResponseDto<object>.Fail("AI Scan trả dữ liệu không hợp lệ.", 502));
        }
    }

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, CancellationToken ct, HttpContent? body = null)
    {
        var key = config["AiScan:ServiceKey"];
        if (string.IsNullOrWhiteSpace(key) || !Uri.TryCreate(config["AiScan:BaseUrl"], UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
            throw new ScanError(503, "Chưa cấu hình AiScan:BaseUrl / AiScan:ServiceKey tại Backend.");
        using var request = new HttpRequestMessage(method, uri.ToString().TrimEnd('/') + path) { Content = body };
        request.Headers.Add("X-Service-Key", key);
        var response = await clients.CreateClient("artifact-scan").SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            string message = "Không thể xử lý yêu cầu AI Scan.";
            try {
                var json = await response.Content.ReadFromJsonAsync<JsonObject>(ct);
                if (json?["detail"] is JsonValue value && value.TryGetValue<string>(out var detail)) message = detail;
            } catch (JsonException) { }
            response.Dispose();
            if (status is 401 or 403) { status = 503; message = "Khóa kết nối AI Scan tại Backend chưa đúng."; }
            throw new ScanError(status, message);
        }
        return response;
    }

    private async Task<JsonObject> Job(int artifactId, Guid jobId, CancellationToken ct)
    {
        using var response = await Send(HttpMethod.Get, $"/api/v1/scans/{jobId}", ct);
        var job = await response.Content.ReadFromJsonAsync<JsonObject>(ct) ?? throw new JsonException();
        if (job["artifactId"]?.GetValue<int>() != artifactId)
            throw new ScanError(403, "Job không thuộc hiện vật này.");
        return job;
    }

    [HttpGet("health")]
    public Task<IActionResult> Health(int artifactId, CancellationToken ct) => Authorized(artifactId, async () => {
        using var response = await Send(HttpMethod.Get, "/ready", ct);
        return Ok(ResponseDto<JsonNode>.Success((await response.Content.ReadFromJsonAsync<JsonNode>(ct))!));
    }, ct);

    [HttpGet]
    public Task<IActionResult> List(int artifactId, CancellationToken ct) => Authorized(artifactId, async () => {
        using var response = await Send(HttpMethod.Get, $"/api/v1/artifacts/{artifactId}/scans", ct);
        var node = (await response.Content.ReadFromJsonAsync<JsonNode>(ct))!;
        if (node is JsonArray list)
        {
            foreach (var item in list)
                await RecordTerminalJobStatusIfNewAsync(artifactId, item as JsonObject, 0);
        }
        return Ok(ResponseDto<JsonNode>.Success(node));
    }, ct);

    [HttpPost]
    [RequestSizeLimit(550L * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 550L * 1024 * 1024)]
    public Task<IActionResult> Create(int artifactId, List<IFormFile> images,
        IFormFile? metadata, IFormFile? referenceObj,
        [FromForm] string mode = "auto", CancellationToken ct = default,
        [FromForm] string quality = "balanced", [FromForm] string captureOrder = "unordered") => Authorized(artifactId, async () => {
        if (quality is not ("balanced" or "detailed" or "fast" or "preview") || captureOrder is not ("ordered" or "unordered"))
            throw new ScanError(422, "Chất lượng hoặc thứ tự ảnh không hợp lệ.");
        if (images.Count is < 5 or > 200) throw new ScanError(422, "Chọn 5–200 ảnh của cùng một hiện vật.");
        if (images.Sum(f => f.Length) + (metadata?.Length ?? 0) + (referenceObj?.Length ?? 0) > 500L * 1024 * 1024)
            throw new ScanError(413, "Bộ dữ liệu tối đa 500 MiB.");
        var sw = Stopwatch.StartNew();
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(artifactId.ToString()), "artifact_id");
        form.Add(new StringContent(mode), "mode");
        form.Add(new StringContent(quality), "quality");
        form.Add(new StringContent(captureOrder), "capture_order");
        void Add(IFormFile file, string field) {
            var part = new StreamContent(file.OpenReadStream());
            part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            form.Add(part, field, Path.GetFileName(file.FileName.Replace('\\', '/')));
        }
        foreach (var file in images) Add(file, "images");
        if (metadata is not null) Add(metadata, "metadata");
        if (referenceObj is not null) Add(referenceObj, "reference_obj");
        using var response = await Send(HttpMethod.Post, "/api/v1/scans/dataset", ct, form);
        var job = await response.Content.ReadFromJsonAsync<JsonNode>(ct);
        var jobId = (job as JsonObject)?["scanJobId"]?.ToString() ?? string.Empty;
        await RecordScanEventAsync(artifactId, "SubmitScan3D", AiEventStatuses.Success, sw.ElapsedMilliseconds,
            $"Đã gửi {images.Count} ảnh dựng 3D cho hiện vật #{artifactId} (job {jobId})");
        return StatusCode(202, ResponseDto<JsonNode>.Success(job!, "Đã nhận bộ ảnh, đang xếp hàng dựng 3D.", 202));
    }, ct, "SubmitScan3D");

    [HttpGet("{jobId:guid}")]
    public Task<IActionResult> Status(int artifactId, Guid jobId, CancellationToken ct) => Authorized(artifactId, async () => {
        var sw = Stopwatch.StartNew();
        var job = await Job(artifactId, jobId, ct);
        await RecordTerminalJobStatusIfNewAsync(artifactId, job, sw.ElapsedMilliseconds);
        return Ok(ResponseDto<JsonObject>.Success(job));
    }, ct, "Scan3DStatus");

    [HttpGet("{jobId:guid}/model")]
    public Task<IActionResult> Model(int artifactId, Guid jobId, CancellationToken ct) => Authorized(artifactId, async () => {
        var job = await Job(artifactId, jobId, ct);
        if (job["status"]?.GetValue<string>() is not ("REVIEW_REQUIRED" or "COMPLETED"))
            throw new ScanError(409, "Model chưa sẵn sàng.");
        var response = await Send(HttpMethod.Get, $"/api/v1/scans/{jobId}/model", ct);
        Response.RegisterForDispose(response);
        if (response.Content.Headers.ContentLength is long contentLength && contentLength > 0)
            Response.ContentLength = contentLength;
        Response.Headers.CacheControl = "private, max-age=300";
        return File(await response.Content.ReadAsStreamAsync(ct), "model/gltf-binary");
    }, ct);

    [HttpPost("{jobId:guid}/save")]
    public Task<IActionResult> Save(int artifactId, Guid jobId, CancellationToken ct) => Authorized(artifactId, async () => {
        var sw = Stopwatch.StartNew();
        var job = await Job(artifactId, jobId, ct);
        if (job["status"]?.GetValue<string>() != "REVIEW_REQUIRED") throw new ScanError(409, "Job phải ở trạng thái chờ xem xét.");
        using var response = await Send(HttpMethod.Get, $"/api/v1/scans/{jobId}/model", ct);
        var length = response.Content.Headers.ContentLength;
        if (length is null or <= 0 or > 104857600) throw new ScanError(413, "GLB phải có dung lượng hợp lệ, tối đa 100 MiB.");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        // Existing media validation rewinds the GLB. HTTP response streams cannot seek.
        // Spool to disk with a strict bound instead of holding a full model in RAM.
        await using var buffered = new FileStream(Path.Combine(Path.GetTempPath(), $"smgs-scan-{Guid.NewGuid():N}.tmp"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        var chunk = new byte[65536]; long received = 0;
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) != 0)
        {
            received += read;
            if (received > length.Value) throw new ScanError(502, "Dung lượng GLB không khớp phản hồi AI.");
            await buffered.WriteAsync(chunk.AsMemory(0, read), ct);
        }
        if (received != length.Value) throw new ScanError(502, "Tải GLB chưa đầy đủ. Vui lòng thử lại.");
        buffered.Position = 0;
        var result = await assets.UploadOrReplace3DModelAsync(artifactId, buffered, length.Value,
            "model/gltf-binary", $"scan-{jobId}.glb", new Update3DModelSettingsRequestDto(), UserId, Admin, ct);
        if (result.StatusCode is >= 200 and < 300)
        {
            try { using var approved = await Send(HttpMethod.Post, $"/api/v1/scans/{jobId}/approve", ct); }
            catch (Exception e) when (e is ScanError or HttpRequestException or OperationCanceledException)
            { logger.LogWarning("Model saved for artifact {ArtifactId}; could not mark scan {JobId} completed", artifactId, jobId); }

            await RecordScanEventAsync(artifactId, "SaveModel", AiEventStatuses.Success, sw.ElapsedMilliseconds,
                $"Đã lưu mô hình 3D GLB cho hiện vật #{artifactId} (job {jobId})");
        }
        else if (result.StatusCode >= 500)
        {
            await RecordScanEventAsync(artifactId, "SaveModel", AiEventStatuses.Error, sw.ElapsedMilliseconds,
                $"Lưu mô hình 3D GLB thất bại cho hiện vật #{artifactId} (job {jobId}): {result.Message}", null,
                autoIncident: true, incidentTitle: $"Lỗi lưu mô hình 3D hiện vật #{artifactId}");
        }
        return StatusCode(result.StatusCode, result);
    }, ct, "SaveModel");

    [HttpPost("{jobId:guid}/cancel")]
    public Task<IActionResult> Cancel(int artifactId, Guid jobId, CancellationToken ct) => Authorized(artifactId, async () => {
        var sw = Stopwatch.StartNew();
        await Job(artifactId, jobId, ct);
        using var response = await Send(HttpMethod.Post, $"/api/v1/scans/{jobId}/cancel", ct);
        var job = await response.Content.ReadFromJsonAsync<JsonObject>(ct) ?? throw new JsonException();
        await RecordScanEventAsync(artifactId, "CancelScan3D", AiEventStatuses.Success, sw.ElapsedMilliseconds,
            $"Đã hủy tác vụ dựng 3D cho hiện vật #{artifactId} (job {jobId})");
        return Ok(ResponseDto<JsonObject>.Success(job, "Đã hủy tác vụ dựng 3D; bộ ảnh và log được giữ lại."));
    }, ct, "CancelScan3D");

    [HttpPost("{jobId:guid}/discard")]
    public Task<IActionResult> Discard(int artifactId, Guid jobId, CancellationToken ct) => Authorized(artifactId, async () => {
        var sw = Stopwatch.StartNew();
        await Job(artifactId, jobId, ct);
        using var response = await Send(HttpMethod.Post, $"/api/v1/scans/{jobId}/discard", ct);
        await RecordScanEventAsync(artifactId, "DiscardScan3D", AiEventStatuses.Success, sw.ElapsedMilliseconds,
            $"Đã hủy bỏ kết quả quét 3D cho hiện vật #{artifactId} (job {jobId})");
        return Ok(ResponseDto<object>.Success(new { status = "DISCARDED" }, "Đã bỏ kết quả scan; model đang lưu không thay đổi."));
    }, ct, "DiscardScan3D");
}
