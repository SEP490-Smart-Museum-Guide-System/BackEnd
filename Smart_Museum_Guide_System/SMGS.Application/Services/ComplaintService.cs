using SMGS.Application.DTOs.Common;
using SMGS.Application.DTOs.Complaint.Request;
using SMGS.Application.DTOs.Complaint.Response;
using SMGS.Application.DTOs.Monitoring;
using SMGS.Application.Interfaces;
using SMGS.Domain.Entities;
using SMGS.Domain.Interfaces;

namespace SMGS.Application.Services;

public class ComplaintService(
    IComplaintRepository complaintRepo,
    INotificationPublisher? notifications = null,
    IAiMonitoringService? monitoring = null) : IComplaintService
{
    // ─────────────────────────── Visitor ───────────────────────────

    public async Task<ResponseDto<ComplaintResponseDto>> CreateAsync(Guid visitorId, CreateComplaintRequestDto dto)
    {
        var subject = dto.Subject.Trim();
        var body = dto.Body.Trim();
        if (subject.Length == 0 || body.Length == 0)
            return ResponseDto<ComplaintResponseDto>.Fail("Tiêu đề và nội dung không được để trống.", 400);

        var refundValidationError = await complaintRepo.ValidateRefundRequestAsync(visitorId, body);
        if (!string.IsNullOrWhiteSpace(refundValidationError))
            return ResponseDto<ComplaintResponseDto>.Fail(refundValidationError, 400);

        var category = ComplaintTags.DetectCategory(body);
        var created = await complaintRepo.CreateAsync(new Complaint
        {
            VisitorId = visitorId,
            Subject = subject,
            Body = body,
            Status = ComplaintStatus.New,
            CreatedAt = DateTime.UtcNow
        });

        var initialHistory = new ComplaintStatusHistory
        {
            ComplaintId = created.Id,
            FromStatus = null,
            ToStatus = ComplaintStatus.New,
            ChangedBy = visitorId,
            Note = category == "refund" ? "Khách gửi yêu cầu hoàn tiền đơn hàng." : "Khách gửi yêu cầu hỗ trợ mới.",
            ChangedAt = created.CreatedAt
        };
        await complaintRepo.AddStatusHistoryAsync(initialHistory);
        if (!created.StatusHistories.Contains(initialHistory))
            created.StatusHistories.Add(initialHistory);

        var mapped = await MapWithUserAsync(created);

        if (notifications is not null)
        {
            var museumSuffix = string.IsNullOrWhiteSpace(mapped.MuseumName)
                ? string.Empty
                : $" tại {mapped.MuseumName}";
            var (notifTitle, notifBody, actionUrl) = category switch
            {
                "refund" => (
                    $"Yêu cầu hoàn tiền mới: {created.Subject}",
                    $"Khách tham quan vừa gửi yêu cầu hoàn tiền cho đơn hàng{museumSuffix}: \"{created.Subject}\".",
                    "/refunds"),
                "technical" => (
                    $"Báo lỗi kỹ thuật / AI mới: {created.Subject}",
                    $"Khách tham quan vừa báo cáo sự cố kỹ thuật hoặc AI: \"{created.Subject}\".",
                    "/operations"),
                _ => (
                    $"Yêu cầu hỗ trợ mới: {created.Subject}",
                    $"Khách tham quan vừa gửi một khiếu nại / yêu cầu hỗ trợ mới cần xử lý: \"{created.Subject}\".",
                    $"/complaints/{created.Id}")
            };

            await notifications.NotifySystemStaffAsync(
                visitorId,
                NotificationTypes.ComplaintCreated,
                notifTitle,
                notifBody,
                NotificationReferenceTypes.Complaint,
                created.Id.ToString(),
                actionUrl);
        }

        if (category == "technical")
        {
            var reportedArtifactId = ComplaintTags.ExtractArtifactId(body);
            if (monitoring is not null)
            {
                try
                {
                    await monitoring.RecordEventAsync(new RecordAiEventRequest(
                        AiServiceNames.Chatbot,
                        "VisitorReport",
                        AiEventStatuses.Fallback,
                        mapped.MuseumId,
                        reportedArtifactId,
                        visitorId,
                        0,
                        $"Khách báo sai thông tin AI: {created.Subject}",
                        body,
                        AutoCreateIncident: true,
                        IncidentTitle: $"Khách báo sai thông tin AI: {created.Subject}",
                        IncidentSeverity: IncidentSeverities.High));
                }
                catch
                {
                    // Không để lỗi ghi nhận incident làm hỏng luồng gửi phản ánh của khách.
                }
            }

            if (notifications is not null && reportedArtifactId.HasValue)
            {
                try
                {
                    await notifications.NotifyArtifactCuratorsAsync(
                        reportedArtifactId.Value,
                        visitorId,
                        NotificationTypes.ComplaintCreated,
                        $"Khách báo sai thông tin AI: {created.Subject}",
                        $"Khách tham quan vừa báo cáo phản hồi của Trợ lý AI có thể chưa chính xác tại hiện vật #{reportedArtifactId.Value}. Vui lòng rà soát Nhật ký hỏi đáp AI.",
                        NotificationReferenceTypes.Complaint,
                        created.Id.ToString(),
                        "/guide-logs");
                }
                catch
                {
                    // Không để lỗi thông báo Curator làm hỏng phản hồi cho khách.
                }
            }
        }

        return ResponseDto<ComplaintResponseDto>.Success(mapped, "Đã gửi yêu cầu hỗ trợ.", 201);
    }

    public async Task<ResponseDto<PaginatedResponseDto<ComplaintResponseDto>>> GetMineAsync(
        Guid visitorId, string? status, int page, int pageSize)
    {
        (page, pageSize) = Paging.Normalize(page, pageSize);
        var (items, total) = await complaintRepo.GetPagedAsync(visitorId, status, null, page, pageSize);
        return await PagedAsync(items, total, page, pageSize);
    }

    public async Task<ResponseDto<ComplaintResponseDto>> GetMineByIdAsync(int id, Guid visitorId)
    {
        var complaint = await complaintRepo.GetByIdAsync(id);
        if (complaint is null || complaint.VisitorId != visitorId)
            return ResponseDto<ComplaintResponseDto>.Fail("Không tìm thấy yêu cầu hỗ trợ.", 404);

        return ResponseDto<ComplaintResponseDto>.Success(await MapWithUserAsync(complaint));
    }

    // ─────────────────────────── System Staff ───────────────────────────

    private static DateTime NormalizeUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    private static string StatusLabel(string status) => status switch
    {
        ComplaintStatus.New => "Mới tiếp nhận",
        ComplaintStatus.InProgress => "Đang xử lý",
        ComplaintStatus.Resolved => "Đã xử lý",
        ComplaintStatus.Closed => "Đã đóng",
        _ => status
    };

    public async Task<ResponseDto<PaginatedResponseDto<ComplaintResponseDto>>> GetAllAsync(
        string? status, Guid? assignedTo, int page, int pageSize, DateTime? from = null, DateTime? to = null)
    {
        DateTime? fromUtc = from.HasValue ? NormalizeUtc(from.Value) : null;
        DateTime? toUtc = to.HasValue ? NormalizeUtc(to.Value) : null;
        if (fromUtc.HasValue && toUtc.HasValue && fromUtc.Value >= toUtc.Value)
            return ResponseDto<PaginatedResponseDto<ComplaintResponseDto>>.Fail(
                "Khoảng thời gian lọc không hợp lệ (từ ngày phải nhỏ hơn đến ngày).", 400);

        (page, pageSize) = Paging.Normalize(page, pageSize);
        var (items, total) = await complaintRepo.GetPagedAsync(null, status, assignedTo, page, pageSize, fromUtc, toUtc);
        return await PagedAsync(items, total, page, pageSize);
    }

    public async Task<ResponseDto<ComplaintResponseDto>> GetByIdAsync(int id)
    {
        var complaint = await complaintRepo.GetByIdAsync(id);
        return complaint is null
            ? ResponseDto<ComplaintResponseDto>.Fail("Không tìm thấy yêu cầu hỗ trợ.", 404)
            : ResponseDto<ComplaintResponseDto>.Success(await MapWithUserAsync(complaint));
    }

    public async Task<ResponseDto<ComplaintResponseDto>> AssignToMeAsync(int id, Guid staffId)
    {
        var complaint = await complaintRepo.GetByIdAsync(id);
        if (complaint is null)
            return ResponseDto<ComplaintResponseDto>.Fail("Không tìm thấy yêu cầu hỗ trợ.", 404);

        if (complaint.Status is ComplaintStatus.Resolved or ComplaintStatus.Closed)
            return ResponseDto<ComplaintResponseDto>.Fail("Yêu cầu đã được xử lý xong.", 400);

        if (complaint.AssignedTo.HasValue && complaint.AssignedTo.Value != staffId)
            return ResponseDto<ComplaintResponseDto>.Fail("Yêu cầu hỗ trợ này đã được nhân viên khác tiếp nhận.", 409);

        if (complaint.AssignedTo == staffId && complaint.Status == ComplaintStatus.InProgress)
            return ResponseDto<ComplaintResponseDto>.Success(await MapWithUserAsync(complaint), "Đã nhận xử lý yêu cầu.");

        var previousStatus = complaint.Status;
        complaint.AssignedTo = staffId;
        if (complaint.Status == ComplaintStatus.New)
            complaint.Status = ComplaintStatus.InProgress;
        complaint.UpdatedAt = DateTime.UtcNow;

        await complaintRepo.UpdateAsync(complaint);

        var assignHistory = new ComplaintStatusHistory
        {
            ComplaintId = complaint.Id,
            FromStatus = previousStatus,
            ToStatus = complaint.Status,
            ChangedBy = staffId,
            Note = "Nhân viên tiếp nhận xử lý yêu cầu.",
            ChangedAt = complaint.UpdatedAt.Value
        };
        await complaintRepo.AddStatusHistoryAsync(assignHistory);
        if (!complaint.StatusHistories.Contains(assignHistory))
            complaint.StatusHistories.Add(assignHistory);

        return ResponseDto<ComplaintResponseDto>.Success(await MapWithUserAsync(complaint), "Đã nhận xử lý yêu cầu.");
    }

    public async Task<ResponseDto<ComplaintResponseDto>> UpdateStatusAsync(
        int id, Guid staffId, UpdateComplaintStatusRequestDto dto)
    {
        var complaint = await complaintRepo.GetByIdAsync(id);
        if (complaint is null)
            return ResponseDto<ComplaintResponseDto>.Fail("Không tìm thấy yêu cầu hỗ trợ.", 404);

        if (!IsValidTransition(complaint.Status, dto.Status))
            return ResponseDto<ComplaintResponseDto>.Fail(
                $"Không thể chuyển trạng thái từ \"{StatusLabel(complaint.Status)}\" sang \"{StatusLabel(dto.Status)}\".", 400);

        var cleanNote = string.IsNullOrWhiteSpace(dto.ResolutionNote) ? null : dto.ResolutionNote.Trim();
        if (complaint.Status == ComplaintStatus.InProgress && dto.Status == ComplaintStatus.InProgress && cleanNote is null)
            return ResponseDto<ComplaintResponseDto>.Fail(
                "Vui lòng nhập nội dung phản hồi / cập nhật tiến độ cho khách hàng.", 400);

        var previousStatus = complaint.Status;
        complaint.Status = dto.Status;
        complaint.AssignedTo ??= staffId;
        if (cleanNote is not null)
            complaint.ResolutionNote = cleanNote;
        complaint.UpdatedAt = DateTime.UtcNow;
        if (dto.Status is ComplaintStatus.Resolved or ComplaintStatus.Closed)
            complaint.ResolvedAt ??= DateTime.UtcNow;

        await complaintRepo.UpdateAsync(complaint);

        var statusHistory = new ComplaintStatusHistory
        {
            ComplaintId = complaint.Id,
            FromStatus = previousStatus,
            ToStatus = complaint.Status,
            ChangedBy = staffId,
            Note = cleanNote,
            ChangedAt = complaint.UpdatedAt.Value
        };
        await complaintRepo.AddStatusHistoryAsync(statusHistory);
        if (!complaint.StatusHistories.Contains(statusHistory))
            complaint.StatusHistories.Add(statusHistory);

        if (notifications is not null && complaint.VisitorId != Guid.Empty)
        {
            var statusLabel = complaint.Status switch
            {
                ComplaintStatus.InProgress => "Đang được xử lý",
                ComplaintStatus.Resolved => "Đã được giải quyết",
                ComplaintStatus.Closed => "Đã đóng",
                _ => complaint.Status
            };
            var noteSuffix = string.IsNullOrWhiteSpace(complaint.ResolutionNote)
                ? string.Empty
                : $" Ghi chú: {complaint.ResolutionNote}";
            await notifications.NotifyUserAsync(
                complaint.VisitorId,
                NotificationTypes.ComplaintStatusUpdated,
                $"Cập nhật yêu cầu hỗ trợ: {statusLabel}",
                $"Yêu cầu hỗ trợ \"{complaint.Subject}\" của bạn đã chuyển sang trạng thái: {statusLabel}.{noteSuffix}",
                NotificationReferenceTypes.Complaint,
                complaint.Id.ToString(),
                $"/complaints/me/{complaint.Id}");
        }

        return ResponseDto<ComplaintResponseDto>.Success(await MapWithUserAsync(complaint), "Đã cập nhật trạng thái.");
    }

    // ─────────────────────────── Helpers ───────────────────────────

    /// <summary>
    /// New → InProgress | Closed
    /// InProgress → InProgress (cập nhật tiến độ) | Resolved | Closed
    /// Resolved → Closed | InProgress (mở lại)
    /// Closed → (kết thúc)
    /// </summary>
    private static bool IsValidTransition(string from, string to) => (from, to) switch
    {
        (ComplaintStatus.New, ComplaintStatus.InProgress) => true,
        (ComplaintStatus.New, ComplaintStatus.Closed) => true,
        (ComplaintStatus.InProgress, ComplaintStatus.InProgress) => true,
        (ComplaintStatus.InProgress, ComplaintStatus.Resolved) => true,
        (ComplaintStatus.InProgress, ComplaintStatus.Closed) => true,
        (ComplaintStatus.Resolved, ComplaintStatus.Closed) => true,
        (ComplaintStatus.Resolved, ComplaintStatus.InProgress) => true,
        _ => false
    };

    private async Task<ComplaintResponseDto> MapWithUserAsync(Complaint c)
    {
        var names = await complaintRepo.GetUserNamesAsync([c.VisitorId]);
        var museums = await complaintRepo.GetComplaintMuseumsAsync([c]);
        return MapToDto(c, names, museums);
    }

    private async Task<ResponseDto<PaginatedResponseDto<ComplaintResponseDto>>> PagedAsync(
        IList<Complaint> items, int total, int page, int pageSize)
    {
        var names = await complaintRepo.GetUserNamesAsync(items.Select(i => i.VisitorId));
        var museums = await complaintRepo.GetComplaintMuseumsAsync(items);
        return ResponseDto<PaginatedResponseDto<ComplaintResponseDto>>.Success(new()
        {
            Items = items.Select(i => MapToDto(i, names, museums)).ToList(),
            Page = page,
            PageSize = pageSize,
            TotalCount = total
        });
    }

    private static ComplaintResponseDto MapToDto(
        Complaint c,
        IReadOnlyDictionary<Guid, string>? names = null,
        IReadOnlyDictionary<int, (int MuseumId, string MuseumName)>? museums = null)
    {
        string? visitorName = null;
        if (names is not null && names.TryGetValue(c.VisitorId, out var resolvedName) && !string.IsNullOrWhiteSpace(resolvedName))
            visitorName = resolvedName;

        int? museumId = null;
        string? museumName = null;
        if (museums is not null && museums.TryGetValue(c.Id, out var museum))
        {
            museumId = museum.MuseumId;
            museumName = museum.MuseumName;
        }

        return new()
        {
            Id = c.Id,
            VisitorId = c.VisitorId,
            VisitorName = visitorName,
            MuseumId = museumId,
            MuseumName = museumName,
            Subject = c.Subject,
            Body = c.Body,
            Status = c.Status,
            AssignedTo = c.AssignedTo,
            ResolutionNote = c.ResolutionNote,
            CreatedAt = c.CreatedAt,
            UpdatedAt = c.UpdatedAt,
            ResolvedAt = c.ResolvedAt,
            StatusHistories = c.StatusHistories
                .OrderBy(h => h.ChangedAt)
                .ThenBy(h => h.Id)
                .Select(h => new ComplaintStatusHistoryDto(
                    h.Id,
                    h.ComplaintId,
                    h.FromStatus,
                    h.ToStatus,
                    h.ChangedBy,
                    h.Note,
                    h.ChangedAt))
                .ToList()
        };
    }
}
