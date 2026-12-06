using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using SMGS.Application.DTOs.Auth.Response;
using SMGS.Application.DTOs.Common;
using SMGS.Domain.Entities;
using SMGS.Domain.Interfaces;
using SMGS.Infrastructure;
using SMGS.Infrastructure.Data;
using SMGS.Infrastructure.Identity;
using SMGS.Infrastructure.Services;

internal static class HttpChecks
{
    public static async Task RunAsync(bool hold)
    {
        var apiPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../SMGS.API"));
        var config = new ConfigurationBuilder().AddJsonFile(Path.Combine(apiPath, "appsettings.json"))
            .AddJsonFile(Path.Combine(apiPath, "appsettings.Development.json"), true)
            .AddUserSecrets("smgs-api-local-development").AddEnvironmentVariables().Build();
        var schema = "smgs_auth_http_test_" + Guid.NewGuid().ToString("N");
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("SMGS_TEST_CONNECTION")
            ?? config.GetConnectionString("DefaultConnection")) { SearchPath = schema, Pooling = false };
        config["ConnectionStrings:DefaultConnection"] = connection.ConnectionString;
        config["JwtSettings:Key"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var services = new ServiceCollection();
        services.AddLogging(); services.AddAuthentication(); services.AddInfrastructure(config);
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var createSql = $"CREATE SCHEMA \"{schema}\""; // Fixed prefix + Guid N, not input.
        var dropSql = $"DROP SCHEMA \"{schema}\" CASCADE";
        await db.Database.ExecuteSqlRawAsync(createSql);
        Process? api = null;
        try
        {
            await db.Database.ExecuteSqlRawAsync(db.Database.GenerateCreateScript());
            await db.Roles.Where(role => role.Name == "Curator").ExecuteDeleteAsync();
            await DataSeeder.EnsureRolesAsync(provider);
            await DataSeeder.EnsureRolesAsync(provider);
            Check(await db.Roles.CountAsync() == 5, "Role initialization must repair missing roles without duplication.");
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var staff = new ApplicationUser { UserName = "admin@auth-test.invalid", Email = "admin@auth-test.invalid", FullName = "Temporary Admin" };
            Check((await users.CreateAsync(staff, " TestPass1 ")).Succeeded, "Test staff creation failed.");
            Check((await users.AddToRoleAsync(staff, "Admin")).Succeeded, "Test admin role failed.");
            using var portProbe = new TcpListener(IPAddress.Loopback, 0);
            portProbe.Start(); var port = ((IPEndPoint)portProbe.LocalEndpoint).Port; portProbe.Stop();
            var baseUrl = $"http://127.0.0.1:{port}";
            var start = new ProcessStartInfo("dotnet") { WorkingDirectory = apiPath,
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "SMGS.API.dll"));
            start.ArgumentList.Add("--urls"); start.ArgumentList.Add(baseUrl);
            start.Environment["ASPNETCORE_ENVIRONMENT"] = "Development";
            start.Environment["ConnectionStrings__DefaultConnection"] = connection.ConnectionString;
            start.Environment["JwtSettings__Key"] = config["JwtSettings:Key"];
            start.Environment["Logging__LogLevel__Default"] = "Error";
            start.Environment["Logging__EventLog__LogLevel__Default"] = "None";
            start.Environment["AccountMail__Host"] = "";
            api = Process.Start(start) ?? throw new Exception("Cannot start isolated API.");
            // Drain redirected pipes; auth data and test tokens are never printed.
            var output = api.StandardOutput.ReadToEndAsync(); var errors = api.StandardError.ReadToEndAsync();
            using var http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(3) };
            var ready = false;
            for (var attempt = 0; attempt < 80; attempt++)
            {
                if (api.HasExited) throw new Exception("Isolated API exited before startup.");
                try { ready = (await http.GetAsync("/api/museums/cities")).IsSuccessStatusCode; }
                catch (HttpRequestException) { }
                if (ready) break;
                await Task.Delay(150);
            }
            Check(ready, "Isolated API startup timed out.");
            using (var preflight = new HttpRequestMessage(HttpMethod.Options, "/api/auth/login"))
            {
                preflight.Headers.Add("Origin", "http://localhost:5173");
                preflight.Headers.Add("Access-Control-Request-Method", "POST");
                preflight.Headers.Add("Access-Control-Request-Headers", "content-type");
                var response = await http.SendAsync(preflight);
                Check(response.StatusCode == HttpStatusCode.NoContent &&
                    response.Headers.GetValues("Access-Control-Allow-Origin").Single() == "http://localhost:5173", "CORS preflight failed.");
            }
            using (var denied = new HttpRequestMessage(HttpMethod.Options, "/api/auth/login"))
            {
                denied.Headers.Add("Origin", "https://untrusted.invalid");
                denied.Headers.Add("Access-Control-Request-Method", "POST");
                Check(!(await http.SendAsync(denied)).Headers.Contains("Access-Control-Allow-Origin"), "Untrusted CORS origin allowed.");
            }
            foreach (var endpoint in new[] { "login", "register" })
                Check((await http.PostAsJsonAsync($"/api/auth/{endpoint}", new { })).StatusCode == HttpStatusCode.BadRequest, "Invalid auth input accepted.");
            var request = new { email = "visitor@auth-test.invalid", fullName = "Ngọc An", password = " TestPass1 ", roles = new[] { "Admin" } };
            var registration = await http.PostAsJsonAsync("/api/auth/register", request);
            Check(registration.StatusCode == HttpStatusCode.Created, "HTTP registration failed.");
            using var registrationJson = System.Text.Json.JsonDocument.Parse(await registration.Content.ReadAsStringAsync());
            var registered = registrationJson.RootElement.GetProperty("data");
            Check(registered.GetProperty("email").GetString() == request.email &&
                registered.GetProperty("fullName").GetString() == request.fullName,
                "Registration must return the created profile.");
            Check(!registered.TryGetProperty("accessToken", out _), "Registration issued a token.");
            Check((await http.PostAsJsonAsync("/api/auth/register", request)).StatusCode == HttpStatusCode.BadRequest, "Duplicate registration accepted.");
            using var pendingLogin = await http.PostAsJsonAsync("/api/auth/login", new { request.email, request.password });
            Check(pendingLogin.StatusCode == HttpStatusCode.Forbidden, "Unverified visitor was allowed to log in.");
            Check((await http.PostAsJsonAsync("/api/auth/login", new { request.email, password = request.password.Trim() })).StatusCode == HttpStatusCode.Unauthorized,
                "Password whitespace must be preserved.");
            var adminLogin = await http.PostAsJsonAsync("/api/auth/login", new { email = staff.Email, password = " TestPass1 " });
            var admin = (await adminLogin.Content.ReadFromJsonAsync<ResponseDto<TokenResponseDto>>())!.Data!;
            Check(admin.Roles.Single() == "Admin", "Staff role response mismatch.");
            using var failedAdminLogin = await http.PostAsJsonAsync("/api/auth/login", new { email = staff.Email, password = "Wrong password1" });
            Check(failedAdminLogin.StatusCode == HttpStatusCode.Unauthorized, "Incorrect admin login must fail.");
            var nextAdminLogin = await http.PostAsJsonAsync("/api/auth/login", new { email = staff.Email, password = " TestPass1 " });
            Check(nextAdminLogin.IsSuccessStatusCode, "Second admin login failed.");
            var nextAdmin = (await nextAdminLogin.Content.ReadFromJsonAsync<ResponseDto<TokenResponseDto>>())!.Data!;
            Check(admin.AccessToken != nextAdmin.AccessToken, "Admin devices must receive distinct tokens.");
            using (var firstDevice = new HttpRequestMessage(HttpMethod.Get, "/api/admin/audit-events"))
            {
                firstDevice.Headers.Authorization = new AuthenticationHeaderValue("Bearer", admin.AccessToken);
                using var response = await http.SendAsync(firstDevice);
                Check(response.IsSuccessStatusCode, "A second admin login must keep the first device signed in.");
            }
            using var auditRequest = new HttpRequestMessage(HttpMethod.Get, "/api/admin/audit-events?category=security&action=login");
            auditRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", nextAdmin.AccessToken);
            using var auditResponse = await http.SendAsync(auditRequest);
            var audit = (await auditResponse.Content.ReadFromJsonAsync<ResponseDto<PaginatedResponseDto<AuditEvent>>>())?.Data;
            Check(auditResponse.IsSuccessStatusCode && audit?.TotalCount == 3 &&
                audit.Items.All(row => row.ActorId == staff.Id) &&
                audit.Items.Select(row => row.Outcome).Order().SequenceEqual(["failed", "success", "success"]),
                "Admin login logs must identify the account for accepted and rejected credentials.");
            using var anonymousChange = await http.PostAsJsonAsync("/api/auth/change-password", new { currentPassword = request.password });
            Check(anonymousChange.StatusCode == HttpStatusCode.Unauthorized, "Anonymous callers must not request password changes.");
            var visitor = (await users.FindByEmailAsync(request.email))!;
            var sessions = scope.ServiceProvider.GetRequiredService<IUserRepository>();
            var oldSession = await sessions.StartSessionAsync(visitor.Id, replaceExisting: true);
            Check(!await sessions.IsActiveSessionAsync(visitor.Id, oldSession, default),
                "An old session let an unverified visitor through.");
            var codes = scope.ServiceProvider.GetRequiredService<AccountCodes>();
            var verificationCode = (await codes.IssueAsync(visitor, "verify-email", default))!;
            Check(await codes.IssueAsync(visitor, "verify-email", default) is null, "Resending too soon issued another code.");
            var wrongCode = verificationCode == "000000" ? "000001" : "000000";
            using var wrongVerification = await http.PostAsJsonAsync("/api/auth/verify-email", new { request.email, code = wrongCode });
            Check(wrongVerification.StatusCode == HttpStatusCode.BadRequest, "Wrong verification code accepted.");
            using var verified = await http.PostAsJsonAsync("/api/auth/verify-email", new { request.email, code = verificationCode });
            Check(verified.IsSuccessStatusCode, "Valid verification code rejected.");
            Check((await verified.Content.ReadFromJsonAsync<ResponseDto<bool>>())?.Data == true,
                "Verification response must contain a result the app can read.");
            await db.Entry(visitor).ReloadAsync();
            Check(visitor.EmailConfirmed, "Email verification did not persist.");
            Check(!await sessions.IsActiveSessionAsync(visitor.Id, oldSession, default),
                "Verification reactivated a pre-existing session.");
            using var login = await http.PostAsJsonAsync("/api/auth/login", new { request.email, request.password });
            Check(login.StatusCode == HttpStatusCode.OK, "Verified visitor could not log in.");
            var authenticated = (await login.Content.ReadFromJsonAsync<ResponseDto<TokenResponseDto>>())!.Data!;
            Check(authenticated.Roles.Single() == "Visitor", "HTTP login role mismatch.");
            var visitorJwt = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().ReadJwtToken(authenticated.AccessToken);
            Check(visitorJwt.ValidTo - visitorJwt.ValidFrom == TimeSpan.FromDays(1), "Login JWT must last one day.");

