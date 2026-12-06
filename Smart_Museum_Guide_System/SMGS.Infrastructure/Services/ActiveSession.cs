using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using SMGS.Domain.Interfaces;

namespace SMGS.Infrastructure.Services;

public static class ActiveSession
{
    internal const string ClaimName = "session_id";

    public static Task<bool> IsCurrentAsync(ClaimsPrincipal? principal, IUserRepository users, CancellationToken ct)
    {
        if (!Guid.TryParse(principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var userId) ||
            !Guid.TryParse(principal?.FindFirstValue(ClaimName) ?? principal?.FindFirstValue(JwtRegisteredClaimNames.Jti), out var sessionId))
            return Task.FromResult(false);

        return users.IsActiveSessionAsync(userId, sessionId, ct);
    }
}
