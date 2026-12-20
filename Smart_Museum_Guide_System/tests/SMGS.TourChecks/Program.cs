using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Npgsql;
using SMGS.API.Controllers;
using SMGS.Application.DTOs.Experience;
using SMGS.Application.DTOs.Visit;
using SMGS.Domain.Constants;
using SMGS.Domain.Entities;
using SMGS.Infrastructure.Data;
using SMGS.Infrastructure.Identity;
using SMGS.Infrastructure.Services;

static void Check(bool ok, string message)
{
    if (!ok)
    {
        throw new Exception("FAIL: " + message);
    }
}

static void CheckThrows<TException>(Action action, string message) where TException : Exception
{
    try
    {
        action();
        throw new Exception("FAIL (no exception): " + message);
    }
    catch (TException)
    {
    }
}

static async Task Reject(Func<Task> action, int expectedStatus, string message)
{
    try
    {
        await action();
        throw new Exception($"FAIL ({message}): Expected HTTP {expectedStatus} but succeeded.");
    }
    catch (ExperienceException e)
    {
        Check(e.StatusCode == expectedStatus, $"{message} (got {e.StatusCode}, expected {expectedStatus}: {e.Message})");
    }
}

// =============================================================================
// 1. KIỂM THỬ PHÂN QUYỀN CONTROLLER & STATE MACHINE / THUẬT TOÁN GỢI Ý (IN-MEMORY)
//    Chạy mặc định trong CI không cần kết nối DB ngoài.
// =============================================================================

// TC-015 (phần RBAC trên Controller):
// Chỉ Curator/Admin mới được Approve hoặc Reject; chỉ Staff/Admin mới được tạo/sửa/gửi duyệt.
var approveAttr = typeof(TourController).GetMethod(nameof(TourController.ApproveVersion))!.GetCustomAttribute<AuthorizeAttribute>()!;
var rejectAttr = typeof(TourController).GetMethod(nameof(TourController.RejectVersion))!.GetCustomAttribute<AuthorizeAttribute>()!;
var submitAttr = typeof(TourController).GetMethod(nameof(TourController.SubmitVersion))!.GetCustomAttribute<AuthorizeAttribute>()!;
var createDraftAttr = typeof(TourController).GetMethod(nameof(TourController.CreateVersionDraft))!.GetCustomAttribute<AuthorizeAttribute>()!;
var updateDraftAttr = typeof(TourController).GetMethod(nameof(TourController.UpdateVersionDraft))!.GetCustomAttribute<AuthorizeAttribute>()!;
var reviewQueueAttr = typeof(TourController).GetMethod(nameof(TourController.ReviewQueue))!.GetCustomAttribute<AuthorizeAttribute>()!;
var statusSummaryAttr = typeof(TourController).GetMethod(nameof(TourController.StatusSummary))!.GetCustomAttribute<AuthorizeAttribute>()!;
var versionDetailAttr = typeof(TourController).GetMethod(nameof(TourController.GetVersionDetail))!.GetCustomAttribute<AuthorizeAttribute>()!;
var cloneDraftAttr = typeof(TourController).GetMethod(nameof(TourController.CloneVersionToDraft))!.GetCustomAttribute<AuthorizeAttribute>()!;
var compareAttr = typeof(TourController).GetMethod(nameof(TourController.CompareVersions))!.GetCustomAttribute<AuthorizeAttribute>()!;
var saveRouteAttr = typeof(TourController).GetMethod(nameof(TourController.SaveRoute))!.GetCustomAttribute<AuthorizeAttribute>()!;
var deleteTourAttr = typeof(TourController).GetMethod(nameof(TourController.Delete))!.GetCustomAttribute<AuthorizeAttribute>()!;
var deleteDraftAttr = typeof(TourController).GetMethod(nameof(TourController.DeleteVersionDraft))!.GetCustomAttribute<AuthorizeAttribute>()!;
var withdrawAttr = typeof(TourController).GetMethod(nameof(TourController.WithdrawVersion))!.GetCustomAttribute<AuthorizeAttribute>()!;
var opStatusAttr = typeof(TourController).GetMethod(nameof(TourController.UpdateOperationalStatus))!.GetCustomAttribute<AuthorizeAttribute>()!;
var impactAttr = typeof(TourController).GetMethod(nameof(TourController.ArtifactImpact))!.GetCustomAttribute<AuthorizeAttribute>()!;
var abandonVisitAttr = typeof(VisitProgressController).GetCustomAttribute<AuthorizeAttribute>()!;

Check(approveAttr.Roles == RoleNames.Admin + "," + RoleNames.Curator, "TC-015: ApproveVersion requires Curator or Admin role");
Check(rejectAttr.Roles == RoleNames.Admin + "," + RoleNames.Curator, "TC-015: RejectVersion requires Curator or Admin role");
Check(withdrawAttr.Roles == RoleNames.Admin + "," + RoleNames.Curator, "TC-036: WithdrawVersion requires Curator or Admin role");
Check(opStatusAttr.Roles == RoleNames.Admin + "," + RoleNames.MuseumStaff + "," + RoleNames.Curator, "TC-038: UpdateOperationalStatus requires Admin, MuseumStaff or Curator role");
Check(impactAttr.Roles == RoleNames.Admin + "," + RoleNames.MuseumStaff + "," + RoleNames.Curator, "TC-034: ArtifactImpact requires Admin, MuseumStaff or Curator role");
Check(submitAttr.Roles == RoleNames.Admin + "," + RoleNames.MuseumStaff, "TC-015: SubmitVersion requires MuseumStaff or Admin role");
Check(createDraftAttr.Roles == RoleNames.Admin + "," + RoleNames.MuseumStaff, "TC-015: CreateVersionDraft requires MuseumStaff or Admin role");
Check(updateDraftAttr.Roles == RoleNames.Admin + "," + RoleNames.MuseumStaff, "TC-015: UpdateVersionDraft requires MuseumStaff or Admin role");
Check(reviewQueueAttr.Roles == RoleNames.Admin + "," + RoleNames.MuseumStaff + "," + RoleNames.Curator, "TC-015: ReviewQueue requires Admin, MuseumStaff or Curator role");
Check(statusSummaryAttr.Roles == RoleNames.Admin + "," + RoleNames.MuseumStaff + "," + RoleNames.Curator, "TC-015: StatusSummary requires Admin, MuseumStaff or Curator role");
Check(versionDetailAttr.Roles == RoleNames.Admin + "," + RoleNames.MuseumStaff + "," + RoleNames.Curator, "TC-015: GetVersionDetail requires Admin, MuseumStaff or Curator role");
Check(cloneDraftAttr.Roles == RoleNames.Admin + "," + RoleNames.MuseumStaff, "TC-015: CloneVersionToDraft requires MuseumStaff or Admin role");
Check(compareAttr.Roles == RoleNames.Admin + "," + RoleNames.MuseumStaff + "," + RoleNames.Curator, "TC-015: CompareVersions requires Admin, MuseumStaff or Curator role");
Check(saveRouteAttr.Roles == RoleNames.Visitor, "TC-019: SaveRoute requires Visitor role");
Check(deleteTourAttr.Roles == RoleNames.Admin + "," + RoleNames.MuseumStaff + "," + RoleNames.Curator, "TC-NEW-01: DeleteTour allows Admin, MuseumStaff or Curator at controller level before service checks approved status");
Check(deleteDraftAttr.Roles == RoleNames.Admin + "," + RoleNames.MuseumStaff, "TC-NEW-02: DeleteVersionDraft requires MuseumStaff or Admin role");
Check(abandonVisitAttr.Roles == RoleNames.Visitor, "TC-NEW-03: VisitProgressController (including Abandon) requires Visitor role");

// TC-024: Chuyển trạng thái hợp lệ Draft -> Submitted -> Approved và Draft -> Submitted -> Rejected.
var staffUser = Guid.NewGuid();
var curatorUser = Guid.NewGuid();
var t0 = new DateTime(2026, 11, 10, 8, 0, 0, DateTimeKind.Utc);
var tPublic = t0.AddHours(2);

var vApprove = new TourVersion
{
    TourId = 1,
    VersionNo = 1,
    Title = "Gốm sứ Việt Nam",
    Description = "Bản v1",
    EstimatedMinutes = 45,
    CreatedBy = staffUser,
    CreatedAt = t0
};
Check(vApprove.Status == TourVersionStatuses.Draft, "TC-024: Initial status is draft");
vApprove.Submit(staffUser, t0.AddMinutes(5));
Check(vApprove.Status == TourVersionStatuses.Submitted && vApprove.SubmittedBy == staffUser, "TC-024: Draft -> Submitted records staff & timestamp");
vApprove.Approve(curatorUser, tPublic, "Nội dung chuẩn xác", t0.AddMinutes(10));
Check(
    vApprove.Status == TourVersionStatuses.Approved &&
    vApprove.ReviewedBy == curatorUser &&
    vApprove.PublicAt == tPublic &&
    vApprove.ReviewNote == "Nội dung chuẩn xác",
    "TC-024: Submitted -> Approved records curator, PublicAt and note");

var vReject = new TourVersion
{
    TourId = 1,
    VersionNo = 2,
    Title = "Bản lỗi",
    Description = "Mô tả",
    EstimatedMinutes = 30,
    CreatedBy = staffUser,
    CreatedAt = t0
};
vReject.Submit(staffUser, t0.AddMinutes(5));
vReject.Reject(curatorUser, "Thiếu thông tin niên đại", t0.AddMinutes(10));
Check(
    vReject.Status == TourVersionStatuses.Rejected &&
    vReject.PublicAt is null &&
    vReject.ReviewNote == "Thiếu thông tin niên đại",
    "TC-024: Submitted -> Rejected clears PublicAt and saves note");

