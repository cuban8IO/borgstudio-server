using System.Security.Cryptography;

using BorgStudio.Server.Application.Abstractions.Notifications;

using Microsoft.AspNetCore.DataProtection;

namespace BorgStudio.Server.Infrastructure.Notifications;

/// <summary>
/// The mail password, webhook URLs and tokens go through ASP.NET Core Data Protection (its key ring is in
/// data/keys), like stored passphrases: the database alone does not give them away.
/// </summary>
internal sealed class NotificationSecrets(IDataProtectionProvider provider) : INotificationSecrets
{
    private readonly IDataProtector protector = provider.CreateProtector("BorgStudio.Server.Notifications.v1");

    public string Protect(string secret) => protector.Protect(secret);

    public string? Unprotect(string protectedSecret)
    {
        try
        {
            return protector.Unprotect(protectedSecret);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}
