using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SMGS.Application.DTOs.Common;
using SMGS.Domain.Constants;
using SMGS.Domain.Entities;
using SMGS.Infrastructure.Data;

namespace SMGS.API.Controllers;

[ApiController, Route("api/admin/audit-events"), Authorize(Roles = RoleNames.Admin)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public class AuditEventsController(ApplicationDbContext db) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(
        CancellationToken token, string? category = null, string? action = null, string? actor = null,
        string? target = null, string? outcome = null, DateTimeOffset? from = null, DateTimeOffset? to = null,
        int page = 1, int pageSize = 25)
    {
        if (from >= to)
            return BadRequest(ResponseDto<object>.Fail("Thời gian bắt đầu phải trước thời gian kết thúc.", 400));

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var query = db.AuditEvents.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(category)) query = query.Where(x => x.Category == category);
        if (!string.IsNullOrWhiteSpace(action)) query = query.Where(x => x.Action == action);
        if (!string.IsNullOrWhiteSpace(outcome)) query = query.Where(x => x.Outcome == outcome);
        if (from is { } start) query = query.Where(x => x.OccurredAt >= start.UtcDateTime);
        if (to is { } end) query = query.Where(x => x.OccurredAt < end.UtcDateTime);
        if (!string.IsNullOrWhiteSpace(actor))
        {
            var term = actor.Trim().ToLowerInvariant();
            var actorId = Guid.TryParse(term, out var id) ? id : (Guid?)null;
            query = query.Where(x => x.Actor.ToLower().Contains(term) || (actorId != null && x.ActorId == actorId));
        }
        if (!string.IsNullOrWhiteSpace(target))
        {
            var term = target.Trim().ToLowerInvariant();
            query = query.Where(x => x.Target.ToLower().Contains(term));
        }

        var total = await query.CountAsync(token);
        var offset = (long)(page - 1) * pageSize;
        var items = offset >= total ? [] : await query.OrderByDescending(x => x.OccurredAt).ThenByDescending(x => x.Id)
            .Skip((int)offset).Take(pageSize).ToListAsync(token);
        return Ok(ResponseDto<PaginatedResponseDto<AuditEvent>>.Success(new()
        {
            Items = items, Page = page, PageSize = pageSize, TotalCount = total
        }));
    }
}