// TC-025: Mọi chuyển trạng thái sai quy trình hoặc tự duyệt đều bị chặn.
var vInvalid = new TourVersion { TourId = 1, VersionNo = 3, CreatedBy = staffUser };
CheckThrows<InvalidOperationException>(
    () => vInvalid.Approve(curatorUser, t0, null, t0),
    "TC-025: Cannot approve a Draft version directly");
CheckThrows<InvalidOperationException>(
    () => vInvalid.Reject(curatorUser, "Lý do", t0),
    "TC-025: Cannot reject a Draft version directly");

vInvalid.Submit(staffUser, t0);
CheckThrows<InvalidOperationException>(
    () => vInvalid.Submit(staffUser, t0),
    "TC-025: Cannot submit an already Submitted version");
CheckThrows<InvalidOperationException>(
    () => vInvalid.Approve(staffUser, t0, null, t0),
    "TC-015/TC-025: Submitter cannot self-approve their own TourVersion");
CheckThrows<ArgumentException>(
    () => vInvalid.Reject(curatorUser, "   ", t0),
    "TC-025: Rejecting without a reason note is forbidden");
CheckThrows<InvalidOperationException>(
    () => vApprove.Submit(staffUser, t0),
    "TC-025: Cannot re-submit an Approved version");
CheckThrows<InvalidOperationException>(
    () => vReject.Approve(curatorUser, t0, null, t0),
    "TC-025: Cannot approve a Rejected version");

// TC-016 & TC-026: Kiểm tra hiển thị theo PublicAt và trạng thái Rejected/Draft/Submitted.
Check(!vApprove.IsPublicAt(tPublic.AddSeconds(-1)), "TC-016/TC-026: Future Approved version (before PublicAt) is invisible");
Check(vApprove.IsPublicAt(tPublic), "TC-014/TC-026: Approved version becomes public at exact PublicAt");
Check(vApprove.IsPublicAt(tPublic.AddMinutes(30)), "TC-014/TC-026: Approved version remains public after PublicAt");
Check(!vReject.IsPublicAt(tPublic.AddDays(1)), "TC-016: Rejected version is never public");
Check(!vInvalid.IsPublicAt(tPublic.AddDays(1)), "TC-016: Submitted (unapproved) version is never public");

// TC-017: Gợi ý tour theo sở thích (TopicIds) và thời gian có sẵn (AvailableMinutes).
var topicNames = new Dictionary<int, string>
{
    [1] = "Gốm sứ",
    [2] = "Triều Nguyễn",
    [3] = "Chiến tranh"
};

var candidates = new List<TourRecommender.CandidateTour>
{
    new(
        TourId: 10,
        TourVersionId: 101,
        VersionNo: 1,
        Title: "Tinh hoa Gốm sứ & Cung đình",
        Description: "Khám phá gốm sứ và cổ vật Triều Nguyễn",
        EstimatedMinutes: 50,
        ArtifactIds: [1, 2, 3],
        TopicIds: [1, 2],
        TopicNames: topicNames,
        AlreadyCompletedByVisitor: false,
        CompletedVisitCount: 5),
    new(
        TourId: 20,
        TourVersionId: 201,
        VersionNo: 1,
        Title: "Chuyên đề Gốm cổ chuyên sâu",
        Description: "Hành trình dài 90 phút",
        EstimatedMinutes: 90,
        ArtifactIds: [1, 4, 5, 6],
        TopicIds: [1],
        TopicNames: topicNames,
        AlreadyCompletedByVisitor: false,
        CompletedVisitCount: 10),
    new(
        TourId: 30,
        TourVersionId: 301,
        VersionNo: 1,
        Title: "Lịch sử kháng chiến",
        Description: "Hiện vật thời kỳ chiến tranh",
        EstimatedMinutes: 30,
        ArtifactIds: [7, 8],
        TopicIds: [3],
        TopicNames: topicNames,
        AlreadyCompletedByVisitor: false,
        CompletedVisitCount: 20)
};

// Khách thích Gốm sứ (1) + Triều Nguyễn (2), có 60 phút -> Tour 20 (90p) bị loại, Tour 10 khớp 2/2 chủ đề đứng đầu.
var rec1 = TourRecommender.Recommend(candidates, [1, 2], availableMinutes: 60);
Check(rec1.FallbackCode is null && rec1.Recommendations.Count == 1, "TC-017: Only matching tours within time budget are returned");
Check(rec1.Recommendations[0].TourVersionId == 101 && rec1.Recommendations[0].InterestScore == 1.0, "TC-017: Tour matching both topics ranks #1 with InterestScore = 1.0");
Check(rec1.Recommendations[0].Explanation.Contains("Gốm sứ") && rec1.Recommendations[0].Explanation.Contains("50/60"), "TC-017: Recommendation includes human-readable explanation");

// Khi khách có 120 phút và chỉ thích Gốm sứ (1): cả Tour 10 và Tour 20 đều khớp, nhưng Tour 20 khớp 1/1 chủ đề thuần túy (Jaccard 1.0 > 0.5) nên lên #1.
var rec2 = TourRecommender.Recommend(candidates, [1], availableMinutes: 120);
Check(rec2.Recommendations.Count == 2 && rec2.Recommendations[0].TourVersionId == 201, "TC-017: Changing available minutes and interests changes the selected top route");

// TC-018: Kiểm tra cả 3 trường hợp Fallback có mã lý do và giải thích rõ ràng.
var fbEmpty = TourRecommender.Recommend([], [1], availableMinutes: 60);
Check(fbEmpty.FallbackCode == TourRecommender.FallbackNoPublicTour && !string.IsNullOrWhiteSpace(fbEmpty.FallbackExplanation), "TC-018: NO_PUBLIC_TOUR fallback when museum has no public tours");

var fbShort = TourRecommender.Recommend(candidates, [1, 2], availableMinutes: 15);
Check(
    fbShort.FallbackCode == TourRecommender.FallbackTimeTooShort &&
    fbShort.FallbackSuggestion?.TourVersionId == 301 &&
    fbShort.FallbackExplanation!.Contains("15 phút"),
    "TC-018: TIME_TOO_SHORT fallback suggests the shortest available tour and explains extra minutes needed");

var fbNoMatch = TourRecommender.Recommend(candidates, [999], availableMinutes: 60);
Check(
    fbNoMatch.FallbackCode == TourRecommender.FallbackNoInterestMatch &&
    fbNoMatch.FallbackSuggestion?.TourVersionId == 301 &&
    !string.IsNullOrWhiteSpace(fbNoMatch.FallbackExplanation),
    "TC-018: NO_INTEREST_MATCH fallback suggests the most popular fitting tour with explanation");

// TC-036 (Unit): Kiểm chứng Domain TourVersion.Withdraw() yêu cầu trạng thái Approved và lý do bắt buộc.
{
    var sampleVer = new TourVersion { Id = 900, TourId = 90, VersionNo = 2, Title = "Sample", Status = TourVersionStatuses.Draft, CreatedBy = Guid.NewGuid() };
    var threwDraft = false;
    try { sampleVer.Withdraw(Guid.NewGuid(), "Lỗi sai", DateTime.UtcNow); } catch (InvalidOperationException) { threwDraft = true; }
    Check(threwDraft, "TC-036: Cannot withdraw a draft version");

    sampleVer.Submit(sampleVer.CreatedBy, DateTime.UtcNow);
    var cur = Guid.NewGuid();
    sampleVer.Approve(cur, DateTime.UtcNow, null, DateTime.UtcNow);
    var threwBlank = false;
    try { sampleVer.Withdraw(cur, "   ", DateTime.UtcNow); } catch (ArgumentException) { threwBlank = true; }
    Check(threwBlank, "TC-036: Withdraw requires non-empty reason");

    sampleVer.Withdraw(cur, "Sai thông tin lịch sử nghiêm trọng", DateTime.UtcNow);
    Check(sampleVer.Status == TourVersionStatuses.Withdrawn && !sampleVer.IsPublicAt(DateTime.UtcNow) && sampleVer.WithdrawReason == "Sai thông tin lịch sử nghiêm trọng",
        "TC-036: Approved version transitions to Withdrawn and is no longer public");
}

