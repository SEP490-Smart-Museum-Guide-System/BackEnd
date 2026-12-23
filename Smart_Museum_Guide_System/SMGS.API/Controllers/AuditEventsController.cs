using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SMGS.Application.DTOs.Common;
using SMGS.Domain.Constants;
using SMGS.Domain.Entities;
using SMGS.Infrastructure.Data;

namespace SMGS.API.Controllers;

[ApiController, Route("api/admin/audit-events"), Authorize(Roles = RoleNames.Admin)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class AuditEventsController(ApplicationDbContext db) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(
        CancellationToken token, string? category = null, string? action = null, string? actor = null,
        string? target = null, string? outcome = null, DateTimeOffset? from = null, DateTimeOffset? to = null,
        int page = 1, int pageSize = 25)
    {
        if (from >= to)
            return BadRequest(ResponseDto<object>.Fail("Thời gian bắt đầu phải trước thời gian kết thúc.", 400));

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var query = db.AuditEvents.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(category)) query = query.Where(x => x.Category == category);
        if (!string.IsNullOrWhiteSpace(action)) query = query.Where(x => x.Action == action);
        if (!string.IsNullOrWhiteSpace(outcome)) query = query.Where(x => x.Outcome == outcome);
        if (from is { } start) query = query.Where(x => x.OccurredAt >= start.UtcDateTime);
        if (to is { } end) query = query.Where(x => x.OccurredAt < end.UtcDateTime);
        if (!string.IsNullOrWhiteSpace(actor))
        {
            var term = actor.Trim().ToLowerInvariant();
            var actorId = Guid.TryParse(term, out var id) ? id : (Guid?)null;
            query = query.Where(x => x.Actor.ToLower().Contains(term) || (actorId != null && x.ActorId == actorId));
        }
        if (!string.IsNullOrWhiteSpace(target))
        {
            var term = target.Trim().ToLowerInvariant();
            var matchedTokens = await BuildTargetSearchTokensAsync(term, token);
            query = matchedTokens.Count == 0
                ? query.Where(x =>
                    x.Target.ToLower().Contains(term) ||
                    (x.Before != null && x.Before.ToLower().Contains(term)) ||
                    (x.After != null && x.After.ToLower().Contains(term)))
                : query.Where(x =>
                    x.Target.ToLower().Contains(term) ||
                    (x.Before != null && x.Before.ToLower().Contains(term)) ||
                    (x.After != null && x.After.ToLower().Contains(term)) ||
                    matchedTokens.Any(t => x.Target.ToLower().Contains(t)));
        }

        var total = await query.CountAsync(token);
        var offset = (long)(page - 1) * pageSize;
        var items = offset >= total ? [] : await query.OrderByDescending(x => x.OccurredAt).ThenByDescending(x => x.Id)
            .Skip((int)offset).Take(pageSize).ToListAsync(token);

        if (items.Count > 0)
            await PopulateTargetDisplayNamesAsync(items, token);

        return Ok(ResponseDto<PaginatedResponseDto<AuditEvent>>.Success(new()
        {
            Items = items, Page = page, PageSize = pageSize, TotalCount = total
        }));
    }

    private async Task<List<string>> BuildTargetSearchTokensAsync(string term, CancellationToken token)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var artifactIds = await db.Artifacts.AsNoTracking()
            .Where(a => a.Name.ToLower().Contains(term) || (a.Code != null && a.Code.ToLower().Contains(term)))
            .Select(a => a.Id).Take(25).ToListAsync(token);
        foreach (var id in artifactIds)
        {
            tokens.Add($"id={id}");
            tokens.Add($"artifactid={id}");
        }

        var tourIds = await db.Tours.AsNoTracking()
            .Where(t => t.Title.ToLower().Contains(term))
            .Select(t => t.Id).Take(25).ToListAsync(token);
        foreach (var id in tourIds)
        {
            tokens.Add($"id={id}");
            tokens.Add($"tourid={id}");
        }

        var versionIds = await (from v in db.TourVersions.AsNoTracking()
                                join t in db.Tours.AsNoTracking() on v.TourId equals t.Id
                                where v.Title.ToLower().Contains(term) || t.Title.ToLower().Contains(term)
                                select v.Id).Take(30).ToListAsync(token);
        foreach (var id in versionIds)
            tokens.Add($"versionid={id}");

        var museumIds = await db.Museums.AsNoTracking()
            .Where(m => m.Name.ToLower().Contains(term))
            .Select(m => m.Id).Take(20).ToListAsync(token);
        foreach (var id in museumIds)
        {
            tokens.Add($"id={id}");
            tokens.Add($"museumid={id}");
        }

        var userIds = await db.Users.AsNoTracking()
            .Where(u => (u.FullName != null && u.FullName.ToLower().Contains(term)) || (u.Email != null && u.Email.ToLower().Contains(term)))
            .Select(u => u.Id).Take(20).ToListAsync(token);
        foreach (var id in userIds)
            tokens.Add($"id={id}".ToLowerInvariant());

        var orderIds = await db.PurchaseOrders.AsNoTracking()
            .Where(o => o.ProductName.ToLower().Contains(term) || o.BuyerName.ToLower().Contains(term))
            .Select(o => o.Id).Take(25).ToListAsync(token);
        foreach (var id in orderIds)
            tokens.Add($"orderid={id}".ToLowerInvariant());

        return tokens.Take(60).ToList();
    }

    private static Dictionary<string, string> ParseTargetMap(string rawTarget)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(rawTarget)) return map;
        foreach (var part in rawTarget.Split('·', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq > 0 && eq < part.Length - 1)
                map[part[..eq].Trim()] = part[(eq + 1)..].Trim();
            else if (!map.ContainsKey("_bare"))
                map["_bare"] = part.Trim();
        }
        return map;
    }

    private static string? TryExtractSnapshotName(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var prop in new[] { "name", "title", "fullName", "productName", "subject", "email" })
            {
                if (doc.RootElement.TryGetProperty(prop, out var val) && val.ValueKind == JsonValueKind.String)
                {
                    var s = val.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(s)) return s;
                }
            }
        }
        catch { }
        return null;
    }

    private async Task PopulateTargetDisplayNamesAsync(List<AuditEvent> items, CancellationToken token)
    {
        var parsedList = items.Select(e => (Event: e, Map: ParseTargetMap(e.Target))).ToList();

        var artifactIds = new HashSet<int>();
        var museumIds = new HashSet<int>();
        var tourIds = new HashSet<int>();
        var tourVersionIds = new HashSet<int>();
        var contentVersionIds = new HashSet<int>();
        var topicIds = new HashSet<int>();
        var buildingIds = new HashSet<int>();
        var floorIds = new HashSet<int>();
        var galleryIds = new HashSet<int>();
        var mapIds = new HashSet<int>();
        var assignmentIds = new HashSet<int>();
        var questionIds = new HashSet<int>();
        var quizIds = new HashSet<int>();
        var categoryIds = new HashSet<int>();
        var complaintIds = new HashSet<int>();
        var feedbackIds = new HashSet<int>();
        var incidentIds = new HashSet<int>();
        var aiEventIds = new HashSet<long>();
        var userIds = new HashSet<Guid>();
        var orderIds = new HashSet<Guid>();

        static bool TryInt(Dictionary<string, string> m, string key, out int v)
        {
            v = 0;
            return m.TryGetValue(key, out var s) && int.TryParse(s, out v);
        }
        static bool TryLong(Dictionary<string, string> m, string key, out long v)
        {
            v = 0;
            return m.TryGetValue(key, out var s) && long.TryParse(s, out v);
        }
        static bool TryGuid(Dictionary<string, string> m, string key, out Guid v)
        {
            v = Guid.Empty;
            return m.TryGetValue(key, out var s) && Guid.TryParse(s, out v);
        }

        foreach (var (ev, map) in parsedList)
        {
            var ctrl = ev.Operation.Split('.')[0];
            var act = ev.Operation.Contains('.') ? ev.Operation.Split('.')[1] : "";

            if (TryInt(map, "artifactId", out var aId)) artifactIds.Add(aId);
            if (TryInt(map, "museumId", out var mId)) museumIds.Add(mId);
            if (TryInt(map, "tourId", out var tId)) tourIds.Add(tId);
            if (TryInt(map, "versionId", out var tvId))
            {
                if (ctrl is "ArtifactContents" or "ArtifactContentSubmissions") contentVersionIds.Add(tvId);
                else tourVersionIds.Add(tvId);
            }
            if (TryInt(map, "buildingId", out var bId)) buildingIds.Add(bId);
            if (TryInt(map, "floorId", out var fId)) floorIds.Add(fId);
            if (TryInt(map, "galleryId", out var gId)) galleryIds.Add(gId);
            if (TryInt(map, "assignmentId", out var asId)) assignmentIds.Add(asId);
            if (TryInt(map, "topicId", out var tpId)) topicIds.Add(tpId);
            if (TryGuid(map, "orderId", out var oId)) orderIds.Add(oId);

            if (TryGuid(map, "id", out var guidId) || TryGuid(map, "_bare", out guidId))
            {
                if (ctrl == "Accounts") userIds.Add(guidId);
                else if (ctrl == "Commerce") orderIds.Add(guidId);
            }
            else if (TryInt(map, "id", out var intId) || TryInt(map, "_bare", out intId))
            {
                switch (ctrl)
                {
                    case "Artifacts" or "ArtifactAssets" or "ArtifactTranslations" or "ArtifactScan":
                        artifactIds.Add(intId);
                        break;
                    case "Topics":
                        topicIds.Add(intId);
                        break;
                    case "ArtifactContents" or "ArtifactContentSubmissions":
                        contentVersionIds.Add(intId);
                        break;
                    case "QuestionBank":
                        if (act.Contains("Quiz", StringComparison.OrdinalIgnoreCase) || act == "Publish") quizIds.Add(intId);
                        else questionIds.Add(intId);
                        break;
                    case "Tour":
                        tourIds.Add(intId);
                        break;
                    case "Museums" or "MuseumForms" or "MuseumImages" or "MuseumTranslations":
                        museumIds.Add(intId);
                        break;
                    case "IndoorMaps":
                        mapIds.Add(intId);
                        break;
                    case "MuseumCategories":
                        categoryIds.Add(intId);
                        break;
                    case "Complaints":
                        complaintIds.Add(intId);
                        break;
                    case "Feedbacks":
                        feedbackIds.Add(intId);
                        break;
                    case "Monitoring":
                        if (act.Contains("Incident", StringComparison.OrdinalIgnoreCase)) incidentIds.Add(intId);
                        else aiEventIds.Add(intId);
                        break;
                }
            }
            else if (ctrl == "Monitoring" && (TryLong(map, "id", out var longId) || TryLong(map, "_bare", out longId)))
            {
                aiEventIds.Add(longId);
            }
        }

        var artifacts = artifactIds.Count == 0 ? new Dictionary<int, string>()
            : await db.Artifacts.AsNoTracking().Where(x => artifactIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.Name, token);

        var museums = museumIds.Count == 0 ? new Dictionary<int, string>()
            : await db.Museums.AsNoTracking().Where(x => museumIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.Name, token);

        var tours = tourIds.Count == 0 ? new Dictionary<int, string>()
            : await db.Tours.AsNoTracking().Where(x => tourIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.Title, token);

        var tourVersions = tourVersionIds.Count == 0 ? new Dictionary<int, string>()
            : await (from v in db.TourVersions.AsNoTracking()
                     join t in db.Tours.AsNoTracking() on v.TourId equals t.Id
                     where tourVersionIds.Contains(v.Id)
                     select new { v.Id, Label = $"{(string.IsNullOrWhiteSpace(v.Title) ? t.Title : v.Title)} (Phiên bản v{v.VersionNo})" })
                    .ToDictionaryAsync(x => x.Id, x => x.Label, token);

        var contentVersions = contentVersionIds.Count == 0 ? new Dictionary<int, string>()
            : await (from v in db.ArtifactContentVersions.AsNoTracking()
                     join c in db.ArtifactContents.AsNoTracking() on v.ArtifactContentId equals c.Id
                     join a in db.Artifacts.AsNoTracking() on c.ArtifactId equals a.Id
                     where contentVersionIds.Contains(v.Id)
                     select new { v.Id, Label = $"{a.Name} · {(c.LanguageCode == "en" ? "Tiếng Anh" : "Tiếng Việt")} (v{v.VersionNo})" })
                    .ToDictionaryAsync(x => x.Id, x => x.Label, token);

        var topics = topicIds.Count == 0 ? new Dictionary<int, string>()
            : await db.Topics.AsNoTracking().Where(x => topicIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.Name, token);

        var buildings = buildingIds.Count == 0 ? new Dictionary<int, string>()
            : await db.Buildings.AsNoTracking().Where(x => buildingIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.Name, token);

        var floors = floorIds.Count == 0 ? new Dictionary<int, string>()
            : await db.Floors.AsNoTracking().Where(x => floorIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => !string.IsNullOrWhiteSpace(x.Name) ? x.Name! : $"Tầng {x.LevelNo}", token);

        var galleries = galleryIds.Count == 0 ? new Dictionary<int, string>()
            : await db.Galleries.AsNoTracking().Where(x => galleryIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.Name, token);

        var maps = mapIds.Count == 0 ? new Dictionary<int, string>()
            : await db.IndoorMaps.AsNoTracking().Where(x => mapIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.Name, token);

        var users = userIds.Count == 0 ? new Dictionary<Guid, string>()
            : await db.Users.AsNoTracking().Where(x => userIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => !string.IsNullOrWhiteSpace(x.FullName) ? $"{x.FullName} ({x.Email})" : (x.Email ?? "Tài khoản người dùng"), token);

        var assignments = assignmentIds.Count == 0 ? new Dictionary<int, string>()
            : await (from sa in db.StaffAssignments.AsNoTracking()
                     join m in db.Museums.AsNoTracking() on sa.MuseumId equals m.Id
                     where assignmentIds.Contains(sa.Id)
                     select new { sa.Id, m.Name })
                    .ToDictionaryAsync(x => x.Id, x => $"Phân công tại {x.Name}", token);

        var orders = orderIds.Count == 0 ? new Dictionary<Guid, string>()
            : await db.PurchaseOrders.AsNoTracking().Where(x => orderIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => string.IsNullOrWhiteSpace(x.BuyerName) ? x.ProductName : $"{x.ProductName} · {x.BuyerName}", token);

        var questions = questionIds.Count == 0 ? new Dictionary<int, string>()
            : await (from q in db.Set<Question>().AsNoTracking()
                     join a in db.Artifacts.AsNoTracking() on q.ArtifactId equals a.Id
                     where questionIds.Contains(q.Id)
                     select new { q.Id, Label = $"Câu hỏi trắc nghiệm · {a.Name}" })
                    .ToDictionaryAsync(x => x.Id, x => x.Label, token);

        var quizzes = quizIds.Count == 0 ? new Dictionary<int, string>()
            : await db.Set<Quiz>().AsNoTracking().Where(x => quizIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.Title, token);

        var categoriesMap = categoryIds.Count == 0 ? new Dictionary<int, string>()
            : await db.Set<MuseumCategory>().AsNoTracking().Where(x => categoryIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.Name, token);

        var complaints = complaintIds.Count == 0 ? new Dictionary<int, string>()
            : await db.Complaints.AsNoTracking().Where(x => complaintIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.Subject, token);

        var feedbacks = feedbackIds.Count == 0 ? new Dictionary<int, string>()
            : await (from f in db.VisitFeedbacks.AsNoTracking()
                     join v in db.Visits.AsNoTracking() on f.VisitId equals v.Id
                     join m in db.Museums.AsNoTracking() on v.MuseumId equals m.Id
                     where feedbackIds.Contains(f.Id)
                     select new { f.Id, Label = $"Đánh giá tham quan · {m.Name}" })
                    .ToDictionaryAsync(x => x.Id, x => x.Label, token);

        var incidents = incidentIds.Count == 0 ? new Dictionary<int, string>()
            : await db.OperationalIncidents.AsNoTracking().Where(x => incidentIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.Title, token);

        var aiEvents = aiEventIds.Count == 0 ? new Dictionary<long, string>()
            : await db.AiExecutionEvents.AsNoTracking().Where(x => aiEventIds.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => !string.IsNullOrWhiteSpace(x.Summary) ? x.Summary : "Sự kiện giám sát AI", token);

        foreach (var (ev, map) in parsedList)
        {
            ev.TargetDisplayName = ResolveSingleDisplayName(
                ev, map, artifacts, museums, tours, tourVersions, contentVersions, topics,
                buildings, floors, galleries, maps, users, assignments, orders,
                questions, quizzes, categoriesMap, complaints, feedbacks, incidents, aiEvents);
        }
    }

    private static string ResolveSingleDisplayName(
        AuditEvent ev,
        Dictionary<string, string> map,
        Dictionary<int, string> artifacts,
        Dictionary<int, string> museums,
        Dictionary<int, string> tours,
        Dictionary<int, string> tourVersions,
        Dictionary<int, string> contentVersions,
        Dictionary<int, string> topics,
        Dictionary<int, string> buildings,
        Dictionary<int, string> floors,
        Dictionary<int, string> galleries,
        Dictionary<int, string> maps,
        Dictionary<Guid, string> users,
        Dictionary<int, string> assignments,
        Dictionary<Guid, string> orders,
        Dictionary<int, string> questions,
        Dictionary<int, string> quizzes,
        Dictionary<int, string> categoriesMap,
        Dictionary<int, string> complaints,
        Dictionary<int, string> feedbacks,
        Dictionary<int, string> incidents,
        Dictionary<long, string> aiEvents)
    {
        if (ev.Category == "security") return "Phiên đăng nhập hệ thống";
        if (ev.Operation.StartsWith("VisitorHome.", StringComparison.Ordinal)) return "Trang chủ khách tham quan";

        var ctrl = ev.Operation.Split('.')[0];
        var act = ev.Operation.Contains('.') ? ev.Operation.Split('.')[1] : "";

        if (map.TryGetValue("versionId", out var vStr) && int.TryParse(vStr, out var vId))
        {
            if (contentVersions.TryGetValue(vId, out var cvLabel)) return cvLabel;
            if (tourVersions.TryGetValue(vId, out var tvLabel)) return tvLabel;
        }
        if (map.TryGetValue("orderId", out var oStr) && Guid.TryParse(oStr, out var oId) && orders.TryGetValue(oId, out var orderLabel))
            return orderLabel;
        if (map.TryGetValue("tourId", out var tStr) && int.TryParse(tStr, out var tId) && tours.TryGetValue(tId, out var tourLabel))
            return tourLabel;
        if (map.TryGetValue("artifactId", out var aStr) && int.TryParse(aStr, out var aId) && artifacts.TryGetValue(aId, out var artLabel))
            return artLabel;
        if (map.TryGetValue("galleryId", out var gStr) && int.TryParse(gStr, out var gId) && galleries.TryGetValue(gId, out var galLabel))
            return galLabel;
        if (map.TryGetValue("floorId", out var fStr) && int.TryParse(fStr, out var fId) && floors.TryGetValue(fId, out var flrLabel))
            return flrLabel;
        if (map.TryGetValue("buildingId", out var bStr) && int.TryParse(bStr, out var bId) && buildings.TryGetValue(bId, out var bldLabel))
            return bldLabel;
        if (map.TryGetValue("topicId", out var tpStr) && int.TryParse(tpStr, out var tpId) && topics.TryGetValue(tpId, out var tpLabel))
            return tpLabel;

        if ((map.TryGetValue("id", out var guidStr) || map.TryGetValue("_bare", out guidStr)) && Guid.TryParse(guidStr, out var gVal))
        {
            if (users.TryGetValue(gVal, out var uLabel))
            {
                if (map.TryGetValue("assignmentId", out var asStr) && int.TryParse(asStr, out var asId) && assignments.TryGetValue(asId, out var asLabel))
                    return $"{uLabel} · {asLabel}";
                return uLabel;
            }
            if (orders.TryGetValue(gVal, out var ordLabel)) return ordLabel;
        }

        if (map.TryGetValue("assignmentId", out var assignOnlyStr) && int.TryParse(assignOnlyStr, out var assignOnlyId) && assignments.TryGetValue(assignOnlyId, out var assignOnlyLabel))
            return assignOnlyLabel;

        if ((map.TryGetValue("id", out var idStr) || map.TryGetValue("_bare", out idStr)) && int.TryParse(idStr, out var intId))
        {
            var resolved = ctrl switch
            {
                "Artifacts" or "ArtifactAssets" or "ArtifactTranslations" or "ArtifactScan" => artifacts.GetValueOrDefault(intId),
                "Topics" => topics.GetValueOrDefault(intId),
                "ArtifactContents" or "ArtifactContentSubmissions" => contentVersions.GetValueOrDefault(intId),
                "QuestionBank" => (act.Contains("Quiz", StringComparison.OrdinalIgnoreCase) || act == "Publish")
                    ? quizzes.GetValueOrDefault(intId)
                    : questions.GetValueOrDefault(intId),
                "Tour" => tours.GetValueOrDefault(intId),
                "Museums" or "MuseumForms" or "MuseumImages" or "MuseumTranslations" => museums.GetValueOrDefault(intId),
                "IndoorMaps" => maps.GetValueOrDefault(intId),
                "MuseumCategories" => categoriesMap.GetValueOrDefault(intId),
                "Complaints" => complaints.GetValueOrDefault(intId),
                "Feedbacks" => feedbacks.GetValueOrDefault(intId),
                "Monitoring" when act.Contains("Incident", StringComparison.OrdinalIgnoreCase) => incidents.GetValueOrDefault(intId),
                _ => null
            };
            if (!string.IsNullOrWhiteSpace(resolved)) return resolved!;
        }

        if (ctrl == "Monitoring" && (map.TryGetValue("id", out var lStr) || map.TryGetValue("_bare", out lStr)) && long.TryParse(lStr, out var lId) && aiEvents.TryGetValue(lId, out var aiLabel))
            return aiLabel;

        if (map.TryGetValue("museumId", out var mStr) && int.TryParse(mStr, out var mId) && museums.TryGetValue(mId, out var musLabel))
            return musLabel;

        var snapName = TryExtractSnapshotName(ev.After) ?? TryExtractSnapshotName(ev.Before);
        if (!string.IsNullOrWhiteSpace(snapName)) return snapName!;

        return ctrl switch
        {
            "Tour" => map.ContainsKey("versionId") ? "Phiên bản tuyến tham quan" : "Tuyến tham quan",
            "Artifacts" or "ArtifactAssets" or "ArtifactTranslations" or "ArtifactScan" => "Hiện vật bảo tàng",
            "ArtifactContents" or "ArtifactContentSubmissions" => "Nội dung thuyết minh hiện vật",
            "QuestionBank" => "Câu hỏi & bộ trắc nghiệm",
            "Topics" => "Chủ đề hiện vật",
            "Accounts" => "Tài khoản người dùng",
            "Museums" or "MuseumForms" or "MuseumImages" or "MuseumTranslations" => "Thông tin bảo tàng",
            "IndoorMaps" => "Không gian & bản đồ bảo tàng",
            "Commerce" => "Đơn giao dịch dịch vụ",
            "Vouchers" => "Voucher ưu đãi",
            "Complaints" => "Yêu cầu hỗ trợ / khiếu nại",
            "Feedbacks" => "Đánh giá của khách tham quan",
            "Monitoring" => "Sự kiện vận hành & AI",
            "MuseumCategories" => "Danh mục bảo tàng",
            _ => "Bản ghi hệ thống"
        };
    }
}
