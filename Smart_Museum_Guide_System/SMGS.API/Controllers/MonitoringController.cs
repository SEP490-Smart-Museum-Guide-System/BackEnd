using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SMGS.Application.DTOs.Common;
using SMGS.Application.DTOs.Monitoring;
using SMGS.Application.Interfaces;
using SMGS.Domain.Constants;
using SMGS.Domain.Entities;

namespace SMGS.API.Controllers;

[ApiController]
[Route("api/monitoring")]
[Produces("application/json")]
[Authorize]
public class MonitoringController(
    IAiMonitoringService monitoring,
    IAccountAdminService accounts) : ControllerBase
{
    private bool TryGetUserId(out Guid userId) =>
        Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out userId);

    private bool IsPrivileged =>
        User.IsInRole(RoleNames.Admin) || User.IsInRole(RoleNames.Staff);

    [Authorize(Roles = $"{RoleNames.Admin},{RoleNames.Staff},{RoleNames.MuseumStaff}")]
    [HttpGet("ai-events")]
    public async Task<IActionResult> GetAiEvents(
        [FromQuery] string? service = null,
        [FromQuery] string? status = null,
        [FromQuery] int? museumId = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        CancellationToken ct = default)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized(ResponseDto<object>.Fail("Vui lòng đăng nhập.", 401));
        var response = await monitoring.GetEventsAsync(service, status, museumId, page, pageSize, userId, IsPrivileged, ct);
        return StatusCode(response.StatusCode, response);
    }

    [Authorize(Roles = $"{RoleNames.Admin},{RoleNames.MuseumStaff}")]
    [HttpPost("scan-events")]
    public async Task<IActionResult> ReportScanEvent([FromBody] ReportScanEventRequest request, CancellationToken ct = default)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized(ResponseDto<object>.Fail("Vui lòng đăng nhập.", 401));
        if (!await accounts.CanManageArtifactAsync(userId, User.IsInRole(RoleNames.Admin), request.ArtifactId))
            return StatusCode(403, ResponseDto<object>.Fail("Bạn không được phân công quản lý hiện vật này.", 403));

        var created = await monitoring.RecordEventAsync(new RecordAiEventRequest(
            AiServiceNames.Scan3D,
            request.Action,
            request.Status,
            null,
            request.ArtifactId,
            userId,
            request.LatencyMs,
            request.Summary,
            request.Detail,
            AutoCreateIncident: request.Status == AiEventStatuses.Error,
            IncidentTitle: request.Status == AiEventStatuses.Error ? $"Lỗi dựng 3D hiện vật #{request.ArtifactId}" : null), ct);

        return StatusCode(201, ResponseDto<AiExecutionEventDto?>.Success(created, "Đã ghi nhận sự kiện 3D Scan.", 201));
    }

    [Authorize(Roles = $"{RoleNames.Admin},{RoleNames.Staff},{RoleNames.MuseumStaff}")]
    [HttpGet("incidents")]
    public async Task<IActionResult> GetIncidents(
        [FromQuery] string? status = null,
        [FromQuery] string? category = null,
        [FromQuery] int? museumId = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken ct = default)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized(ResponseDto<object>.Fail("Vui lòng đăng nhập.", 401));
        var response = await monitoring.GetIncidentsAsync(status, category, museumId, page, pageSize, userId, IsPrivileged, ct);
        return StatusCode(response.StatusCode, response);
    }

    [Authorize(Roles = $"{RoleNames.Admin},{RoleNames.Staff},{RoleNames.MuseumStaff}")]
    [HttpPost("incidents")]
    public async Task<IActionResult> CreateIncident([FromBody] CreateIncidentRequest request, CancellationToken ct = default)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized(ResponseDto<object>.Fail("Vui lòng đăng nhập.", 401));
        var response = await monitoring.CreateIncidentAsync(request, userId, IsPrivileged, ct);
        return StatusCode(response.StatusCode, response);
    }

    [Authorize(Roles = $"{RoleNames.Admin},{RoleNames.Staff}")]
    [HttpPatch("incidents/{id:int}/status")]
    public async Task<IActionResult> UpdateIncidentStatus(int id, [FromBody] UpdateIncidentStatusRequest request, CancellationToken ct = default)
    {
        if (!TryGetUserId(out var userId))
            return Unauthorized(ResponseDto<object>.Fail("Vui lòng đăng nhập.", 401));
        var response = await monitoring.UpdateIncidentStatusAsync(id, request, userId, ct);
        return StatusCode(response.StatusCode, response);
    }
}
