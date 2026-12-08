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
        if (!NormalizeEvidence(dto)) return BadRequest(ResponseDto<object>.Fail("Vui lòng chọn tệp tài liệu chứng minh được tải lên hệ thống cho hiện vật này."));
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
        if (!NormalizeEvidence(dto)) return BadRequest(ResponseDto<object>.Fail("Vui lòng chọn tệp tài liệu chứng minh được tải lên hệ thống cho hiện vật này."));
        var response = await service.SubmitAsync(artifactId, dto, userId);
        return StatusCode(response.StatusCode, response);
    }

    private bool NormalizeAudio(SubmitArtifactContentRequestDto dto)
    {
        if (!TryNormalizeMediaUrl(dto.AudioUrl, out var normalized)) return false;
        dto.AudioUrl = normalized;
        return true;
    }

    private bool NormalizeEvidence(SubmitArtifactContentRequestDto dto)
    {
        if (!TryNormalizeMediaUrl(dto.EvidenceFileUrl, out var normalized)) return false;
        dto.EvidenceFileUrl = normalized;
        return true;
    }

    private bool TryNormalizeMediaUrl(string? raw, out string? normalized)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            normalized = null;
            return true;
        }
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("/api/", StringComparison.Ordinal))
        {
            normalized = trimmed;
            return true;
        }
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var url) ||
            url.Scheme != Request.Scheme || !string.Equals(url.Authority, Request.Host.Value, StringComparison.OrdinalIgnoreCase) ||
            url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0)
        {
            normalized = null;
            return false;
        }
        normalized = url.AbsolutePath;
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
