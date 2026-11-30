using BorgStudio.Server.Domain.Shares;

namespace BorgStudio.Server.Application.Abstractions.Shares;

/// <summary>The mounts and the users' SMB accounts.</summary>
public interface IMountStore
{
    /// <summary>Mounts of one repository (or all), tracked.</summary>
    Task<IReadOnlyList<ArchiveMount>> GetMountsAsync(Guid? repositoryId, CancellationToken cancellationToken);

    Task<SmbAccount?> GetSmbAccountAsync(string userId, CancellationToken cancellationToken);

    /// <summary>The users who have an SMB password.</summary>
    Task<IReadOnlySet<string>> GetSmbUserIdsAsync(CancellationToken cancellationToken);

    void Add(ArchiveMount mount);

    void Add(SmbAccount account);

    void Remove(ArchiveMount mount);

    void Remove(SmbAccount account);

    Task SaveChangesAsync(CancellationToken cancellationToken);
}

/// <summary>The folders in data/mounts that mounts go to.</summary>
public interface IMountFolders
{
    /// <summary>Creates the (empty) folder for a mount and returns its path.</summary>
    string Create(Guid mountId);

    string PathOf(Guid mountId);

    /// <summary>Removes the folder (once it is unmounted).</summary>
    void Delete(Guid mountId);
}
