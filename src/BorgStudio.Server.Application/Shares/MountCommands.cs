using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text;

using BorgStudio.Server.Application.Abstractions.Accounts;
using BorgStudio.Server.Application.Abstractions.Archives;
using BorgStudio.Server.Application.Abstractions.Messaging;
using BorgStudio.Server.Application.Abstractions.Settings;
using BorgStudio.Server.Application.Abstractions.Shares;
using BorgStudio.Server.Application.Archives;
using BorgStudio.Server.Application.Storage;
using BorgStudio.Server.Domain.Settings;
using BorgStudio.Server.Domain.Shares;
using BorgStudio.Server.Domain.Storage;

using Microsoft.Extensions.Logging;

namespace BorgStudio.Server.Application.Shares;

/// <summary>Messages of mounting and sharing, in the user's language.</summary>
public interface ISharesTexts
{
    string MountNotAvailable { get; }

    string SmbNotAvailable { get; }

    /// <summary>{0}: what went wrong.</summary>
    string MountFailed { get; }

    string ArchiveUnknown { get; }

    string PasswordInvalid { get; }

    string IdleInvalid { get; }

    string NfsNotAvailable { get; }

    string NfsClientsInvalid { get; }
}

/// <summary>Mounting, unmounting and sharing, as the commands and the worker need it.</summary>
internal sealed partial class Mounting(
    StorageContext storage,
    IMountStore mounts,
    IShareHelper helper,
    IMountFolders folders,
    IServerSettingsStore settings,
    ILogger<Mounting> logger)
{
    public async Task<TimeSpan> IdleAsync(CancellationToken cancellationToken) =>
        TimeSpan.FromMinutes((await settings.GetAsync(cancellationToken)).MountIdleMinutes);

    /// <summary>The users an SMB share of the repository lets in: who may see its contents and has an SMB password.</summary>
    public async Task<IReadOnlyList<string>> ShareUsersAsync(BackupRepository repository, CancellationToken cancellationToken)
    {
        var withPassword = await mounts.GetSmbUserIdsAsync(cancellationToken);
        var users = await storage.UsersByIdAsync(cancellationToken);
        return [.. users.Values
            .Where(u => withPassword.Contains(u.Id) && ArchiveAccess.CanReadContents(u, repository))
            .Select(u => u.UserName)
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>Unshares and unmounts (not saved).</summary>
    public async Task UnmountAsync(ArchiveMount mount, CancellationToken cancellationToken)
    {
        if (mount.ShareName is { } share)
        {
            await helper.UnshareAsync(share, cancellationToken);
        }

        if (mount.NfsClients is not null)
        {
            await helper.UnexportAsync(mount.Id.ToString("N"), cancellationToken);
        }

        var result = await helper.UnmountAsync(folders.PathOf(mount.Id), cancellationToken);
        if (!result.Succeeded)
        {
            logger.LogWarning("Unmounting {Path} failed: {Error}", folders.PathOf(mount.Id), result.Error);
        }

        folders.Delete(mount.Id);
        mounts.Remove(mount);
    }

    /// <summary>Gives every share the users it should let in now (after SMB passwords or permissions changed).</summary>
    public async Task RefreshSharesAsync(CancellationToken cancellationToken)
    {
        foreach (var mount in (await mounts.GetMountsAsync(null, cancellationToken)).Where(m => m.ShareName is not null))
        {
            if (await storage.Store.FindRepositoryAsync(mount.RepositoryId, cancellationToken) is { } repository)
            {
                await helper.ShareAsync(mount.ShareName!, folders.PathOf(mount.Id), await ShareUsersAsync(repository, cancellationToken), cancellationToken);
            }
        }
    }

    /// <summary>The clients typed (separated by spaces or commas), each an address, a network or a host name; <c>null</c> if one is not.</summary>
    public static IReadOnlyList<string>? NfsClients(string? text)
    {
        var clients = (text ?? string.Empty).Split([' ', ',', ';', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return clients.Count is > 0 and <= 20 && clients.All(c => c.Length <= 100 && NfsClient().IsMatch(c)) ? clients : null;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^(\*\.)?[A-Za-z0-9][A-Za-z0-9.:-]*(/[0-9]{1,3})?$")]
    private static partial System.Text.RegularExpressions.Regex NfsClient();

    /// <summary>"alice-laptop" or "alice-laptop-laptop-2026-11-30": letters, digits and "-", unique among the mounts.</summary>
    public static string ShareName(string owner, string repository, string? archive, IReadOnlyCollection<string> taken)
    {
        static string Clean(string text)
        {
            var builder = new StringBuilder();
            foreach (var c in text.ToLowerInvariant())
            {
                builder.Append(char.IsAsciiLetterOrDigit(c) ? c : '-');
            }

            return builder.ToString();
        }

        var name = Clean(string.Join('-', new[] { owner, repository, archive }.Where(p => !string.IsNullOrEmpty(p))));
        while (name.Contains("--", StringComparison.Ordinal))
        {
            name = name.Replace("--", "-", StringComparison.Ordinal);
        }

        name = name.Trim('-');
        if (name.Length == 0 || !char.IsAsciiLetterOrDigit(name[0]))
        {
            name = "borg-" + name;
        }

        name = name.Length > ArchiveMount.ShareNameMaxLength - 4 ? name[..(ArchiveMount.ShareNameMaxLength - 4)].TrimEnd('-') : name;
        var unique = name;
        for (var i = 2; taken.Contains(unique, StringComparer.OrdinalIgnoreCase); i++)
        {
            unique = $"{name}-{i.ToString(CultureInfo.InvariantCulture)}";
        }

        return unique;
    }
}

/// <summary>
/// Someone who may look inside the repository mounts it (or one archive) read only on the server –
/// shared over SMB and exported over NFS (to <see cref="NfsClients"/>) if asked. borg reads without
/// its lock: backups go on meanwhile.
/// </summary>
public sealed record MountArchiveCommand(
    [property: Required] string ActingUserId, Guid RepositoryId, string? BorgId, bool Share, string? NfsClients = null) : ICommand<AccountResult>;

internal sealed class MountArchiveCommandHandler(
    StorageContext storage,
    IMountStore mounts,
    IArchiveListStore archives,
    IShareHelper helper,
    IMountFolders folders,
    ArchiveAccess access,
    Mounting mounting,
    ISharesTexts texts) : ICommandHandler<MountArchiveCommand, AccountResult>
{
    public async Task<AccountResult> HandleAsync(MountArchiveCommand command, CancellationToken cancellationToken)
    {
        if (await access.RepositoryAsync(command.ActingUserId, command.RepositoryId, cancellationToken) is not { } repository
            || await access.SourceAsync(repository, cancellationToken) is not { } source)
        {
            return AccountResult.Failed(storage.Texts.NoAccessToRepository);
        }

        var status = await helper.StatusAsync(cancellationToken);
        if (!status.Mount)
        {
            return AccountResult.Failed(texts.MountNotAvailable);
        }

        if (command.Share && !status.Smb)
        {
            return AccountResult.Failed(texts.SmbNotAvailable);
        }

        IReadOnlyList<string>? nfsClients = null;
        if (!string.IsNullOrWhiteSpace(command.NfsClients))
        {
            if (!status.Nfs)
            {
                return AccountResult.Failed(texts.NfsNotAvailable);
            }

            nfsClients = Mounting.NfsClients(command.NfsClients);
            if (nfsClients is null)
            {
                return AccountResult.Failed(texts.NfsClientsInvalid);
            }
        }

        string? archiveName = null;
        if (command.BorgId is { } borgId)
        {
            archiveName = (await archives.GetArchivesAsync(repository.Id, cancellationToken))
                .FirstOrDefault(a => string.Equals(a.BorgId, borgId, StringComparison.OrdinalIgnoreCase))?.Name;
            if (archiveName is null)
            {
                return AccountResult.Failed(texts.ArchiveUnknown);
            }
        }

        var all = await mounts.GetMountsAsync(null, cancellationToken);
        if (all.Any(m => m.RepositoryId == repository.Id && string.Equals(m.BorgId, command.BorgId, StringComparison.OrdinalIgnoreCase)))
        {
            return AccountResult.Success;
        }

        var acting = await storage.RequireActingAsync(command.ActingUserId, cancellationToken);
        var users = await storage.UsersByIdAsync(cancellationToken);
        var shareName = command.Share
            ? Mounting.ShareName(RepositoryViews.OwnerName(repository, users), repository.Name, archiveName,
                [.. all.Select(m => m.ShareName).OfType<string>()])
            : null;
        var mount = ArchiveMount.Create(repository.Id, command.BorgId?.ToLowerInvariant(), archiveName, shareName, acting.Id, storage.Now,
            await mounting.IdleAsync(cancellationToken), nfsClients is null ? null : string.Join(' ', nfsClients));
        var path = folders.Create(mount.Id);
        var remote = source.Target.Remote;
        var mounted = await helper.MountAsync(new MountRequest(
            path,
            remote is null ? source.Target.Path : $"ssh://{remote.UserName}@{remote.Host}:{remote.Port.ToString(CultureInfo.InvariantCulture)}/./{source.Target.Path.TrimStart('/')}",
            archiveName,
            source.Secrets.Passphrase,
            source.Secrets.KeyFile,
            remote?.DatastoreId,
            remote?.RemoteBorg), cancellationToken);
        if (!mounted.Succeeded)
        {
            folders.Delete(mount.Id);
            return AccountResult.Failed(string.Format(CultureInfo.CurrentCulture, texts.MountFailed, mounted.Error));
        }

        if (shareName is not null)
        {
            var shared = await helper.ShareAsync(shareName, path, await mounting.ShareUsersAsync(repository, cancellationToken), cancellationToken);
            if (!shared.Succeeded)
            {
                await helper.UnmountAsync(path, cancellationToken);
                folders.Delete(mount.Id);
                return AccountResult.Failed(string.Format(CultureInfo.CurrentCulture, texts.MountFailed, shared.Error));
            }
        }

        if (nfsClients is not null)
        {
            var exported = await helper.ExportAsync(mount.Id.ToString("N"), path, nfsClients, cancellationToken);
            if (!exported.Succeeded)
            {
                if (shareName is not null)
                {
                    await helper.UnshareAsync(shareName, cancellationToken);
                }

                await helper.UnmountAsync(path, cancellationToken);
                folders.Delete(mount.Id);
                return AccountResult.Failed(string.Format(CultureInfo.CurrentCulture, texts.MountFailed, exported.Error));
            }
        }

        mounts.Add(mount);
        await mounts.SaveChangesAsync(cancellationToken);
        return AccountResult.Success;
    }
}

/// <summary>Unmounts (and unshares) one mount of the repository.</summary>
public sealed record UnmountArchiveCommand([property: Required] string ActingUserId, Guid RepositoryId, Guid MountId) : ICommand<AccountResult>;

internal sealed class UnmountArchiveCommandHandler(StorageContext storage, IMountStore mounts, ArchiveAccess access, Mounting mounting)
    : ICommandHandler<UnmountArchiveCommand, AccountResult>
{
    public async Task<AccountResult> HandleAsync(UnmountArchiveCommand command, CancellationToken cancellationToken)
    {
        if (await access.RepositoryAsync(command.ActingUserId, command.RepositoryId, cancellationToken) is not { } repository)
        {
            return AccountResult.Failed(storage.Texts.NoAccessToRepository);
        }

        if ((await mounts.GetMountsAsync(repository.Id, cancellationToken)).FirstOrDefault(m => m.Id == command.MountId) is { } mount)
        {
            await mounting.UnmountAsync(mount, cancellationToken);
            await mounts.SaveChangesAsync(cancellationToken);
        }

        return AccountResult.Success;
    }
}

/// <summary>Keeps a mount for another idle time from now.</summary>
public sealed record KeepMountCommand([property: Required] string ActingUserId, Guid RepositoryId, Guid MountId) : ICommand<AccountResult>;

internal sealed class KeepMountCommandHandler(StorageContext storage, IMountStore mounts, ArchiveAccess access, Mounting mounting)
    : ICommandHandler<KeepMountCommand, AccountResult>
{
    public async Task<AccountResult> HandleAsync(KeepMountCommand command, CancellationToken cancellationToken)
    {
        if (await access.RepositoryAsync(command.ActingUserId, command.RepositoryId, cancellationToken) is not { } repository)
        {
            return AccountResult.Failed(storage.Texts.NoAccessToRepository);
        }

        if ((await mounts.GetMountsAsync(repository.Id, cancellationToken)).FirstOrDefault(m => m.Id == command.MountId) is { } mount)
        {
            mount.KeepUntil(storage.Now + await mounting.IdleAsync(cancellationToken));
            await mounts.SaveChangesAsync(cancellationToken);
        }

        return AccountResult.Success;
    }
}

/// <summary>
/// The worker's step: mounts whose share someone is connected to stay; the others are unmounted
/// when their time is up – and at once when the server may no longer read their repository.
/// </summary>
public sealed record RunMountsCommand : ICommand;

internal sealed class RunMountsCommandHandler(StorageContext storage, IMountStore mounts, IArchiveListStore archives, IShareHelper helper, Mounting mounting)
    : ICommandHandler<RunMountsCommand>
{
    public async Task HandleAsync(RunMountsCommand command, CancellationToken cancellationToken)
    {
        var all = await mounts.GetMountsAsync(null, cancellationToken);
        if (all.Count == 0)
        {
            return;
        }

        var active = await helper.ActiveSharesAsync(cancellationToken);
        var idle = await mounting.IdleAsync(cancellationToken);
        foreach (var mount in all)
        {
            var repository = await storage.Store.FindRepositoryAsync(mount.RepositoryId, cancellationToken);
            if (repository is null || repository.IsDeleted || await archives.GetKeyAsync(mount.RepositoryId, cancellationToken) is null)
            {
                await mounting.UnmountAsync(mount, cancellationToken);
            }
            else if (mount.ShareName is { } share && active.Contains(share))
            {
                mount.KeepUntil(storage.Now + idle);
            }
            else if (storage.Now >= mount.ExpiresAt)
            {
                await mounting.UnmountAsync(mount, cancellationToken);
            }
        }

        await mounts.SaveChangesAsync(cancellationToken);
    }
}

/// <summary>After the server started: what was mounted before is gone or stale – unmount and unshare everything.</summary>
public sealed record ResetMountsCommand : ICommand;

internal sealed class ResetMountsCommandHandler(IMountStore mounts, IShareHelper helper, IMountFolders folders) : ICommandHandler<ResetMountsCommand>
{
    public async Task HandleAsync(ResetMountsCommand command, CancellationToken cancellationToken)
    {
        if ((await helper.StatusAsync(cancellationToken)).Reachable)
        {
            await helper.ResetAsync(cancellationToken);
        }

        foreach (var mount in await mounts.GetMountsAsync(null, cancellationToken))
        {
            folders.Delete(mount.Id);
            mounts.Remove(mount);
        }

        await mounts.SaveChangesAsync(cancellationToken);
    }
}

/// <summary>A user sets (or changes) their password for the SMB shares; they log in with their BorgStudio name.</summary>
public sealed record SetSmbPasswordCommand([property: Required] string ActingUserId, string Password) : ICommand<AccountResult>;

internal sealed class SetSmbPasswordCommandHandler(StorageContext storage, IMountStore mounts, IShareHelper helper, Mounting mounting, ISharesTexts texts)
    : ICommandHandler<SetSmbPasswordCommand, AccountResult>
{
    public async Task<AccountResult> HandleAsync(SetSmbPasswordCommand command, CancellationToken cancellationToken)
    {
        var acting = await storage.RequireActingAsync(command.ActingUserId, cancellationToken);
        if (command.Password is not { Length: >= 8 and <= 128 } || command.Password.Any(char.IsControl))
        {
            return AccountResult.Failed(texts.PasswordInvalid);
        }

        if (!(await helper.StatusAsync(cancellationToken)).Smb)
        {
            return AccountResult.Failed(texts.SmbNotAvailable);
        }

        var set = await helper.SetSmbPasswordAsync(acting.UserName, command.Password, cancellationToken);
        if (!set.Succeeded)
        {
            return AccountResult.Failed(string.Format(CultureInfo.CurrentCulture, texts.MountFailed, set.Error));
        }

        if (await mounts.GetSmbAccountAsync(acting.Id, cancellationToken) is { } account)
        {
            account.Changed(storage.Now);
        }
        else
        {
            mounts.Add(SmbAccount.Create(acting.Id, storage.Now));
        }

        await mounts.SaveChangesAsync(cancellationToken);
        await mounting.RefreshSharesAsync(cancellationToken);
        return AccountResult.Success;
    }
}

/// <summary>A user removes their SMB password: they can no longer connect to shares.</summary>
public sealed record RemoveSmbPasswordCommand([property: Required] string ActingUserId) : ICommand<AccountResult>;

internal sealed class RemoveSmbPasswordCommandHandler(StorageContext storage, IMountStore mounts, IShareHelper helper, Mounting mounting)
    : ICommandHandler<RemoveSmbPasswordCommand, AccountResult>
{
    public async Task<AccountResult> HandleAsync(RemoveSmbPasswordCommand command, CancellationToken cancellationToken)
    {
        var acting = await storage.RequireActingAsync(command.ActingUserId, cancellationToken);
        if (await mounts.GetSmbAccountAsync(acting.Id, cancellationToken) is { } account)
        {
            await helper.RemoveSmbUserAsync(acting.UserName, cancellationToken);
            mounts.Remove(account);
            await mounts.SaveChangesAsync(cancellationToken);
            await mounting.RefreshSharesAsync(cancellationToken);
        }

        return AccountResult.Success;
    }
}

/// <summary>How long mounts stay without use (administrators).</summary>
public sealed record SetMountIdleCommand([property: Required] string ActingUserId, int Minutes) : ICommand<AccountResult>;

internal sealed class SetMountIdleCommandHandler(StorageContext storage, IServerSettingsStore settings, ISharesTexts texts)
    : ICommandHandler<SetMountIdleCommand, AccountResult>
{
    public async Task<AccountResult> HandleAsync(SetMountIdleCommand command, CancellationToken cancellationToken)
    {
        await storage.RequireAdministratorAsync(command.ActingUserId, cancellationToken);
        if (command.Minutes is < 5 or > ServerSettings.MaxMountIdleMinutes)
        {
            return AccountResult.Failed(texts.IdleInvalid);
        }

        var current = await settings.GetAsync(cancellationToken);
        current.MountIdleMinutes = command.Minutes;
        await settings.SaveAsync(current, cancellationToken);
        return AccountResult.Success;
    }
}

/// <summary>One mount for the repository page.</summary>
/// <param name="ArchiveName"><c>null</c> for the whole repository.</param>
/// <param name="ShareName">The SMB share (\\server\name); <c>null</c> when not shared.</param>
/// <param name="NfsPath">The exported folder (server:path); <c>null</c> when not exported.</param>
/// <param name="NfsClients">Who may mount it over NFS.</param>
/// <param name="BorgId">borg's id of the mounted archive; <c>null</c> for the whole repository.</param>
public sealed record MountItem(
    Guid Id, string? ArchiveName, string? ShareName, string MountedBy, DateTimeOffset MountedAt, DateTimeOffset ExpiresAt,
    string? NfsPath = null, string? NfsClients = null, string? BorgId = null);

/// <param name="CanMount">The user may mount (sees the contents, the server has the passphrase).</param>
/// <param name="MountAvailable">The share helper runs and FUSE is there.</param>
/// <param name="SmbAvailable">Samba is set up for BorgStudio.</param>
/// <param name="HasSmbPassword">The user set an SMB password (else they cannot open shares).</param>
/// <param name="NfsAvailable">The kernel's NFS server runs here.</param>
public sealed record RepositoryMounts(
    bool CanMount, bool MountAvailable, bool SmbAvailable, bool HasSmbPassword, IReadOnlyList<MountItem> Mounts, bool NfsAvailable = false);

/// <summary>The repository's mounts for its page; <c>null</c> if the user may not see the repository.</summary>
public sealed record GetMountsQuery([property: Required] string ActingUserId, Guid RepositoryId) : IQuery<RepositoryMounts?>;

internal sealed class GetMountsQueryHandler(StorageContext storage, IMountStore mounts, IShareHelper helper, ArchiveAccess access, IMountFolders folders)
    : IQueryHandler<GetMountsQuery, RepositoryMounts?>
{
    public async Task<RepositoryMounts?> HandleAsync(GetMountsQuery query, CancellationToken cancellationToken)
    {
        var acting = await storage.RequireActingAsync(query.ActingUserId, cancellationToken);
        var repository = await storage.Store.FindRepositoryAsync(query.RepositoryId, cancellationToken);
        if (repository is null || repository.IsDeleted || !StorageContext.CanSee(acting, repository))
        {
            return null;
        }

        var canMount = await access.RepositoryAsync(query.ActingUserId, repository.Id, cancellationToken) is not null;
        var status = canMount ? await helper.StatusAsync(cancellationToken) : ShareHelperStatus.Unreachable;
        var users = await storage.UsersByIdAsync(cancellationToken);
        return new RepositoryMounts(
            canMount,
            status.Mount,
            status.Smb,
            await mounts.GetSmbAccountAsync(acting.Id, cancellationToken) is not null,
            canMount
                ? [.. (await mounts.GetMountsAsync(repository.Id, cancellationToken)).Select(m => new MountItem(
                    m.Id, m.ArchiveName, m.ShareName, users.TryGetValue(m.MountedByUserId, out var user) ? user.UserName : "?", m.MountedAt, m.ExpiresAt,
                    m.NfsClients is null ? null : folders.PathOf(m.Id), m.NfsClients, m.BorgId))]
                : [],
            status.Nfs);
    }
}

/// <summary>The user's SMB access for the account page.</summary>
public sealed record SmbAccess(bool Available, bool HasPassword, string LoginName, DateTimeOffset? SetAt);

public sealed record GetSmbAccessQuery([property: Required] string ActingUserId) : IQuery<SmbAccess>;

internal sealed class GetSmbAccessQueryHandler(StorageContext storage, IMountStore mounts, IShareHelper helper) : IQueryHandler<GetSmbAccessQuery, SmbAccess>
{
    public async Task<SmbAccess> HandleAsync(GetSmbAccessQuery query, CancellationToken cancellationToken)
    {
        var acting = await storage.RequireActingAsync(query.ActingUserId, cancellationToken);
        var account = await mounts.GetSmbAccountAsync(acting.Id, cancellationToken);
        return new SmbAccess((await helper.StatusAsync(cancellationToken)).Smb, account is not null, acting.UserName, account?.SetAt);
    }
}

/// <summary>The mount settings and whether the share helper runs (for the settings page).</summary>
public sealed record MountSettings(int IdleMinutes, ShareHelperStatus Helper);

public sealed record GetMountSettingsQuery : IQuery<MountSettings>;

internal sealed class GetMountSettingsQueryHandler(IServerSettingsStore settings, IShareHelper helper) : IQueryHandler<GetMountSettingsQuery, MountSettings>
{
    public async Task<MountSettings> HandleAsync(GetMountSettingsQuery query, CancellationToken cancellationToken) =>
        new((await settings.GetAsync(cancellationToken)).MountIdleMinutes, await helper.StatusAsync(cancellationToken));
}
