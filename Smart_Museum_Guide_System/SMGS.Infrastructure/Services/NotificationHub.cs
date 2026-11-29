using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using SMGS.Application.DTOs.Monitoring;
using SMGS.Application.DTOs.Notification;
using SMGS.Application.Interfaces;
using SMGS.Domain.Constants;

namespace SMGS.Infrastructure.Services;

[Authorize]
public class NotificationHub : Hub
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
