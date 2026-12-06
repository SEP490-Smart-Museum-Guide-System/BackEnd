using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using SMGS.Application.DTOs.Guide;
using SMGS.Domain.Constants;
using SMGS.Domain.Entities;
using SMGS.Infrastructure.Data;
using SMGS.Infrastructure.Identity;
using SMGS.Infrastructure.Services;

internal static class GuideAndDashboardDbChecks
{
    public static async Task RunAsync()
    {
        static void Check(bool condition, string message)
        {
            if (!condition) throw new Exception("FAIL: " + message);
        }

        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase("smgs-guide-dashboard-db-" + Guid.NewGuid().ToString("N"))
            .Options;

        await using var db = new ApplicationDbContext(options);

        var roles = DataSeeder.CreateRoleSeeds();
        db.Roles.AddRange(roles);

        var adminId = Guid.NewGuid();
        var staffId = Guid.NewGuid();
        var museumStaff1Id = Guid.NewGuid();
        var museumStaff2Id = Guid.NewGuid();
        var visitorId = Guid.NewGuid();

        db.Users.AddRange(
            new ApplicationUser { Id = adminId, UserName = "admin@smgs.vn", Email = "admin@smgs.vn", FullName = "Admin", IsActive = true },
            new ApplicationUser { Id = staffId, UserName = "staff@smgs.vn", Email = "staff@smgs.vn", FullName = "System Staff", IsActive = true },
            new ApplicationUser { Id = museumStaff1Id, UserName = "ms1@smgs.vn", Email = "ms1@smgs.vn", FullName = "Museum Staff 1", IsActive = true },
            new ApplicationUser { Id = museumStaff2Id, UserName = "ms2@smgs.vn", Email = "ms2@smgs.vn", FullName = "Museum Staff 2", IsActive = true },
            new ApplicationUser { Id = visitorId, UserName = "visitor@smgs.vn", Email = "visitor@smgs.vn", FullName = "Visitor", IsActive = true });

        db.UserRoles.AddRange(
            new IdentityUserRole<Guid> { UserId = adminId, RoleId = roles.Single(r => r.Name == RoleNames.Admin).Id },
            new IdentityUserRole<Guid> { UserId = staffId, RoleId = roles.Single(r => r.Name == RoleNames.Staff).Id },
            new IdentityUserRole<Guid> { UserId = museumStaff1Id, RoleId = roles.Single(r => r.Name == RoleNames.MuseumStaff).Id },
            new IdentityUserRole<Guid> { UserId = museumStaff2Id, RoleId = roles.Single(r => r.Name == RoleNames.MuseumStaff).Id },
            new IdentityUserRole<Guid> { UserId = visitorId, RoleId = roles.Single(r => r.Name == RoleNames.Visitor).Id });

        var museum1 = new Museum { Id = 1, Name = "Bảo tàng Lịch sử", IsActive = true, CreatedAt = DateTime.UtcNow };
        var museum2 = new Museum { Id = 2, Name = "Bảo tàng Mỹ thuật", IsActive = true, CreatedAt = DateTime.UtcNow };
        db.Museums.AddRange(museum1, museum2);

        db.StaffAssignments.Add(new StaffAssignment
        {
            Id = 1,
            UserId = museumStaff1Id,
            MuseumId = museum1.Id,
            AssignedAt = DateTime.UtcNow
        });

        var building = new Building { Id = 1, MuseumId = museum1.Id, Name = "Tòa chính" };
        var floor = new Floor { Id = 1, BuildingId = building.Id, LevelNo = 1, Name = "Tầng 1" };
        var gallery = new Gallery { Id = 1, FloorId = floor.Id, Name = "Phòng Đông Sơn" };
        db.Buildings.Add(building);
        db.Floors.Add(floor);
        db.Galleries.Add(gallery);

        var artifact17 = new Artifact { Id = 17, MuseumId = museum1.Id, GalleryId = gallery.Id, Name = "Trống đồng Ngọc Lũ", AccessLevel = "free", IsActive = true, CreatedAt = DateTime.UtcNow };
        var artifact18 = new Artifact { Id = 18, MuseumId = museum1.Id, GalleryId = gallery.Id, Name = "Thạp đồng Đào Thịnh", AccessLevel = "premium", IsActive = true, CreatedAt = DateTime.UtcNow };
        var artifact20 = new Artifact { Id = 20, MuseumId = museum2.Id, GalleryId = gallery.Id, Name = "Tượng Phật Quan Âm", AccessLevel = "free", IsActive = true, CreatedAt = DateTime.UtcNow };
        db.Artifacts.AddRange(artifact17, artifact18, artifact20);

        db.Artifact3DModels.Add(new Artifact3DModel
        {
            Id = 1,
            ArtifactId = artifact17.Id,
            Name = "Mô hình 3D Trống đồng",
            FileName = "drum.glb",
            StorageKey = "artifacts/17/drum.glb",
            FileFormat = "glb",
            ContentType = "model/gltf-binary",
            FileSize = 1024,
            UpdatedAt = DateTime.UtcNow
        });

        await db.SaveChangesAsync();

        var historyService = new GuideHistoryService(db);
        var source17 = new GuideSource(91, 2, "Trống đồng Ngọc Lũ", "vi");

        // Seed an expired message (> 24 hours ago) to verify 24h TTL auto-purge for supported messages,
        // while unsupported messages (Supported = false) are preserved for F15 AI monitoring.
        db.GuideChatMessages.AddRange(
            new GuideChatMessage
            {
                UserId = visitorId,
                ArtifactId = 17,
                MuseumId = 1,
                Question = "Câu hỏi từ hôm qua (>24h)",
                Answer = "Câu trả lời đã hết hạn 24h",
                Supported = true,
                LanguageCode = "vi",
                CreatedAt = DateTime.UtcNow.AddHours(-25)
            },
            new GuideChatMessage
            {
                UserId = visitorId,
                ArtifactId = 17,
                MuseumId = 1,
                Question = "Câu hỏi chưa có nguồn từ hôm qua (>24h)",
                Answer = "Chưa có nguồn tài liệu.",
                Supported = false,
                LanguageCode = "vi",
                CreatedAt = DateTime.UtcNow.AddHours(-25)
            });
        await db.SaveChangesAsync();

        await historyService.RecordExchangeAsync(visitorId, 17, 1, "Trống đồng có hoa văn gì?", "Hoa văn mặt trời và chim Lạc.", true, source17);
        Check(!await db.GuideChatMessages.AnyAsync(m => m.Question == "Câu hỏi từ hôm qua (>24h)"), "Expired >24h supported chat messages are automatically purged.");
        Check(await db.GuideChatMessages.AnyAsync(m => m.Question == "Câu hỏi chưa có nguồn từ hôm qua (>24h)"), "Expired >24h unsupported chat messages are preserved for AI monitoring.");
        await historyService.RecordExchangeAsync(visitorId, 17, 1, "Tìm thấy ở đâu?", "Tại Hà Nam.", true, source17);
        await historyService.RecordExchangeAsync(visitorId, 20, 2, "Giá bán bao nhiêu?", "Chưa có thông tin.", false, null);

        var recentTurns = await historyService.GetRecentTurnsAsync(visitorId, 17, 4);
        Check(recentTurns.Count == 4 && recentTurns[0].Role == "user" && recentTurns[1].Role == "assistant", "GetRecentTurns returns chronological pairs.");

        var art17History = await historyService.GetArtifactHistoryAsync(17, visitorId);
        Check(art17History.StatusCode == 200 && art17History.Data?.Count == 2 && art17History.Data[0].ArtifactName == "Trống đồng Ngọc Lũ",
            "GetArtifactHistoryAsync joins artifact and museum names.");

        var convos = await historyService.GetMyConversationsAsync(visitorId);
        Check(convos.StatusCode == 200 && convos.Data?.TotalCount == 2, "GetMyConversationsAsync groups across artifacts.");

        var feed = await historyService.GetMyMessagesFeedAsync(visitorId);
        Check(feed.StatusCode == 200 && feed.Data?.TotalCount == 3, "GetMyMessagesFeedAsync returns full cross-artifact stream.");

        var staffLogs = await historyService.GetLogsAsync(null, null, false, 1, 20, staffId, true);
        Check(staffLogs.StatusCode == 200 && staffLogs.Data?.TotalCount == 2 && staffLogs.Data.Items[0].ArtifactId == 20,
            "System Staff filters unsupported AI answers including preserved >24h entries.");

        var ms1Logs = await historyService.GetLogsAsync(null, null, null, 1, 20, museumStaff1Id, false);
        Check(ms1Logs.StatusCode == 200 && ms1Logs.Data?.TotalCount == 3 && ms1Logs.Data.Items.All(x => x.MuseumId == 1),
            "Assigned Museum Staff sees only their museum chatbot logs.");

        var ms2Logs = await historyService.GetLogsAsync(null, null, null, 1, 20, museumStaff2Id, false);
        Check(ms2Logs.StatusCode == 403, "Unassigned Museum Staff denied chatbot logs.");

        var order1 = new PurchaseOrder
        {
            Id = Guid.NewGuid(),
            BuyerId = visitorId,
            MuseumId = museum1.Id,
            ProductId = 1,
            ProductName = "Combo Tham quan & Hướng dẫn số",
            ProductKind = "digital",
            Amount = 150000m,
            Currency = "VND",
            Seats = 2,
            ValidityHours = 24,
            VisitDate = DateOnly.FromDateTime(DateTime.UtcNow),
            Status = "paid",
            CreatedAt = DateTime.UtcNow.AddHours(-2),
            PaidAt = DateTime.UtcNow.AddHours(-2),
            ExpiresAt = DateTime.UtcNow.AddHours(22)
        };
        db.PurchaseOrders.Add(order1);
        db.MuseumPasses.Add(new MuseumPass
        {
            Id = Guid.NewGuid(),
            OrderId = order1.Id,
            UserId = visitorId,
            ClaimedAt = DateTime.UtcNow.AddHours(-2),
            RevokedAt = DateTime.UtcNow.AddHours(22)
        });
        db.PaymentAttempts.Add(new PaymentAttempt
        {
            Id = Guid.NewGuid(),
            OrderId = order1.Id,
            Status = "failed",
            FailureReason = "Thẻ hết hạn",
            CreatedAt = DateTime.UtcNow.AddHours(-3),
            CompletedAt = DateTime.UtcNow.AddHours(-3)
        });

        var visit1 = new Visit
        {
            Id = 1,
            VisitorId = visitorId,
            MuseumId = museum1.Id,
            Status = VisitStatus.Completed,
            StartedAt = DateTime.UtcNow.AddHours(-2),
            CompletedAt = DateTime.UtcNow.AddHours(-1)
        };
        db.Visits.Add(visit1);
        db.VisitFeedbacks.Add(new VisitFeedback
        {
            Id = 1,
            VisitId = visit1.Id,
            OverallRating = 5,
            ContentRating = 5,
            TourRating = 4,
            ChatbotRating = 5,
            Comment = "Trải nghiệm rất tuyệt vời!",
            ModerationStatus = FeedbackModerationStatus.Visible,
            CreatedAt = DateTime.UtcNow.AddMinutes(-30)
        });
        db.Set<RecognitionHistory>().AddRange(
            new RecognitionHistory { Id = 1, UserId = visitorId, VisitId = visit1.Id, ArtifactId = 17, Method = "qr", ConfirmedQrScan = true, IsSuccess = true, RecognizedAt = DateTime.UtcNow.AddHours(-2), RequestId = Guid.NewGuid() },
            new RecognitionHistory { Id = 2, UserId = visitorId, VisitId = visit1.Id, ArtifactId = 18, Method = "image", ConfirmedQrScan = false, IsSuccess = true, RecognizedAt = DateTime.UtcNow.AddHours(-1), RequestId = Guid.NewGuid() });
        db.Complaints.Add(new Complaint
        {
            Id = 1,
            VisitorId = visitorId,
            Subject = "Không tải được âm thanh",
            Body = "Audio hiện vật 18 bị chậm",
            Status = ComplaintStatus.New,
            CreatedAt = DateTime.UtcNow.AddMinutes(-20)
        });
        await db.SaveChangesAsync();

        var dashboardService = new DashboardService(db);

        var adminDash = await dashboardService.GetAdminDashboardAsync();
        Check(adminDash.StatusCode == 200
            && adminDash.Data!.Overview.TotalMuseums == 2
            && adminDash.Data.Overview.TotalArtifacts == 3
            && adminDash.Data.Overview.ArtifactsWith3DModel == 1
            && adminDash.Data.Commerce.TotalPaidOrders == 1
            && adminDash.Data.Commerce.ActivePassesCount == 1
            && adminDash.Data.Commerce.RevenueByCurrency.Single().NetRevenue == 150000m
            && adminDash.Data.Engagement.TotalChatbotQuestions == 4
            && adminDash.Data.Engagement.SupportedChatbotAnswers == 2
            && adminDash.Data.Engagement.QrRecognitions == 1
            && adminDash.Data.Engagement.ImageRecognitions == 1
            && adminDash.Data.SupportAndFeedback.TotalComplaints == 1,
            "Admin dashboard aggregates overview, commerce, engagement, AI and support stats accurately.");

        var staffDash = await dashboardService.GetSystemStaffDashboardAsync();
        Check(staffDash.StatusCode == 200
            && staffDash.Data!.Complaints.NewComplaints == 1
            && staffDash.Data.Complaints.UnassignedComplaints == 1
            && staffDash.Data.PaymentReconciliation.FailedPaymentAttemptsCount == 1
            && staffDash.Data.AiAndRecognitionQuality.UnsupportedChatbotAnswers == 2
            && staffDash.Data.AiAndRecognitionQuality.RecentUnsupportedQuestions.Count == 2,
            "System Staff dashboard reports complaint queue, payment failures and unsupported AI questions.");

        var museumDashForbidden = await dashboardService.GetMuseumDashboardAsync(1, museumStaff2Id, false);
        Check(museumDashForbidden.StatusCode == 403, "Unassigned museum staff denied museum dashboard.");

        var museumDashOk = await dashboardService.GetMuseumDashboardAsync(1, museumStaff1Id, false);
        Check(museumDashOk.StatusCode == 200
            && museumDashOk.Data!.MuseumId == 1
            && museumDashOk.Data.Catalog.TotalArtifacts == 2
            && museumDashOk.Data.Catalog.BuildingsCount == 1
            && museumDashOk.Data.VisitsAndEngagement.TotalVisits == 1
            && museumDashOk.Data.VisitsAndEngagement.TopScannedArtifacts.Count == 2
            && museumDashOk.Data.VisitsAndEngagement.TopChattedArtifacts.Single().ArtifactId == 17
            && museumDashOk.Data.Feedback.UnrespondedFeedbacksCount == 1,
            "Assigned museum staff receives complete museum dashboard metrics.");

        var cleared = await historyService.ClearArtifactHistoryAsync(17, visitorId);
        Check(cleared.StatusCode == 200 && cleared.Data == 3, "ClearArtifactHistory removes saved exchanges for artifact.");

        // ComplaintStatusHistory & Staff Refund checks (WF-05)
        var complaintRepo = new SMGS.Infrastructure.Repositories.ComplaintRepository(db);
        var complaintSvc = new SMGS.Application.Services.ComplaintService(complaintRepo);
        var createdComplaint = await complaintSvc.CreateAsync(visitorId, new() { Subject = "Yêu cầu hoàn tiền", Body = "Đơn bị lỗi" });
        Check(createdComplaint.StatusCode == 201 && createdComplaint.Data!.StatusHistories.Count == 1, "Create complaint records initial status history.");
        var assignedComplaint = await complaintSvc.AssignToMeAsync(createdComplaint.Data.Id, staffId);
        Check(assignedComplaint.StatusCode == 200 && assignedComplaint.Data!.StatusHistories.Count == 2, "Assign complaint records transition history.");

        var commerceSvc = new CommerceService(db);
        var refundableOrder = new PurchaseOrder
        {
            Id = Guid.NewGuid(),
            BuyerId = visitorId,
            MuseumId = museum1.Id,
            ProductId = 1,
            ProductName = "Vé tham quan thử nghiệm",
            ProductKind = "digital",
            Amount = 200000m,
            Currency = "VND",
            Seats = 1,
            ValidityHours = 24,
            VisitDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(5)),
            Status = "paid",
            CreatedAt = DateTime.UtcNow.AddHours(-1),
            PaidAt = DateTime.UtcNow.AddHours(-1),
            ExpiresAt = DateTime.UtcNow.AddHours(23)
        };
        db.PurchaseOrders.Add(refundableOrder);
        await db.SaveChangesAsync();

