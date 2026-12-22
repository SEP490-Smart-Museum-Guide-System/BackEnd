using System.Security.Claims;
using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SMGS.Application.DTOs.Artifact.Request;
using SMGS.Application.DTOs.Artifact.Response;
using SMGS.Application.DTOs.Common;
using SMGS.Application.Interfaces;
using SMGS.Domain.Constants;

namespace SMGS.API.Controllers;

[ApiController]
[Route("api/[controller]")]
[Produces("application/json")]
[TypeFilter(typeof(CommerceExceptionFilter))]
[TypeFilter(typeof(ExperienceExceptionFilter))]
public class ArtifactsController(
    IArtifactService artifactService,
    ICommerceService commerce,
    IAccountAdminService? accountAdmin = null) : ControllerBase
{
    private Guid UserId => Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id)
        ? id : throw new SMGS.Application.DTOs.Commerce.CommerceException("Vui lòng đăng nhập.", 401);

    private bool IsAdmin => User.IsInRole(RoleNames.Admin);

    private async Task EnsureManagement(int artifactId)
    {
        var artifact = await artifactService.GetByIdAsync(artifactId);
        if (artifact.Data == null)
            throw new SMGS.Application.DTOs.Commerce.CommerceException("Không tìm thấy hiện vật.", 404);

        if (accountAdmin is not null)
        {
            if (!await accountAdmin.CanManageArtifactAsync(UserId, IsAdmin, artifactId))
                throw new SMGS.Application.DTOs.Commerce.CommerceException("Bạn không được phân công quản lý hiện vật này.", 403);
            return;
        }

        await commerce.EnsureMuseumManagement(artifact.Data.MuseumId, UserId, IsAdmin);
    }

    /// <summary>
    /// Lấy danh sách hiện vật (phân trang, tìm kiếm, lọc theo bảo tàng / phòng / chủ đề).
    /// </summary>
    [AllowAnonymous]
    [HttpGet]
    [ProducesResponseType(typeof(ResponseDto<PaginatedResponseDto<ArtifactResponseDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAll(
        [FromQuery] int? museumId,
        [FromQuery] int? galleryId,
        [FromQuery] int? topicId,
        [FromQuery] string? keyword,
        [FromQuery] bool? isActive,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 10)
    {
        Guid? userId = Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;
        var bypassEntitlement = User.IsInRole(RoleNames.Admin) || User.IsInRole(RoleNames.Staff)
            || User.IsInRole(RoleNames.MuseumStaff) || User.IsInRole(RoleNames.Curator);
        var response = await artifactService.GetAllAsync(museumId, galleryId, keyword, bypassEntitlement ? isActive : true, page, pageSize, topicId, CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, userId, bypassEntitlement);
        return StatusCode(response.StatusCode, response);
    }

    /// <summary>
    /// Lấy chi tiết một hiện vật.
    /// </summary>
    [AllowAnonymous]
    [HttpGet("{id:int}")]
    [ProducesResponseType(typeof(ResponseDto<ArtifactResponseDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ResponseDto<ArtifactResponseDto>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetById(int id)
    {
        Guid? userId = Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userIdValue) ? userIdValue : null;
        var bypassEntitlement = User.IsInRole(RoleNames.Admin) || User.IsInRole(RoleNames.Staff)
            || User.IsInRole(RoleNames.MuseumStaff) || User.IsInRole(RoleNames.Curator);
        var response = await artifactService.GetByIdAsync(id, CultureInfo.CurrentUICulture.TwoLetterISOLanguageName, userId, bypassEntitlement);
        if (!bypassEntitlement && response.Data is { IsActive: false })
            return NotFound(ResponseDto<ArtifactResponseDto>.Fail("Không tìm thấy hiện vật.", 404));
        return StatusCode(response.StatusCode, response);
    }

    /// <summary>
    /// Tạo hiện vật mới (chỉ Admin hoặc Museum Staff).
    /// QR code sẽ được tự động sinh nếu không truyền.
    /// </summary>
    [Authorize(Roles = RoleNames.Admin + "," + RoleNames.MuseumStaff)]
    [HttpPost]
    [ProducesResponseType(typeof(ResponseDto<ArtifactResponseDto>), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ResponseDto<ArtifactResponseDto>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Create([FromBody] CreateArtifactRequestDto dto)
    {
        if (accountAdmin is not null && dto.GalleryId.HasValue)
        {
            if (!await accountAdmin.CanManageGalleryAsync(UserId, IsAdmin, dto.GalleryId.Value))
                throw new SMGS.Application.DTOs.Commerce.CommerceException("Bạn không được phân công quản lý phòng trưng bày này.", 403);
        }
        else
        {
            await commerce.EnsureMuseumManagement(dto.MuseumId, UserId, IsAdmin);
        }

        var response = await artifactService.CreateAsync(dto, UserId);
        return StatusCode(response.StatusCode, response);
    }

    /// <summary>
    /// Cập nhật hiện vật (chỉ Admin hoặc Museum Staff).
    /// </summary>
    [Authorize(Roles = RoleNames.Admin + "," + RoleNames.MuseumStaff)]
    [HttpPut("{id:int}")]
    [ProducesResponseType(typeof(ResponseDto<ArtifactResponseDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ResponseDto<ArtifactResponseDto>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ResponseDto<ArtifactResponseDto>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Update(int id, [FromBody] UpdateArtifactRequestDto dto)
    {
        await EnsureManagement(id);
        var response = await artifactService.UpdateAsync(id, dto);
        return StatusCode(response.StatusCode, response);
    }

    /// <summary>
    /// Xóa vĩnh viễn hiện vật đã ẩn.
    /// </summary>
    [Authorize(Roles = RoleNames.Admin)]
    [HttpDelete("{id:int}")]
    [ProducesResponseType(typeof(ResponseDto<object>), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ResponseDto<object>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ResponseDto<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(int id)
    {
        await EnsureManagement(id);
        var response = await artifactService.DeleteAsync(id);
        if (response.StatusCode is >= 200 and < 300)
        {
            var tourService = HttpContext.RequestServices.GetService<ITourService>();
            if (tourService is not null)
                await tourService.NotifyVisitorsOnArtifactUnavailableAsync(id, "Hiện vật đã ngừng trưng bày");
        }
        return StatusCode(response.StatusCode, response);
    }

    [Authorize(Roles = RoleNames.Admin + "," + RoleNames.MuseumStaff)]
    [HttpPatch("{id:int}/visibility")]
    public async Task<IActionResult> SetVisibility(int id, [FromBody] ArtifactVisibilityRequest request)
    {
        await EnsureManagement(id);
        var response = await artifactService.SetActiveAsync(id, request.IsVisible, request.Reason, request.ExpectedReturnAt);
        if (response.StatusCode is >= 200 and < 300 && !request.IsVisible)
        {
            var tourService = HttpContext.RequestServices.GetService<ITourService>();
            if (tourService is not null)
                await tourService.NotifyVisitorsOnArtifactUnavailableAsync(id, request.Reason);
        }
        return StatusCode(response.StatusCode, response);
    }

    public sealed class ArtifactVisibilityRequest
    {
        public required bool IsVisible { get; init; }
        public string? Reason { get; init; }
        public DateTime? ExpectedReturnAt { get; init; }
    }

    // ────────────────────────────────────────────────────────────
    //  QR CODE ENDPOINTS
    // ────────────────────────────────────────────────────────────

    /// <summary>
    /// Quét QR code → trả về thông tin chi tiết hiện vật kèm nội dung đã xuất bản (đa ngôn ngữ).
    /// Đây là endpoint mà QR code sẽ trỏ tới khi được quét.
    /// </summary>
    [AllowAnonymous]
    [HttpGet("scan/{qrCode}")]
    [ProducesResponseType(typeof(ResponseDto<ArtifactScanResponseDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ResponseDto<ArtifactScanResponseDto>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Scan(string qrCode)
    {
        var response = await artifactService.ScanAsync(qrCode,
            Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null,
            CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);
        return StatusCode(response.StatusCode, response);
    }

    /// <summary>
    /// Tải ảnh QR code (PNG) của hiện vật — dùng để in và dán lên hiện vật.
    /// </summary>
    [AllowAnonymous]
    [HttpGet("{id:int}/qr-image")]
    [Produces("image/png")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ResponseDto<object>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetQrImage(int id)
    {
        var baseUrl = $"{Request.Scheme}://{Request.Host}";
        var response = await artifactService.GetQrCodeImageAsync(id, baseUrl);

        if (response.StatusCode != 200)
            return StatusCode(response.StatusCode, ResponseDto<object>.Fail(response.Message, response.StatusCode));

        return File(response.Data!, "image/png", $"artifact-{id}-qr.png");
    }

    /// <summary>
    /// Tạo lại mã QR mới cho hiện vật (khi mã cũ bị lộ hoặc hỏng).
    /// </summary>
    [Authorize(Roles = RoleNames.Admin + "," + RoleNames.MuseumStaff)]
    [HttpPost("{id:int}/regenerate-qr")]
    [ProducesResponseType(typeof(ResponseDto<ArtifactResponseDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ResponseDto<ArtifactResponseDto>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> RegenerateQr(int id)
    {
        await EnsureManagement(id);
        var response = await artifactService.RegenerateQrCodeAsync(id);
        return StatusCode(response.StatusCode, response);
    }
}
