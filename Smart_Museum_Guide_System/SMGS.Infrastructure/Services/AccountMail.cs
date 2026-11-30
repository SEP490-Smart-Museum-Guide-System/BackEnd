using System.Net;
using System.Net.Mail;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace SMGS.Infrastructure.Services;

public sealed class AccountMail(IConfiguration configuration)
{
    private IConfigurationSection Settings => configuration.GetSection("AccountMail");

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Settings["Host"]) &&
        MailAddress.TryCreate(Settings["From"], out _);

    public async Task SendAsync(string recipient, string subject, string code, CancellationToken ct)
    {
        using var client = new SmtpClient(Settings["Host"]!, Settings.GetValue("Port", 587))
        {
            EnableSsl = true,
            Credentials = string.IsNullOrWhiteSpace(Settings["Username"]) ? null
                : new NetworkCredential(Settings["Username"], Settings["Password"])
        };
        using var message = new MailMessage(Settings["From"]!, recipient, subject,
            $"{subject} cho tài khoản Smart Museum Guide.\n\nMã xác nhận: {code}\nMã có hiệu lực trong 10 phút.\n\nNếu bạn không yêu cầu thao tác này, hãy bỏ qua email.")
        {
            BodyEncoding = Encoding.UTF8,
            SubjectEncoding = Encoding.UTF8
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        await client.SendMailAsync(message, timeout.Token);
    }
}