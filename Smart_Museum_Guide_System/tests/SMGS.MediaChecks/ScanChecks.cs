using System.Net;
using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SMGS.API.Controllers;
using SMGS.Application.Interfaces;
using SMGS.Application.DTOs.Common;
using SMGS.Application.DTOs.Artifact;
using SMGS.Application.DTOs.Monitoring;

static class ScanChecks
{
    public static async Task Run()
    {
        void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
        var scope = DispatchProxy.Create<IAccountAdminService, ScanScopeProxy>();
        var state = (ScanScopeProxy)(object)scope;
        var http = new ScanHttp();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["AiScan:BaseUrl"] = "http://scan.test", ["AiScan:ServiceKey"] = "internal-test-key"
        }).Build();
        var assetService = DispatchProxy.Create<IArtifactAssetService, ScanAssetProxy>();
        var assetState = (ScanAssetProxy)(object)assetService;
        var controller = new ArtifactScanController(scope, assetService, http, config, NullLogger<ArtifactScanController>.Instance) {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var job = Guid.NewGuid();
        Check(await controller.Status(7, job, default) is UnauthorizedResult, "Scan: anonymous rejected");
        controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()), new Claim(ClaimTypes.Role, "Museum Staff")], "test"));
        Check(await controller.Status(7, job, default) is ObjectResult { StatusCode: 403 }, "Scan: staff must be assigned");
        Check(http.Calls == 0, "Scan: forbidden request never reaches AI");
        state.Allowed = true;
        http.Json = "{\"artifactId\":8,\"status\":\"REVIEW_REQUIRED\"}";
        Check(await controller.Save(7, job, default) is ObjectResult { StatusCode: 403 }, "Scan: cross-artifact save denied before storage");
        http.Json = "{\"artifactId\":7,\"status\":\"PROCESSING\"}";
        Check(await controller.Save(7, job, default) is ObjectResult { StatusCode: 409 }, "Scan: incomplete result cannot be published");
        http.Json = "{\"artifactId\":7,\"status\":\"REVIEW_REQUIRED\"}";
        Check(await controller.Save(7, job, default) is ObjectResult { StatusCode: 200 }, "Scan: reviewed GLB saves through asset service");
        Check(assetState.Bytes.SequenceEqual(http.Model) && http.Approvals == 1, "Scan: original GLB bytes reach asset service before approval");
        assetState.Success = false;
        Check(await controller.Save(7, job, default) is ObjectResult { StatusCode: 503 }, "Scan: storage failure is visible");
        Check(http.Approvals == 1, "Scan: failed storage does not complete AI job");
        http.Status = HttpStatusCode.Unauthorized;
        Check(await controller.List(7, default) is ObjectResult { StatusCode: 503 }, "Scan: internal key mismatch is configuration failure");
        var roles = typeof(ArtifactScanController).GetCustomAttribute<AuthorizeAttribute>()!.Roles!;
        Check(roles.Contains("Museum Staff") && !roles.Contains("Visitor"), "Scan: staff/admin authorization");
        Check(http.Key == "internal-test-key", "Scan: BE supplies server key");
        http.Status = HttpStatusCode.OK;
        http.Json = "{\"artifactId\":8,\"status\":\"PROCESSING\"}";
        var previousCalls = http.Calls;
        Check(await controller.Cancel(7, job, default) is ObjectResult { StatusCode: 403 }, "Scan: cross-artifact cancellation denied");
        Check(http.Calls == previousCalls + 1 && !http.LastPath!.EndsWith("/cancel"), "Scan: foreign job never receives cancellation request");
        state.Allowed = false;
        previousCalls = http.Calls;
        Check(await controller.Cancel(7, job, default) is ObjectResult { StatusCode: 403 } && http.Calls == previousCalls, "Scan: unassigned staff cancellation never reaches AI");
        state.Allowed = true;
        http.Json = "{\"artifactId\":7,\"status\":\"CANCELLED\"}";
        Check(await controller.Cancel(7, job, default) is OkObjectResult && http.LastPath!.EndsWith("/cancel"), "Scan: authorized cancellation forwarded");
        var photos = Enumerable.Range(0, 5).Select(i => (IFormFile)new FormFile(new MemoryStream([1, 2, 3]), 0, 3, "images", $"{i}.jpg")).ToList();
        Check(await controller.Create(7, photos, null, null, quality: "preview", captureOrder: "ordered") is ObjectResult { StatusCode: 202 }, "Scan: quality upload accepted");
        Check(http.Fields["quality"] == "preview" && http.Fields["capture_order"] == "ordered", "Scan: quality and capture order forwarded to AI");
        previousCalls = http.Calls;
        Check(await controller.Create(7, photos, null, null, quality: "invalid") is ObjectResult { StatusCode: 422 } && http.Calls == previousCalls, "Scan: invalid quality never reaches AI");

        // Verify optional IAiMonitoringService records WF-01 scan events and deduplicates FAILED Status polls.
        var spy = new ScanMonitoringSpy();
        var monitoredController = new ArtifactScanController(scope, assetService, http, config, NullLogger<ArtifactScanController>.Instance, spy) {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = controller.HttpContext.User } }
        };
        http.Json = $"{{\"scanJobId\":\"{job}\",\"artifactId\":7,\"status\":\"QUEUED\"}}";
        Check(await monitoredController.Create(7, photos, null, null) is ObjectResult { StatusCode: 202 }, "Monitored scan upload accepted");
        http.Json = $"{{\"scanJobId\":\"{job}\",\"artifactId\":7,\"status\":\"FAILED\",\"error\":\"COLMAP failed\"}}";
        Check(await monitoredController.Status(7, job, default) is OkObjectResult, "First FAILED poll ok");
        Check(await monitoredController.Status(7, job, default) is OkObjectResult, "Second FAILED poll ok");
        Check(spy.Events.Count == 2 && spy.Events[0].Action == "SubmitScan3D" && spy.Events[1].Action == "Scan3DStatus" && spy.Events[1].AutoCreateIncident,
            "Scan gateway records SubmitScan3D + deduplicated FAILED Scan3DStatus incident once.");

        var monController = new MonitoringController(spy, scope, http, config);
        http.Status = HttpStatusCode.OK;
        http.Json = "{\"status\":\"ok\",\"colmap_available\":true}";
        Check(await monController.GetScanHealth() is OkObjectResult && http.LastPath == "/ready", "Monitoring scan-health proxies /ready via BE.");

        Console.WriteLine("PASS: scan gateway staff scope, cross-artifact save rejection, unfinished job rejection, internal auth failure.");
    }
}
sealed class ScanMonitoringSpy : IAiMonitoringService
{
    public List<RecordAiEventRequest> Events { get; } = new();
    public Task<AiExecutionEventDto?> RecordEventAsync(RecordAiEventRequest request, CancellationToken ct = default)
    {
        Events.Add(request);
        return Task.FromResult<AiExecutionEventDto?>(new AiExecutionEventDto(Events.Count, request.Service, request.Action, request.Status,
            request.MuseumId, string.Empty, request.ArtifactId, string.Empty, request.UserId, request.LatencyMs, request.Summary, request.Detail, DateTime.UtcNow));
    }
    public Task<bool> HasEventMarkerAsync(string service, int? artifactId, string marker, CancellationToken ct = default)
        => Task.FromResult(Events.Any(e => e.Service == service && e.ArtifactId == artifactId && (e.Detail?.Contains(marker) ?? false)));
    public Task<ResponseDto<PaginatedResponseDto<AiExecutionEventDto>>> GetEventsAsync(string? service, string? status, int? museumId, int page, int pageSize, Guid callerId, bool isPrivileged, DateTime? from = null, DateTime? to = null, CancellationToken ct = default) => throw new NotImplementedException();
    public Task<ResponseDto<PaginatedResponseDto<OperationalIncidentDto>>> GetIncidentsAsync(string? status, string? category, int? museumId, int page, int pageSize, Guid callerId, bool isPrivileged, DateTime? from = null, DateTime? to = null, CancellationToken ct = default) => throw new NotImplementedException();
    public Task<ResponseDto<OperationalIncidentDto>> CreateIncidentAsync(CreateIncidentRequest request, Guid callerId, bool isPrivileged, CancellationToken ct = default) => throw new NotImplementedException();
    public Task<ResponseDto<OperationalIncidentDto>> UpdateIncidentStatusAsync(int id, UpdateIncidentStatusRequest request, Guid staffId, CancellationToken ct = default) => throw new NotImplementedException();
}
public class ScanScopeProxy : DispatchProxy
{
    public bool Allowed;
    protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name == "CanManageArtifactAsync"
        ? Task.FromResult(Allowed) : throw new NotSupportedException();
}
class ScanHttp : HttpMessageHandler, IHttpClientFactory
{
    public byte[] Model = "glTF-test-model"u8.ToArray(); public int Approvals;
    public int Calls; public string? Key, LastPath; public string Json = "{}"; public HttpStatusCode Status = HttpStatusCode.OK;
    public Dictionary<string, string> Fields = new();
    public HttpClient CreateClient(string name) => new(this, false);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Calls++; Key = request.Headers.GetValues("X-Service-Key").Single(); LastPath = request.RequestUri!.AbsolutePath;
        if (request.Content is MultipartFormDataContent multipart)
            foreach (var part in multipart)
                if (part.Headers.ContentDisposition?.FileName is null)
                    Fields[part.Headers.ContentDisposition!.Name!.Trim('"')] = await part.ReadAsStringAsync(ct);
        if (request.RequestUri!.AbsolutePath.EndsWith("/approve")) Approvals++;
        HttpContent content = request.RequestUri.AbsolutePath.EndsWith("/model") ? new StreamContent(new ScanNetworkStream(Model)) : new StringContent(Json, System.Text.Encoding.UTF8, "application/json");
        if (request.RequestUri.AbsolutePath.EndsWith("/model")) content.Headers.ContentLength = Model.Length;
        return new HttpResponseMessage(Status) { Content = content };
    }
}
class ScanNetworkStream(byte[] bytes) : Stream
{
    private readonly MemoryStream inner = new(bytes);
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => inner.ReadAsync(buffer, token);
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
}
public class ScanAssetProxy : DispatchProxy
{
    public byte[] Bytes = []; public bool Success = true;
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name != "UploadOrReplace3DModelAsync") throw new NotSupportedException();
        if (!((Stream)args![1]!).CanSeek) throw new Exception("GLB validation needs seekable stream");
        using var buffer = new MemoryStream(); ((Stream)args![1]!).CopyTo(buffer); Bytes = buffer.ToArray();
        return Task.FromResult(Success ? ResponseDto<Artifact3DModelResponseDto>.Success(new Artifact3DModelResponseDto())
            : ResponseDto<Artifact3DModelResponseDto>.Fail("storage unavailable", 503));
    }
}
