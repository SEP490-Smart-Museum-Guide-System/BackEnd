namespace SMGS.Domain.Entities;

/// <summary>
/// Lịch sử chuyển trạng thái khiếu nại phục vụ kiểm toán (F15 Auditable Status History).
/// </summary>
public class ComplaintStatusHistory
{
    public int Id { get; set; }
    public int ComplaintId { get; set; }
    public string? FromStatus { get; set; }
    public string ToStatus { get; set; } = string.Empty;
    public Guid ChangedBy { get; set; }
    public string? Note { get; set; }
    public DateTime ChangedAt { get; set; } = DateTime.UtcNow;

    public virtual Complaint? Complaint { get; set; }
}
