namespace SMGS.Application.DTOs.Auth.Response;

public class LoginAuditIdentity
{
    public Guid? UserId { get; set; }
    public string? Email { get; set; }
    public string? FullName { get; set; }
    public IList<string> Roles { get; set; } = [];
}
