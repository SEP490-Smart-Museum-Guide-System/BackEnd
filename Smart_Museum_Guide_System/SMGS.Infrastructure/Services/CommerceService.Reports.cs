using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SMGS.Application.DTOs.Commerce;
using SMGS.Application.DTOs.Common;
using SMGS.Domain.Entities;

namespace SMGS.Infrastructure.Services;

public partial class CommerceService
{
    private static string CsvEscape(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var needsQuotes = value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r');
        var escaped = value.Replace("\"", "\"\"");
        return needsQuotes ? $"\"{escaped}\"" : escaped;
    }

    public async Task<PaginatedResponseDto<RevenueSourceOrderDto>> RevenueOrders(
        int museumId,
        DateTime fromUtc,
        DateTime toUtc,
        string? currency,
        int page,
        int pageSize,
        Guid staff,
        bool admin)
    {
        await StaffAccess(museumId, staff, admin);
        var from = NormalizeUtc(fromUtc) ?? throw new CommerceException("Cần chọn thời điểm bắt đầu.");
        var to = NormalizeUtc(toUtc) ?? throw new CommerceException("Cần chọn thời điểm kết thúc.");
        if (to <= from || to - from > TimeSpan.FromDays(366))
            throw new CommerceException("Chọn khoảng thời gian UTC hợp lệ, tối đa 366 ngày.");

        var query = db.PurchaseOrders.AsNoTracking()
            .Where(o => o.MuseumId == museumId && o.PaidAt != null && o.PaidAt >= from && o.PaidAt < to && (o.Status == "paid" || o.Status == "cancelled"));

        if (!string.IsNullOrWhiteSpace(currency))
        {
            var curr = currency.Trim().ToUpperInvariant();
            query = query.Where(o => o.Currency == curr);
        }

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var totalCount = await query.CountAsync();

        var rows = await query
            .OrderByDescending(o => o.PaidAt)
            .ThenBy(o => o.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        var items = rows.Select(o => new RevenueSourceOrderDto(
            o.Id,
            o.BuyerName,
            o.ProductName,
            o.ProductKind,
            o.Amount,
            o.RefundedAmount,
            o.Amount - o.RefundedAmount,
            o.Currency,
            o.Status,
            o.CreatedAt,
            o.PaidAt,
            o.CancelledAt)).ToList();

        return new PaginatedResponseDto<RevenueSourceOrderDto>
        {
            Items = items,
            Page = page,
            PageSize = pageSize,
            TotalCount = totalCount
        };
    }

    public async Task<IReadOnlyList<ReportRequestDto>> GetReportRequests(int museumId, Guid staff, bool admin)
    {
        await StaffAccess(museumId, staff, admin);
        var rows = await db.ReportRequests.AsNoTracking()
            .Where(r => r.MuseumId == museumId)
            .OrderByDescending(r => r.CreatedAt)
            .Take(20)
            .ToListAsync();

        return rows.Select(MapReportRequest).ToList();
    }

    public async Task<ExportReportResult> ExportReport(int museumId, ExportReportRequest request, Guid staff, bool admin)
    {
        await StaffAccess(museumId, staff, admin);

        var from = NormalizeUtc(request.From);
        var to = NormalizeUtc(request.To);
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;

        var reportReq = new ReportRequest
        {
            Id = Guid.NewGuid(),
            MuseumId = museumId,
            ReportType = request.ReportType,
            Format = request.Format,
            FromUtc = from ?? now,
            ToUtc = to ?? now,
            FiltersJson = JsonSerializer.Serialize(new { request.TourId, request.VisitStatus, request.VisitMode }),
            Status = ReportRequestStatuses.Requested,
            RequestedBy = staff,
            CreatedAt = now
        };
        db.ReportRequests.Add(reportReq);
        await db.SaveChangesAsync();

        try
        {
            if (!from.HasValue || !to.HasValue || to.Value <= from.Value || to.Value - from.Value > TimeSpan.FromDays(366))
                throw new CommerceException("Khoảng thời gian xuất báo cáo UTC không hợp lệ (tối đa 366 ngày).");

            var sb = new StringBuilder();
            if (request.ReportType == "revenue")
            {
                var summary = await Revenue(museumId, from.Value, to.Value, staff, admin);
                var allOrders = new List<RevenueSourceOrderDto>();
                for (var page = 1; page <= 1000; page++)
                {
                    var batch = await RevenueOrders(museumId, from.Value, to.Value, null, page, 100, staff, admin);
                    allOrders.AddRange(batch.Items);
                    if (batch.Items.Count < 100 || allOrders.Count >= batch.TotalCount)
                        break;
                }

                sb.AppendLine("Loai,TienTe,TongTienDaThu,DaHoanTra,DoanhThuThucThu");
                foreach (var r in summary)
                {
                    sb.AppendLine(string.Join(",",
                        "TOM_TAT",
                        CsvEscape(r.Currency),
                        r.GrossRevenue.ToString("0.##", CultureInfo.InvariantCulture),
                        r.RefundedAmount.ToString("0.##", CultureInfo.InvariantCulture),
                        r.NetRevenue.ToString("0.##", CultureInfo.InvariantCulture)));
                }
                sb.AppendLine();
                sb.AppendLine("MaDon,NguoiMua,DichVu,TienTe,SoTienThu,TienHoanTra,ThucThu,TrangThai,ThoiGianThanhToanGMT7");
                foreach (var o in allOrders)
                {
                    var statusLabel = o.Status == "cancelled"
                        ? (o.RefundedAmount > 0 ? "Đã hoàn / hủy" : "Đã hủy")
                        : o.Status == "paid"
                            ? (o.RefundedAmount > 0 ? "Đã thanh toán (hoàn một phần)" : "Đã thanh toán")
                            : o.Status;
                    string? paidAtVn = null;
                    if (o.PaidAt.HasValue)
                    {
                        var utc = o.PaidAt.Value.Kind == DateTimeKind.Utc
                            ? o.PaidAt.Value
                            : DateTime.SpecifyKind(o.PaidAt.Value, DateTimeKind.Utc);
                        paidAtVn = TimeZoneInfo.ConvertTimeFromUtc(utc, VisitTimeZone)
                            .ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture);
                    }
                    sb.AppendLine(string.Join(",",
                        CsvEscape(o.OrderId.ToString()),
                        CsvEscape(o.BuyerName),
                        CsvEscape(o.ProductName),
                        CsvEscape(o.Currency),
                        o.Amount.ToString("0.##", CultureInfo.InvariantCulture),
                        o.RefundedAmount.ToString("0.##", CultureInfo.InvariantCulture),
                        o.NetAmount.ToString("0.##", CultureInfo.InvariantCulture),
                        CsvEscape(statusLabel),
                        CsvEscape(paidAtVn)));
                }
            }
            else
            {
                var visitReport = await VisitReport(museumId, from.Value, to.Value, staff, admin, request.TourId, request.VisitStatus, request.VisitMode);
                sb.AppendLine("TongLuotHanhTrinh,KhachThamQuan,TuyenCoSan,LoTrinhAICaNhanHoa,DaHoanThanh,DangThamQuan,DaBoDoHetHan,HienVatDaGhiNhan");
                sb.AppendLine(string.Join(",",
                    visitReport.TotalVisits.ToString(CultureInfo.InvariantCulture),
                    visitReport.UniqueVisitors.ToString(CultureInfo.InvariantCulture),
                    visitReport.StandardTourVisits.ToString(CultureInfo.InvariantCulture),
                    visitReport.PersonalizedTourVisits.ToString(CultureInfo.InvariantCulture),
                    visitReport.CompletedVisits.ToString(CultureInfo.InvariantCulture),
                    visitReport.InProgressVisits.ToString(CultureInfo.InvariantCulture),
                    visitReport.AbandonedVisits.ToString(CultureInfo.InvariantCulture),
                    visitReport.ArtifactViews.ToString(CultureInfo.InvariantCulture)));
                if (visitReport.RouteBreakdown.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("TuyenHoacLoTrinh,TongLuot,DaHoanThanh,DangThamQuan,DaBoDoHetHan,HienVatDaGhiNhan");
                    foreach (var row in visitReport.RouteBreakdown)
                    {
                        sb.AppendLine(string.Join(",",
                            CsvEscape(row.Label),
                            row.TotalVisits.ToString(CultureInfo.InvariantCulture),
                            row.CompletedVisits.ToString(CultureInfo.InvariantCulture),
                            row.InProgressVisits.ToString(CultureInfo.InvariantCulture),
                            row.AbandonedVisits.ToString(CultureInfo.InvariantCulture),
                            row.ArtifactViews.ToString(CultureInfo.InvariantCulture)));
                    }
                }
                sb.AppendLine();
                sb.AppendLine("MaHienVat,TenHienVat,SoLuotGhiNhan");
                foreach (var a in visitReport.PopularArtifacts)
                {
                    sb.AppendLine(string.Join(",",
                        a.ArtifactId.ToString(CultureInfo.InvariantCulture),
                        CsvEscape(a.ArtifactName),
                        a.VisitCount.ToString(CultureInfo.InvariantCulture)));
                }
            }

            reportReq.Status = ReportRequestStatuses.Ready;
            reportReq.CompletedAt = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync();

            var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
            var fileName = $"smgs-{request.ReportType}-museum-{museumId}-{from.Value:yyyyMMdd}-{to.Value:yyyyMMdd}.csv";
            return new ExportReportResult(MapReportRequest(reportReq), fileName, "text/csv; charset=utf-8", bytes);
        }
        catch (Exception ex)
        {
            reportReq.Status = ReportRequestStatuses.Failed;
            reportReq.ErrorMessage = ex.Message.Length > 1000 ? ex.Message[..1000] : ex.Message;
            reportReq.CompletedAt = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync();
            throw;
        }
    }

    private static ReportRequestDto MapReportRequest(ReportRequest r) => new(
        r.Id,
        r.MuseumId,
        r.ReportType,
        r.Format,
        r.FromUtc,
        r.ToUtc,
        r.Status,
        r.ErrorMessage,
        r.CreatedAt,
        r.CompletedAt);
}
