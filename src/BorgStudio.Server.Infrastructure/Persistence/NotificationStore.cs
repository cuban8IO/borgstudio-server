using BorgStudio.Server.Application.Abstractions.Notifications;
using BorgStudio.Server.Domain.Notifications;

using Microsoft.EntityFrameworkCore;

namespace BorgStudio.Server.Infrastructure.Persistence;

internal sealed class NotificationStore(AppDbContext db) : INotificationStore
{
    public Task<NotificationSettings?> GetAsync(string userId, CancellationToken cancellationToken) =>
        db.NotificationSettings.FirstOrDefaultAsync(s => s.UserId == userId, cancellationToken);

    public void Add(NotificationSettings settings) => db.NotificationSettings.Add(settings);

    public Task SaveChangesAsync(CancellationToken cancellationToken) => db.SaveChangesAsync(cancellationToken);
}