        var ms2ForbiddenRefunds = false;
        try { await commerceSvc.GetRefundList(museum1.Id, null, null, "all", 1, 20, museumStaff2Id, false); }
        catch (SMGS.Application.DTOs.Commerce.CommerceException ex) when (ex.StatusCode == 403) { ms2ForbiddenRefunds = true; }
        Check(ms2ForbiddenRefunds, "Unassigned museum staff denied GetRefundList for another museum (N03).");

        var refundExec = await commerceSvc.ProcessRefund(refundableOrder.Id, staffId, new()
        {
            Approved = true,
            OverridePercentage = 50,
            Reason = "Hỗ trợ khách hoàn 50%",
            ComplaintId = createdComplaint.Data.Id
        });
        Check(refundExec.Approved && refundExec.RefundedAmount == 100000m && refundExec.WalletBalance == 100000m,
            "Staff refund credits wallet and updates RefundedAmount.");

        var updatedComplaintAfterRefund = await complaintSvc.GetByIdAsync(createdComplaint.Data.Id);
        Check(updatedComplaintAfterRefund.Data!.Status == ComplaintStatus.Resolved && updatedComplaintAfterRefund.Data.StatusHistories.Count == 3,
            "Linked complaint resolved with auditable status history.");

        var refundList = await commerceSvc.GetRefundList(museum1.Id, null, null, "refunded", 1, 20, museumStaff1Id, false);
        Check(refundList.TotalCount == 1 && refundList.Items[0].RefundedAmount == 100000m,
            "Assigned museum staff can inspect museum-scoped refunds.");

