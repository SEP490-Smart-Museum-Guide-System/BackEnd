using System.ComponentModel.DataAnnotations;
using System.Net.Mail;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using SMGS.Application.DTOs.Common;
using SMGS.Infrastructure.Data;
using SMGS.Infrastructure.Identity;
using SMGS.Infrastructure.Services;

namespace SMGS.API.Controllers;

[ApiController]
[Route("api/auth")]
[EnableRateLimiting("account-email")]
public sealed class AccountEmailController(UserManager<ApplicationUser> users,
    SignInManager<ApplicationUser> signIn, AccountMail mail, AccountCodes codes, ApplicationDbContext db,
    ILogger<AccountEmailController> logger) : ControllerBase
{
    internal const string Confirmation = "verify-email";
    private const string Recovery = "reset-password";
    private const string Change = "change-password";

    [HttpPost("resend-verification")]
    public Task<IActionResult> Resend(EmailRequest request, CancellationToken ct) =>
        RequestEmail(request.Email, Confirmation, ct);

    [HttpPost("forgot-password")]
    public Task<IActionResult> Forgot(EmailRequest request, CancellationToken ct) =>
        RequestEmail(request.Email, Recovery, ct);

    private async Task<IActionResult> RequestEmail(string email, string action, CancellationToken ct)
    {
        if (!mail.IsConfigured) return MailUnavailable();
        var user = await users.FindByEmailAsync(email.Trim());
        if (user is { IsActive: true } && user.EmailConfirmed == (action == Recovery))
            await SendEmailAsync(codes, mail, user, action, logger, ct);

        return Ok(ResponseDto<object>.Success(null!, "Nếu tài khoản đủ điều kiện, bạn sẽ nhận được mã qua email."));
    }

    [Authorize]
    [HttpPost("change-password")]
    public async Task<IActionResult> RequestChange(ChangeRequest request, CancellationToken ct)
    {
        if (!mail.IsConfigured) return MailUnavailable();
        var user = await users.GetUserAsync(User);
        if (user is null || !(await signIn.CheckPasswordSignInAsync(user, request.CurrentPassword, true)).Succeeded)
            return BadRequest(ResponseDto<object>.Fail("Mật khẩu hiện tại không đúng hoặc tài khoản đang bị khóa.", 400));
        if (!user.EmailConfirmed)
            return BadRequest(ResponseDto<object>.Fail("Vui lòng xác thực email trước khi đổi mật khẩu.", 400));

        return await SendEmailAsync(codes, mail, user, Change, logger, ct)
            ? Ok(ResponseDto<object>.Success(null!, "Hãy kiểm tra email để lấy mã đổi mật khẩu."))
            : MailUnavailable();
    }

    [HttpPost("verify-email")]
    public async Task<IActionResult> Verify(VerifyRequest request, CancellationToken ct) =>
        await Complete(await users.FindByEmailAsync(request.Email.Trim()), Confirmation, request.Code, null, ct);

    [HttpPost("reset-password")]
    public async Task<IActionResult> Reset(ResetRequest request, CancellationToken ct) =>
        await Complete(await users.FindByEmailAsync(request.Email.Trim()), Recovery, request.Code, request.NewPassword, ct);

    [HttpPost("confirm-password-change")]
    [Authorize]
    public async Task<IActionResult> ConfirmChange(ConfirmChangeRequest request, CancellationToken ct) =>
        await Complete(await users.GetUserAsync(User), Change, request.Code, request.NewPassword, ct);

    private async Task<IActionResult> Complete(ApplicationUser? user, string purpose, string code, string? password, CancellationToken ct)
    {
        const string invalid = "Mã không đúng hoặc đã hết hiệu lực. Vui lòng kiểm tra hoặc yêu cầu mã mới.";
        if (user is not { IsActive: true } || user.EmailConfirmed != (purpose != Confirmation))
            return BadRequest(ResponseDto<object>.Fail(invalid, 400));

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await codes.ConsumeAsync(user, purpose, code, ct))
        {
            await transaction.CommitAsync(ct);
            return BadRequest(ResponseDto<object>.Fail(invalid, 400));
        }

        var result = purpose == Confirmation
            ? await users.ConfirmEmailAsync(user, await users.GenerateEmailConfirmationTokenAsync(user))
            : await users.ResetPasswordAsync(user, await users.GeneratePasswordResetTokenAsync(user), password!);
        if (!result.Succeeded)
        {
            var error = result.Errors.Any(e => e.Code.StartsWith("Password", StringComparison.Ordinal))
                ? "Mật khẩu cần ít nhất 6 ký tự, có chữ thường và chữ số." : invalid;
            return BadRequest(ResponseDto<object>.Fail(error, 400));
        }

        if (purpose != Confirmation)
        {
            await db.Set<IdentityUserToken<Guid>>().Where(row => row.UserId == user.Id &&
                row.LoginProvider == "SMGS" && row.Name == "ActiveSession").ExecuteDeleteAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return Ok(ResponseDto<object>.Success(null!, purpose == Confirmation
            ? "Đã xác thực email." : "Đã cập nhật mật khẩu. Vui lòng đăng nhập lại."));
    }

    internal static async Task<bool> SendEmailAsync(AccountCodes codes, AccountMail mail,
        ApplicationUser user, string action, ILogger logger, CancellationToken ct)
    {
        if (!mail.IsConfigured || user.Email is null) return false;
        var code = await codes.IssueAsync(user, action, ct);
        if (code is null) return true; // A code was issued less than one minute ago.

        var subject = action switch
        {
            Confirmation => "Xác thực email",
            Recovery => "Đặt lại mật khẩu",
            _ => "Đổi mật khẩu"
        };
        try
        {
            await mail.SendAsync(user.Email, subject, code, ct);
            return true;
        }
        catch (Exception exception) when (exception is SmtpException or FormatException ||
            exception is OperationCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("Account email delivery failed for action {Action} ({FailureType}).", action, exception.GetType().Name);
            return false;
        }
    }

    private IActionResult MailUnavailable() =>
        StatusCode(503, ResponseDto<object>.Fail("Chưa gửi được email. Vui lòng thử lại.", 503));

    public sealed record EmailRequest([Required, EmailAddress, MaxLength(256)] string Email);
    public sealed record VerifyRequest([Required, EmailAddress, MaxLength(256)] string Email,
        [Required, RegularExpression("^[0-9]{6}$")] string Code);
    public sealed record ResetRequest([Required, EmailAddress, MaxLength(256)] string Email,
        [Required, RegularExpression("^[0-9]{6}$")] string Code,
        [Required, StringLength(1024, MinimumLength = 6)] string NewPassword);
    public sealed record ChangeRequest([Required, MaxLength(1024)] string CurrentPassword);
    public sealed record ConfirmChangeRequest([Required, RegularExpression("^[0-9]{6}$")] string Code,
        [Required, StringLength(1024, MinimumLength = 6)] string NewPassword);
}