using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SMGS.Application.DTOs.Experience;
using SMGS.Infrastructure.Data;

namespace SMGS.Infrastructure.Services;

/// <summary>
/// Chạy nền định kỳ dọn các lượt tham quan đang InProgress nhưng bị khách bỏ dở
/// (quá hạn 1 ngày không hoạt động hoặc Gói dịch vụ số 1 ngày đã hết hạn) sang trạng thái Abandoned.
/// </summary>
public sealed class StaleVisitCleanupWorker(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    IOptions<ExperienceOptions> options,
    ILogger<StaleVisitCleanupWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var now = clock.GetUtcNow().UtcDateTime;
                var timeoutHours = options.Value.StaleVisitTimeoutHours;
                var count = await VisitProgressService.ExpireStaleVisitsAsync(db, now, timeoutHours, ct: stoppingToken);
                if (count > 0)
                {
                    logger.LogInformation("Auto-abandoned {Count} stale InProgress visit(s).", count);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Stale visit cleanup iteration failed; will retry on next cycle.");
            }

            try
            {
                await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
