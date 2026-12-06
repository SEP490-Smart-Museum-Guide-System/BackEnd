using Microsoft.EntityFrameworkCore;
using SMGS.Application.DTOs.Commerce;
using SMGS.Application.DTOs.Common;
using SMGS.Domain.Entities;

namespace SMGS.Infrastructure.Services;

public partial class CommerceService
{
    private static DateTime? NormalizeUtc(DateTime? value) =>
        value.HasValue
            ? (value.Value.Kind == DateTimeKind.Unspecified
                ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc)
                : value.Value.ToUniversalTime())
            : null;

    private async Task<PurchaseOrder> LockOrLoadOrderAsync(Guid id) =>
        db.Database.IsNpgsql()
            ? await LockOrder(id)
            : await db.PurchaseOrders.SingleOrDefaultAsync(o => o.Id == id)
                ?? throw new CommerceException("Không tìm thấy đơn hàng.", 404);

    public async Task<PaginatedResponseDto<RefundListItemDto>> GetRefundList(
        int? museumId,
        DateTime? fromUtc,
        DateTime? toUtc,
        string? scope,
        int page,
        int pageSize,
        Guid staff,
        bool isPrivileged)
    {
        if (staff == Guid.Empty)
            throw new CommerceException("Vui lòng đăng nhập.", 401);

        var from = NormalizeUtc(fromUtc);
        var to = NormalizeUtc(toUtc);
        if (from.HasValue && to.HasValue && to.Value <= from.Value)
            throw new CommerceException("Khoảng thời gian lọc không hợp lệ (to phải lớn hơn from).");

        var query = db.PurchaseOrders.AsNoTracking().AsQueryable();

        if (!isPrivileged)
        {
            if (museumId.HasValue)
            {
                await StaffAccess(museumId.Value, staff, false);
                query = query.Where(o => o.MuseumId == museumId.Value);
            }
            else
            {
                var managedMuseumIds = await db.StaffAssignments.AsNoTracking()
                    .Where(a => a.UserId == staff && a.GalleryId == null && a.ArtifactId == null)
                    .Select(a => a.MuseumId)
                    .Distinct()
                    .ToListAsync();
                if (managedMuseumIds.Count == 0)
                    throw new CommerceException("Bạn không được phân công quản lý bảo tàng nào.", 403);
                query = query.Where(o => managedMuseumIds.Contains(o.MuseumId));
            }
        }
        else if (museumId.HasValue)
        {
            query = query.Where(o => o.MuseumId == museumId.Value);
        }

        var normalizedScope = (scope ?? "refunded").Trim().ToLowerInvariant();
        var activeRefundComplaints = (await db.Complaints.AsNoTracking()
            .Where(c => c.Status == ComplaintStatus.New || c.Status == ComplaintStatus.InProgress)
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync())
            .Where(c => ComplaintTags.IsRefundRequest(c.Body) && ComplaintTags.ExtractOrderRef(c.Body) is not null)
            .ToList();

        List<PurchaseOrder> rows;
        int totalCount;
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        if (normalizedScope == "requested")
        {
            var requestedQuery = query.Where(o => o.Status == "paid" || o.Status == "cancelled");
            if (from.HasValue)
                requestedQuery = requestedQuery.Where(o => o.CreatedAt >= from.Value);
            if (to.HasValue)
                requestedQuery = requestedQuery.Where(o => o.CreatedAt < to.Value);

            var candidateOrders = await requestedQuery.ToListAsync();
            var matched = candidateOrders
                .Select(o => new
                {
                    Order = o,
                    Complaint = activeRefundComplaints.FirstOrDefault(c =>
                        c.VisitorId == o.BuyerId && ComplaintTags.MatchesOrder(c.Body, o.Id))
                })
                .Where(x => x.Complaint is not null)
                .OrderByDescending(x => x.Complaint!.CreatedAt)
                .ThenBy(x => x.Order.Id)
                .ToList();

            totalCount = matched.Count;
            rows = matched
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .Select(x => x.Order)
                .ToList();
        }
        else
        {
            query = normalizedScope switch
            {
                "eligible" => query.Where(o => o.Status == "paid" && o.RefundedAmount < o.Amount && o.CancelledAt == null),
                "all" => query.Where(o => o.Status == "cancelled" || o.RefundedAmount > 0 || o.DigitalCancelledAt != null || o.Status == "paid"),
                _ => query.Where(o => o.Status == "cancelled" || o.RefundedAmount > 0 || o.DigitalCancelledAt != null)
            };

            if (from.HasValue)
                query = query.Where(o => (o.CancelledAt ?? o.CreatedAt) >= from.Value);
            if (to.HasValue)
                query = query.Where(o => (o.CancelledAt ?? o.CreatedAt) < to.Value);

            totalCount = await query.CountAsync();

            rows = await query
                .OrderByDescending(o => o.CancelledAt ?? o.PaidAt ?? o.CreatedAt)
                .ThenBy(o => o.Id)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();
        }

        var museumIds = rows.Select(o => o.MuseumId).Distinct().ToArray();
        var museumNames = museumIds.Length == 0
            ? new Dictionary<int, string>()
            : await db.Museums.AsNoTracking()
                .Where(m => museumIds.Contains(m.Id))
                .ToDictionaryAsync(m => m.Id, m => m.Name);

        var orderIds = rows.Select(o => o.Id).ToArray();
        var refundNotes = orderIds.Length == 0
            ? new Dictionary<Guid, string>()
            : (await db.WalletTransactions.AsNoTracking()
                .Where(w => w.OrderId != null && orderIds.Contains(w.OrderId.Value) && w.Type == "refund")
                .OrderByDescending(w => w.CreatedAt)
                .ToListAsync())
                .GroupBy(w => w.OrderId!.Value)
                .ToDictionary(g => g.Key, g => g.First().Description);

        var items = rows.Select(o =>
        {
            var linkedComplaint = activeRefundComplaints.FirstOrDefault(c =>
                c.VisitorId == o.BuyerId && ComplaintTags.MatchesOrder(c.Body, o.Id));
            return new RefundListItemDto(
                o.Id,
                o.MuseumId,
                museumNames.GetValueOrDefault(o.MuseumId, $"Bảo tàng #{o.MuseumId}"),
                o.ProductName,
                o.ProductKind,
                o.BuyerName,
                o.VisitDate,
                o.Amount,
                o.RefundedAmount,
                o.Currency,
                o.Status,
                o.CreatedAt,
                o.PaidAt,
                o.CancelledAt,
                refundNotes.GetValueOrDefault(o.Id),
                linkedComplaint?.Id,
                linkedComplaint?.CreatedAt,
                linkedComplaint is null ? null : ComplaintTags.StripMetadataLines(linkedComplaint.Body));
        }).ToList();

        return new PaginatedResponseDto<RefundListItemDto>
        {
            Items = items,
            Page = page,
            PageSize = pageSize,
            TotalCount = totalCount
        };
    }

    public async Task<RefundExecutionResponse> ProcessRefund(Guid orderId, Guid staffId, ProcessRefundRequest request)
    {
        if (staffId == Guid.Empty)
            throw new CommerceException("Vui lòng đăng nhập.", 401);

        var cleanReason = request.Reason?.Trim() ?? string.Empty;
        if (cleanReason.Length < 3)
            throw new CommerceException("Vui lòng nhập lý do xử lý hoàn tiền tối thiểu 3 ký tự.");

        var useTx = db.Database.IsNpgsql() || !string.Equals(db.Database.ProviderName, "Microsoft.EntityFrameworkCore.InMemory", StringComparison.Ordinal);
        await using var tx = useTx ? await db.Database.BeginTransactionAsync() : null;

        var order = await LockOrLoadOrderAsync(orderId);
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        Complaint? complaint = null;
        if (request.ComplaintId.HasValue)
        {
            complaint = await db.Complaints.SingleOrDefaultAsync(c => c.Id == request.ComplaintId.Value)
                ?? throw new CommerceException("Không tìm thấy khiếu nại liên kết với yêu cầu hoàn tiền.", 404);
            if (complaint.Status == ComplaintStatus.Closed)
                throw new CommerceException("Khiếu nại liên kết đã được đóng, không thể xử lý hoàn tiền bổ sung.", 409);
        }

        // Load all open refund complaints linked to this order so duplicate requests (e.g. from legacy flows) are closed together.
        var matchingOpenComplaints = (await db.Complaints
            .Where(c => c.VisitorId == order.BuyerId
                && (c.Status == ComplaintStatus.New || c.Status == ComplaintStatus.InProgress))
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync())
            .Where(c => ComplaintTags.IsRefundRequest(c.Body) && ComplaintTags.MatchesOrder(c.Body, order.Id))
            .ToList();

        if (complaint is not null
            && complaint.Status != ComplaintStatus.Resolved
            && complaint.Status != ComplaintStatus.Closed
            && matchingOpenComplaints.All(c => c.Id != complaint.Id))
        {
            matchingOpenComplaints.Insert(0, complaint);
        }

        if (request.Approved)
        {
            if (order.Status == "cancelled" || order.CancelledAt != null)
                throw new CommerceException("Đơn hàng đã được hủy trước đó.", 409);
            if (order.Status != "paid")
                throw new CommerceException("Chỉ có thể hoàn tiền cho đơn hàng đã thanh toán.", 400);
            if (order.RefundedAmount >= order.Amount)
                throw new CommerceException("Đơn hàng này đã được hoàn toàn bộ tiền trước đó.", 409);
        }
        else
        {
            if (order.Status != "paid" && order.Status != "cancelled")
                throw new CommerceException("Chỉ có thể hoàn tiền cho đơn hàng đã thanh toán.", 400);
            if ((order.Status == "cancelled" || order.CancelledAt != null || order.RefundedAmount >= order.Amount)
                && matchingOpenComplaints.Count == 0)
            {
                throw new CommerceException("Đơn hàng đã được hủy hoặc hoàn toàn bộ tiền trước đó.", 409);
            }
        }

        decimal refundAmount = 0m;

        if (request.Approved)
        {
            decimal rate;
            if (request.OverridePercentage.HasValue)
            {
                rate = request.OverridePercentage.Value / 100m;
            }
            else
            {
                var referenceDate = ComplaintTags.ToVietnamDate(complaint?.CreatedAt ?? now);
                var daysBefore = order.VisitDate.DayNumber - referenceDate.DayNumber;
                rate = daysBefore >= 3 ? 1m : daysBefore == 2 ? 0.5m : 0m;
            }

            var remaining = order.Amount - order.RefundedAmount;
            var calculated = decimal.Round(order.Amount * rate, 2, MidpointRounding.AwayFromZero);
            refundAmount = Math.Min(remaining, calculated);

            if (refundAmount <= 0m)
                throw new CommerceException("Số tiền hoàn bằng 0 theo chính sách hiện tại. Hãy nhập tỷ lệ hoàn hoặc chọn từ chối.", 400);

            db.WalletTransactions.Add(new WalletTransaction
            {
                UserId = order.BuyerId,
                OrderId = order.Id,
                Amount = refundAmount,
                Currency = order.Currency,
                Type = "refund",
                Description = $"Nhân viên duyệt hoàn tiền đơn {order.Id:N}: {cleanReason}",
                CreatedAt = now
            });

            order.RefundedAmount += refundAmount;
            var cancelWholeOrder = !request.OverridePercentage.HasValue || order.RefundedAmount >= order.Amount;
            if (cancelWholeOrder)
            {
                order.Status = "cancelled";
                order.CancelledAt ??= now;

                var admissionTicket = await db.Set<AdmissionTicket>().SingleOrDefaultAsync(t => t.OrderId == order.Id);
                if (admissionTicket is not null && admissionTicket.CancelledAt is null)
                {
                    admissionTicket.CancelledAt = now;
                    admissionTicket.RefundedAmount = Math.Max(
                        admissionTicket.RefundedAmount,
                        Math.Min(admissionTicket.Amount, refundAmount));
                }
            }
        }

        var nextComplaintStatus = request.Approved ? ComplaintStatus.Resolved : ComplaintStatus.Closed;
        var nextResolutionNote = request.Approved
            ? $"Đã duyệt hoàn {refundAmount:N0} {order.Currency}: {cleanReason}"
            : $"Đóng yêu cầu không đủ điều kiện hoàn tiền: {cleanReason}";

        foreach (var openComplaint in matchingOpenComplaints)
        {
            var prevStatus = openComplaint.Status;
            openComplaint.AssignedTo ??= staffId;
            openComplaint.Status = nextComplaintStatus;
            openComplaint.ResolutionNote = nextResolutionNote;
            openComplaint.UpdatedAt = now;
            openComplaint.ResolvedAt ??= now;

            db.ComplaintStatusHistories.Add(new ComplaintStatusHistory
            {
                ComplaintId = openComplaint.Id,
                FromStatus = prevStatus,
                ToStatus = nextComplaintStatus,
                ChangedBy = staffId,
                Note = nextResolutionNote,
                ChangedAt = now
            });
        }

        await db.SaveChangesAsync();
        var balance = await db.WalletTransactions
            .Where(t => t.UserId == order.BuyerId && t.Currency == order.Currency)
            .SumAsync(t => (decimal?)t.Amount) ?? 0m;
        if (tx is not null) await tx.CommitAsync();

        var message = request.Approved
            ? $"Đã hoàn {refundAmount:N0} {order.Currency} vào ví khách tham quan."
            : "Đã đóng yêu cầu hoàn tiền không đủ điều kiện.";

        if (notifications is not null && order.BuyerId != Guid.Empty)
        {
            await notifications.NotifyUserAsync(
                order.BuyerId,
                NotificationTypes.RefundProcessed,
                request.Approved ? "Yêu cầu hoàn tiền đã được duyệt" : "Yêu cầu hoàn tiền đã được đóng",
                request.Approved
                    ? $"Đơn hàng {order.ProductName} đã được hoàn {refundAmount:N0} {order.Currency} vào ví. Lý do: {cleanReason}"
                    : $"Yêu cầu hoàn tiền cho đơn hàng {order.ProductName} đã được đóng vì không đủ điều kiện. Lý do: {cleanReason}",
                NotificationReferenceTypes.PurchaseOrder,
                order.Id.ToString(),
                $"/orders/{order.Id}",
                order.MuseumId);
        }

        return new RefundExecutionResponse(
            order.Id,
            request.Approved,
            refundAmount,
            order.Currency,
            order.Status,
            balance,
            message,
            now);
    }
}
