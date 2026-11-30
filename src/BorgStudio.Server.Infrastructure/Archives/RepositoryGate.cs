using BorgStudio.Server.Application.Abstractions.Archives;

namespace BorgStudio.Server.Infrastructure.Archives;

/// <summary>
/// One lock file per repository in data/gates, opened exclusively: the operating system keeps
/// it apart between the web server and the SSH service's processes (and frees it when a process ends).
/// </summary>
internal sealed class RepositoryGate(ServerPaths paths) : IRepositoryGate
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(200);

    public async Task<IAsyncDisposable?> EnterAsync(Guid repositoryId, TimeSpan wait, CancellationToken cancellationToken)
    {
        var folder = Path.Combine(paths.DataDirectory, "gates");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, $"{repositoryId:N}.lock");
        var deadline = DateTime.UtcNow + wait;
        while (true)
        {
            try
            {
                return new FileStream(file, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(Poll, cancellationToken);
            }
            catch (IOException)
            {
                return null;
            }
        }
    }
}
