using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SMGS.Infrastructure.Data;
using SMGS.Infrastructure.Identity;

namespace SMGS.Infrastructure.Services;

public sealed class AccountCodes(ApplicationDbContext db, IOptions<JwtSettings> settings)
{
    private const string Provider = "SMGS.EmailCode";
    private const int MaxAttempts = 5;

    public async Task<string?> IssueAsync(ApplicationUser user, string purpose, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var code = RandomNumberGenerator.GetInt32(1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        var value = JsonSerializer.Serialize(new Challenge(Hash(user, purpose, code), now.AddMinutes(10), MaxAttempts));
        var cooldown = now.AddMinutes(9);
        var affected = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "UserTokens" ("UserId", "LoginProvider", "Name", "Value")
            VALUES ({user.Id}, {Provider}, {purpose}, {value})
            ON CONFLICT ("UserId", "LoginProvider", "Name") DO UPDATE SET "Value" = EXCLUDED."Value"
            WHERE (("UserTokens"."Value"::jsonb ->> 'ExpiresAt')::timestamptz) <= {cooldown}
            """, ct);
        return affected == 1 ? code : null;
    }

    // The caller holds a transaction so consuming the code and updating the account are atomic.
    public async Task<bool> ConsumeAsync(ApplicationUser user, string purpose, string code, CancellationToken ct)
    {
        var rows = await db.Set<IdentityUserToken<Guid>>().FromSqlInterpolated($"""
            SELECT * FROM "UserTokens"
            WHERE "UserId" = {user.Id} AND "LoginProvider" = {Provider} AND "Name" = {purpose}
            FOR UPDATE
            """).ToListAsync(ct);
        var row = rows.SingleOrDefault();
        if (row?.Value is null) return false;
        var challenge = JsonSerializer.Deserialize<Challenge>(row.Value)!;
        if (challenge.ExpiresAt <= DateTimeOffset.UtcNow || challenge.Attempts == 0) return false;

        var valid = CryptographicOperations.FixedTimeEquals(
            Convert.FromHexString(challenge.Hash), Convert.FromHexString(Hash(user, purpose, code)));

        // Keep the consumed row until the resend cooldown ends.
        row.Value = JsonSerializer.Serialize(challenge with { Attempts = valid ? 0 : challenge.Attempts - 1 });
        await db.SaveChangesAsync(ct);
        return valid;
    }

    private string Hash(ApplicationUser user, string purpose, string code) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(settings.Value.Key),
            Encoding.UTF8.GetBytes($"SMGS.EmailCode:{user.Id:D}:{user.SecurityStamp}:{user.NormalizedEmail}:{purpose}:{code}")));

    private sealed record Challenge(string Hash, DateTimeOffset ExpiresAt, int Attempts);
}