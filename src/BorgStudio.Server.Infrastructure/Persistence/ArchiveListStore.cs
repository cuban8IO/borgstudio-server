using BorgStudio.Server.Application.Abstractions.Archives;
using BorgStudio.Server.Domain.Archives;

using Microsoft.EntityFrameworkCore;

namespace BorgStudio.Server.Infrastructure.Persistence;

internal sealed class ArchiveListStore(AppDbContext db) : IArchiveListStore
{
    public Task<ArchiveListState?> GetStateAsync(Guid repositoryId, CancellationToken cancellationToken) =>
        db.ArchiveLists.FirstOrDefaultAsync(s => s.RepositoryId == repositoryId, cancellationToken);

    public async Task<IReadOnlyList<ReportedArchive>> GetArchivesAsync(Guid repositoryId, CancellationToken cancellationToken) =>
        await db.ReportedArchives.Where(a => a.RepositoryId == repositoryId).ToListAsync(cancellationToken);

    public void Add(ArchiveListState state) => db.ArchiveLists.Add(state);

    public void Add(ReportedArchive archive) => db.ReportedArchives.Add(archive);

    public void Remove(ReportedArchive archive) => db.ReportedArchives.Remove(archive);

    public Task SaveChangesAsync(CancellationToken cancellationToken) => db.SaveChangesAsync(cancellationToken);
}
