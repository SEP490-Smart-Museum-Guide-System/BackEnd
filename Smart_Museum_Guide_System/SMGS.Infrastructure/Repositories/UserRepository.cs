using Microsoft.EntityFrameworkCore;
using Npgsql;
using Microsoft.AspNetCore.Identity;
using SMGS.Domain.Interfaces;
using SMGS.Infrastructure.Identity;
using SMGS.Infrastructure.Data;
using SMGS.Domain.Constants;

namespace SMGS.Infrastructure.Repositories;

public class UserRepository(UserManager<ApplicationUser> userManager,
    SignInManager<ApplicationUser> signInManager, ApplicationDbContext db) : IUserRepository
{
    public async Task<UserAccountDto?> FindByEmailAsync(string email)
    {
        var user = await userManager.FindByEmailAsync(email);
        return user is null ? null : new(user.Id, user.Email!, user.FullName, user.EmailConfirmed);
    }

    public async Task<(UserAccountDto? User, IEnumerable<string> Errors)> CreateWithPasswordAsync(
        string email, string fullName, string password)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        var user = new ApplicationUser { UserName = email, Email = email, FullName = fullName, IsActive = true };
        try
        {
            var result = await userManager.CreateAsync(user, password);
            if (!result.Succeeded)
                return (null, result.Errors.Select(error => error.Description).ToArray());

            result = await userManager.AddToRoleAsync(user, RoleNames.Visitor);
            if (!result.Succeeded)
                return (null, result.Errors.Select(error => error.Description).ToArray());

            await transaction.CommitAsync();
            return (new UserAccountDto(user.Id, user.Email!, user.FullName, user.EmailConfirmed), Array.Empty<string>());
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "EmailIndex" or "UserNameIndex" })
        {
            // Concurrent requests can pass Identity's duplicate check before either insert completes.
            return (null, new[] { "Email đã được sử dụng." });
        }
    }

    public async Task<bool> CheckPasswordAsync(Guid userId, string password)
    {
        var user = await userManager.FindByIdAsync(userId.ToString());
        if (user is null || !user.IsActive) return false;

        var result = await signInManager.CheckPasswordSignInAsync(user, password, lockoutOnFailure: true);
        return result.Succeeded;
    }

    private const string SessionProvider = "SMGS";
    private const string SessionName = "ActiveSession";

    public async Task<Guid> StartSessionAsync(Guid userId, bool replaceExisting)
    {
        var sessionId = Guid.NewGuid();
        var sessions = await db.Database.SqlQuery<Guid>($"""
            INSERT INTO "UserTokens" ("UserId", "LoginProvider", "Name", "Value")
            VALUES ({userId}, {SessionProvider}, {SessionName}, {sessionId.ToString()})
            ON CONFLICT ("UserId", "LoginProvider", "Name")
            DO UPDATE SET "Value" = CASE WHEN {replaceExisting} THEN EXCLUDED."Value" ELSE "UserTokens"."Value" END
            RETURNING "Value"::uuid AS "Value"
            """).ToListAsync();
        return sessions.Single();
    }

    public Task<bool> IsActiveSessionAsync(Guid userId, Guid sessionId, CancellationToken ct)
    {
        var value = sessionId.ToString();
        return db.Set<IdentityUserToken<Guid>>().AnyAsync(token =>
            token.UserId == userId && token.LoginProvider == SessionProvider &&
            token.Name == SessionName && token.Value == value &&
            db.Users.Any(user => user.Id == userId && user.IsActive &&
                (user.EmailConfirmed || !db.UserRoles.Any(membership => membership.UserId == user.Id &&
                    db.Roles.Any(role => role.Id == membership.RoleId && role.Name == RoleNames.Visitor)))), ct);
    }

    public async Task<IList<string>> GetRolesAsync(Guid userId)
    {
        var user = await userManager.FindByIdAsync(userId.ToString());
        return user is null ? new List<string>() : await userManager.GetRolesAsync(user);
    }
}
