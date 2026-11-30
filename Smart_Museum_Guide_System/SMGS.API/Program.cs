using Microsoft.AspNetCore.Authentication.JwtBearer;
using SMGS.Domain.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;
using Microsoft.OpenApi.Models;
using SMGS.Application.DTOs.Common;
using SMGS.Application.DTOs.Auth.Response;
using SMGS.Infrastructure;
using SMGS.Infrastructure.Data;
using SMGS.Infrastructure.Services;
using SMGS.API.Localization;
using SMGS.API.Auditing;

var builder = WebApplication.CreateBuilder(args);
if (string.IsNullOrEmpty(builder.Configuration["VietMap:ApiKey"]))
    builder.Configuration.AddJsonFile("vietmap.local.json", optional: true);

builder.Services.AddControllers(options => options.Filters.Add<AuditResultFilter>()).ConfigureApiBehaviorOptions(options =>
{
    options.InvalidModelStateResponseFactory = _ => new BadRequestObjectResult(
        ResponseDto<object>.Fail("Dữ liệu yêu cầu không hợp lệ.", 400));
});
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo { Title = "Smart Museum Guide API", Version = "v1" });
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        Description = "Nhập access token nhận được từ API login."
    });
    options.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        [new OpenApiSecurityScheme
        {
            Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" }
        }] = Array.Empty<string>()
    });
});

builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddScoped<LoginAuditIdentity>();
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<IOptions<JwtSettings>>((options, settings) =>
    {
        options.TokenValidationParameters = settings.Value.CreateValidationParameters();
        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = async context =>
            {
                var sessions = context.HttpContext.RequestServices.GetRequiredService<IUserRepository>();
                if (!await ActiveSession.IsCurrentAsync(context.Principal, sessions, context.HttpContext.RequestAborted))
                    context.Fail("Phiên đăng nhập đã hết hiệu lực.");
            },
            OnMessageReceived = context =>
            {
                var accessToken = context.Request.Query["access_token"];
                var path = context.HttpContext.Request.Path;
                if (!string.IsNullOrEmpty(accessToken) && path.StartsWithSegments("/hubs/notifications"))
                {
                    context.Token = accessToken;
                }
                return Task.CompletedTask;
            }
        };
    });
builder.Services.AddAuthorization();
builder.Services.AddCors(options => options.AddPolicy("Frontend", policy =>
{
    var origins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
    if (origins.Length > 0) policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod().AllowCredentials();
}));
builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy("account-email", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 20, Window = TimeSpan.FromMinutes(5), QueueLimit = 0, AutoReplenishment = true
        }));
    options.AddPolicy("personal-tour", context => RateLimitPartition.GetFixedWindowLimiter(
        context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "anonymous",
        _ => new FixedWindowRateLimiterOptions {
            PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true
        }));
    options.AddPolicy("artifact-guide", context => RateLimitPartition.GetFixedWindowLimiter(
        context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "anonymous",
        _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true
        }));
    // shortcut: instance-wide demo quota; use a shared limiter when running multiple instances.
    options.AddFixedWindowLimiter("place-search", limiter =>
    {
        limiter.PermitLimit = 2;
        limiter.Window = TimeSpan.FromSeconds(1);
        limiter.QueueLimit = 0;
    });
    options.AddFixedWindowLimiter("outdoor-routing", limiter =>
    {
        // shortcut: one API instance/demo server, use a shared limiter when scaling out.
        limiter.PermitLimit = 1;
        limiter.Window = TimeSpan.FromSeconds(1);
        limiter.QueueLimit = 0;
    });
    options.OnRejected = async (context, token) =>
    {
        context.HttpContext.Response.StatusCode = 429;
        context.HttpContext.Response.Headers.RetryAfter = "1";
        await context.HttpContext.Response.WriteAsJsonAsync(ResponseDto<object>.Fail("Vui lòng thử lại sau.", 429), token);
    };
});

var app = builder.Build();
await NotificationSchemaBootstrapper.EnsureNotificationsTableAsync(app.Services);
if (app.Environment.IsDevelopment()) await DataSeeder.SeedDevelopmentAccountsAsync(app.Services);
if (args.Contains("--seed"))
{
    Console.WriteLine("Development accounts initialized successfully.");
    return;
}
if (args.Contains("--seed-data"))
{
    if (!app.Environment.IsDevelopment())
        throw new InvalidOperationException("--seed-data is only available in Development.");
    await DataSeeder.SeedDevelopmentDataAsync(app.Services);
    Console.WriteLine("Development museum, artifacts, and chatbot content seeded successfully.");
    return;
}
if (args.Contains("--create-user"))
{
    if (!app.Environment.IsDevelopment())
        throw new InvalidOperationException("--create-user is only available in Development.");
    await DataSeeder.CreateUserAsync(app.Services, app.Configuration);
    Console.WriteLine("Development account created successfully.");
    return;
}

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

if (!app.Environment.IsDevelopment()) app.UseHttpsRedirection();
app.UseRouting();
app.UseCors("Frontend");
app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
{
    if (context.Response.HasStarted || context.RequestAborted.IsCancellationRequested) return;
    var feature = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>();
    var ex = feature?.Error;
    var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("SMGS.API.GlobalExceptionHandler");
    var (status, message) = ex switch
    {
        TimeoutException or OperationCanceledException => (StatusCodes.Status504GatewayTimeout, "Yêu cầu xử lý quá lâu. Vui lòng thử lại."),
        BadHttpRequestException => (StatusCodes.Status400BadRequest, "Dữ liệu yêu cầu không hợp lệ."),
        _ => (StatusCodes.Status500InternalServerError, "Hệ thống đang gặp sự cố. Vui lòng thử lại sau.")
    };
    logger.LogError(ex, "Unhandled exception for {Method} {Path}; trace {TraceId}", context.Request.Method, context.Request.Path, context.TraceIdentifier);
    context.Response.StatusCode = status;
    context.Response.ContentType = "application/json; charset=utf-8";
    await context.Response.WriteAsJsonAsync(ResponseDto<object>.Fail(message, status), context.RequestAborted);
}));
app.UseAuthentication();
app.UseMiddleware<AuditMiddleware>();
app.UseMiddleware<RequestLanguageMiddleware>();
app.UseRateLimiter();
app.UseAuthorization();
app.MapControllers();
app.MapHub<NotificationHub>("/hubs/notifications", options => options.CloseOnAuthenticationExpiration = true);
app.Run();
