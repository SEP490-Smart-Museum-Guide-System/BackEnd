using System.ComponentModel.DataAnnotations;
using SMGS.Application.DTOs.Auth.Request;
using SMGS.Application.DTOs.Auth.Response;
using SMGS.Application.DTOs.Common;
using SMGS.Application.Interfaces;
using SMGS.Domain.Constants;
using SMGS.Domain.Interfaces;

namespace SMGS.Application.Services;

public class AuthService(IUserRepository userRepo, ITokenService tokenService, LoginAuditIdentity? audit = null) : IAuthService
{
    public async Task<ResponseDto<RegistrationResponseDto>> RegisterAsync(RegisterRequestDto dto)
    {
        if (!Validator.TryValidateObject(dto, new ValidationContext(dto), null, validateAllProperties: true))
            return ResponseDto<RegistrationResponseDto>.Fail("Thông tin đăng ký không hợp lệ.", 400);

        var email = dto.Email.Trim();
        if (await userRepo.FindByEmailAsync(email) is not null)
            return ResponseDto<RegistrationResponseDto>.Fail("Email đã được sử dụng.", 400);

        var (user, errors) = await userRepo.CreateWithPasswordAsync(email, dto.FullName.Trim(), dto.Password);
        if (user is null)
            return ResponseDto<RegistrationResponseDto>.Fail($"Đăng ký thất bại: {string.Join(", ", errors)}", 400);

        return ResponseDto<RegistrationResponseDto>.Success(
            new RegistrationResponseDto(user.Email, user.FullName), "Đăng ký thành công.", 201);
    }

    public async Task<ResponseDto<TokenResponseDto>> LoginAsync(LoginRequestDto dto)
    {
        if (!Validator.TryValidateObject(dto, new ValidationContext(dto), null, validateAllProperties: true))
            return ResponseDto<TokenResponseDto>.Fail("Email hoặc mật khẩu không hợp lệ.", 400);

        var user = await userRepo.FindByEmailAsync(dto.Email.Trim());
        if (user is null)
            return ResponseDto<TokenResponseDto>.Fail("Email hoặc mật khẩu không đúng.", 401);

        var valid = await userRepo.CheckPasswordAsync(user.Id, dto.Password);
        var roles = valid || audit != null ? await userRepo.GetRolesAsync(user.Id) : null;
        if (audit != null && roles?.Contains(RoleNames.Admin) == true)
        {
            audit.UserId = user.Id;
            audit.Email = user.Email;
            audit.FullName = user.FullName;
            audit.Roles = roles;
        }
        if (!valid)
            return ResponseDto<TokenResponseDto>.Fail("Email hoặc mật khẩu không đúng.", 401);
        if (!user.EmailConfirmed && roles?.Contains(RoleNames.Visitor) == true)
            return ResponseDto<TokenResponseDto>.Fail("Vui lòng xác thực email trước khi đăng nhập.", 403);

        return ResponseDto<TokenResponseDto>.Success(await BuildTokenResponseAsync(user, roles), "Đăng nhập thành công.");
    }

    private async Task<TokenResponseDto> BuildTokenResponseAsync(UserAccountDto user, IList<string>? roles = null)
    {
        roles ??= await userRepo.GetRolesAsync(user.Id);
        var sessionId = await userRepo.StartSessionAsync(user.Id, replaceExisting: roles.Contains(RoleNames.Visitor));
        var (token, expiration) = tokenService.GenerateAccessToken(user.Id, user.Email, user.FullName, roles, sessionId);
        return new TokenResponseDto
        {
            AccessToken = token,
            AccessTokenExpiration = expiration,
            Email = user.Email,
            FullName = user.FullName,
            Roles = roles
        };
    }
}
