using SMGS.Application.DTOs.Common;
using SMGS.Application.DTOs.Monitoring;

namespace SMGS.Application.Interfaces;

public interface IAiMonitoringService
{
    Task<AiExecutionEventDto?> RecordEventAsync(RecordAiEventRequest request, CancellationToken ct = default);

    Task<bool> HasEventMarkerAsync(string service, int? artifactId, string marker, CancellationToken ct = default)
        => Task.FromResult(false);

    Task<ResponseDto<PaginatedResponseDto<AiExecutionEventDto>>> GetEventsAsync(
        string? service,
        string? status,
        int? museumId,
        int page,
        int pageSize,
        Guid callerId,
        bool isPrivileged,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken ct = default);

    Task<ResponseDto<PaginatedResponseDto<OperationalIncidentDto>>> GetIncidentsAsync(
        string? status,
        string? category,
        int? museumId,
        int page,
        int pageSize,
        Guid callerId,
        bool isPrivileged,
        DateTime? from = null,
        DateTime? to = null,
        CancellationToken ct = default);

    Task<ResponseDto<OperationalIncidentDto>> CreateIncidentAsync(
        CreateIncidentRequest request,
        Guid callerId,
        bool isPrivileged,
        CancellationToken ct = default);

    Task<ResponseDto<OperationalIncidentDto>> UpdateIncidentStatusAsync(
        int id,
        UpdateIncidentStatusRequest request,
        Guid staffId,
        CancellationToken ct = default);
}

public interface IAiMonitoringRealtimeDispatcher
{
    Task BroadcastAiEventAsync(AiExecutionEventDto aiEvent, CancellationToken ct = default);
}
