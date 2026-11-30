using Microsoft.EntityFrameworkCore;
using SMGS.Application.DTOs.Common;
using SMGS.Application.DTOs.Monitoring;
using SMGS.Application.Interfaces;
using SMGS.Domain.Entities;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Services;

public class AiMonitoringService(
    ApplicationDbContext db,
    IAccountAdminService? accountAdmin = null,
    IAiMonitoringRealtimeDispatcher? realtime = null,
    TimeProvider? clock = null) : IAiMonitoringService
{
    private DateTime UtcNow => (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    private static string Truncate(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var clean = value.Trim();
        return clean.Length > max ? clean[..max] : clean;
    }

    public Task<bool> HasEventMarkerAsync(string service, int? artifactId, string marker, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(service) || string.IsNullOrWhiteSpace(marker))
            return Task.FromResult(false);

        var query = db.AiExecutionEvents.AsNoTracking()
            .Where(e => e.Service == service && e.Detail != null && e.Detail.Contains(marker));

        if (artifactId.HasValue)
            query = query.Where(e => e.ArtifactId == artifactId.Value);

        return query.AnyAsync(ct);
    }

    public async Task<AiExecutionEventDto?> RecordEventAsync(RecordAiEventRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Service) || string.IsNullOrWhiteSpace(request.Summary))
            return null;

        var now = UtcNow;
        int? museumId = request.MuseumId;
        string artifactName = string.Empty;
        string museumName = string.Empty;

        if (request.ArtifactId is int aid && aid > 0)
        {
            var art = await db.Artifacts.AsNoTracking()
                .Where(a => a.Id == aid)
                .Select(a => new { a.Name, a.MuseumId })
                .SingleOrDefaultAsync(ct);
            if (art is not null)
            {
                artifactName = art.Name;
                museumId ??= art.MuseumId;
            }
        }

        if (museumId is int mid && mid > 0)
        {
            museumName = await db.Museums.AsNoTracking()
                .Where(m => m.Id == mid)
                .Select(m => m.Name)
                .SingleOrDefaultAsync(ct) ?? string.Empty;
        }

        var entity = new AiExecutionEvent
        {
            Service = Truncate(request.Service, 40),
            Action = Truncate(request.Action, 80),
            Status = Truncate(request.Status, 20),
            MuseumId = museumId,
            ArtifactId = request.ArtifactId,
            UserId = request.UserId,
            LatencyMs = Math.Max(0, request.LatencyMs),
            Summary = Truncate(request.Summary, 500),
            Detail = string.IsNullOrWhiteSpace(request.Detail) ? null : Truncate(request.Detail, 2000),
            CreatedAt = now
        };
        db.AiExecutionEvents.Add(entity);
        await db.SaveChangesAsync(ct);

        if (request.AutoCreateIncident)
        {
            var category = entity.Service switch
            {
                AiServiceNames.Chatbot => "AiChatbot",
                AiServiceNames.Vision => "AiVision",
                AiServiceNames.Tts => "AiTts",
                AiServiceNames.Tour => "AiTour",
                AiServiceNames.StaffAi => "AiStudio",
                AiServiceNames.Scan3D => "AiScan3D",
                _ => "System"
            };
            var incident = new OperationalIncident
            {
                Category = category,
                Severity = request.IncidentSeverity ?? (entity.Status == AiEventStatuses.Error ? IncidentSeverities.High : IncidentSeverities.Medium),
                Status = IncidentStatuses.Open,
                MuseumId = entity.MuseumId,
                ArtifactId = entity.ArtifactId,
                AiEventId = entity.Id,
                Title = Truncate(request.IncidentTitle ?? entity.Summary, 300),
                Description = Truncate(entity.Detail ?? entity.Summary, 4000),
                CreatedBy = entity.UserId,
                CreatedAt = now
            };
            db.OperationalIncidents.Add(incident);
            await db.SaveChangesAsync(ct);

            db.IncidentStatusHistories.Add(new IncidentStatusHistory
            {
                IncidentId = incident.Id,
                FromStatus = null,
                ToStatus = IncidentStatuses.Open,
                ChangedBy = entity.UserId ?? Guid.Empty,
                Note = $"Tự động ghi nhận từ dịch vụ {entity.Service} ({entity.Status}).",
                ChangedAt = now
            });
            await db.SaveChangesAsync(ct);
        }

        var dto = new AiExecutionEventDto(
            entity.Id,
            entity.Service,
            entity.Action,
            entity.Status,
            entity.MuseumId,
            museumName,
            entity.ArtifactId,
            artifactName,
            entity.UserId,
            entity.LatencyMs,
            entity.Summary,
            entity.Detail,
            entity.CreatedAt);

        if (realtime is not null)
        {
            try { await realtime.BroadcastAiEventAsync(dto, ct); }
            catch { /* Không để lỗi SignalR làm hỏng luồng chính */ }
        }

        return dto;
    }

    private static DateTime NormalizeUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
    };

    private static string IncidentStatusLabel(string status) => status switch
    {
        IncidentStatuses.Open => "Mới mở",
        IncidentStatuses.Investigating => "Đang điều tra",
        IncidentStatuses.Resolved => "Đã khắc phục",
        _ => status
    };

    public async Task<ResponseDto<PaginatedResponseDto<AiExecutionEventDto>>> GetEventsAsync(
        string? service,
        string? status,
        int? museumId,
        int page,
        int pageSize,
        Guid callerId,
        bool isPrivileged,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken ct = default)
    {
        if (callerId == Guid.Empty)
            return ResponseDto<PaginatedResponseDto<AiExecutionEventDto>>.Fail("Vui lòng đăng nhập.", 401);

        DateTime? fromUtc = from.HasValue ? NormalizeUtc(from.Value) : null;
        DateTime? toUtc = to.HasValue ? NormalizeUtc(to.Value) : null;
        if (fromUtc.HasValue && toUtc.HasValue && fromUtc.Value >= toUtc.Value)
            return ResponseDto<PaginatedResponseDto<AiExecutionEventDto>>.Fail("Khoảng thời gian lọc không hợp lệ (từ ngày phải nhỏ hơn đến ngày).", 400);

        var query = db.AiExecutionEvents.AsNoTracking().AsQueryable();

        if (!isPrivileged)
        {
            var managedIds = await GetManagedMuseumIdsAsync(callerId, museumId, ct);
            if (managedIds is null)
                return ResponseDto<PaginatedResponseDto<AiExecutionEventDto>>.Fail("Bạn không có quyền xem nhật ký giám sát AI của bảo tàng này.", 403);
            query = query.Where(e => e.MuseumId.HasValue && managedIds.Contains(e.MuseumId.Value));
        }
        else if (museumId.HasValue)
        {
            query = query.Where(e => e.MuseumId == museumId.Value);
        }

        if (!string.IsNullOrWhiteSpace(service))
            query = query.Where(e => e.Service == service.Trim());
        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(e => e.Status == status.Trim());
        if (fromUtc.HasValue)
            query = query.Where(e => e.CreatedAt >= fromUtc.Value);
        if (toUtc.HasValue)
            query = query.Where(e => e.CreatedAt < toUtc.Value);

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var totalCount = await query.CountAsync(ct);

        var rows = await query
            .OrderByDescending(e => e.CreatedAt)
            .ThenByDescending(e => e.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        var museumIds = rows.Where(r => r.MuseumId.HasValue).Select(r => r.MuseumId!.Value).Distinct().ToArray();
        var artifactIds = rows.Where(r => r.ArtifactId.HasValue).Select(r => r.ArtifactId!.Value).Distinct().ToArray();
        var museumNames = museumIds.Length == 0
            ? new Dictionary<int, string>()
            : await db.Museums.AsNoTracking().Where(m => museumIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.Name, ct);
        var artifactNames = artifactIds.Length == 0
            ? new Dictionary<int, string>()
            : await db.Artifacts.AsNoTracking().Where(a => artifactIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.Name, ct);

        var items = rows.Select(e => new AiExecutionEventDto(
            e.Id,
            e.Service,
            e.Action,
            e.Status,
            e.MuseumId,
            e.MuseumId.HasValue ? museumNames.GetValueOrDefault(e.MuseumId.Value, $"Bảo tàng #{e.MuseumId.Value}") : "Hệ thống",
            e.ArtifactId,
            e.ArtifactId.HasValue ? artifactNames.GetValueOrDefault(e.ArtifactId.Value, $"Hiện vật #{e.ArtifactId.Value}") : string.Empty,
            e.UserId,
            e.LatencyMs,
            e.Summary,
            e.Detail,
            e.CreatedAt)).ToList();

        return ResponseDto<PaginatedResponseDto<AiExecutionEventDto>>.Success(new()
        {
            Items = items,
            Page = page,
            PageSize = pageSize,
            TotalCount = totalCount
        });
    }

    public async Task<ResponseDto<PaginatedResponseDto<OperationalIncidentDto>>> GetIncidentsAsync(
        string? status,
        string? category,
        int? museumId,
        int page,
        int pageSize,
        Guid callerId,
        bool isPrivileged,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken ct = default)
    {
        if (callerId == Guid.Empty)
            return ResponseDto<PaginatedResponseDto<OperationalIncidentDto>>.Fail("Vui lòng đăng nhập.", 401);

        DateTime? fromUtc = from.HasValue ? NormalizeUtc(from.Value) : null;
        DateTime? toUtc = to.HasValue ? NormalizeUtc(to.Value) : null;
        if (fromUtc.HasValue && toUtc.HasValue && fromUtc.Value >= toUtc.Value)
            return ResponseDto<PaginatedResponseDto<OperationalIncidentDto>>.Fail("Khoảng thời gian lọc không hợp lệ (từ ngày phải nhỏ hơn đến ngày).", 400);

        var query = db.OperationalIncidents.AsNoTracking().Include(i => i.StatusHistories).AsQueryable();

        if (!isPrivileged)
        {
            var managedIds = await GetManagedMuseumIdsAsync(callerId, museumId, ct);
            if (managedIds is null)
                return ResponseDto<PaginatedResponseDto<OperationalIncidentDto>>.Fail("Bạn không có quyền xem sự cố của bảo tàng này.", 403);
            query = query.Where(i => i.MuseumId.HasValue && managedIds.Contains(i.MuseumId.Value));
        }
        else if (museumId.HasValue)
        {
            query = query.Where(i => i.MuseumId == museumId.Value);
        }

        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(i => i.Status == status.Trim());
        if (!string.IsNullOrWhiteSpace(category))
            query = query.Where(i => i.Category == category.Trim());
        if (fromUtc.HasValue)
            query = query.Where(i => i.CreatedAt >= fromUtc.Value);
        if (toUtc.HasValue)
            query = query.Where(i => i.CreatedAt < toUtc.Value);

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var totalCount = await query.CountAsync(ct);

        var rows = await query
            .OrderByDescending(i => i.CreatedAt)
            .ThenByDescending(i => i.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        var items = await MapIncidentsAsync(rows, ct);
        return ResponseDto<PaginatedResponseDto<OperationalIncidentDto>>.Success(new()
        {
            Items = items,
            Page = page,
            PageSize = pageSize,
            TotalCount = totalCount
        });
    }

    public async Task<ResponseDto<OperationalIncidentDto>> CreateIncidentAsync(
        CreateIncidentRequest request,
        Guid callerId,
        bool isPrivileged,
        CancellationToken ct = default)
    {
        if (callerId == Guid.Empty)
            return ResponseDto<OperationalIncidentDto>.Fail("Vui lòng đăng nhập.", 401);

        int? museumId = request.MuseumId;
        if (request.ArtifactId is int aid && aid > 0 && !museumId.HasValue)
        {
            museumId = await db.Artifacts.AsNoTracking().Where(a => a.Id == aid).Select(a => (int?)a.MuseumId).SingleOrDefaultAsync(ct);
        }

        if (!isPrivileged)
        {
            if (!museumId.HasValue)
                return ResponseDto<OperationalIncidentDto>.Fail("Vui lòng chọn bảo tàng thuộc phạm vi quản lý.", 403);
            var managedIds = await GetManagedMuseumIdsAsync(callerId, museumId, ct);
            if (managedIds is null)
                return ResponseDto<OperationalIncidentDto>.Fail("Bạn không được phân công quản lý bảo tàng này.", 403);
        }

        var now = UtcNow;
        var incident = new OperationalIncident
        {
            Category = Truncate(request.Category, 40),
            Severity = Truncate(request.Severity, 20),
            Status = IncidentStatuses.Open,
            MuseumId = museumId,
            ArtifactId = request.ArtifactId,
            AiEventId = request.AiEventId,
            Title = Truncate(request.Title, 300),
            Description = Truncate(request.Description, 4000),
            CreatedBy = callerId,
            CreatedAt = now
        };
        db.OperationalIncidents.Add(incident);
        await db.SaveChangesAsync(ct);

        var initial = new IncidentStatusHistory
        {
            IncidentId = incident.Id,
            FromStatus = null,
            ToStatus = IncidentStatuses.Open,
            ChangedBy = callerId,
            Note = "Khởi tạo hồ sơ sự cố vận hành / chất lượng AI.",
            ChangedAt = now
        };
        db.IncidentStatusHistories.Add(initial);
        await db.SaveChangesAsync(ct);
        if (!incident.StatusHistories.Contains(initial))
            incident.StatusHistories.Add(initial);

        var mapped = (await MapIncidentsAsync([incident], ct)).Single();
        return ResponseDto<OperationalIncidentDto>.Success(mapped, "Đã tạo hồ sơ sự cố.", 201);
    }

    public async Task<ResponseDto<OperationalIncidentDto>> UpdateIncidentStatusAsync(
        int id,
        UpdateIncidentStatusRequest request,
        Guid staffId,
        CancellationToken ct = default)
    {
        if (staffId == Guid.Empty)
            return ResponseDto<OperationalIncidentDto>.Fail("Vui lòng đăng nhập.", 401);

        var incident = await db.OperationalIncidents
            .Include(i => i.StatusHistories)
            .SingleOrDefaultAsync(i => i.Id == id, ct);
        if (incident is null)
            return ResponseDto<OperationalIncidentDto>.Fail("Không tìm thấy hồ sơ sự cố.", 404);

        var valid = (incident.Status, request.Status) switch
        {
            (IncidentStatuses.Open, IncidentStatuses.Investigating) => true,
            (IncidentStatuses.Open, IncidentStatuses.Resolved) => true,
            (IncidentStatuses.Investigating, IncidentStatuses.Resolved) => true,
            (IncidentStatuses.Investigating, IncidentStatuses.Open) => true,
            (IncidentStatuses.Resolved, IncidentStatuses.Investigating) => true,
            _ => false
        };
        if (!valid)
            return ResponseDto<OperationalIncidentDto>.Fail(
                $"Không thể chuyển trạng thái sự cố từ \"{IncidentStatusLabel(incident.Status)}\" sang \"{IncidentStatusLabel(request.Status)}\".", 400);

        var now = UtcNow;
        var prev = incident.Status;
        incident.Status = request.Status;
        incident.AssignedTo ??= staffId;
        var cleanNote = string.IsNullOrWhiteSpace(request.Note) ? null : Truncate(request.Note, 2000);
        if (cleanNote is not null)
            incident.ResolutionNote = cleanNote;
        incident.UpdatedAt = now;
        if (request.Status == IncidentStatuses.Resolved)
            incident.ResolvedAt ??= now;

        var hist = new IncidentStatusHistory
        {
            IncidentId = incident.Id,
            FromStatus = prev,
            ToStatus = incident.Status,
            ChangedBy = staffId,
            Note = cleanNote,
            ChangedAt = now
        };
        db.IncidentStatusHistories.Add(hist);
        await db.SaveChangesAsync(ct);
        if (!incident.StatusHistories.Contains(hist))
            incident.StatusHistories.Add(hist);

        var mapped = (await MapIncidentsAsync([incident], ct)).Single();
        return ResponseDto<OperationalIncidentDto>.Success(mapped, "Đã cập nhật trạng thái sự cố.");
    }

    private async Task<List<int>?> GetManagedMuseumIdsAsync(Guid callerId, int? requestedMuseumId, CancellationToken ct)
    {
        if (requestedMuseumId.HasValue)
        {
            var canManage = accountAdmin is not null
                ? await accountAdmin.CanManageMuseumAsync(callerId, false, requestedMuseumId.Value)
                : await db.StaffAssignments.AsNoTracking().AnyAsync(s => s.UserId == callerId && s.MuseumId == requestedMuseumId.Value && s.GalleryId == null && s.ArtifactId == null, ct);
            return canManage ? [requestedMuseumId.Value] : null;
        }

        var ids = await db.StaffAssignments.AsNoTracking()
            .Where(s => s.UserId == callerId && s.GalleryId == null && s.ArtifactId == null)
            .Select(s => s.MuseumId)
            .Distinct()
            .ToListAsync(ct);
        return ids.Count > 0 ? ids : null;
    }

    private async Task<List<OperationalIncidentDto>> MapIncidentsAsync(IReadOnlyList<OperationalIncident> rows, CancellationToken ct)
    {
        var museumIds = rows.Where(r => r.MuseumId.HasValue).Select(r => r.MuseumId!.Value).Distinct().ToArray();
        var artifactIds = rows.Where(r => r.ArtifactId.HasValue).Select(r => r.ArtifactId!.Value).Distinct().ToArray();

        var museumNames = museumIds.Length == 0
            ? new Dictionary<int, string>()
            : await db.Museums.AsNoTracking().Where(m => museumIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.Name, ct);
        var artifactNames = artifactIds.Length == 0
            ? new Dictionary<int, string>()
            : await db.Artifacts.AsNoTracking().Where(a => artifactIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.Name, ct);

        return rows.Select(i => new OperationalIncidentDto(
            i.Id,
            i.Category,
            i.Severity,
            i.Status,
            i.MuseumId,
            i.MuseumId.HasValue ? museumNames.GetValueOrDefault(i.MuseumId.Value, $"Bảo tàng #{i.MuseumId.Value}") : "Hệ thống",
            i.ArtifactId,
            i.ArtifactId.HasValue ? artifactNames.GetValueOrDefault(i.ArtifactId.Value, $"Hiện vật #{i.ArtifactId.Value}") : string.Empty,
            i.AiEventId,
            i.Title,
            i.Description,
            i.CreatedBy,
            i.AssignedTo,
            i.ResolutionNote,
            i.CreatedAt,
            i.UpdatedAt,
            i.ResolvedAt,
            i.StatusHistories
                .OrderBy(h => h.ChangedAt)
                .ThenBy(h => h.Id)
                .Select(h => new IncidentStatusHistoryDto(h.Id, h.IncidentId, h.FromStatus, h.ToStatus, h.ChangedBy, h.Note, h.ChangedAt))
                .ToList())).ToList();
    }
}