// TC-028 (Unit/InMemory): Kiểm chứng quy tắc tự động hủy lượt tham quan bỏ dở theo chu kỳ 1 ngày (24h / hết hạn MuseumPass).
{
    var memOpts = new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase("smgs_stale_visit_unit_" + Guid.NewGuid().ToString("N"))
        .Options;
    await using var memDb = new ApplicationDbContext(memOpts);
    var baseUtc = new DateTime(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc);
    var userFresh = Guid.NewGuid();
    var userRecentScan = Guid.NewGuid();
    var userPassExpired = Guid.NewGuid();
    var userIdle25h = Guid.NewGuid();

    memDb.CommerceProducts.Add(new CommerceProduct
    {
        Id = 1,
        MuseumId = 100,
        Name = "Gói 1 ngày",
        Kind = "digital",
        Price = 50000m,
        Currency = "VND",
        Seats = 1,
        ValidityHours = 24,
        ResourceIdsJson = "[1]",
        IsActive = true
    });

    var tz = TimeZoneInfo.FindSystemTimeZoneById(
        OperatingSystem.IsWindows() ? "SE Asia Standard Time" : "Asia/Ho_Chi_Minh");
    var todayLocal = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(baseUtc, tz));

    // User 1: vừa bắt đầu 2h trước, gói 1 ngày còn hạn -> giữ nguyên InProgress
    var orderFresh = new PurchaseOrder
    {
        Id = Guid.NewGuid(), MuseumId = 100, ProductId = 1, BuyerId = userFresh,
        ProductName = "Gói 1 ngày", ProductKind = "digital", Amount = 50000m, Currency = "VND",
        Seats = 1, ValidityHours = 24, VisitDate = todayLocal, ResourceIdsJson = "[1]",
        BuyerName = "A", BuyerDetailsJson = "{}", Status = "paid",
        CreatedAt = baseUtc.AddHours(-2), PaidAt = baseUtc.AddHours(-2), ExpiresAt = baseUtc.AddHours(22)
    };
    memDb.PurchaseOrders.Add(orderFresh);
    memDb.MuseumPasses.Add(new MuseumPass
    {
        Id = Guid.NewGuid(), OrderId = orderFresh.Id, UserId = userFresh,
        ClaimedAt = baseUtc.AddHours(-2), RevokedAt = baseUtc.AddHours(22)
    });
    var visitFresh = new Visit { Id = 1, VisitorId = userFresh, MuseumId = 100, TourId = 10, StartedAt = baseUtc.AddHours(-2), Status = VisitStatus.InProgress };

    // User 2: ở bảo tàng miễn phí, bắt đầu 25h trước nhưng vừa quét QR 1h trước -> giữ nguyên InProgress
    var visitRecentScan = new Visit { Id = 2, VisitorId = userRecentScan, MuseumId = 200, TourId = 20, StartedAt = baseUtc.AddHours(-25), Status = VisitStatus.InProgress };
    memDb.Set<VisitItem>().Add(new VisitItem { Id = 1, VisitId = 2, ArtifactId = 1, LastVisitedAt = baseUtc.AddHours(-1) });

    // User 3: mới bắt đầu 5h trước (cuối ngày hôm qua) nhưng Gói dịch vụ số 1 ngày đã hết hạn -> tự chuyển Abandoned
    var orderExpired = new PurchaseOrder
    {
        Id = Guid.NewGuid(), MuseumId = 100, ProductId = 1, BuyerId = userPassExpired,
        ProductName = "Gói 1 ngày", ProductKind = "digital", Amount = 50000m, Currency = "VND",
        Seats = 1, ValidityHours = 24, VisitDate = todayLocal.AddDays(-1), ResourceIdsJson = "[1]",
        BuyerName = "B", BuyerDetailsJson = "{}", Status = "paid",
        CreatedAt = baseUtc.AddHours(-25), PaidAt = baseUtc.AddHours(-25), ExpiresAt = baseUtc.AddHours(-1)
    };
    memDb.PurchaseOrders.Add(orderExpired);
    memDb.MuseumPasses.Add(new MuseumPass
    {
        Id = Guid.NewGuid(), OrderId = orderExpired.Id, UserId = userPassExpired,
        ClaimedAt = baseUtc.AddHours(-25), RevokedAt = baseUtc.AddHours(-1)
    });
    var visitPassExpired = new Visit { Id = 3, VisitorId = userPassExpired, MuseumId = 100, TourId = 10, StartedAt = baseUtc.AddHours(-5), Status = VisitStatus.InProgress };

    // User 4: bỏ về quá 24h không tương tác -> tự chuyển Abandoned
    var visitIdle25h = new Visit { Id = 4, VisitorId = userIdle25h, MuseumId = 200, TourId = 20, StartedAt = baseUtc.AddHours(-25), Status = VisitStatus.InProgress };

    memDb.Visits.AddRange(visitFresh, visitRecentScan, visitPassExpired, visitIdle25h);
    await memDb.SaveChangesAsync();

    var expiredTotal = await VisitProgressService.ExpireStaleVisitsAsync(memDb, baseUtc, staleTimeoutHours: 24);
    Check(expiredTotal == 2, "TC-028: Exactly the 2 stale visits (pass-expired & >24h idle) are auto-abandoned");
    Check((await memDb.Visits.FindAsync(1))!.Status == VisitStatus.InProgress, "TC-028: Active visit with valid 1-day pass stays InProgress");
    Check((await memDb.Visits.FindAsync(2))!.Status == VisitStatus.InProgress, "TC-028: Active visit with recent QR scan stays InProgress");
    Check((await memDb.Visits.FindAsync(3))!.Status == VisitStatus.Abandoned && (await memDb.Visits.FindAsync(3))!.CompletedAt == baseUtc,
        "TC-028: Guided visit whose 1-day MuseumPass expired is automatically marked Abandoned");
    Check((await memDb.Visits.FindAsync(4))!.Status == VisitStatus.Abandoned && (await memDb.Visits.FindAsync(4))!.CompletedAt == baseUtc,
        "TC-028: Forgotten visit idle > 24h is automatically marked Abandoned");
}

