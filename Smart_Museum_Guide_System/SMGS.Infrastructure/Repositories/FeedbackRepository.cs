using Microsoft.EntityFrameworkCore;
using SMGS.Domain.Entities;
using SMGS.Domain.Interfaces;
using SMGS.Infrastructure.Data;
using SMGS.Infrastructure.Services;

namespace SMGS.Infrastructure.Repositories;

public class VisitRepository(ApplicationDbContext db, TimeProvider? clock = null) : IVisitRepository
{
    private DateTime UtcNow => (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    public async Task<Visit?> GetByIdAsync(int id) =>
        await db.Visits.Include(v => v.Feedback).FirstOrDefaultAsync(v => v.Id == id);

    public async Task<Visit?> GetActiveVisitAsync(Guid visitorId, int museumId)
    {
        await VisitProgressService.ExpireStaleVisitsAsync(db, UtcNow, visitorId: visitorId, museumId: museumId);
        return await db.Visits.FirstOrDefaultAsync(v =>
            v.VisitorId == visitorId && v.MuseumId == museumId && v.Status == VisitStatus.InProgress);
    }

    public async Task<(IList<Visit> Items, int TotalCount)> GetPagedAsync(
        Guid? visitorId, int? museumId, string? status, int page, int pageSize)
    {
        if (visitorId.HasValue || museumId.HasValue || string.Equals(status, VisitStatus.InProgress, StringComparison.OrdinalIgnoreCase))
        {
            await VisitProgressService.ExpireStaleVisitsAsync(db, UtcNow, visitorId: visitorId, museumId: museumId);
        }
        var query = db.Visits.Include(v => v.Feedback).AsNoTracking().AsQueryable();

        if (visitorId.HasValue) query = query.Where(v => v.VisitorId == visitorId.Value);
        if (museumId.HasValue) query = query.Where(v => v.MuseumId == museumId.Value);
        if (!string.IsNullOrWhiteSpace(status)) query = query.Where(v => v.Status == status);

        var total = await query.CountAsync();
        var items = await query
            .OrderByDescending(v => v.StartedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        return (items, total);
    }

    public async Task<Visit> CreateAsync(Visit visit)
    {
        db.Visits.Add(visit);
        await db.SaveChangesAsync();
        return visit;
    }

    public async Task UpdateAsync(Visit visit)
    {
        db.Visits.Update(visit);
        await db.SaveChangesAsync();
    }
}

public class FeedbackRepository(ApplicationDbContext db) : IFeedbackRepository
{
    private IQueryable<VisitFeedback> WithDetails() =>
        db.VisitFeedbacks.Include(f => f.Visit).Include(f => f.StaffResponse);

    public async Task<VisitFeedback?> GetByIdAsync(int id) =>
        await WithDetails().FirstOrDefaultAsync(f => f.Id == id);

    public async Task<VisitFeedback?> GetByVisitIdAsync(int visitId) =>
        await WithDetails().FirstOrDefaultAsync(f => f.VisitId == visitId);

    public Task<(IList<VisitFeedback> Items, int TotalCount)> GetPagedByMuseumAsync(
        int museumId, string? moderationStatus, int page, int pageSize) =>
        PageAsync(WithDetails().Where(f => f.Visit!.MuseumId == museumId), moderationStatus, page, pageSize);

    public Task<(IList<VisitFeedback> Items, int TotalCount)> GetPagedAllAsync(
        string? moderationStatus, int page, int pageSize) =>
        PageAsync(WithDetails(), moderationStatus, page, pageSize);

    private static async Task<(IList<VisitFeedback> Items, int TotalCount)> PageAsync(
        IQueryable<VisitFeedback> query, string? moderationStatus, int page, int pageSize)
    {
        query = query.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(moderationStatus))
            query = query.Where(f => f.ModerationStatus == moderationStatus);

        var total = await query.CountAsync();
        var items = await query
            .OrderByDescending(f => f.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        return (items, total);
    }

    public async Task<VisitFeedback> CreateAsync(VisitFeedback feedback)
    {
        db.VisitFeedbacks.Add(feedback);
        await db.SaveChangesAsync();
        return feedback;
    }

    public async Task UpdateAsync(VisitFeedback feedback)
    {
        db.VisitFeedbacks.Update(feedback);
        await db.SaveChangesAsync();
    }

    public async Task<StaffResponse?> GetResponseByFeedbackIdAsync(int feedbackId) =>
        await db.StaffResponses.FirstOrDefaultAsync(r => r.FeedbackId == feedbackId);

    public async Task<StaffResponse> CreateResponseAsync(StaffResponse response)
    {
        db.StaffResponses.Add(response);
        await db.SaveChangesAsync();
        return response;
    }

    public async Task UpdateResponseAsync(StaffResponse response)
    {
        db.StaffResponses.Update(response);
        await db.SaveChangesAsync();
    }
}

public class ComplaintRepository(ApplicationDbContext db) : IComplaintRepository
{
    public async Task<Complaint?> GetByIdAsync(int id) =>
        await db.Complaints.Include(c => c.StatusHistories).SingleOrDefaultAsync(c => c.Id == id);

    public async Task<(IList<Complaint> Items, int TotalCount)> GetPagedAsync(
        Guid? visitorId, string? status, Guid? assignedTo, int page, int pageSize,
        DateTime? from = null, DateTime? to = null)
    {
        var query = db.Complaints.AsNoTracking().Include(c => c.StatusHistories).AsQueryable();

        if (visitorId.HasValue) query = query.Where(c => c.VisitorId == visitorId.Value);
        if (assignedTo.HasValue) query = query.Where(c => c.AssignedTo == assignedTo.Value);
        if (!string.IsNullOrWhiteSpace(status)) query = query.Where(c => c.Status == status);
        if (from.HasValue) query = query.Where(c => c.CreatedAt >= from.Value);
        if (to.HasValue) query = query.Where(c => c.CreatedAt < to.Value);

        var total = await query.CountAsync();
        var items = await query
            .OrderByDescending(c => c.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        return (items, total);
    }

    public async Task<Complaint> CreateAsync(Complaint complaint)
    {
        db.Complaints.Add(complaint);
        await db.SaveChangesAsync();
        return complaint;
    }

    public async Task UpdateAsync(Complaint complaint)
    {
        db.Complaints.Update(complaint);
        await db.SaveChangesAsync();
    }

    public async Task AddStatusHistoryAsync(ComplaintStatusHistory history)
    {
        db.ComplaintStatusHistories.Add(history);
        await db.SaveChangesAsync();
    }

    public async Task<IReadOnlyDictionary<Guid, string>> GetUserNamesAsync(IEnumerable<Guid> userIds)
    {
        var ids = userIds.Where(id => id != Guid.Empty).Distinct().ToList();
        if (ids.Count == 0)
            return new Dictionary<Guid, string>();

        var rows = await db.Users
            .AsNoTracking()
            .Where(u => ids.Contains(u.Id))
            .Select(u => new
            {
                u.Id,
                Name = string.IsNullOrWhiteSpace(u.FullName)
                    ? (u.Email ?? u.UserName ?? string.Empty)
                    : u.FullName!
            })
            .ToListAsync();

        return rows.ToDictionary(x => x.Id, x => x.Name);
    }

    public async Task<string?> ValidateRefundRequestAsync(Guid visitorId, string body)
    {
        if (!ComplaintTags.IsRefundRequest(body))
            return null;

        var orderRef = ComplaintTags.ExtractOrderRef(body);
        if (string.IsNullOrWhiteSpace(orderRef))
            return "Vui lòng chọn đơn hàng hợp lệ cần hoàn tiền.";

        var buyerOrders = await db.PurchaseOrders
            .AsNoTracking()
            .Where(o => o.BuyerId == visitorId)
            .ToListAsync();

        var order = buyerOrders.FirstOrDefault(o =>
            Guid.TryParse(orderRef, out var parsed)
                ? o.Id == parsed
                : o.Id.ToString("D").StartsWith(orderRef, StringComparison.OrdinalIgnoreCase));

        if (order is null)
            return "Không tìm thấy đơn hàng thuộc tài khoản của bạn.";

        if (order.Status == "cancelled" || order.CancelledAt != null || order.RefundedAmount >= order.Amount)
            return "Đơn hàng này đã được hủy hoặc hoàn tiền trước đó.";

        if (order.Status != "paid")
            return "Chỉ có thể gửi yêu cầu hoàn tiền cho đơn hàng đã thanh toán.";

        var hasCheckedIn = await db.Set<AdmissionCheckIn>()
            .AsNoTracking()
            .AnyAsync(c => c.OrderId == order.Id);
        if (hasCheckedIn)
            return "Vé vào cổng của đơn hàng này đã được sử dụng, không thể hoàn tiền.";

        var todayVn = ComplaintTags.ToVietnamDate(DateTime.UtcNow);
        var daysBefore = order.VisitDate.DayNumber - todayVn.DayNumber;
        if (daysBefore < 2)
            return "Đơn hàng còn dưới 2 ngày trước ngày tham quan nên không đủ điều kiện hoàn tiền theo chính sách (≥ 3 ngày: 100%, đúng 2 ngày: 50%, < 2 ngày: 0%).";

        var openComplaints = await db.Complaints
            .AsNoTracking()
            .Where(c => c.VisitorId == visitorId
                && (c.Status == ComplaintStatus.New || c.Status == ComplaintStatus.InProgress))
            .Select(c => c.Body)
            .ToListAsync();

        if (openComplaints.Any(existingBody => ComplaintTags.IsRefundRequest(existingBody)
            && ComplaintTags.MatchesOrder(existingBody, order.Id)))
        {
            return "Đơn hàng này đang có một yêu cầu hoàn tiền chờ xử lý. Vui lòng theo dõi tiến độ bên dưới.";
        }

        return null;
    }

    public async Task<IReadOnlyDictionary<int, (int MuseumId, string MuseumName)>> GetComplaintMuseumsAsync(
        IEnumerable<Complaint> complaints)
    {
        var list = complaints.ToList();
        if (list.Count == 0)
            return new Dictionary<int, (int MuseumId, string MuseumName)>();

        var matched = new Dictionary<int, int>();

        var orderCandidates = list
            .Select(c => (Complaint: c, OrderRef: ComplaintTags.ExtractOrderRef(c.Body)))
            .Where(x => !string.IsNullOrWhiteSpace(x.OrderRef))
            .ToList();

        if (orderCandidates.Count > 0)
        {
            var visitorIds = orderCandidates.Select(x => x.Complaint.VisitorId).Distinct().ToList();
            var buyerOrders = await db.PurchaseOrders
                .AsNoTracking()
                .Where(o => visitorIds.Contains(o.BuyerId))
                .Select(o => new { o.Id, o.BuyerId, o.MuseumId })
                .ToListAsync();

            foreach (var (complaint, _) in orderCandidates)
            {
                var order = buyerOrders.FirstOrDefault(o =>
                    o.BuyerId == complaint.VisitorId && ComplaintTags.MatchesOrder(complaint.Body, o.Id));
                if (order is not null)
                    matched[complaint.Id] = order.MuseumId;
            }
        }

        var artifactCandidates = list
            .Where(c => !matched.ContainsKey(c.Id))
            .Select(c => (Complaint: c, ArtifactId: ComplaintTags.ExtractArtifactId(c.Body)))
            .Where(x => x.ArtifactId.HasValue)
            .ToList();

        if (artifactCandidates.Count > 0)
        {
            var artifactIds = artifactCandidates.Select(x => x.ArtifactId!.Value).Distinct().ToList();
            var artifactMuseums = await db.Artifacts
                .AsNoTracking()
                .Where(a => artifactIds.Contains(a.Id))
                .ToDictionaryAsync(a => a.Id, a => a.MuseumId);

            foreach (var (complaint, artifactId) in artifactCandidates)
            {
                if (artifactMuseums.TryGetValue(artifactId!.Value, out var museumId))
                    matched[complaint.Id] = museumId;
            }
        }

        if (matched.Count == 0)
            return new Dictionary<int, (int MuseumId, string MuseumName)>();

        var museumIds = matched.Values.Distinct().ToList();
        var museumNames = await db.Museums
            .AsNoTracking()
            .Where(m => museumIds.Contains(m.Id))
            .ToDictionaryAsync(m => m.Id, m => m.Name);

        return matched.ToDictionary(
            x => x.Key,
            x => (x.Value, museumNames.GetValueOrDefault(x.Value, $"Bảo tàng #{x.Value}")));
    }
}
