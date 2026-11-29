using System.ComponentModel.DataAnnotations;

using BorgStudio.Server.Application.Abstractions.Accounts;
using BorgStudio.Server.Application.Abstractions.Archives;
using BorgStudio.Server.Application.Abstractions.Messaging;
using BorgStudio.Server.Application.Abstractions.Statistics;
using BorgStudio.Server.Application.Storage;
using BorgStudio.Server.Domain.Archives;
using BorgStudio.Server.Domain.Statistics;

namespace BorgStudio.Server.Application.Archives;

/// <summary>
/// A BorgStudio app reports a repository's archives as it listed them just now (after a backup,
/// a prune, or when it showed them). The list replaces the one reported before; details the app
/// did not know this time (it loads them for the newest archives only) are kept.
/// </summary>
public sealed record ReportArchiveListCommand(
    [property: Required] string UserId,
    string? By,
    Guid RepositoryId,
    IReadOnlyList<ArchiveFacts> Archives) : ICommand<AccountResult>;

internal sealed class ReportArchiveListCommandHandler(StorageContext storage, IArchiveListStore archives)
    : ICommandHandler<ReportArchiveListCommand, AccountResult>
{
    /// <summary>More than any repository should hold; protects the database from a broken app.</summary>
    public const int MaxArchives = 100_000;

    public async Task<AccountResult> HandleAsync(ReportArchiveListCommand command, CancellationToken cancellationToken)
    {
        var acting = await storage.RequireActingAsync(command.UserId, cancellationToken);
        var repository = await storage.Store.FindRepositoryAsync(command.RepositoryId, cancellationToken);
        if (repository is null || repository.IsDeleted || repository.AccessFor(acting.Id) is null)
        {
            return AccountResult.Failed(storage.Texts.NoAccessToRepository);
        }

        var listed = command.Archives
            .Where(a => ReportedArchive.IsBorgId(a.BorgId) && !string.IsNullOrWhiteSpace(a.Name))
            .Take(MaxArchives)
            .Select(Clean)
            .DistinctBy(a => a.BorgId, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var known = (await archives.GetArchivesAsync(repository.Id, cancellationToken))
            .ToDictionary(a => a.BorgId, StringComparer.OrdinalIgnoreCase);
        foreach (var facts in listed)
        {
            if (known.Remove(facts.BorgId, out var archive))
            {
                archive.Update(facts);
            }
            else
            {
                archives.Add(ReportedArchive.Create(repository.Id, facts));
            }
        }

        // What the app no longer lists was deleted (by a prune, by hand, or by another computer).
        foreach (var gone in known.Values)
        {
            archives.Remove(gone);
        }

        if (await archives.GetStateAsync(repository.Id, cancellationToken) is { } state)
        {
            state.Reported(storage.Now, acting.Id, command.By);
        }
        else
        {
            archives.Add(ArchiveListState.Create(repository.Id, storage.Now, acting.Id, command.By));
        }

        await archives.SaveChangesAsync(cancellationToken);
        return AccountResult.Success;
    }

    private static ArchiveFacts Clean(ArchiveFacts facts) => facts with
    {
        BorgId = facts.BorgId.ToLowerInvariant(),
        Name = Cut(facts.Name.Trim(), ReportedArchive.NameMaxLength)!,
        Hostname = Cut(facts.Hostname, ReportedArchive.TextMaxLength),
        Username = Cut(facts.Username, ReportedArchive.TextMaxLength),
        Comment = Cut(facts.Comment, ReportedArchive.CommentMaxLength),
        DurationSeconds = facts.DurationSeconds is >= 0 ? facts.DurationSeconds : null,
        OriginalBytes = facts.OriginalBytes is >= 0 ? facts.OriginalBytes : null,
        CompressedBytes = facts.CompressedBytes is >= 0 ? facts.CompressedBytes : null,
        Files = facts.Files is >= 0 ? facts.Files : null,
    };

    private static string? Cut(string? text, int length) =>
        string.IsNullOrEmpty(text) ? null : text.Length > length ? text[..length] : text;
}

/// <summary>One archive for the repository page.</summary>
/// <param name="AddedBytes">What the archive added to the repository when it was created (from the app's backup report).</param>
public sealed record ArchiveItem(
    string Name,
    DateTimeOffset Start,
    string? Hostname,
    string? Username,
    string? Comment,
    double? DurationSeconds,
    long? OriginalBytes,
    long? CompressedBytes,
    long? AddedBytes,
    long? Files);

/// <summary>A repository's archives as last reported; <see cref="ReportedAt"/> is <c>null</c> if no app reported them yet.</summary>
/// <param name="ReportedBy">The user whose app reported the list.</param>
/// <param name="By">The paired app (computer) that reported it.</param>
public sealed record RepositoryArchives(DateTimeOffset? ReportedAt, string? ReportedBy, string? By, IReadOnlyList<ArchiveItem> Archives);

/// <summary>The archives of a repository as the apps reported them; <c>null</c> if the user may not see the repository.</summary>
public sealed record GetRepositoryArchivesQuery([property: Required] string ActingUserId, Guid RepositoryId) : IQuery<RepositoryArchives?>;

internal sealed class GetRepositoryArchivesQueryHandler(StorageContext storage, IArchiveListStore archives, IStatisticsStore statistics)
    : IQueryHandler<GetRepositoryArchivesQuery, RepositoryArchives?>
{
    public async Task<RepositoryArchives?> HandleAsync(GetRepositoryArchivesQuery query, CancellationToken cancellationToken)
    {
        var acting = await storage.RequireActingAsync(query.ActingUserId, cancellationToken);
        var repository = await storage.Store.FindRepositoryAsync(query.RepositoryId, cancellationToken);
        if (repository is null || repository.IsDeleted || !StorageContext.CanSee(acting, repository))
        {
            return null;
        }

        var state = await archives.GetStateAsync(repository.Id, cancellationToken);
        if (state is null)
        {
            return new RepositoryArchives(null, null, null, []);
        }

        // Backup reports know what each new archive added, and its sizes when the list has none.
        var listed = await archives.GetArchivesAsync(repository.Id, cancellationToken);
        var oldest = listed.Count == 0 ? state.ReportedAt : listed.Min(a => a.Start);
        var backups = (await statistics.GetReportsAsync(repository.Id, oldest.AddDays(-1), cancellationToken))
            .Where(r => r.Kind == AppReportKind.Backup && r.ArchiveName is not null)
            .GroupBy(r => r.ArchiveName!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);

        var users = await storage.UsersByIdAsync(cancellationToken);
        var items = listed
            .OrderByDescending(a => a.Start)
            .ThenByDescending(a => a.Name, StringComparer.Ordinal)
            .Select(a =>
            {
                var backup = backups.GetValueOrDefault(a.Name);
                return new ArchiveItem(
                    a.Name,
                    a.Start,
                    a.Hostname,
                    a.Username,
                    a.Comment,
                    a.DurationSeconds ?? backup?.DurationSeconds,
                    a.OriginalBytes ?? backup?.OriginalBytes,
                    a.CompressedBytes ?? backup?.CompressedBytes,
                    backup?.DeduplicatedBytes,
                    a.Files ?? backup?.Files);
            })
            .ToList();
        return new RepositoryArchives(
            state.ReportedAt,
            users.TryGetValue(state.UserId, out var user) ? user.UserName : null,
            state.By,
            items);
    }
}
