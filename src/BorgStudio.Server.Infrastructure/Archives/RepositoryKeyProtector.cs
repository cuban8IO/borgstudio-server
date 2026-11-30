using System.Security.Cryptography;

using BorgStudio.Server.Application.Abstractions.Archives;

using Microsoft.AspNetCore.DataProtection;

namespace BorgStudio.Server.Infrastructure.Archives;

/// <summary>
/// Stored passphrases and keys go through ASP.NET Core Data Protection (its key ring is in
/// data/keys): the database alone does not give them away; the whole data folder does.
/// </summary>
internal sealed class RepositoryKeyProtector(IDataProtectionProvider provider) : IRepositoryKeyProtector
{
    private readonly IDataProtector protector = provider.CreateProtector("BorgStudio.Server.RepositoryKeys.v1");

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
