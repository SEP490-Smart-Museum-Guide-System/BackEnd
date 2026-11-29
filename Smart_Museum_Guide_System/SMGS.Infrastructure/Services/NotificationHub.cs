using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SMGS.Domain.Interfaces;
using SMGS.Application.DTOs.Monitoring;
using SMGS.Application.DTOs.Notification;
using SMGS.Application.Interfaces;
using SMGS.Domain.Constants;

namespace SMGS.Infrastructure.Services;

[Authorize]
public class NotificationHub(IServiceScopeFactory scopes, ILogger<NotificationHub> logger) : Hub
{
    public const string PrivilegedMonitoringGroup = "monitoring:privileged";
    public static string UserGroup(Guid userId) => $"user:{userId:D}";

    private bool IsMonitoringStaff =>
        Context.User?.IsInRole(RoleNames.Admin) == true || Context.User?.IsInRole(RoleNames.Staff) == true;

    public override async Task OnConnectedAsync()
    {
        if (Guid.TryParse(Context.User?.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, UserGroup(userId));
        }
        if (IsMonitoringStaff)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, PrivilegedMonitoringGroup);
        }
        await base.OnConnectedAsync();
        _ = WatchSessionAsync(Context, scopes, logger);
    }

    private static async Task WatchSessionAsync(HubCallerContext connection, IServiceScopeFactory scopes,
        ILogger<NotificationHub> logger)
    {
        var ct = connection.ConnectionAborted;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            do
            {
                await using var scope = scopes.CreateAsyncScope();
                var sessions = scope.ServiceProvider.GetRequiredService<IUserRepository>();
                if (!await ActiveSession.IsCurrentAsync(connection.User, sessions, ct))
                {
                    connection.Abort();
                    return;
                }
            } while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Could not verify the notification connection session.");
            connection.Abort();
        }
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        if (Guid.TryParse(Context.User?.FindFirstValue(ClaimTypes.NameIdentifier), out var userId))
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, UserGroup(userId));
        }
        if (IsMonitoringStaff)
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, PrivilegedMonitoringGroup);
        }
        await base.OnDisconnectedAsync(exception);
    }
}

public class SignalRNotificationDispatcher(IHubContext<NotificationHub> hubContext)
    : INotificationRealtimeDispatcher, IAiMonitoringRealtimeDispatcher
{
    public async Task PushNotificationAsync(
        Guid recipientId,
        NotificationResponseDto notification,
        int unreadCount,
        CancellationToken ct = default)
    {
        var group = hubContext.Clients.Group(NotificationHub.UserGroup(recipientId));
        await group.SendAsync("ReceiveNotification", notification, ct);
        await group.SendAsync("UnreadCountChanged", new UnreadCountResponseDto { UnreadCount = unreadCount }, ct);
    }

    public Task PushUnreadCountAsync(Guid recipientId, int unreadCount, CancellationToken ct = default) =>
        hubContext.Clients.Group(NotificationHub.UserGroup(recipientId))
            .SendAsync("UnreadCountChanged", new UnreadCountResponseDto { UnreadCount = unreadCount }, ct);

    public Task BroadcastAiEventAsync(AiExecutionEventDto aiEvent, CancellationToken ct = default) =>
        hubContext.Clients.Group(NotificationHub.PrivilegedMonitoringGroup)
            .SendAsync("AiEventRecorded", aiEvent, ct);
}