        // AI Monitoring & OperationalIncident checks (WF-05 F15 + N03)
        var monitoringSvc = new AiMonitoringService(db);
        await monitoringSvc.RecordEventAsync(new SMGS.Application.DTOs.Monitoring.RecordAiEventRequest(
            AiServiceNames.Vision, "Recognize", AiEventStatuses.Success, museum1.Id, artifact17.Id, visitorId, 145,
            "Nhận diện thành công Trống đồng Ngọc Lũ"));
        await monitoringSvc.RecordEventAsync(new SMGS.Application.DTOs.Monitoring.RecordAiEventRequest(
            AiServiceNames.Chatbot, "Ask", AiEventStatuses.Fallback, museum1.Id, artifact17.Id, visitorId, 320,
            "Chưa có nguồn cho câu hỏi về giá bán", "Giá bán?", AutoCreateIncident: true,
            IncidentTitle: "Câu hỏi AI chưa có tài liệu: Trống đồng Ngọc Lũ"));

        var ms1Events = await monitoringSvc.GetEventsAsync(null, null, museum1.Id, 1, 20, museumStaff1Id, false);
        Check(ms1Events.StatusCode == 200 && ms1Events.Data!.TotalCount == 2, "Assigned museum staff sees AI events for museum 1.");
        var ms2Events = await monitoringSvc.GetEventsAsync(null, null, museum1.Id, 1, 20, museumStaff2Id, false);
        Check(ms2Events.StatusCode == 403, "Unassigned museum staff denied AI events for museum 1 (N03).");

