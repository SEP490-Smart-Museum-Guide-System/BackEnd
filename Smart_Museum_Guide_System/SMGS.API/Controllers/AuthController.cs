using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using SMGS.Infrastructure.Identity;
using SMGS.Infrastructure.Services;
using Microsoft.AspNetCore.Mvc;
using SMGS.Application.DTOs.Auth.Request;
using SMGS.Application.DTOs.Auth.Response;
using SMGS.Application.DTOs.Common;
using SMGS.Application.Interfaces;

namespace SMGS.API.Controllers;

[ApiController]
[Route("api/[controller]")]
[Produces("application/json")]
public class AuthController(IAuthService authService) : ControllerBase
{
    [AllowAnonymous]
    [HttpPost("register")]
    [EnableRateLimiting("account-email")]
    [ProducesResponseType(typeof(ResponseDto<RegistrationResponseDto>), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ResponseDto<RegistrationResponseDto>), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Register([FromBody] RegisterRequestDto dto,
        [FromServices] UserManager<ApplicationUser> users, [FromServices] AccountMail mail, [FromServices] AccountCodes codes,
        [FromServices] ILogger<AuthController> logger, CancellationToken ct)
    {
        var response = await authService.RegisterAsync(dto);
        if (response.Data is not null && await users.FindByEmailAsync(response.Data.Email) is { } user)
        {
            var sent = await AccountEmailController.SendEmailAsync(codes, mail, user, AccountEmailController.Confirmation, logger, ct);
            return StatusCode(response.StatusCode, ResponseDto<RegistrationResponseDto>.Success(response.Data, sent
                ? "Đăng ký thành công. Hãy kiểm tra email để lấy mã xác thực."
                : "Đăng ký thành công. Chưa gửi được email xác thực, bạn có thể yêu cầu gửi lại.", 201));
        }
        return StatusCode(response.StatusCode, response);
    }

    [AllowAnonymous]
    [HttpPost("login")]
    [ProducesResponseType(typeof(ResponseDto<TokenResponseDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ResponseDto<TokenResponseDto>), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ResponseDto<TokenResponseDto>), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ResponseDto<TokenResponseDto>), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Login([FromBody] LoginRequestDto dto)
    {
        var response = await authService.LoginAsync(dto);
        return StatusCode(response.StatusCode, response);
    }
}