            using var secondLogin = await http.PostAsJsonAsync("/api/auth/login", new { request.email, request.password });
            Check(secondLogin.IsSuccessStatusCode, "Second visitor login failed.");
            var secondVisitor = (await secondLogin.Content.ReadFromJsonAsync<ResponseDto<TokenResponseDto>>())!.Data!;
            using var firstVisitorDevice = new HttpRequestMessage(HttpMethod.Post, "/api/auth/change-password")
            {
                Content = JsonContent.Create(new { currentPassword = request.password })
            };
            firstVisitorDevice.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authenticated.AccessToken);
            using var firstVisitorResponse = await http.SendAsync(firstVisitorDevice);
            Check(firstVisitorResponse.StatusCode == HttpStatusCode.Unauthorized, "Previous visitor device must receive 401.");

            var changeCode = (await codes.IssueAsync(visitor, "change-password", default))!;
            using var wrongPurpose = await http.PostAsJsonAsync("/api/auth/reset-password",
                new { request.email, code = changeCode, newPassword = "Different123" });
            Check(wrongPurpose.StatusCode == HttpStatusCode.BadRequest, "A password-change code was accepted for recovery.");
            using var changeRequest = new HttpRequestMessage(HttpMethod.Post, "/api/auth/confirm-password-change")
            {
                Content = JsonContent.Create(new { code = changeCode, newPassword = "Different123" })
            };
            changeRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secondVisitor.AccessToken);
            using var changed = await http.SendAsync(changeRequest);
            Check(changed.IsSuccessStatusCode, "Valid password-change code rejected.");
            Check(!await db.Set<IdentityUserToken<Guid>>().AnyAsync(row => row.UserId == visitor.Id && row.Name == "ActiveSession"),
                "Password change did not revoke the active session.");

            await db.Entry(visitor).ReloadAsync();
            var resetCode = (await codes.IssueAsync(visitor, "reset-password", default))!;
            using var reset = await http.PostAsJsonAsync("/api/auth/reset-password",
                new { request.email, code = resetCode, newPassword = "Recovered123" });
            Check(reset.IsSuccessStatusCode, "Valid password reset code rejected.");
            using var recoveredLogin = await http.PostAsJsonAsync("/api/auth/login", new { request.email, password = "Recovered123" });
            Check(recoveredLogin.IsSuccessStatusCode, "New password could not be used to sign in.");
            using var reusedReset = await http.PostAsJsonAsync("/api/auth/reset-password",
                new { request.email, code = resetCode, newPassword = "Another123" });
            Check(reusedReset.StatusCode == HttpStatusCode.BadRequest, "Password reset code could be reused.");
            await db.Entry(staff).ReloadAsync();
            staff.EmailConfirmed = true;
            Check((await users.UpdateAsync(staff)).Succeeded, "Could not confirm fixture staff email.");
            var staffCode = (await codes.IssueAsync(staff, "reset-password", default))!;
            var invalidStaffCode = staffCode == "000000" ? "000001" : "000000";
            for (var attempt = 0; attempt < 5; attempt++)
            {
                using var failedAttempt = await http.PostAsJsonAsync("/api/auth/reset-password",
                    new { email = staff.Email, code = invalidStaffCode, newPassword = "Another123" });
                Check(failedAttempt.StatusCode == HttpStatusCode.BadRequest, "Wrong reset code accepted.");
            }
            using var lockedCode = await http.PostAsJsonAsync("/api/auth/reset-password",
                new { email = staff.Email, code = staffCode, newPassword = "Another123" });
            Check(lockedCode.StatusCode == HttpStatusCode.BadRequest, "Reset code still worked after five failed attempts.");
            Console.WriteLine("PASS: email verification, password change and reset codes, resend cooldown, purpose, replay, attempt limit and session revocation.");
            Console.WriteLine("PASS: real HTTP register/login, PostgreSQL Identity, duplicate/invalid credentials, password whitespace, Visitor-only registration, 24-hour JWT, session replacement and CORS allow/deny.");
            if (hold)
            {
                Console.WriteLine($"AUTH_TEST_BASE_URL={baseUrl}");
                Console.WriteLine("Press Enter to stop the fixture and remove its isolated schema.");
                await Console.In.ReadLineAsync();
            }
        }
        finally
        {
            if (api is not null)
            {
                if (!api.HasExited) { api.Kill(entireProcessTree: true); await api.WaitForExitAsync(); }
                api.Dispose();
            }
            await db.Database.ExecuteSqlRawAsync(dropSql);
        }
    }

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
}
