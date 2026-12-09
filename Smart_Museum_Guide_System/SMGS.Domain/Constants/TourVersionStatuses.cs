namespace SMGS.Domain.Constants;

/// <summary>
/// Các trạng thái của một phiên bản tour (TourVersion) trong luồng kiểm duyệt WF-02.
/// Lộ trình hợp lệ: Draft -> Submitted -> Approved / Rejected.
/// Phiên bản chỉ công khai với khách khi ở trạng thái Approved và PublicAt &lt;= thời điểm hiện tại.
/// </summary>
public static class TourVersionStatuses
{
    public const string Draft = "draft";
    public const string Submitted = "submitted";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string Withdrawn = "withdrawn";
}

/// <summary>
/// Trạng thái vận hành của tuyến tham quan (Tour): Đang hoạt động | Tạm ngưng | Đã lưu trữ.
/// </summary>
public static class TourOperationalStatuses
{
    public const string Active = "active";
    public const string Paused = "paused";
    public const string Archived = "archived";
}

/// <summary>
/// Phân loại hoàn thành lượt tham quan: hoàn thành đủ 100% trạm hay có trạm bảo trì được miễn.
/// </summary>
public static class VisitCompletionTypes
{
    public const string Full = "full";
    public const string WithExemptions = "with_exemptions";
}

/// <summary>
/// Nguyên nhân kết thúc lượt tham quan ở trạng thái Abandoned.
/// </summary>
public static class VisitEndReasons
{
    public const string VisitorCancelled = "visitor_cancelled";
    public const string IdleTimeout = "idle_timeout";
    public const string PassExpired = "pass_expired";
    public const string EndedByMuseum = "ended_by_museum";
}

/// <summary>
/// Trạng thái chốt của từng trạm trong bảng visit_items.
/// </summary>
public static class VisitItemStatuses
{
    public const string Visited = "visited";
    public const string Exempted = "exempted";
}

