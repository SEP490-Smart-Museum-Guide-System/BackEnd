using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Globalization;
using System.Security.Claims;
using SMGS.Application.DTOs.Common;
using SMGS.Application.DTOs.IndoorMap;
using SMGS.Application.DTOs.Museum.Request;
using SMGS.Application.DTOs.Museum.Response;
using SMGS.Application.Interfaces;
using SMGS.Domain.Constants;

namespace SMGS.API.Controllers;

[ApiController]
[Route("api/[controller]")]
[Produces("application/json")]
public class MuseumsController(IMuseumService museumService, IIndoorMapService indoorMapService) : ControllerBase
{
    [Authorize(Roles = RoleNames.Admin + "," + RoleNames.MuseumStaff + "," + RoleNames.Curator)]
    [HttpGet("~/api/me/museums")]
    [ProducesResponseType(typeof(ResponseDto<IReadOnlyList<MuseumOption>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetMyAssignedMuseums()
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
            return Unauthorized(ResponseDto<object>.Fail("Phiên đăng nhập không hợp lệ.", 401));

        var assigned = await indoorMapService.Museums(userId, User.IsInRole(RoleNames.Admin));
        return Ok(ResponseDto<IReadOnlyList<MuseumOption>>.Success(assigned));
    }
    /// <summary>
    /// Lấy danh sách bảo tàng (phân trang, tìm kiếm).
    /// </summary>
    [AllowAnonymous]
    [HttpGet]
    [ProducesResponseType(typeof(ResponseDto<PaginatedResponseDto<MuseumResponseDto>>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetAll(
        [FromQuery] DiscoverMuseumsRequestDto request, CancellationToken cancellationToken)
    {
        var response = await museumService.DiscoverAsync(request, User.IsInRole(RoleNames.Admin), cancellationToken, CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);
        return StatusCode(response.StatusCode, response);
    }

    [AllowAnonymous]
    [HttpGet("cities")]
    public IActionResult GetCities() => Ok(ResponseDto<object>.Success(CityCatalog.Items));

    /// <summary>
    /// Lấy chi tiết một bảo tàng.
    /// </summary>
    [AllowAnonymous]
    [HttpGet("{id:int}")]
    [ProducesResponseType(typeof(ResponseDto<MuseumResponseDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ResponseDto<MuseumResponseDto>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetById(int id)
    {
        var response = await museumService.GetByIdAsync(id, CultureInfo.CurrentUICulture.TwoLetterISOLanguageName);
        if (response.Data is { IsActive: false } && !User.IsInRole(RoleNames.Admin))
            return NotFound(ResponseDto<MuseumResponseDto>.Fail("Không tìm thấy bảo tàng.", 404));
        return StatusCode(response.StatusCode, response);
    }

    /// <summary>
    /// Tạo bảo tàng mới (chỉ Admin).
    /// </summary>
    [Authorize(Roles = RoleNames.Admin)]
    [HttpPost]
    [ProducesResponseType(typeof(ResponseDto<MuseumResponseDto>), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ResponseDto<MuseumResponseDto>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Create([FromBody] CreateMuseumRequestDto dto)
    {
        var response = await museumService.CreateAsync(dto);
        return StatusCode(response.StatusCode, response);
    }

    /// <summary>
    /// Cập nhật bảo tàng (chỉ Admin).
    /// </summary>
    [Authorize(Roles = RoleNames.Admin)]
    [HttpPut("{id:int}")]
    [ProducesResponseType(typeof(ResponseDto<MuseumResponseDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ResponseDto<MuseumResponseDto>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ResponseDto<MuseumResponseDto>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Update(int id, [FromBody] UpdateMuseumRequestDto dto)
    {
        var response = await museumService.UpdateAsync(id, dto);
        return StatusCode(response.StatusCode, response);
    }

    /// <summary>
    /// Vô hiệu hóa bảo tàng — soft delete (chỉ Admin).
    /// </summary>
    [Authorize(Roles = RoleNames.Admin)]
    [HttpDelete("{id:int}")]
    [ProducesResponseType(typeof(ResponseDto<object>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ResponseDto<object>), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ResponseDto<object>), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Delete(int id)
    {
        var response = await museumService.DeleteAsync(id);
        return StatusCode(response.StatusCode, response);
    }

    /// <summary>
    /// Kích hoạt lại bảo tàng đã vô hiệu hóa (chỉ Admin).
    /// </summary>
    [Authorize(Roles = RoleNames.Admin)]
    [HttpPost("{id:int}/reactivate")]
    [ProducesResponseType(typeof(ResponseDto<MuseumResponseDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ResponseDto<MuseumResponseDto>), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Reactivate(int id)
    {
        var response = await museumService.ReactivateAsync(id);
        return StatusCode(response.StatusCode, response);
    }
}
