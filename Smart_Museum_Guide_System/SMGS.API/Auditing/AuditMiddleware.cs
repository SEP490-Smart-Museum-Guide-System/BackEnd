using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using SMGS.Application.DTOs.Auth.Response;
using SMGS.Domain.Entities;
using SMGS.Infrastructure.Data;

namespace SMGS.API.Auditing;

public class AuditMiddleware(RequestDelegate next, IServiceScopeFactory scopes, ILogger<AuditMiddleware> logger)
{
    internal static readonly object EventKey = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] TargetKeys = ["id", "artifactId", "museumId", "buildingId", "floorId", "galleryId",
        "versionId", "tourId", "assignmentId", "orderId", "attemptId", "mediaId", "topicId", "jobId"];

    public async Task InvokeAsync(HttpContext context)
    {
        var endpoint = context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>();
        var category = endpoint == null ? null : Category(endpoint, context.Request.RouteValues);
        var method = context.Request.Method;
        if (category == null || method is not ("POST" or "PUT" or "PATCH" or "DELETE") ||
            (category != "security" && context.User.Identity?.IsAuthenticated != true))
        {
            await next(context);
            return;
        }

        var user = context.User;
        var email = user.FindFirstValue(ClaimTypes.Email);
        var name = user.FindFirstValue("fullName") ?? user.Identity?.Name;
        var entry = new AuditEvent
        {
            ActorId = Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null,
            Actor = ActorLabel(name, email),
            Roles = string.Join(", ", user.FindAll(ClaimTypes.Role).Select(x => x.Value)),
            Category = category,
            Action = Action(endpoint!.ActionName, method),
            Operation = $"{endpoint.ControllerName}.{endpoint.ActionName}",
            Target = string.Join(" · ", TargetKeys.Where(context.Request.RouteValues.ContainsKey)
                .Select(key => $"{key}={context.Request.RouteValues[key]}"))
        };
        context.Items[EventKey] = entry;

        var before = await ReadSnapshot(endpoint, context, entry);
        var threw = false;
        try { await next(context); }
        catch
        {
            threw = true;
            throw;
        }
        finally
        {
            entry.OccurredAt = DateTime.UtcNow;
            entry.StatusCode = threw ? 500 : context.Response.StatusCode;
            entry.Outcome = entry.StatusCode switch
            {
                >= 200 and < 300 => "success",
                401 when category == "security" => "failed",
                401 or 403 => "denied",
                _ => "failed"
            };
            var login = category == "security" ? context.RequestServices.GetService<LoginAuditIdentity>() : null;
            if (login?.UserId != null)
            {
                entry.ActorId = login.UserId;
                entry.Actor = ActorLabel(login.FullName, login.Email);
                entry.Roles = string.Join(", ", login.Roles);
            }
            if (category != "security" || login?.UserId != null)
            {
                if (entry.Outcome == "success")
                {
                    var after = await ReadSnapshot(endpoint, context, entry);
                    if (before != after) (entry.Before, entry.After) = (before, after);
                }
                if (endpoint.ControllerName == "Artifacts" && (entry.After ?? before) is { } snapshot)
                {
                    using var artifact = JsonDocument.Parse(snapshot);
                    if (artifact.RootElement.GetProperty("code").GetString() is { Length: > 0 } code)
                        entry.Target = $"{entry.Target} · {code}";
                }
                await Save(entry);
            }
        }
    }

    internal static string ActorLabel(string? name, string? email) =>
        string.IsNullOrWhiteSpace(name) ? email ?? "" :
        string.IsNullOrWhiteSpace(email) ? name : $"{name} · {email}";

    private async Task<string?> ReadSnapshot(ControllerActionDescriptor endpoint, HttpContext context, AuditEvent entry)
    {
        if (endpoint.ControllerName is not ("Artifacts" or "VisitorHome" or "Accounts" or "Museums" or "MuseumForms" or "ArtifactContents")) return null;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var routeId = context.Request.RouteValues["id"]?.ToString() ?? entry.Target;
            var token = context.RequestAborted;
            object? value = endpoint.ControllerName switch
            {
                "Artifacts" when int.TryParse(routeId, out var artifactId) => await db.Artifacts.AsNoTracking()
                    .Where(x => x.Id == artifactId).Select(x => new { x.Code, x.Name, x.AccessLevel, x.IsActive, x.GalleryId })
                    .SingleOrDefaultAsync(token),
                "VisitorHome" => await db.Set<VisitorHome>().AsNoTracking()
                    .Where(x => x.Id == 1).Select(x => new { x.Title, x.TitleEn, x.Revision }).SingleOrDefaultAsync(token),
                "Museums" or "MuseumForms" when int.TryParse(routeId, out var museumId) => await db.Museums.AsNoTracking()
                    .Where(x => x.Id == museumId).Select(x => new { x.Name, x.IsActive, x.CityCode })
                    .SingleOrDefaultAsync(token),
                "ArtifactContents" when int.TryParse(routeId, out var versionId) => await db.ArtifactContentVersions.AsNoTracking()
                    .Where(x => x.Id == versionId)
                    .Select(x => new { x.Content.ArtifactId, x.Content.LanguageCode, x.VersionNo, x.Status, x.IsCurrent })
                    .SingleOrDefaultAsync(token),
                "Accounts" when Guid.TryParse(routeId, out var userId) && endpoint.ActionName == "SetStatus" =>
                    await db.Users.AsNoTracking().Where(x => x.Id == userId)
                        .Select(x => new { x.IsActive }).SingleOrDefaultAsync(token),
                _ => null
            };
            return value == null ? null : JsonSerializer.Serialize(value, Json);
        }
        catch (Exception error)
        {
            logger.LogWarning(error, "Could not read audit details for {Operation}", entry.Operation);
            return null;
        }
    }

    private async Task Save(AuditEvent entry)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.AuditEvents.Add(entry);
            await db.SaveChangesAsync(timeout.Token);
        }
        catch (Exception error)
        {
            logger.LogError(error, "Could not persist audit event for {Operation} ({StatusCode})", entry.Operation, entry.StatusCode);
        }
    }

    private static string? Category(ControllerActionDescriptor endpoint, RouteValueDictionary route) =>
        endpoint.ControllerName switch
        {
            "Accounts" => "accounts",
            "Auth" when endpoint.ActionName == "Login" => "security",
            "Museums" or "MuseumForms" or "MuseumImages" or "MuseumTranslations" or "IndoorMaps"
                when endpoint.ActionName != "PreviewRoute" => "museums",
            "Artifacts" or "ArtifactAssets" or "ArtifactTranslations" or "ArtifactScan" or "Topics" => "artifacts",
            "ArtifactContents" or "ArtifactContentSubmissions" or "QuestionBank" => "curation",
            "VisitorHome" or "MuseumCategories" => "homepage",
            "Tour" when endpoint.ActionName is not ("Recommend" or "SaveRoute") => "tours",
            "Commerce" when (route.ContainsKey("orderId") || route.ContainsKey("attemptId")) &&
                endpoint.AttributeRouteInfo?.Template?.EndsWith("/group-key") != true
                => "commerce",
            "Vouchers" when endpoint.AttributeRouteInfo?.Template?.Contains("/manage") == true => "commerce",
            "Feedbacks" or "Complaints" => "feedback",
            "Monitoring" => "monitoring",
            _ => null
        };

    private static string Action(string name, string method) => name switch
    {
        "Login" => "login",
        "SetStatus" or "UpdateStatus" => "status",
        "AssignRoles" or "AssignScope" or "RevokeScope" or "RevokeUserScope" or "Assign" => "assign",
        "Approve" or "ApproveVersion" => "approve",
        "Reject" or "RejectVersion" => "reject",
        "Publish" or "PublishVersion" => "publish",
        "Unpublish" => "unpublish",
        "Submit" or "SubmitManual" or "SubmitVersion" => "submit",
        "RegenerateQr" or "RegenerateQrCode" => "regenerate",
        _ when name.Contains("Cancel", StringComparison.Ordinal) => "cancel",
        _ when name.Contains("Pay", StringComparison.Ordinal) => "payment",
        _ when method == "DELETE" => "delete",
        _ when method == "POST" && (name.StartsWith("Create", StringComparison.Ordinal) || name == "Post") => "create",
        _ => "update"
    };
}