        var incidentsPage = await monitoringSvc.GetIncidentsAsync(IncidentStatuses.Open, null, null, 1, 20, staffId, true);
        Check(incidentsPage.StatusCode == 200 && incidentsPage.Data!.TotalCount == 1 && incidentsPage.Data.Items[0].StatusHistories.Count == 1,
            "Auto-created incident starts Open with initial status history.");
        var incId = incidentsPage.Data.Items[0].Id;
        var invRes = await monitoringSvc.UpdateIncidentStatusAsync(incId, new() { Status = IncidentStatuses.Investigating, Note = "Đang kiểm tra nguồn" }, staffId);
        Check(invRes.StatusCode == 200 && invRes.Data!.Status == IncidentStatuses.Investigating && invRes.Data.StatusHistories.Count == 2,
            "Incident transitions Open -> Investigating with history.");
        var resInc = await monitoringSvc.UpdateIncidentStatusAsync(incId, new() { Status = IncidentStatuses.Resolved, Note = "Đã bổ sung tài liệu" }, staffId);
        Check(resInc.StatusCode == 200 && resInc.Data!.Status == IncidentStatuses.Resolved && resInc.Data.StatusHistories.Count == 3,
            "Incident transitions Investigating -> Resolved with history.");

        // F13/F14 Revenue Gross/Refund/Net, Order Trace, VisitReport filter & ReportRequest Export (WF-05)
        // Add an order created 5 days ago but paid today, plus a fully-refunded cancelled order paid today, to verify Dashboard == CommerceService.Revenue (PaidAt).
        db.PurchaseOrders.AddRange(
            new PurchaseOrder
            {
                Id = Guid.NewGuid(),
                BuyerId = visitorId,
                MuseumId = museum1.Id,
                ProductId = 1,
                ProductName = "Vé đặt trước thanh toán hôm nay",
                ProductKind = "digital",
                Amount = 100000m,
                Currency = "VND",
                Seats = 1,
                ValidityHours = 24,
                VisitDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1)),
                Status = "paid",
                CreatedAt = DateTime.UtcNow.AddDays(-5),
                PaidAt = DateTime.UtcNow.AddMinutes(-15),
                ExpiresAt = DateTime.UtcNow.AddHours(24)
            },
            new PurchaseOrder
            {
                Id = Guid.NewGuid(),
                BuyerId = visitorId,
                MuseumId = museum1.Id,
                ProductId = 1,
                ProductName = "Vé hoàn toàn phần",
                ProductKind = "digital",
                Amount = 50000m,
                RefundedAmount = 50000m,
                Currency = "VND",
                Seats = 1,
                ValidityHours = 24,
                VisitDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(4)),
                Status = "cancelled",
                CreatedAt = DateTime.UtcNow.AddHours(-2),
                PaidAt = DateTime.UtcNow.AddMinutes(-10),
                CancelledAt = DateTime.UtcNow.AddMinutes(-5),
                ExpiresAt = DateTime.UtcNow.AddHours(22)
            });
        await db.SaveChangesAsync();

        var revFrom = DateTime.UtcNow.AddDays(-1);
        var revTo = DateTime.UtcNow.AddDays(1);
        var revSummary = await commerceSvc.Revenue(museum1.Id, revFrom, revTo, museumStaff1Id, false);
        var vndRev = revSummary.Single(r => r.Currency == "VND");
        Check(vndRev.GrossRevenue == 500000m && vndRev.RefundedAmount == 150000m && vndRev.NetRevenue == 350000m && vndRev.PaidOrders == 3,
            "Revenue report splits Gross, Refunded and Net accurately.");

        var museumDashRange = await dashboardService.GetMuseumDashboardAsync(museum1.Id, museumStaff1Id, false, revFrom, revTo);
        var dashVnd = museumDashRange.Data!.Commerce.RevenueByCurrency.Single(r => r.Currency == "VND");
        Check(dashVnd.GrossRevenue == vndRev.GrossRevenue && dashVnd.RefundedAmount == vndRev.RefundedAmount && dashVnd.NetRevenue == vndRev.NetRevenue && dashVnd.PaidOrders == vndRev.PaidOrders,
            "MuseumDashboard revenue matches CommerceService.Revenue across PaidAt and full refunds.");

        var adminDashRange = await dashboardService.GetAdminDashboardAsync(revFrom, revTo);
        var adminVnd = adminDashRange.Data!.Commerce.RevenueByCurrency.Single(r => r.Currency == "VND");
        Check(adminVnd.GrossRevenue == vndRev.GrossRevenue && adminVnd.RefundedAmount == vndRev.RefundedAmount && adminVnd.NetRevenue == vndRev.NetRevenue && adminVnd.PaidOrders == vndRev.PaidOrders,
            "AdminDashboard revenue matches CommerceService.Revenue across PaidAt and full refunds.");

        var revOrders = await commerceSvc.RevenueOrders(museum1.Id, revFrom, revTo, "VND", 1, 20, museumStaff1Id, false);
        Check(revOrders.TotalCount == 4 && revOrders.Items.Sum(x => x.NetAmount) == vndRev.NetRevenue,
            "Revenue source orders trace 100% to NetRevenue.");

        var visitFiltered = await commerceSvc.VisitReport(museum1.Id, DateTime.SpecifyKind(revFrom, DateTimeKind.Unspecified), DateTime.SpecifyKind(revTo, DateTimeKind.Unspecified), museumStaff1Id, false, null, VisitStatus.Completed);
        Check(visitFiltered.CompletedVisits == 1 && visitFiltered.TotalVisits == 1
            && visitFiltered.StandardTourVisits + visitFiltered.PersonalizedTourVisits == visitFiltered.GuidedVisits,
            "VisitReport accepts unspecified DateTime, filters status, and exposes Standard/Personalized breakdown.");

        var badVisitStatus = false;
        try { await commerceSvc.VisitReport(museum1.Id, revFrom, revTo, museumStaff1Id, false, null, "InvalidStatus"); }
        catch (SMGS.Application.DTOs.Commerce.CommerceException ex) when (ex.StatusCode == 400) { badVisitStatus = true; }
        Check(badVisitStatus, "VisitReport rejects invalid visitStatus with 400 (UC-08).");

        // UC-18: Validate ComplaintId in ProcessRefund (404 missing, 409 closed).
        var missingComplaintRefund = false;
        try
        {
            await commerceSvc.ProcessRefund(refundableOrder.Id, staffId, new()
            {
                Approved = true,
                OverridePercentage = 10,
                Reason = "Test missing complaint",
                ComplaintId = 999999
            });
        }
        catch (SMGS.Application.DTOs.Commerce.CommerceException ex) when (ex.StatusCode == 404) { missingComplaintRefund = true; }
        Check(missingComplaintRefund, "ProcessRefund rejects unknown ComplaintId with 404 (UC-18).");

        await complaintSvc.UpdateStatusAsync(createdComplaint.Data.Id, staffId, new() { Status = ComplaintStatus.Closed, ResolutionNote = "Đóng sau hoàn tiền" });
        var closedComplaintRefund = false;
        try
        {
            await commerceSvc.ProcessRefund(refundableOrder.Id, staffId, new()
            {
                Approved = true,
                OverridePercentage = 10,
                Reason = "Test closed complaint",
                ComplaintId = createdComplaint.Data.Id
            });
        }
        catch (SMGS.Application.DTOs.Commerce.CommerceException ex) when (ex.StatusCode == 409) { closedComplaintRefund = true; }
        Check(closedComplaintRefund, "ProcessRefund rejects Closed ComplaintId with 409 (UC-18).");

        // Monitoring from/to date range checks (#23) & Vietnamese incident transition check (UC-19).
        var eventsRange = await monitoringSvc.GetEventsAsync(null, null, museum1.Id, 1, 20, museumStaff1Id, false, revFrom, revTo);
        var badEventsRange = await monitoringSvc.GetEventsAsync(null, null, museum1.Id, 1, 20, museumStaff1Id, false, revTo, revFrom);
        var badIncTransition = await monitoringSvc.UpdateIncidentStatusAsync(incId, new() { Status = IncidentStatuses.Open }, staffId);
        Check(eventsRange.StatusCode == 200 && eventsRange.Data!.TotalCount == 2 && badEventsRange.StatusCode == 400,
            "AiMonitoringService validates and filters by from/to date range (#23).");
        Check(badIncTransition.StatusCode == 400 && !badIncTransition.Message.Contains("Resolved") && !badIncTransition.Message.Contains("Open"),
            "AiMonitoringService incident invalid transition returns Vietnamese error without raw enum names (UC-19).");

        // Verify CSV export does not truncate > 100 orders (UC-05).
        var bulkMuseum = new Museum { Id = 99, Name = "Bảo tàng Bulk CSV", IsActive = true };
        db.Museums.Add(bulkMuseum);
        var bulkOrders = Enumerable.Range(1, 105).Select(i => new PurchaseOrder
        {
            Id = Guid.NewGuid(),
            BuyerId = visitorId,
            MuseumId = bulkMuseum.Id,
            ProductId = 1,
            ProductName = $"Vé #{i}",
            ProductKind = "digital",
            Amount = 10000m,
            Currency = "VND",
            Seats = 1,
            ValidityHours = 24,
            VisitDate = DateOnly.FromDateTime(DateTime.UtcNow),
            Status = "paid",
            CreatedAt = DateTime.UtcNow.AddMinutes(-30),
            PaidAt = DateTime.UtcNow.AddMinutes(-20),
            ExpiresAt = DateTime.UtcNow.AddHours(20)
        });
        db.PurchaseOrders.AddRange(bulkOrders);
        await db.SaveChangesAsync();
        var bulkCsv = await commerceSvc.ExportReport(bulkMuseum.Id, new() { ReportType = "revenue", Format = "csv", From = revFrom, To = revTo }, adminId, true);
        var bulkText = System.Text.Encoding.UTF8.GetString(bulkCsv.Content);
        var exportedOrderLines = bulkText.Split('\n', StringSplitOptions.RemoveEmptyEntries).Count(l => l.Contains(",Vé #"));
        Check(exportedOrderLines == 105, $"ExportReport must include all 105 orders without 100-row truncation (got {exportedOrderLines}).");

        var exportCsv = await commerceSvc.ExportReport(museum1.Id, new() { ReportType = "revenue", Format = "csv", From = revFrom, To = revTo }, museumStaff1Id, false);
        Check(exportCsv.Request.Status == ReportRequestStatuses.Ready && exportCsv.Content.Length > 10,
            "ReportRequest transitions Requested -> Ready with CSV bytes.");

        var exportFailed = false;
        try { await commerceSvc.ExportReport(museum1.Id, new() { ReportType = "revenue", Format = "csv", From = revTo, To = revFrom }, museumStaff1Id, false); }
        catch (SMGS.Application.DTOs.Commerce.CommerceException) { exportFailed = true; }
        var reqList = await commerceSvc.GetReportRequests(museum1.Id, museumStaff1Id, false);
        Check(exportFailed && reqList.Any(r => r.Status == ReportRequestStatuses.Failed) && reqList.Any(r => r.Status == ReportRequestStatuses.Ready),
            "Invalid ReportRequest transitions Requested -> Failed and persists request history.");

        // E2E WF-05 Refund Request Routing, <2-Day Block, Submission-Date Rate & Wallet Credit
        var todayVn = SMGS.Domain.Entities.ComplaintTags.ToVietnamDate(DateTime.UtcNow);
        var orderTooClose = new PurchaseOrder
        {
            Id = Guid.NewGuid(),
            BuyerId = visitorId,
            MuseumId = museum1.Id,
            ProductId = 1,
            ProductName = "Vé sát ngày (<2 ngày)",
            ProductKind = "admission",
            Amount = 100000m,
            Currency = "VND",
            Seats = 1,
            ValidityHours = 24,
            VisitDate = todayVn.AddDays(1),
            Status = "paid",
            CreatedAt = DateTime.UtcNow.AddHours(-1),
            PaidAt = DateTime.UtcNow.AddHours(-1),
            ExpiresAt = DateTime.UtcNow.AddHours(24)
        };
        var orderEligible100 = new PurchaseOrder
        {
            Id = Guid.NewGuid(),
            BuyerId = visitorId,
            MuseumId = museum1.Id,
            ProductId = 1,
            ProductName = "Vé vào cổng E2E 100%",
            ProductKind = "admission",
            Amount = 150000m,
            Currency = "VND",
            Seats = 1,
            ValidityHours = 24,
            VisitDate = todayVn.AddDays(3),
            Status = "paid",
            CreatedAt = DateTime.UtcNow.AddHours(-1),
            PaidAt = DateTime.UtcNow.AddHours(-1),
            ExpiresAt = DateTime.UtcNow.AddDays(4)
        };
        var orderEligible50 = new PurchaseOrder
        {
            Id = Guid.NewGuid(),
            BuyerId = visitorId,
            MuseumId = museum1.Id,
            ProductId = 1,
            ProductName = "Gói số E2E 50% duyệt trễ",
            ProductKind = "digital",
            Amount = 80000m,
            Currency = "VND",
            Seats = 1,
            ValidityHours = 24,
            VisitDate = todayVn.AddDays(2),
            Status = "paid",
            CreatedAt = DateTime.UtcNow.AddHours(-1),
            PaidAt = DateTime.UtcNow.AddHours(-1),
            ExpiresAt = DateTime.UtcNow.AddDays(3)
        };
        db.PurchaseOrders.AddRange(orderTooClose, orderEligible100, orderEligible50);
        db.Set<AdmissionTicket>().Add(new AdmissionTicket
        {
            OrderId = orderEligible100.Id,
            Code = "E2E-TKT-100",
            Quantity = 1,
            Amount = 150000m
        });
        await db.SaveChangesAsync();

        var walletBeforeE2e = (await commerceSvc.Wallet(visitorId)).Balances
            .FirstOrDefault(b => b.Currency == "VND")?.Balance ?? 0m;

        var blockedTooClose = await complaintSvc.CreateAsync(visitorId, new()
        {
            Subject = "Yêu cầu hoàn tiền sát ngày",
            Body = $"[Loại: Hoàn tiền]\n[Mã đơn: #{orderTooClose.Id}]\nXin hoàn vé sát ngày"
        });
        Check(blockedTooClose.StatusCode == 400, "Refund request for <2 days order must be rejected (400).");

        var validRefundReq = await complaintSvc.CreateAsync(visitorId, new()
        {
            Subject = "Yêu cầu hoàn tiền đơn 100%",
            Body = $"[Loại: Hoàn tiền]\n[Mã đơn: #{orderEligible100.Id}]\nĐổi kế hoạch tham quan"
        });
        Check(validRefundReq.StatusCode == 201, "Eligible >=3 days order submits refund request.");

        var duplicateRefundReq = await complaintSvc.CreateAsync(visitorId, new()
        {
            Subject = "Gửi lại lần 2",
            Body = $"[Loại: Hoàn tiền]\n[Mã đơn: #{orderEligible100.Id}]\nGửi trùng"
        });
        Check(duplicateRefundReq.StatusCode == 400, "Duplicate open refund request for same order is blocked.");

        var serviceCase = await complaintSvc.CreateAsync(visitorId, new()
        {
            Subject = "Khiếu nại dịch vụ",
            Body = "[Loại: Khiếu nại dịch vụ]\nQuầy hướng dẫn đóng sớm"
        });
        var techCase = await complaintSvc.CreateAsync(visitorId, new()
        {
            Subject = "Lỗi kỹ thuật / AI",
            Body = "[Loại: Lỗi kỹ thuật / AI]\nTTS không phát âm thanh"
        });
        Check(serviceCase.StatusCode == 201 && techCase.StatusCode == 201
            && SMGS.Domain.Entities.ComplaintTags.DetectCategory(validRefundReq.Data!.Body) == "refund"
            && SMGS.Domain.Entities.ComplaintTags.DetectCategory(serviceCase.Data!.Body) == "service"
            && SMGS.Domain.Entities.ComplaintTags.DetectCategory(techCase.Data!.Body) == "technical",
            "3 mobile categories classify cleanly into refund, service, and technical.");

        var requestedList = await commerceSvc.GetRefundList(museum1.Id, null, null, "requested", 1, 20, staffId, true);
        Check(requestedList.Items.Any(i => i.OrderId == orderEligible100.Id
                && i.ComplaintId == validRefundReq.Data.Id
                && i.RequestReason == "Đổi kế hoạch tham quan")
            && requestedList.Items.All(i => i.OrderId != orderEligible50.Id),
            "GetRefundList(scope=requested) only returns paid orders with open visitor refund requests.");

        var exec100 = await commerceSvc.ProcessRefund(orderEligible100.Id, staffId, new()
        {
            Approved = true,
            OverridePercentage = null,
            Reason = "Duyệt hoàn E2E 100%",
            ComplaintId = validRefundReq.Data.Id
        });
        Check(exec100.Approved && exec100.RefundedAmount == 150000m && exec100.Status == "cancelled",
            "Policy-based 100% refund credits full amount and cancels order.");

        var ticketAfterRefund = await db.Set<AdmissionTicket>().SingleAsync(t => t.OrderId == orderEligible100.Id);
        var complaintAfter100 = await complaintSvc.GetByIdAsync(validRefundReq.Data.Id);
        var requestedAfter100 = await commerceSvc.GetRefundList(museum1.Id, null, null, "requested", 1, 20, staffId, true);
        Check(ticketAfterRefund.CancelledAt != null
            && complaintAfter100.Data!.Status == ComplaintStatus.Resolved
            && requestedAfter100.Items.All(i => i.OrderId != orderEligible100.Id),
            "Full refund cancels AdmissionTicket, resolves linked Complaint, and removes item from pending requested queue.");

        var blockedCancelledReq = await complaintSvc.CreateAsync(visitorId, new()
        {
            Subject = "Gửi lại đơn đã hủy",
            Body = $"[Loại: Hoàn tiền]\n[Mã đơn: #{orderEligible100.Id}]\nChọn lại đơn đã hủy"
        });
        Check(blockedCancelledReq.StatusCode == 400, "Refund request on already-cancelled/refunded order is rejected (400).");

        var req50 = await complaintSvc.CreateAsync(visitorId, new()
        {
            Subject = "Yêu cầu hoàn 50%",
            Body = $"[Loại: Hoàn tiền]\n[Mã đơn: #{orderEligible50.Id}]\nXin hoàn trước 2 ngày"
        });
        Check(req50.StatusCode == 201, "2-day-before order accepted for refund request.");
        // Simulate staff reviewing 2 days later (VisitDate == todayVn, so LocalToday() would be 0%, while complaint.CreatedAt was 2 days before VisitDate => 50%).
        var trackedOrder50 = await db.PurchaseOrders.SingleAsync(o => o.Id == orderEligible50.Id);
        var trackedReq50 = await db.Complaints.SingleAsync(c => c.Id == req50.Data!.Id);
        trackedOrder50.VisitDate = todayVn;
        trackedReq50.CreatedAt = DateTime.UtcNow.AddDays(-2);
        await db.SaveChangesAsync();

        var exec50 = await commerceSvc.ProcessRefund(orderEligible50.Id, staffId, new()
        {
            Approved = true,
            OverridePercentage = null,
            Reason = "Duyệt theo ngày gửi yêu cầu (50%)",
            ComplaintId = req50.Data!.Id
        });
        Check(exec50.Approved && exec50.RefundedAmount == 40000m && exec50.Status == "cancelled",
            "Late staff review calculates 50% from complaint.CreatedAt (not LocalToday) and cancels policy-refunded order.");

        var walletAfterE2e = (await commerceSvc.Wallet(visitorId)).Balances
            .FirstOrDefault(b => b.Currency == "VND")?.Balance ?? 0m;
        Check(walletAfterE2e == walletBeforeE2e + 190000m,
            $"Wallet balance reflects both 100% and 50% refunds (before={walletBeforeE2e}, after={walletAfterE2e}).");

        // Regression checks for OrderResponse metadata + legacy duplicate/expired refund complaints (#REQ-3 case).
        var ordersDto = (await commerceSvc.Orders(visitorId, 1, 100))
            .Concat(await commerceSvc.Orders(visitorId, 2, 100))
            .ToList();
        var dto100 = ordersDto.Single(o => o.Id == orderEligible100.Id);
        Check(dto100.RefundedAmount == 150000m && dto100.CancelledAt != null,
            "OrderResponse exposes RefundedAmount and CancelledAt for mobile refund filtering.");

        var expiredLegacyOrder = new PurchaseOrder
        {
            Id = Guid.NewGuid(),
            BuyerId = visitorId,
            MuseumId = museum1.Id,
            ProductId = 1,
            ProductName = "Đơn cũ quá hạn",
            ProductKind = "digital",
            Amount = 60000m,
            Currency = "VND",
            Seats = 1,
            ValidityHours = 24,
            VisitDate = todayVn.AddDays(-1),
            Status = "paid",
            CreatedAt = DateTime.UtcNow.AddDays(-3),
            PaidAt = DateTime.UtcNow.AddDays(-3),
            ExpiresAt = DateTime.UtcNow.AddDays(-2)
        };
        db.PurchaseOrders.Add(expiredLegacyOrder);
        var legacyDup1 = new Complaint
        {
            VisitorId = visitorId,
            Subject = "Đơn cũ trùng #1",
            Body = $"[Mã đơn: #{expiredLegacyOrder.Id}]\nhhhh",
            Status = ComplaintStatus.InProgress,
            CreatedAt = DateTime.UtcNow.AddDays(-2)
        };
        var legacyDup2 = new Complaint
        {
            VisitorId = visitorId,
            Subject = "Đơn cũ trùng #2",
            Body = $"[Mã đơn: #{expiredLegacyOrder.Id}]\naaaa",
            Status = ComplaintStatus.New,
            CreatedAt = DateTime.UtcNow.AddDays(-1)
        };
        db.Complaints.AddRange(legacyDup1, legacyDup2);
        await db.SaveChangesAsync();

        var legacyRequested = await commerceSvc.GetRefundList(museum1.Id, null, null, "requested", 1, 20, staffId, true);
        Check(legacyRequested.Items.Any(i => i.OrderId == expiredLegacyOrder.Id && i.ComplaintId == legacyDup2.Id),
            "Expired legacy refund request still surfaces in requested scope for staff closure.");

        var closedLegacy = await commerceSvc.ProcessRefund(expiredLegacyOrder.Id, staffId, new()
        {
            Approved = false,
            Reason = "Đơn đã quá ngày tham quan, không đủ điều kiện hoàn tiền",
            ComplaintId = legacyDup2.Id
        });
        Check(!closedLegacy.Approved && closedLegacy.RefundedAmount == 0m && closedLegacy.Status == "paid",
            "Closing ineligible refund request leaves money/order untouched.");

        var dup1Reloaded = await db.Complaints.AsNoTracking().SingleAsync(c => c.Id == legacyDup1.Id);
        var dup2Reloaded = await db.Complaints.AsNoTracking().SingleAsync(c => c.Id == legacyDup2.Id);
        var requestedAfterClose = await commerceSvc.GetRefundList(museum1.Id, null, null, "requested", 1, 20, staffId, true);
        Check(dup1Reloaded.Status == ComplaintStatus.Closed
            && dup2Reloaded.Status == ComplaintStatus.Closed
            && requestedAfterClose.Items.All(i => i.OrderId != expiredLegacyOrder.Id),
            "Closing an order's refund request closes all duplicate open complaints for that order.");

        Console.WriteLine("PASS: GuideHistoryService, DashboardService, ComplaintStatusHistory, Staff Refund, E2E 3-way Routing, Submission-Date Policy & Wallet Credit checks.");
    }
}