// TC-041..TC-044 (Unit/InMemory): Kiểm chứng các edge cases WF-02 (AI impact exact ID, pinned TourTitle, SavedRoute status, Archived 404).
{
    var memOpts = new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase("smgs_wf02_regression_" + Guid.NewGuid().ToString("N"))
        .Options;
    await using var memDb = new ApplicationDbContext(memOpts);
    var nowUtc = new DateTime(2026, 12, 20, 6, 0, 0, DateTimeKind.Utc);
    var testClock = new TestClock(new DateTimeOffset(nowUtc));
    var expOpts = Options.Create(new ExperienceOptions { ScanPoints = 3, CorrectAnswerPoints = 5 });
    var tourSvc = new TourService(memDb, testClock);
    var progSvc = new VisitProgressService(memDb, testClock, new GamificationService(memDb, testClock, expOpts));

    var staffId = Guid.NewGuid();
    var visitorId = Guid.NewGuid();
    var otherVisitorId = Guid.NewGuid();
    memDb.Users.AddRange(
        new ApplicationUser { Id = staffId, UserName = "staff", NormalizedEmail = "STAFF@TEST" },
        new ApplicationUser { Id = visitorId, UserName = "v1", NormalizedEmail = "V1@TEST" },
        new ApplicationUser { Id = otherVisitorId, UserName = "v2", NormalizedEmail = "V2@TEST" });

    var m = new Museum { Id = 50, Name = "Bảo tàng Kiểm thử", IsActive = true };
    memDb.Museums.Add(m);
    memDb.StaffAssignments.Add(new StaffAssignment { MuseumId = 50, UserId = staffId });
    memDb.Artifacts.AddRange(
        new Artifact { Id = 1, MuseumId = 50, Name = "Trống đồng", QrCode = "QR-1", IsActive = true },
        new Artifact { Id = 10, MuseumId = 50, Name = "Bình gốm", QrCode = "QR-10", IsActive = true },
        new Artifact { Id = 11, MuseumId = 50, Name = "Tượng đá bảo trì", QrCode = "QR-11", IsActive = false, UnavailableReason = "Đang bảo trì" });

    // Tour 1: v1 live (art10) + v2 future-scheduled (art1) -> GetArtifactImpactAsync(1) must include scheduled v2!
    var tourScheduled = new Tour
    {
        Id = 501, MuseumId = 50, Title = "Tuyến Hẹn Giờ", Description = "Desc",
        EstimatedMinutes = 30, Status = "published", OperationalStatus = TourOperationalStatuses.Active
    };
    var verLive = new TourVersion
    {
        Id = 5011, TourId = 501, VersionNo = 1, Title = "Tuyến Hẹn Giờ v1", Description = "v1",
        EstimatedMinutes = 30, Status = TourVersionStatuses.Approved, PublicAt = nowUtc.AddDays(-1),
        CreatedBy = staffId, CreatedAt = nowUtc.AddDays(-2),
        Items = [new TourVersionItem { ArtifactId = 10, OrderNo = 1 }]
    };
    var verFuture = new TourVersion
    {
        Id = 5012, TourId = 501, VersionNo = 2, Title = "Tuyến Hẹn Giờ v2", Description = "v2",
        EstimatedMinutes = 40, Status = TourVersionStatuses.Approved, PublicAt = nowUtc.AddDays(3),
        CreatedBy = staffId, CreatedAt = nowUtc.AddHours(-1),
        Items = [new TourVersionItem { ArtifactId = 1, OrderNo = 1 }]
    };

    // Tour 2: Paused with v1 Withdrawn (art1 + art11 inactive) & v2 Approved -> tests pinned title + SavedRoute status
    var tourPinned = new Tour
    {
        Id = 502, MuseumId = 50, Title = "Tuyến Mới v2", Description = "Desc",
        EstimatedMinutes = 35, Status = "published", OperationalStatus = TourOperationalStatuses.Paused
    };
    var verWithdrawnV1 = new TourVersion
    {
        Id = 5021, TourId = 502, VersionNo = 1, Title = "Hành trình Di sản v1", Description = "v1",
        EstimatedMinutes = 30, Status = TourVersionStatuses.Withdrawn, WithdrawReason = "Thu hồi kiểm thử",
        CreatedBy = staffId, CreatedAt = nowUtc.AddDays(-3),
        Items = [new TourVersionItem { ArtifactId = 1, OrderNo = 1 }, new TourVersionItem { ArtifactId = 11, OrderNo = 2 }]
    };
    var verNewV2 = new TourVersion
    {
        Id = 5022, TourId = 502, VersionNo = 2, Title = "Tuyến Mới v2", Description = "v2",
        EstimatedMinutes = 35, Status = TourVersionStatuses.Approved, PublicAt = nowUtc.AddHours(-2),
        CreatedBy = staffId, CreatedAt = nowUtc.AddHours(-3),
        Items = [new TourVersionItem { ArtifactId = 1, OrderNo = 1 }]
    };

    // Tour 3: Archived tour -> anonymous GetAsync must return 404
    var tourArchived = new Tour
    {
        Id = 503, MuseumId = 50, Title = "Tuyến Đã Lưu Trữ", Description = "Desc",
        EstimatedMinutes = 20, Status = "published", OperationalStatus = TourOperationalStatuses.Archived
    };
    var verArchived = new TourVersion
    {
        Id = 5031, TourId = 503, VersionNo = 1, Title = "Tuyến Đã Lưu Trữ v1", Description = "v1",
        EstimatedMinutes = 20, Status = TourVersionStatuses.Approved, PublicAt = nowUtc.AddDays(-5),
        CreatedBy = staffId, CreatedAt = nowUtc.AddDays(-6),
        Items = [new TourVersionItem { ArtifactId = 1, OrderNo = 1 }]
    };

    memDb.AddRange(tourScheduled, verLive, verFuture, tourPinned, verWithdrawnV1, verNewV2, tourArchived, verArchived);

    // Two AI personalized tours: one with stops [10, 11] (must NOT match artifactId=1!) and one with stop [1] (must match!)
    var aiNoMatch = Guid.NewGuid();
    var aiExactMatch = Guid.NewGuid();
    memDb.AddRange(
        new PersonalizedTour
        {
            Id = aiNoMatch, OwnerId = otherVisitorId, MuseumId = 50, CreatedAt = nowUtc.AddMinutes(-20),
            SnapshotJson = "{\"stops\":[{\"artifactId\":10,\"orderNo\":1},{\"artifactId\":11,\"orderNo\":2}]}"
        },
        new PersonalizedTour
        {
            Id = aiExactMatch, OwnerId = visitorId, MuseumId = 50, CreatedAt = nowUtc.AddMinutes(-15),
            SnapshotJson = "{\"stops\":[{\"artifactId\":1,\"orderNo\":1}]}"
        });

    memDb.Visits.AddRange(
        new Visit { Id = 5001, VisitorId = otherVisitorId, MuseumId = 50, PersonalizedTourId = aiNoMatch, Status = VisitStatus.InProgress, StartedAt = nowUtc.AddMinutes(-10) },
        new Visit { Id = 5002, VisitorId = visitorId, MuseumId = 50, PersonalizedTourId = aiExactMatch, Status = VisitStatus.InProgress, StartedAt = nowUtc.AddMinutes(-10) },
        new Visit { Id = 5003, VisitorId = visitorId, MuseumId = 50, TourId = 502, TourVersionId = 5021, Status = VisitStatus.InProgress, StartedAt = nowUtc.AddMinutes(-5) });

    var saved = new SavedRoute
    {
        Id = 5101, VisitorId = visitorId, MuseumId = 50, TourId = 502, TourVersionId = 5021,
        TopicIdsJson = "[]", AvailableMinutes = 45, Score = 0.9, Explanation = "Test", SavedAt = nowUtc.AddHours(-1)
    };
    memDb.Add(saved);
    await memDb.SaveChangesAsync();

    // TC-041: Exact AI JSON stop matching + both live and future-scheduled version inclusion
    var impact1 = await tourSvc.GetArtifactImpactAsync(1, staffId, false);
    Check(impact1.AffectedTourCount == 2
        && impact1.AffectedTours.Any(t => t.TourId == 501 && t.VersionNo == 2)
        && impact1.AffectedTours.Any(t => t.TourId == 502 && t.VersionNo == 2),
        $"TC-041: GetArtifactImpactAsync includes both future-scheduled (501 v2) and live (502 v2) approved versions (got {impact1.AffectedTourCount})");
    Check(impact1.ActiveVisitCount == 2,
        $"TC-041: GetArtifactImpactAsync matches exact artifactId=1 (1 AI visit + 1 pinned tour visit) without falsely matching artifactId=10/11 (got {impact1.ActiveVisitCount})");
    var impact10 = await tourSvc.GetArtifactImpactAsync(10, staffId, false);
    Check(impact10.AffectedTourCount == 1 && impact10.AffectedTours[0].TourId == 501 && impact10.AffectedTours[0].VersionNo == 1,
        $"TC-041b: GetArtifactImpactAsync still detects currently live v1 (art10) even when future-scheduled v2 removed art10 (got {impact10.AffectedTourCount})");

    // TC-042: VisitProgress returns exact pinned v1 TourTitle even after v1 withdrawn and v2 published
    var pinnedProgress = await progSvc.GetProgressAsync(visitorId, 5003);
    Check(pinnedProgress.TourVersionNo == 1 && pinnedProgress.TourTitle == "Hành trình Di sản v1",
        $"TC-042: GetProgressAsync returns pinned version title 'Hành trình Di sản v1' (got '{pinnedProgress.TourTitle}', v{pinnedProgress.TourVersionNo})");

    // TC-043: SavedRouteDto exposes VersionStatus, TourOperationalStatus, and UnavailableStopCount
    var savedList = await tourSvc.ListSavedRoutesAsync(visitorId, 50);
    Check(savedList.Count == 1
        && savedList[0].VersionStatus == TourVersionStatuses.Withdrawn
        && savedList[0].TourOperationalStatus == TourOperationalStatuses.Paused
        && savedList[0].UnavailableStopCount == 1,
        "TC-043: ListSavedRoutesAsync returns VersionStatus, TourOperationalStatus, and UnavailableStopCount");
    var savedOne = await tourSvc.GetSavedRouteAsync(visitorId, 5101);
    Check(savedOne.VersionStatus == TourVersionStatuses.Withdrawn && savedOne.UnavailableStopCount == 1,
        "TC-043: GetSavedRouteAsync returns VersionStatus and UnavailableStopCount");

    // TC-044: Anonymous GetAsync rejects Archived tour with 404
    await Reject(() => tourSvc.GetAsync(503, null, false), 404,
        "TC-044: Anonymous GetAsync returns 404 for Archived tour");
}

Console.WriteLine("WF-02 unit & authorization checks passed (TC-014..TC-018, TC-024..TC-028, TC-036, TC-041..TC-044).");

if (!args.Contains("--database"))
{
    return;
}

// =============================================================================
// 2. KIỂM THỬ TÍCH HỢP DATABASE & END-TO-END (TC-014..TC-026 đầy đủ trên PostgreSQL)
// =============================================================================

var api = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../SMGS.API"));
var config = new ConfigurationBuilder()
    .AddJsonFile(Path.Combine(api, "appsettings.json"))
    .AddJsonFile(Path.Combine(api, "appsettings.Development.json"), true)
    .AddUserSecrets("smgs-api-local-development")
    .AddEnvironmentVariables()
    .Build();

var connection = Environment.GetEnvironmentVariable("SMGS_TEST_CONNECTION")
    ?? config.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("Set SMGS_TEST_CONNECTION.");

var schema = "smgs_tour_test_" + Guid.NewGuid().ToString("N");
var cs = new NpgsqlConnectionStringBuilder(connection) { SearchPath = schema, Pooling = false, Timeout = 5 };
ApplicationDbContext Open() => new(new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(cs.ConnectionString).Options);

var clock = new TestClock(new DateTimeOffset(2026, 11, 10, 9, 0, 0, TimeSpan.Zero));
var expOptions = Options.Create(new ExperienceOptions { ScanPoints = 3, CorrectAnswerPoints = 5 });
using var cache = new MemoryCache(new MemoryCacheOptions());
using var http = new HttpClient();
var personalModel = new PersonalizedTourModel(http, Options.Create(new PersonalizedTourOptions()));

TourService Tours(ApplicationDbContext db) => new(db, clock);
VisitProgressService Progress(ApplicationDbContext db) => new(db, clock, new GamificationService(db, clock, expOptions));
RecognitionService Recognition(ApplicationDbContext db) => new(
    db,
    Progress(db),
    new DailyQuizService(db, clock, expOptions),
    new GamificationService(db, clock, expOptions),
    clock,
    new PersonalizedTourService(db, personalModel, new CommerceService(db), cache, clock));

async Task<T> Run<T>(Func<ApplicationDbContext, Task<T>> action)
{
    await using var db = Open();
    return await action(db);
}

await using var setup = Open();
var createSchemaSql = $"CREATE SCHEMA \"{schema}\"";
var dropSchemaSql = $"DROP SCHEMA \"{schema}\" CASCADE";
await setup.Database.ExecuteSqlRawAsync(createSchemaSql);

