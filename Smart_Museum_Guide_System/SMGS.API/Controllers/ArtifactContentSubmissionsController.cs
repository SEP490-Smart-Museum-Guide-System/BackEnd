using System.Security.Claims;
using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SMGS.Application.DTOs.ArtifactContent.Request;
using SMGS.Application.Interfaces;
using SMGS.Domain.Constants;
using SMGS.Application.DTOs.Common;
namespace SMGS.API.Controllers;

[ApiController]
[TypeFilter(typeof(ContentErrorFilter))]
[Route("api/artifacts/{artifactId:int}/contents")]
[Produces("application/json")]
public class ArtifactContentSubmissionsController(IArtifactContentService service, IAccountAdminService accounts) : ControllerBase
{
    /// <summary>Nhận kết quả AI hoặc nội dung nhập và tạo phiên bản mới chờ Curator duyệt.</summary>
    [Authorize(Roles = RoleNames.Admin + "," + RoleNames.MuseumStaff)]
    [HttpPost]
    public async Task<IActionResult> Submit(int artifactId, [FromBody] SubmitArtifactContentRequestDto dto)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)) return Unauthorized();
        if (!await accounts.CanManageArtifactAsync(userId, User.IsInRole(RoleNames.Admin), artifactId)) return Forbid();
        if (!NormalizeAudio(dto)) return BadRequest(ResponseDto<object>.Fail("Vui lòng chọn âm thanh được tải lên hệ thống cho hiện vật này."));
        var response = await service.SubmitAsync(artifactId, dto, userId);
        return StatusCode(response.StatusCode, response);
    }

    /// <summary>Nhập thủ công narration & nội dung đa ngôn ngữ, tạo phiên bản mới chờ Curator duyệt.</summary>
    [Authorize(Roles = RoleNames.Admin + "," + RoleNames.MuseumStaff)]
    [HttpPost("manual")]
    public async Task<IActionResult> SubmitManual(int artifactId, [FromBody] SubmitArtifactContentRequestDto dto)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)) return Unauthorized();
        if (!await accounts.CanManageArtifactAsync(userId, User.IsInRole(RoleNames.Admin), artifactId)) return Forbid();
        dto.IsAiGenerated = false;
        if (!NormalizeAudio(dto)) return BadRequest(ResponseDto<object>.Fail("Vui lòng chọn âm thanh được tải lên hệ thống cho hiện vật này."));
        var response = await service.SubmitAsync(artifactId, dto, userId);
        return StatusCode(response.StatusCode, response);
    }

    private bool NormalizeAudio(SubmitArtifactContentRequestDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.AudioUrl)) return true;
        dto.AudioUrl = dto.AudioUrl.Trim();
        if (dto.AudioUrl.StartsWith("/api/", StringComparison.Ordinal)) return true;
        if (!Uri.TryCreate(dto.AudioUrl, UriKind.Absolute, out var url) ||
            url.Scheme != Request.Scheme || !string.Equals(url.Authority, Request.Host.Value, StringComparison.OrdinalIgnoreCase) ||
            url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0) return false;
        dto.AudioUrl = url.AbsolutePath;
        return true;
    }

    /// <summary>Chỉ trả về phiên bản đang xuất bản của ngôn ngữ được chọn.</summary>
    [AllowAnonymous]
    [HttpGet("published")]
    public async Task<IActionResult> GetPublished(int artifactId, [FromQuery] string? languageCode = null)
    {
        var response = await service.GetPublishedAsync(artifactId, languageCode ?? CultureInfo.CurrentUICulture.TwoLetterISOLanguageName,
            Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null);
        return StatusCode(response.StatusCode, response);
    }

    /// <summary>Trả về tất cả các ngôn ngữ đang xuất bản của hiện vật (kèm narration).</summary>
    [AllowAnonymous]
    [HttpGet("published/all")]
    public async Task<IActionResult> GetAllPublished(int artifactId)
    {
        var response = await service.GetAllPublishedByArtifactAsync(artifactId,
            Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null);
        return StatusCode(response.StatusCode, response);
    }

    /// <summary>Lịch sử phiên bản nội dung & narration của hiện vật (dành cho Admin, Museum Staff, Curator).</summary>
    [Authorize(Roles = RoleNames.Admin + "," + RoleNames.MuseumStaff + "," + RoleNames.Curator)]
    [HttpGet("versions")]
    public async Task<IActionResult> GetVersionHistory(int artifactId, [FromQuery] string? languageCode = null)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId)) return Unauthorized();
        if (!await accounts.CanManageArtifactAsync(userId, User.IsInRole(RoleNames.Admin), artifactId)) return Forbid();
        var response = await service.GetVersionHistoryAsync(artifactId, languageCode);
        return StatusCode(response.StatusCode, response);
    }
}
