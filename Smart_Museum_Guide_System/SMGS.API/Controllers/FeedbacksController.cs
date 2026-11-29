using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SMGS.Application.DTOs.Common;
using SMGS.Application.DTOs.Feedback.Request;
using SMGS.Application.Interfaces;
using SMGS.Domain.Constants;
using SMGS.Domain.Interfaces;

namespace SMGS.API.Controllers;

[ApiController]
[Route("api/feedbacks")]
[Produces("application/json")]
[Authorize]
public class FeedbacksController(IFeedbackService feedbackService, IAccountAdminService accounts, IFeedbackRepository feedbackRepository) : ControllerBase
{
    // ─────────────────────────── Visitor ───────────────────────────

    /// <summary>Gửi đánh giá cho lượt tham quan đã hoàn thành.</summary>
    [Authorize(Roles = RoleNames.Visitor)]
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateFeedbackRequestDto dto)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        try
        {
            var response = await feedbackService.CreateAsync(userId, dto);
            return StatusCode(response.StatusCode, response);
        }
        catch (DbUpdateException e) when (IsDuplicate(e, "IX_visit_feedbacks_VisitId"))
        {
            return Conflict(ResponseDto<object>.Fail("Lượt tham quan này đã được đánh giá.", 409));
        }
    }

    /// <summary>Sửa đánh giá (trong thời hạn cho phép).</summary>
    [Authorize(Roles = RoleNames.Visitor)]
    [HttpPut("{id:int}")]
    public async Task<IActionResult> Update(int id, [FromBody] UpdateFeedbackRequestDto dto)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var response = await feedbackService.UpdateAsync(id, userId, dto);
        return StatusCode(response.StatusCode, response);
    }

    /// <summary>Xem đánh giá của mình theo lượt tham quan.</summary>
    [Authorize(Roles = RoleNames.Visitor)]
    [HttpGet("visit/{visitId:int}")]
    public async Task<IActionResult> GetByVisit(int visitId)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var response = await feedbackService.GetByVisitAsync(visitId, userId);
        return StatusCode(response.StatusCode, response);
    }

    // ─────────────────────────── Museum Staff ───────────────────────────

    /// <summary>
    /// Museum Staff xem feedback của bảo tàng.
    /// </summary>
    [Authorize(Roles = $"{RoleNames.MuseumStaff},{RoleNames.Admin}")]
    [HttpGet("museum/{museumId:int}")]
    public async Task<IActionResult> GetByMuseum(int museumId, [FromQuery] int page = 1, [FromQuery] int pageSize = 10)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        if (!await accounts.CanManageMuseumAsync(userId, User.IsInRole(RoleNames.Admin), museumId)) return Forbid();
        var response = await feedbackService.GetByMuseumAsync(museumId, page, pageSize);
        return StatusCode(response.StatusCode, response);
    }

    /// <summary>Museum Staff phản hồi (hoặc sửa phản hồi) một feedback.</summary>
    [Authorize(Roles = RoleNames.MuseumStaff)]
    [HttpPut("{id:int}/response")]
    public async Task<IActionResult> Respond(int id, [FromBody] StaffResponseRequestDto dto)
    {
        if (!TryGetUserId(out var userId)) return Unauthorized();
        var feedback = await feedbackRepository.GetByIdAsync(id);
        if (feedback?.Visit == null) return NotFound();
        if (!await accounts.CanManageMuseumAsync(userId, false, feedback.Visit.MuseumId)) return Forbid();
        try
        {
            var response = await feedbackService.RespondAsync(id, userId, dto);
            return StatusCode(response.StatusCode, response);
        }
        catch (DbUpdateException e) when (IsDuplicate(e, "IX_staff_responses_FeedbackId"))
        {
            return Conflict(ResponseDto<object>.Fail("Phản hồi đã được cập nhật. Vui lòng tải lại đánh giá.", 409));
        }
    }

    // ─────────────────────────── System Staff / Admin ───────────────────────────

    /// <summary>Danh sách toàn bộ feedback, lọc theo trạng thái kiểm duyệt.</summary>
    [Authorize(Roles = $"{RoleNames.Staff},{RoleNames.Admin}")]
    [HttpGet]
    public async Task<IActionResult> GetAll([FromQuery] string? moderationStatus, [FromQuery] int page = 1, [FromQuery] int pageSize = 10)
    {
        var response = await feedbackService.GetAllAsync(moderationStatus, page, pageSize);
        return StatusCode(response.StatusCode, response);
    }

    /// <summary>Ẩn / hiện feedback không phù hợp.</summary>
    [Authorize(Roles = $"{RoleNames.Staff},{RoleNames.Admin}")]
    [HttpPatch("{id:int}/moderation")]
    public async Task<IActionResult> Moderate(int id, [FromBody] ModerateFeedbackRequestDto dto)
    {
        var response = await feedbackService.ModerateAsync(id, dto);
        return StatusCode(response.StatusCode, response);
    }

    private static bool IsDuplicate(DbUpdateException error, string constraint) =>
        error.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } postgres
        && postgres.ConstraintName == constraint;

    private bool TryGetUserId(out Guid userId) =>
        Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out userId);
}