try
{
    await setup.Database.ExecuteSqlRawAsync(setup.Database.GenerateCreateScript());

    var staff = Guid.NewGuid();
    var curator = Guid.NewGuid();
    var foreignCurator = Guid.NewGuid();
    var visitorA = Guid.NewGuid();
    var visitorB = Guid.NewGuid();

    setup.Users.AddRange(new[] { staff, curator, foreignCurator, visitorA, visitorB }.Select(id =>
        new ApplicationUser { Id = id, UserName = id.ToString(), NormalizedEmail = id + "@TEST" }));

    var museum = new Museum { Name = "Bảo tàng Lịch sử TP.HCM", IsActive = true };
    var otherMuseum = new Museum { Name = "Bảo tàng Mỹ thuật", IsActive = true };
    setup.Museums.AddRange(museum, otherMuseum);
    await setup.SaveChangesAsync();

    setup.StaffAssignments.AddRange(
        new StaffAssignment { MuseumId = museum.Id, UserId = staff },
        new StaffAssignment { MuseumId = museum.Id, UserId = curator },
        new StaffAssignment { MuseumId = otherMuseum.Id, UserId = foreignCurator });

    var topicCeramics = new Topic { MuseumId = museum.Id, Name = "Gốm sứ", IsActive = true };
    var topicDynasty = new Topic { MuseumId = museum.Id, Name = "Triều Nguyễn", IsActive = true };
    var topicWar = new Topic { MuseumId = museum.Id, Name = "Chiến tranh", IsActive = true };
    setup.Topics.AddRange(topicCeramics, topicDynasty, topicWar);

    var art1 = new Artifact { MuseumId = museum.Id, Name = "Bình gốm Chu Đậu", QrCode = "QR-ART-1", AccessLevel = "free", IsActive = true };
    var art2 = new Artifact { MuseumId = museum.Id, Name = "Ấn vàng Triều Nguyễn", QrCode = "QR-ART-2", AccessLevel = "free", IsActive = true };
    var art3 = new Artifact { MuseumId = museum.Id, Name = "Đĩa ngọc Hoàng cung", QrCode = "QR-ART-3", AccessLevel = "free", IsActive = true };
    setup.Artifacts.AddRange(art1, art2, art3);
    await setup.SaveChangesAsync();

    setup.ArtifactTopics.AddRange(
        new ArtifactTopic { ArtifactId = art1.Id, TopicId = topicCeramics.Id },
        new ArtifactTopic { ArtifactId = art2.Id, TopicId = topicDynasty.Id },
        new ArtifactTopic { ArtifactId = art3.Id, TopicId = topicCeramics.Id },
        new ArtifactTopic { ArtifactId = art3.Id, TopicId = topicDynasty.Id });
    await setup.SaveChangesAsync();

    // -------------------------------------------------------------------------
    await using (var englishDb = Open())
    await using (var isolatedData = await englishDb.Database.BeginTransactionAsync())
    {
        await VisitorEnglishChecks.Run(englishDb, museum.Id, otherMuseum.Id, staff, art1, topicCeramics);
        await isolatedData.RollbackAsync();
    }

    // TC-014, TC-015, TC-016: Tạo tour -> v1 Draft -> Submit -> Curator Approve
    // -------------------------------------------------------------------------
    var createdTour = await Run(db => Tours(db).CreateAsync(
        museum.Id,
        new TourRequest("Hành trình Gốm & Cung đình v1", "Bản đầu tiên gồm 2 điểm dừng", 40, [art1.Id, art2.Id], "Ceramics tour", "Two stops"),
        staff,
        false));

    var versions = await Run(db => Tours(db).ListVersionsAsync(createdTour.Id, staff, false));
    Check(versions.Count == 1 && versions[0].VersionNo == 1 && versions[0].Status == TourVersionStatuses.Draft, "TC-014: Creating tour creates Version 1 in Draft");
    var v1Id = versions[0].Id;
    await Reject(async () => await Run(db => Tours(db).PublishAsync(createdTour.Id, createdTour.Revision, staff, false)), 409,
        "Legacy publish must not approve a draft or create reviewer metadata");

    // Khi v1 còn là Draft, khách chưa thấy được.
    await Reject(
        async () => await Run(db => Tours(db).GetPublicTourVersionAsync(createdTour.Id)),
        404,
        "TC-016: Draft version is invisible to visitors");

    // Staff gửi duyệt v1.
    var submittedV1 = await Run(db => Tours(db).SubmitVersionAsync(v1Id, staff, false));
    Check(submittedV1.Status == TourVersionStatuses.Submitted, "TC-014: Staff submits v1");

    // TC-025: Sau khi Submit, bản v1 là bất biến -> Staff cố sửa sẽ nhận 409.
    await Reject(
        async () => await Run(db => Tours(db).UpdateVersionDraftAsync(
            v1Id,
            new TourRequest("Sửa trái phép", "Mô tả", 40, [art1.Id]),
            staff,
            false)),
        409,
        "TC-025: Submitted version is immutable");

    // TC-015: Curator của bảo tàng khác không được duyệt; người gửi (staff) không được tự duyệt.
    await Reject(
        async () => await Run(db => Tours(db).ApproveVersionAsync(v1Id, new ApproveTourVersionRequest(null, null), foreignCurator, false)),
        403,
        "TC-015: Curator from another museum cannot approve");

    await Reject(
        async () => await Run(db => Tours(db).ApproveVersionAsync(v1Id, new ApproveTourVersionRequest(null, null), staff, false)),
        409,
        "TC-015: Submitter cannot self-approve");

    // Curator hợp lệ duyệt v1 với PublicAt = hiện tại.
    var approvedV1 = await Run(db => Tours(db).ApproveVersionAsync(
        v1Id,
        new ApproveTourVersionRequest(clock.Now.UtcDateTime, "Duyệt v1 công bố ngay"),
        curator,
        false));
    Check(approvedV1.Status == TourVersionStatuses.Approved && approvedV1.ReviewedBy == curator, "TC-014: Curator approves v1");

    var pubV1 = await Run(db => Tours(db).GetPublicTourVersionAsync(createdTour.Id));
    Check(pubV1.Id == v1Id && pubV1.VersionNo == 1, "TC-014: Approved v1 with PublicAt <= now is public");

    // -------------------------------------------------------------------------
    var originalCulture = System.Globalization.CultureInfo.CurrentUICulture;
    try
    {
        System.Globalization.CultureInfo.CurrentUICulture = new("en");
        var english = await Run(db => Tours(db).GetAsync(createdTour.Id, null, false));
        Check(english.Title == "Ceramics tour" && english.Description == "Two stops", "Visitor receives approved English tour");
        Check((await Run(db => Tours(db).GetPublicTourVersionAsync(createdTour.Id))).Title == english.Title, "Public tour version matches visitor detail");
        System.Globalization.CultureInfo.CurrentUICulture = new("vi");
        Check((await Run(db => Tours(db).GetAsync(createdTour.Id, null, false))).Title == "Hành trình Gốm & Cung đình v1", "Reading English preserves Vietnamese");
    }
    finally { System.Globalization.CultureInfo.CurrentUICulture = originalCulture; }

    // TC-017, TC-018, TC-019: Gợi ý lộ trình, lưu SavedRoute và mở lại
    // -------------------------------------------------------------------------
    var recResult = await Run(db => Tours(db).RecommendAsync(
        museum.Id,
        new TourRecommendRequest([topicCeramics.Id, topicDynasty.Id], AvailableMinutes: 60),
        visitorA));
    Check(recResult.Recommendations.Count == 1 && recResult.Recommendations[0].TourVersionId == v1Id, "TC-017: Recommendation returns public v1");

    var savedRoute = await Run(db => Tours(db).SaveRouteAsync(
        visitorA,
        new SaveRouteRequest(v1Id, [topicCeramics.Id], AvailableMinutes: 60)));
    Check(savedRoute.TourVersionId == v1Id && savedRoute.VersionNo == 1, "TC-019: Visitor saves recommended route");

    // -------------------------------------------------------------------------
    // TC-020, TC-021, TC-022, TC-023, TC-026:
    // Khách A bắt đầu tham quan (gắn v1) -> Staff tạo v2 (bị Reject) -> tạo v3 (hẹn giờ tương lai)
    // -> đến giờ v3 công bố -> Khách B bắt đầu (nhận v3) trong khi Khách A vẫn giữ nguyên v1!
    // -------------------------------------------------------------------------
    var visitA = await Run(db => Progress(db).StartVisitAsync(
        visitorA,
        new StartVisitRequestDto { MuseumId = museum.Id, TourId = createdTour.Id }));
    Check(visitA.TourVersionId == v1Id && visitA.TourVersionNo == 1, "TC-020: Visitor A visit pins TourVersion v1");

    // Khách A quét điểm dừng 1/2 của v1.
    await Run(db => Recognition(db).RecordQrAsync(new ScanQrRequest(art1.QrCode!, visitA.Id, Guid.NewGuid()), visitorA));

    // Staff tạo v2 rồi bị Curator từ chối (TC-016).
    var v2 = await Run(db => Tours(db).CreateVersionDraftAsync(
        createdTour.Id,
        new CreateTourVersionRequest(CopyFromVersionId: v1Id, Content: null),
        staff,
        false));
    await Run(db => Tours(db).SubmitVersionAsync(v2.Id, staff, false));
    var rejectedV2 = await Run(db => Tours(db).RejectVersionAsync(v2.Id, new RejectTourVersionRequest("Cần bổ sung Đĩa ngọc"), curator, false));
    Check(rejectedV2.Status == TourVersionStatuses.Rejected, "TC-016: v2 is rejected");
    Check((await Run(db => Tours(db).GetPublicTourVersionAsync(createdTour.Id))).Id == v1Id, "TC-016: Rejected v2 is invisible; v1 remains public");

    // Staff tạo v3 (3 điểm dừng: art1, art2, art3), Curator duyệt nhưng hẹn giờ công bố sau 2 tiếng (TC-016, TC-026).
    var v3 = await Run(db => Tours(db).CreateVersionDraftAsync(
        createdTour.Id,
        new CreateTourVersionRequest(
            CopyFromVersionId: null,
            Content: new TourRequest("Hành trình Gốm & Cung đình v3", "Bản mở rộng 3 điểm dừng", 55, [art1.Id, art2.Id, art3.Id])),
        staff,
        false));
    await Run(db => Tours(db).SubmitVersionAsync(v3.Id, staff, false));
    var futureTime = clock.Now.UtcDateTime.AddHours(2);
    await Run(db => Tours(db).ApproveVersionAsync(v3.Id, new ApproveTourVersionRequest(futureTime, "Hẹn công bố sau 2h"), curator, false));

    // Kiểm tra so sánh sự khác biệt giữa 2 phiên bản (Version Diff: v1 vs v3)
    var diffV1ToV3 = await Run(db => Tours(db).CompareVersionsAsync(createdTour.Id, v1Id, v3.Id, curator, false));
    Check(
        diffV1ToV3.FromVersionNo == 1 &&
        diffV1ToV3.ToVersionNo == 3 &&
        diffV1ToV3.EstimatedMinutesDelta == 15 &&
        diffV1ToV3.AddedStops.Count == 1 &&
        diffV1ToV3.AddedStops[0].ArtifactId == art3.Id &&
        diffV1ToV3.RemovedStops.Count == 0 &&
        diffV1ToV3.UnchangedStopCount == 2,
        "CompareVersions computes added stops, unchanged stops and time delta accurately");

    // Kiểm tra thêm trường hợp duyệt công bố NGAY LẬP TỨC (PublicAt <= now) trong lúc khách đang có Visit_Item quét dở ở v1.
    var v4 = await Run(db => Tours(db).CreateVersionDraftAsync(
        createdTour.Id,
        new CreateTourVersionRequest(
            CopyFromVersionId: null,
            Content: new TourRequest("Hành trình Gốm & Cung đình v4", "Bản mở rộng công bố ngay", 55, [art1.Id, art2.Id, art3.Id])),
        staff,
        false));
    await Run(db => Tours(db).SubmitVersionAsync(v4.Id, staff, false));

    // Trước giờ PublicAt của v3: bản công khai vẫn là v1.
    Check((await Run(db => Tours(db).GetPublicTourVersionAsync(createdTour.Id))).Id == v1Id, "TC-016/TC-026: Future v3 is invisible before PublicAt");

    // Tua đồng hồ qua thời điểm PublicAt của v3 -> v3 tự động trở thành bản công khai hiện tại!
    clock.Now = clock.Now.AddHours(3);
    var currentPublic = await Run(db => Tours(db).GetPublicTourVersionAsync(createdTour.Id));
    Check(currentPublic.Id == v3.Id && currentPublic.VersionNo == 3, "TC-026: v3 automatically becomes public once clock passes PublicAt");

    // Duyệt luôn v4 công bố ngay lập tức khi đang có visit_items của v1 -> không bị lỗi khóa ngoại!
    await Run(db => Tours(db).ApproveVersionAsync(v4.Id, new ApproveTourVersionRequest(clock.Now.UtcDateTime, "Công bố ngay v4"), curator, false));
    currentPublic = await Run(db => Tours(db).GetPublicTourVersionAsync(createdTour.Id));
    Check(currentPublic.Id == v4.Id && currentPublic.VersionNo == 4, "Immediate approval while active visits have scanned items succeeds");

    // TC-019: Mở lại SavedRoute của Khách A vẫn trả về đúng v1 (2 điểm dừng), không bị nhảy sang v4.
    var reopened = await Run(db => Tours(db).GetSavedRouteAsync(visitorA, savedRoute.Id));
    Check(reopened.TourVersionId == v1Id && reopened.VersionNo == 1 && reopened.ArtifactIds.Count == 2, "TC-019: Reopened saved route retains pinned v1");

    // TC-NEW-05: Lưu lại cùng một TourVersionId cho cùng Visitor không tạo bản ghi SavedRoute trùng lặp.
    var duplicateSave = await Run(db => Tours(db).SaveRouteAsync(
        visitorA,
        new SaveRouteRequest(v1Id, [topicCeramics.Id, topicDynasty.Id], AvailableMinutes: 45)));
    var allSavedForA = await Run(db => Tours(db).ListSavedRoutesAsync(visitorA, museum.Id));
    Check(duplicateSave.Id == savedRoute.Id && allSavedForA.Count(r => r.TourVersionId == v1Id) == 1, "TC-NEW-05: Saving the same TourVersion updates existing SavedRoute instead of duplicating");

    // TC-NEW-01 & TC-NEW-02: Khi đang có khách đi (Visitor A đang InProgress), kể cả Curator cũng không được xóa Tour (409); Staff xóa Tour đã duyệt bị chặn 403.
    await Reject(
        async () => await Run(async db => { await Tours(db).DeleteAsync(createdTour.Id, staff, admin: false, curator: false); return true; }),
        403,
        "TC-NEW-01: MuseumStaff cannot delete a tour that has an approved version");
    await Reject(
        async () => await Run(async db => { await Tours(db).DeleteAsync(createdTour.Id, curator, admin: false, curator: true); return true; }),
        409,
        "TC-NEW-02: Curator cannot delete a tour while Visitor A is InProgress");

    // TC-022: Khách B bắt đầu tour mới lúc này sẽ nhận v4 (3 điểm dừng).
    var visitB = await Run(db => Progress(db).StartVisitAsync(
        visitorB,
        new StartVisitRequestDto { MuseumId = museum.Id, TourId = createdTour.Id }));
    Check(visitB.TourVersionId == v4.Id && visitB.TourVersionNo == 4, "TC-022: New Visitor B receives newly published v4");

    var progressB = await Run(db => Progress(db).GetProgressAsync(visitorB, visitB.Id));
    Check(progressB.TourVersionId == v4.Id && progressB.Stops.Count == 3, "TC-022: Visitor B has 3 stops from v4");

    // TC-020 & TC-021: Tiến độ của Khách A vẫn giữ nguyên ở v1 (2 điểm dừng, đã đi 1/2), không hề bị đổi thành 3 điểm dừng.
    var progressA = await Run(db => Progress(db).GetProgressAsync(visitorA, visitA.Id));
    Check(
        progressA.TourVersionId == v1Id &&
        progressA.TourVersionNo == 1 &&
        progressA.Stops.Count == 2 &&
        progressA.Stops.Count(s => s.LastVisitedAt != null) == 1 &&
        progressA.NextArtifactId == art2.Id,
        "TC-020/TC-021: v3 publication never alters Visitor A's v1 progress or stop list");

    // TC-023: Khách A quét nốt điểm dừng thứ 2 của v1 và hoàn thành tour thành công (không cần quét điểm thứ 3 của v3).
    await Run(db => Recognition(db).RecordQrAsync(new ScanQrRequest(art2.QrCode!, visitA.Id, Guid.NewGuid()), visitorA));
    var completedA = await Run(db => Progress(db).CompleteTourAsync(visitorA, visitA.Id));
    Check(
        completedA.Status == VisitStatus.Completed &&
        completedA.TourVersionId == v1Id &&
        completedA.TourVersionNo == 1,
        "TC-021/TC-023: Visitor A completes tour against pinned v1 stops");

    // -------------------------------------------------------------------------
    await using (var db = Open())
    await using (var rollback = await db.Database.BeginTransactionAsync())
    {
        var repository = new SMGS.Infrastructure.Repositories.ArtifactRepository(db);
        foreach (var artifact in new[] { art1, art2, art3 })
        {
            await db.Artifacts.Where(a => a.Id == artifact.Id).ExecuteUpdateAsync(u => u.SetProperty(a => a.IsActive, false));
            Check(await repository.DeleteHiddenAsync(artifact.Id) == SMGS.Domain.Interfaces.ArtifactDeletionResult.Deleted,
                "Admin can remove a hidden artifact with tour and visitor references.");
            Check(await repository.GetByIdAsync(artifact.Id) == null && await repository.GetByQrCodeAsync(artifact.QrCode!) == null,
                "Removed artifact cannot be opened or scanned.");
            if (artifact.Id == art1.Id)
            {
                var published = await Tours(db).GetPublicTourVersionAsync(createdTour.Id);
                Check(published.Items.Count == 2 && published.Items.All(i => i.ArtifactId != artifact.Id), "Partial tour remains available with two stops.");
                var history = await Progress(db).GetProgressAsync(visitorA, visitA.Id);
                Check(history.Status == VisitStatus.Completed && history.Stops.Any(i => i.ArtifactId == art1.Id && i.ArtifactName != null && i.LastVisitedAt != null),
                    "Completed visit retains the deleted stop name and scan result.");
            }
        }
        Check(!(await Tours(db).ListAsync(museum.Id, false, null, false, 1, 100)).Any(t => t.Id == createdTour.Id),
            "Empty tour disappears from the public catalog.");
        await Reject(async () => { await Tours(db).GetPublicTourVersionAsync(createdTour.Id); }, 404, "An empty tour has no public route.");
        await rollback.RollbackAsync();
    }

    // TC-027: Khi bảo tàng mở bán Gói dịch vụ số (CommerceProduct Kind=digital),
    // khách chưa có MuseumPass còn hiệu lực bị chặn 403 khi đi tour / lưu lộ trình;
    // sau khi mua gói số còn hiệu lực cho ngày hôm nay thì bắt đầu tour thành công.
    // -------------------------------------------------------------------------
    var digitalProductId = await Run(async db =>
    {
        var resource = new CommerceResource
        {
            MuseumId = museum.Id,
            Name = "Gói thuyết minh & hành trình",
            Kind = "digital",
            AccessLevel = "premium"
        };
        db.CommerceResources.Add(resource);
        await db.SaveChangesAsync();

        var product = new CommerceProduct
        {
            MuseumId = museum.Id,
            Name = "Gói dịch vụ số tiêu chuẩn",
            Kind = "digital",
            Price = 50000m,
            Currency = "VND",
            Seats = 1,
            ValidityHours = 24,
            ResourceIdsJson = $"[{resource.Id}]",
            IsActive = true
        };
        db.CommerceProducts.Add(product);
        await db.SaveChangesAsync();
        return product.Id;
    });

    await Reject(
        async () => await Run(db => Progress(db).StartVisitAsync(
            visitorA,
            new StartVisitRequestDto { MuseumId = museum.Id, TourId = createdTour.Id })),
        403,
        "TC-027: Guided tour requires active digital MuseumPass when museum sells digital packages");

    await Reject(
        async () => await Run(db => Tours(db).SaveRouteAsync(
            visitorA,
            new SaveRouteRequest(v4.Id, [topicCeramics.Id], AvailableMinutes: 60))),
        403,
        "TC-027: Saving tour route requires active digital MuseumPass when museum sells digital packages");

    var freeVisitWithoutPass = await Run(db => Progress(db).StartVisitAsync(
        visitorA,
        new StartVisitRequestDto { MuseumId = museum.Id }));
    Check(freeVisitWithoutPass.TourId is null, "TC-027: Free museum exploration remains allowed without tour pass");
    await Run(db => Progress(db).AbandonTourAsync(visitorA, freeVisitWithoutPass.Id));

    await Run(async db =>
    {
        var tz = TimeZoneInfo.FindSystemTimeZoneById(
            OperatingSystem.IsWindows() ? "SE Asia Standard Time" : "Asia/Ho_Chi_Minh");
        var localToday = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(clock.Now.UtcDateTime, tz));
        var order = new PurchaseOrder
        {
            Id = Guid.NewGuid(),
            MuseumId = museum.Id,
            ProductId = digitalProductId,
            BuyerId = visitorA,
            ProductName = "Gói dịch vụ số tiêu chuẩn",
            ProductKind = "digital",
            Amount = 50000m,
            Currency = "VND",
            Seats = 1,
            ValidityHours = 24,
            VisitDate = localToday,
            ResourceIdsJson = "[]",
            BuyerName = "Khách A",
            BuyerDetailsJson = "{}",
            Status = "paid",
            CreatedAt = clock.Now.UtcDateTime,
            PaidAt = clock.Now.UtcDateTime,
            ExpiresAt = clock.Now.UtcDateTime.AddHours(24)
        };
        db.PurchaseOrders.Add(order);
        db.MuseumPasses.Add(new MuseumPass
        {
            Id = Guid.NewGuid(),
            OrderId = order.Id,
            UserId = visitorA,
            ClaimedAt = clock.Now.UtcDateTime.AddHours(-1),
            RevokedAt = clock.Now.UtcDateTime.AddHours(23)
        });
        await db.SaveChangesAsync();
        return true;
    });

    var entitledVisit = await Run(db => Progress(db).StartVisitAsync(
        visitorA,
        new StartVisitRequestDto { MuseumId = museum.Id, TourId = createdTour.Id }));
    Check(entitledVisit.TourVersionId == v4.Id, "TC-027: Visitor with active digital MuseumPass can start guided tour");

    // -------------------------------------------------------------------------
    // TC-028: Khách đang đi tour mà bỏ về không bấm hủy:
    // - Khi gói 1 ngày còn hạn (< 24h), Curator vẫn bị chặn 409 chưa được xóa tour.
    // - Khi hết hạn 1 ngày (> 24h / hết hạn gói), hệ thống tự đóng lượt bỏ dở sang Abandoned,
    //   số khách đang đi về 0 và Curator gỡ hành trình thành công.
    // -------------------------------------------------------------------------
    await Reject(
        async () => await Run(async db => { await Tours(db).DeleteAsync(createdTour.Id, curator, admin: false, curator: true); return true; }),
        409,
        "TC-028: Active visit within 1-day validity still protects tour from deletion");

    clock.Now = clock.Now.AddHours(25);

    // Include approved versions so this assertion actually reads visit statistics.
    var queueAfterExpiry = await Run(db => Tours(db).ListReviewQueueAsync(museum.Id, "all", curator, false, 1, 20));
    Check(
        queueAfterExpiry.Any(q => q.TourId == createdTour.Id) && queueAfterExpiry.Where(q => q.TourId == createdTour.Id).All(q => q.ActiveVisitorCount == 0),
        "TC-028: Stale InProgress visits auto-expire after 1 day so ActiveVisitorCount drops to 0");

    var expiredVisitRow = await Run(db => db.Visits.AsNoTracking().SingleAsync(v => v.Id == entitledVisit.Id));
    Check(
        expiredVisitRow.Status == VisitStatus.Abandoned && expiredVisitRow.CompletedAt is not null,
        "TC-028: Forgotten InProgress visit is automatically marked Abandoned with CompletedAt");

    // Vì createdTour đã có lịch sử hoàn thành (Visitor A & B), hệ thống chặn xóa cứng (409) để bảo toàn thống kê báo cáo,
    // và cho phép Curator Lưu trữ tuyến sau khi lượt bỏ dở đã tự động đóng.
    await Reject(
        async () => await Run(async db => { await Tours(db).DeleteAsync(createdTour.Id, curator, admin: false, curator: true); return true; }),
        409,
        "TC-028: Tour with completed visit history cannot be hard-deleted; must be archived");

    await Run(db => Tours(db).UpdateOperationalStatusAsync(
        createdTour.Id,
        new UpdateTourOperationalStatusRequest(TourOperationalStatuses.Archived, "Đóng tuyến đã có lịch sử"),
        curator,
        admin: false,
        curator: true));
    Check(
        (await Run(db => db.Tours.AsNoTracking().SingleAsync(t => t.Id == createdTour.Id))).OperationalStatus == TourOperationalStatuses.Archived,
        "TC-028: Curator can archive tour with history once stale visits have expired");

    // Tuyến chưa có lượt hoàn thành và 0 khách đang đi vẫn xóa cứng được bình thường.
    var disposableTour = await Run(db => Tours(db).CreateAsync(
        museum.Id,
        new TourRequest("Tuyến thử xóa", "Mô tả", 20, [art1.Id]),
        staff,
        false));
    await Run(async db => { await Tours(db).DeleteAsync(disposableTour.Id, curator, admin: false, curator: true); return true; });
    Check(
        !await Run(db => db.Tours.AnyAsync(t => t.Id == disposableTour.Id)),
        "TC-028: Tour with 0 active and 0 completed visits can be hard-deleted");

    // -------------------------------------------------------------------------
    // TC-029 .. TC-038: Quản lý trạng thái hành trình, thu hồi phiên bản & xử lý hiện vật bảo trì
    // -------------------------------------------------------------------------
    // Renew MuseumPass for visitorA so guided tours can start in this test block.
    await Run(async db =>
    {
        var prod = await db.CommerceProducts.FirstAsync(p => p.MuseumId == museum.Id && p.Kind == "digital");
        var order2 = new PurchaseOrder
        {
            Id = Guid.NewGuid(), MuseumId = museum.Id, ProductId = prod.Id, BuyerId = visitorA,
            ProductName = prod.Name, ProductKind = "digital", Amount = prod.Price, Currency = "VND",
            Seats = 1, ValidityHours = 24, VisitDate = DateOnly.FromDateTime(clock.Now.UtcDateTime),
            ResourceIdsJson = "[]", BuyerName = "Visitor A", BuyerDetailsJson = "{}", Status = "paid",
            CreatedAt = clock.Now.UtcDateTime, PaidAt = clock.Now.UtcDateTime, ExpiresAt = clock.Now.UtcDateTime.AddHours(24)
        };
        db.PurchaseOrders.Add(order2);
        db.MuseumPasses.Add(new MuseumPass
        {
            Id = Guid.NewGuid(), OrderId = order2.Id, UserId = visitorA,
            ClaimedAt = clock.Now.UtcDateTime, RevokedAt = clock.Now.UtcDateTime.AddHours(24)
        });
        await db.SaveChangesAsync();
        return true;
    });

    var maintTour = await Run(db => Tours(db).CreateAsync(
        museum.Id,
        new TourRequest("Tuyến bảo trì test", "Mô tả", 20, [art1.Id, art2.Id, art3.Id]),
        staff,
        false));
    var mv1 = (await Run(db => Tours(db).ListVersionsAsync(maintTour.Id, staff, false))).Single();
    await Run(db => Tours(db).SubmitVersionAsync(mv1.Id, staff, false));
    await Run(db => Tours(db).ApproveVersionAsync(mv1.Id, new ApproveTourVersionRequest(clock.Now.UtcDateTime.AddMinutes(-1), null), curator, false));

    // Visitor A starts v1 and scans stop #1 (art1)
    var visitMaint = await Run(db => Progress(db).StartVisitAsync(
        visitorA,
        new StartVisitRequestDto { MuseumId = museum.Id, TourId = maintTour.Id }));
    await Run(db => Recognition(db).RecordQrAsync(new ScanQrRequest(art1.QrCode!, visitMaint.Id, Guid.NewGuid()), visitorA));

    // Staff puts art2 into maintenance (IsActive = false)
    await Run(async db =>
    {
        var a2 = await db.Artifacts.SingleAsync(a => a.Id == art2.Id);
        a2.IsActive = false;
        a2.UnavailableReason = "Đang bảo trì kỹ thuật";
        await db.SaveChangesAsync();
        return true;
    });

    // TC-029 & TC-030: art1 stays visited, art2 is marked unavailable, NextArtifactId skips art2 -> art3
    var progMaint = await Run(db => Progress(db).GetProgressAsync(visitorA, visitMaint.Id));
    Check(
        progMaint.Stops.Single(s => s.ArtifactId == art1.Id).StopStatus == VisitItemStatuses.Visited &&
        progMaint.Stops.Single(s => s.ArtifactId == art2.Id).StopStatus == "unavailable" &&
        !progMaint.Stops.Single(s => s.ArtifactId == art2.Id).IsAvailable &&
        progMaint.NextArtifactId == art3.Id &&
        progMaint.UnavailableStopCount == 1,
        "TC-029/030: Maintenance stop is marked unavailable, NextArtifactId skips to art3, visited stop preserved");

    // TC-031: Scanning QR of inactive art2 is rejected (409)
    await Reject(
        () => Run(db => Recognition(db).RecordQrAsync(new ScanQrRequest(art2.QrCode!, visitMaint.Id, Guid.NewGuid()), visitorA)),
        409,
        "TC-031: Scanning QR of an artifact under maintenance is rejected");

    // TC-034: New visitor cannot start tour with maintenance artifact & recommendations exclude it
    await Reject(
        () => Run(db => Progress(db).StartVisitAsync(visitorB, new StartVisitRequestDto { MuseumId = museum.Id, TourId = maintTour.Id })),
        409,
        "TC-034: New visitor blocked from starting tour containing maintenance artifact");
    var recDuringMaint = await Run(db => Tours(db).RecommendAsync(museum.Id, new TourRecommendRequest(null, 60), visitorB));
    Check(!recDuringMaint.Recommendations.Any(r => r.TourId == maintTour.Id),
        "TC-034: Tour with maintenance artifact is excluded from recommendations");

    // Visitor A scans remaining available stop art3, then completes tour -> WithExemptions & immutable visit_items
    await Run(db => Recognition(db).RecordQrAsync(new ScanQrRequest(art3.QrCode!, visitMaint.Id, Guid.NewGuid()), visitorA));
    var completedMaint = await Run(db => Progress(db).CompleteTourAsync(visitorA, visitMaint.Id));
    Check(
        completedMaint.Status == VisitStatus.Completed &&
        completedMaint.CompletionType == VisitCompletionTypes.WithExemptions,
        "TC-029: Visitor completes tour with exempted maintenance stop");

    // TC-033: Reopen art2 -> historical completed visit STILL keeps art2 as exempted (immutable!)
    await Run(async db =>
    {
        var a2 = await db.Artifacts.SingleAsync(a => a.Id == art2.Id);
        a2.IsActive = true;
        a2.UnavailableReason = null;
        await db.SaveChangesAsync();
        return true;
    });
    var histAfterReopen = await Run(db => Progress(db).GetProgressAsync(visitorA, visitMaint.Id));
    Check(
        histAfterReopen.Stops.Single(s => s.ArtifactId == art2.Id).StopStatus == VisitItemStatuses.Exempted &&
        histAfterReopen.CompletionType == VisitCompletionTypes.WithExemptions,
        "TC-033: Reopening maintenance artifact never mutates already-completed visit history");

    // TC-032: 0 stops visited + 100% stops under maintenance -> completion blocked (409 anti-cheat)
    var zeroVisit = await Run(db => Progress(db).StartVisitAsync(
        visitorA,
        new StartVisitRequestDto { MuseumId = museum.Id, TourId = maintTour.Id }));
    await Run(async db =>
    {
        foreach (var a in await db.Artifacts.Where(x => x.Id == art1.Id || x.Id == art2.Id || x.Id == art3.Id).ToListAsync())
            a.IsActive = false;
        await db.SaveChangesAsync();
        return true;
    });
    await Reject(
        () => Run(db => Progress(db).CompleteTourAsync(visitorA, zeroVisit.Id)),
        409,
        "TC-032: Cannot complete tour with 0 visited stops even when all stops are under maintenance");
    var abandonedZero = await Run(db => Progress(db).AbandonTourAsync(visitorA, zeroVisit.Id));
    Check(abandonedZero.EndReason == VisitEndReasons.VisitorCancelled, "TC-032: Visitor cancel records VisitorCancelled end reason");
    await Run(async db =>
    {
        foreach (var a in await db.Artifacts.Where(x => x.Id == art1.Id || x.Id == art2.Id || x.Id == art3.Id).ToListAsync())
            a.IsActive = true;
        await db.SaveChangesAsync();
        return true;
    });

    // TC-036 & TC-037: Publish v2, visitor starts v2, Curator withdraws v2 with StopActiveVisits=true -> falls back to v1 & visit ends with EndedByMuseum
    var mv2 = await Run(db => Tours(db).CreateVersionDraftAsync(maintTour.Id, new CreateTourVersionRequest(mv1.Id, new TourRequest("Tuyến bảo trì v2", "Mô tả v2", 25, [art1.Id, art2.Id])), staff, false));
    await Run(db => Tours(db).SubmitVersionAsync(mv2.Id, staff, false));
    await Run(db => Tours(db).ApproveVersionAsync(mv2.Id, new ApproveTourVersionRequest(clock.Now.UtcDateTime.AddMinutes(-1), null), curator, false));
    var visitV2 = await Run(db => Progress(db).StartVisitAsync(visitorA, new StartVisitRequestDto { MuseumId = museum.Id, TourId = maintTour.Id }));
    Check(visitV2.TourVersionId == mv2.Id, "TC-036: New visitor starts latest v2 before withdrawal");

    await Run(db => Tours(db).WithdrawVersionAsync(mv2.Id, new WithdrawTourVersionRequest("Sai thông tin lịch sử", StopActiveVisits: true), curator, false));
    var pubAfterWithdraw = await Run(db => Tours(db).GetPublicTourVersionAsync(maintTour.Id));
    Check(pubAfterWithdraw.Id == mv1.Id, "TC-036: Withdrawing v2 automatically rolls public version back to v1");
    var endedV2Visit = await Run(db => db.Visits.AsNoTracking().SingleAsync(v => v.Id == visitV2.Id));
    Check(endedV2Visit.Status == VisitStatus.Abandoned && endedV2Visit.EndReason == VisitEndReasons.EndedByMuseum,
        "TC-037: Withdraw with StopActiveVisits marks active visit Abandoned with EndReason=EndedByMuseum");

    // TC-038: Archive tour preserves historical visits & blocks new starts / public lookup / save route
    // TC-039: Cannot create another Draft while a Submitted version is pending review, and cannot Archive while Submitted exists
    var mv3Pending = await Run(db => Tours(db).CreateVersionDraftAsync(maintTour.Id, new CreateTourVersionRequest(mv1.Id, new TourRequest("Tuyến bảo trì v3", "Chờ duyệt", 25, [art1.Id, art2.Id])), staff, false));
    await Run(db => Tours(db).SubmitVersionAsync(mv3Pending.Id, staff, false));
    await Reject(
        () => Run(db => Tours(db).CreateVersionDraftAsync(maintTour.Id, new CreateTourVersionRequest(mv1.Id, null), staff, false)),
        409,
        "TC-039: Cannot create parallel Draft while another version is Submitted");
    await Reject(
        () => Run(db => Tours(db).UpdateOperationalStatusAsync(maintTour.Id, new UpdateTourOperationalStatusRequest(TourOperationalStatuses.Archived, "Đóng sớm"), curator, false, true)),
        409,
        "TC-040: Cannot archive tour while a Submitted version is pending review");
    await Run(db => Tours(db).RejectVersionAsync(mv3Pending.Id, new RejectTourVersionRequest("Hủy để lưu trữ tuyến"), curator, false));

    await Run(db => Tours(db).UpdateOperationalStatusAsync(maintTour.Id, new UpdateTourOperationalStatusRequest(TourOperationalStatuses.Archived, "Đóng tuyến cũ"), curator, false, true));
    await Reject(
        () => Run(db => Progress(db).StartVisitAsync(visitorA, new StartVisitRequestDto { MuseumId = museum.Id, TourId = maintTour.Id })),
        409,
        "TC-038: Archived tour blocks new visitor starts while preserving historical visits");
    await Reject(
        () => Run(db => Tours(db).GetPublicTourVersionAsync(maintTour.Id)),
        409,
        "TC-040: Archived tour blocks GetPublicTourVersionAsync");
    await Reject(
        () => Run(db => Tours(db).SaveRouteAsync(visitorA, new SaveRouteRequest(mv1.Id, [], 30))),
        409,
        "TC-040: Archived tour blocks SaveRouteAsync");

    Console.WriteLine("WF-02 database & E2E checks passed (all TC-014..TC-040 verified against PostgreSQL).");
}
finally
{
    setup.ChangeTracker.Clear();
    await setup.Database.ExecuteSqlRawAsync(dropSchemaSql);
}

sealed class TestClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
}
