using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SMGS.API.Controllers;
using SMGS.Application.DTOs.Common;
using SMGS.Application.DTOs.Experience;
using SMGS.Application.Interfaces;
using SMGS.Domain.Constants;
using SMGS.Domain.Entities;
using SMGS.Infrastructure.Data;
using SMGS.Infrastructure.Services;

static class VisionChecks
{
    public static async Task Run()
    {
        void Check(bool value, string name) { if (!value) throw new Exception("Vision: " + name); }
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var scope = DispatchProxy.Create<IAccountAdminService, ScanScopeProxy>();
        var state = (ScanScopeProxy)(object)scope;
        var http = new VisionHttp();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["AiVision:BaseUrl"] = "https://vision.test", ["AiVision:ServiceKey"] = "test-server-key"
        }).Build();
        var recorder = new VisionRecognitionRecorder();
        var controller = new ArtifactVisionController(scope, db, http, config, recorder) {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        IFormFile Photo() => new FormFile(new MemoryStream([1, 2, 3]), 0, 3, "image", "photo.jpg");
        Check(await controller.Health(default) is UnauthorizedResult, "anonymous denied");
        controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()), new Claim(ClaimTypes.Role, RoleNames.MuseumStaff)], "test"));
        Check(await controller.Index(7, Photo(), default) is ObjectResult { StatusCode: 403 }, "unassigned staff denied");
        Check(await controller.Delete(7, default) is ObjectResult { StatusCode: 403 } && http.Calls == 0, "denied mutations never reach AI");
        state.Allowed = true;
        Check(await controller.Index(7, Photo(), default) is OkObjectResult, "assigned staff can index");
        Check(http.Path == "/api/v1/references?artifact_id=7" && http.Key == "test-server-key", "BE supplies internal key and artifact ID");
        http.Status = HttpStatusCode.Unauthorized;
        Check(await controller.Health(default) is ObjectResult { StatusCode: 503 }, "internal key failure is configuration error");
        http.Status = HttpStatusCode.OK;
        var active = new Museum { Id = 1, IsActive = true };
        var inactive = new Museum { Id = 2, IsActive = false };
        db.Museums.AddRange(active, inactive);
        foreach (var id in new[] { 7, 8, 9, 10 }) {
            var artifact = new Artifact { Id = id, Museum = id == 10 ? inactive : active, IsActive = id != 9 };
            var content = new ArtifactContent { Id = id, Artifact = artifact, LanguageCode = "vi" };
            db.Set<ArtifactContentVersion>().Add(new ArtifactContentVersion {
                Id = id, Content = content, Status = id == 8 ? ContentStatuses.PendingReview : ContentStatuses.Published,
                IsCurrent = true, VersionNo = 1
            });
        }
        await db.SaveChangesAsync();
        var recognition = new RecognitionService(db, null!, null!, null!, TimeProvider.System, null!);
        try
        {
            await recognition.RecordQrAsync(new ScanQrRequest("test", null, Guid.NewGuid(), "image"), Guid.NewGuid());
            throw new Exception("An image recognition must be confirmed by Vision.");
        }
        catch (ExperienceException e) when (e.StatusCode == 400) { }
        http.Json = "{\"matched\":true,\"artifactId\":\"invalid\",\"candidates\":[]}";
        Check(await controller.Recognize(Photo()) is ObjectResult { StatusCode: 502 }, "invalid Vision field type is a gateway error");
        http.Json = "{\"matched\":true,\"artifactId\":8,\"similarity\":0.99,\"candidates\":[{\"artifactId\":8,\"similarity\":0.99},{\"artifactId\":7,\"similarity\":0.8}]}";
        var result = (OkObjectResult)await controller.Recognize(Photo());
        var data = ((ResponseDto<JsonObject>)result.Value!).Data!;
        Check(http.ArtifactIds == "[7]", "only active published artifacts in active museums enter search scope");
        Check(data["matched"]!.GetValue<bool>() == false && data["artifactId"] == null, "older AI cannot return draft match");
        Check(data["candidates"]!.AsArray().Count == 1 && data["candidates"]![0]!["artifactId"]!.GetValue<int>() == 7, "private candidates filtered defensively");
        var visitor = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        Check(await controller.Recognize(Photo(), requestId: requestId) is ForbidResult, "non-visitors cannot record progress");
        controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, visitor.ToString()), new Claim(ClaimTypes.Role, RoleNames.Visitor)], "test"));
        await controller.Recognize(Photo(), requestId: requestId);
        Check(recorder.Recorded is null, "a rejected winner cannot record progress");
        http.Json = "{\"matched\":true,\"artifactId\":7,\"candidates\":[{\"artifactId\":7}]}";
        var recordedResult = (OkObjectResult)await controller.Recognize(Photo(), requestId: requestId);
        Check(recorder.Recorded == (7, requestId, visitor), "Vision records the verified winner for the signed-in visitor");
        Check(((ResponseDto<JsonObject>)recordedResult.Value!).Data!["recording"]?["visitId"]?.GetValue<int>() == 2,
            "Vision returns the recorded visit to the client");
        var calls = http.Calls;
        Check(await controller.Recognize(Photo(), museumId: 999) is OkObjectResult && http.Calls == calls, "empty museum never calls global AI index");
        Check(await controller.Recognize(Photo(), topK: 11) is ObjectResult { StatusCode: 422 }, "invalid top K denied");
        Check(typeof(ArtifactVisionController).GetCustomAttribute<AuthorizeAttribute>() != null, "all routes require authentication");
        foreach (var name in new[] { "Index", "Delete" })
            Check(typeof(ArtifactVisionController).GetMethod(name)!.GetCustomAttribute<AuthorizeAttribute>()!.Roles == RoleNames.Admin + "," + RoleNames.MuseumStaff, "reference mutations restricted to staff");
        Console.WriteLine("PASS: Vision JWT gateway, staff assignment, internal key handling, published catalog scope and private result filtering.");
    }
}

class VisionRecognitionRecorder : IRecognitionService
{
    public (int, Guid, Guid)? Recorded { get; private set; }

    public Task<ScanResult> RecordImageAsync(int artifactId, Guid requestId, Guid user)
    {
        Recorded = (artifactId, requestId, user);
        return Task.FromResult(new ScanResult(1, artifactId, 2, DateTime.UtcNow));
    }

    public Task<ScanResult> RecordQrAsync(ScanQrRequest request, Guid user) => throw new NotSupportedException();
    public Task<ArtifactCollectionDto> GetCollectionAsync(Guid user, int? museumId, int page, int pageSize) => throw new NotSupportedException();
    public Task<IReadOnlyList<RecognitionHistory>> GetHistoryAsync(Guid user, int page, int pageSize) => throw new NotSupportedException();
}

class VisionHttp : HttpMessageHandler, IHttpClientFactory
{
    public int Calls; public string? Key, Path, ArtifactIds;
    public HttpStatusCode Status = HttpStatusCode.OK; public string Json = "{}";
    public HttpClient CreateClient(string name) => new(this, false);
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Calls++; Key = request.Headers.GetValues("X-Service-Key").Single(); Path = request.RequestUri!.PathAndQuery;
        if (request.Content is MultipartFormDataContent form)
            foreach (var part in form)
                if (part.Headers.ContentDisposition?.Name?.Trim('"') == "artifact_ids") ArtifactIds = await part.ReadAsStringAsync(ct);
        return new HttpResponseMessage(Status) { Content = new StringContent(Json, System.Text.Encoding.UTF8, "application/json") };
    }
}
