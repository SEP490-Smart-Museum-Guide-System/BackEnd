namespace SMGS.Domain.Entities;

/// <summary>
/// Khiếu nại / yêu cầu hỗ trợ của khách gửi tới System Staff.
/// Tách biệt với VisitFeedback: khiếu nại có flow xử lý riêng.
/// </summary>
public class Complaint
{
    public int Id { get; set; }

    /// <summary>Khách gửi khiếu nại.</summary>
    public Guid VisitorId { get; set; }

    /// <summary>Tiêu đề khiếu nại.</summary>
    public string Subject { get; set; } = string.Empty;

    /// <summary>Nội dung chi tiết khiếu nại.</summary>
    public string Body { get; set; } = string.Empty;

    /// <summary>
    /// Trạng thái xử lý.
    /// New | InProgress | Resolved | Closed
    /// </summary>
    public string Status { get; set; } = ComplaintStatus.New;

    /// <summary>System Staff đang xử lý khiếu nại này.</summary>
    public Guid? AssignedTo { get; set; }

    /// <summary>Ghi chú nội bộ của System Staff.</summary>
    public string? ResolutionNote { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? UpdatedAt { get; set; }
    public DateTime? ResolvedAt { get; set; }

    public virtual ICollection<ComplaintStatusHistory> StatusHistories { get; set; } = new List<ComplaintStatusHistory>();
}

public static class ComplaintStatus
{
    public const string New = "New";
    public const string InProgress = "InProgress";
    public const string Resolved = "Resolved";
    public const string Closed = "Closed";
}

/// <summary>
/// Chuẩn hóa thẻ phân loại và mã đơn đính kèm trong nội dung khiếu nại/hỗ trợ
/// để tách luồng xử lý mà không làm thay đổi cấu trúc bảng dữ liệu hiện tại.
/// </summary>
public static partial class ComplaintTags
{
    public const string RefundMarker = "[Loại: Hoàn tiền]";
    public const string ServiceMarker = "[Loại: Khiếu nại dịch vụ]";
    public const string TechnicalMarker = "[Loại: Lỗi kỹ thuật / AI]";

    private static readonly System.Text.RegularExpressions.Regex OrderTagRegex = new(
        @"\[Mã đơn(?: hàng)?:\s*#?([0-9a-fA-F]{8}(?:-[0-9a-fA-F-]+)?)\]",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex ArtifactTagRegex = new(
        @"\[Hiện vật:\s*#?(\d+)\]",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex UuidRegex = new(
        @"\b([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex MetadataLineRegex = new(
        @"^\[(?:Loại|Mã đơn(?: hàng)?):[^\]]*\]\s*$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.Compiled);

    public static bool IsRefundRequest(string? body) => DetectCategory(body) == "refund";

    public static string DetectCategory(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "service";
        if (body.Contains(RefundMarker, StringComparison.OrdinalIgnoreCase) || OrderTagRegex.IsMatch(body))
            return "refund";
        if (body.Contains(TechnicalMarker, StringComparison.OrdinalIgnoreCase)
            || body.Contains("[Loại: Lỗi kỹ thuật]", StringComparison.OrdinalIgnoreCase))
            return "technical";
        return "service";
    }

    public static string? ExtractOrderRef(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var tagged = OrderTagRegex.Match(text);
        if (tagged.Success) return tagged.Groups[1].Value.Trim().ToLowerInvariant();
        var uuid = UuidRegex.Match(text);
        return uuid.Success ? uuid.Groups[1].Value.Trim().ToLowerInvariant() : null;
    }

    public static int? ExtractArtifactId(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var match = ArtifactTagRegex.Match(text);
        return match.Success && int.TryParse(match.Groups[1].Value, out var artifactId) && artifactId > 0
            ? artifactId
            : null;
    }

    public static bool MatchesOrder(string? text, Guid orderId)
    {
        var extracted = ExtractOrderRef(text);
        if (string.IsNullOrEmpty(extracted)) return false;
        if (Guid.TryParse(extracted, out var parsed)) return parsed == orderId;
        var compactOrder = orderId.ToString("D").ToLowerInvariant();
        return compactOrder.StartsWith(extracted, StringComparison.OrdinalIgnoreCase);
    }

    public static string StripMetadataLines(string? body) =>
        string.IsNullOrWhiteSpace(body)
            ? string.Empty
            : MetadataLineRegex.Replace(body, string.Empty).Trim();

    public static DateOnly ToVietnamDate(DateTime utcOrLocal)
    {
        var utc = utcOrLocal.Kind switch
        {
            DateTimeKind.Utc => utcOrLocal,
            DateTimeKind.Local => utcOrLocal.ToUniversalTime(),
            _ => DateTime.SpecifyKind(utcOrLocal, DateTimeKind.Utc)
        };
        var tz = TimeZoneInfo.FindSystemTimeZoneById(
            OperatingSystem.IsWindows() ? "SE Asia Standard Time" : "Asia/Ho_Chi_Minh");
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, tz));
    }
}
