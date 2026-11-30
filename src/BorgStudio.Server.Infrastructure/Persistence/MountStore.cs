using BorgStudio.Server.Application.Abstractions.Shares;
using BorgStudio.Server.Domain.Shares;

using Microsoft.EntityFrameworkCore;

namespace BorgStudio.Server.Infrastructure.Persistence;

internal sealed class MountStore(AppDbContext db) : IMountStore
{
    public async Task<IReadOnlyList<ArchiveMount>> GetMountsAsync(Guid? repositoryId, CancellationToken cancellationToken) =>
        await db.ArchiveMounts.Where(m => repositoryId == null || m.RepositoryId == repositoryId).OrderBy(m => m.MountedAt).ToListAsync(cancellationToken);

    public Task<SmbAccount?> GetSmbAccountAsync(string userId, CancellationToken cancellationToken) =>
        db.SmbAccounts.FirstOrDefaultAsync(a => a.UserId == userId, cancellationToken);

    public async Task<IReadOnlySet<string>> GetSmbUserIdsAsync(CancellationToken cancellationToken) =>
        (await db.SmbAccounts.AsNoTracking().Select(a => a.UserId).ToListAsync(cancellationToken)).ToHashSet();

    public void Add(ArchiveMount mount) => db.ArchiveMounts.Add(mount);

    public void Add(SmbAccount account) => db.SmbAccounts.Add(account);

    public void Remove(ArchiveMount mount) => db.ArchiveMounts.Remove(mount);

    public void Remove(SmbAccount account) => db.SmbAccounts.Remove(account);

    public Task SaveChangesAsync(CancellationToken cancellationToken) => db.SaveChangesAsync(cancellationToken);
}

/// <summary>data/mounts/&lt;id&gt;: owned by the service account; the share helper mounts there as root.</summary>
internal sealed class MountFolders(ServerPaths paths) : IMountFolders
{
    private string Folder => Path.Combine(paths.DataDirectory, "mounts");

    public string Create(Guid mountId)
    {
        var path = PathOf(mountId);
        Directory.CreateDirectory(path);
        return path;
    }

    public string PathOf(Guid mountId) => Path.Combine(Folder, mountId.ToString("N"));

    public void Delete(Guid mountId)
    {
        try
        {
            if (Directory.Exists(PathOf(mountId)) && !Directory.EnumerateFileSystemEntries(PathOf(mountId)).Any())
            {
                Directory.Delete(PathOf(mountId));
            }
        }
        catch (IOException)
        {
            // Still mounted (the helper failed to unmount): the next start cleans up.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
