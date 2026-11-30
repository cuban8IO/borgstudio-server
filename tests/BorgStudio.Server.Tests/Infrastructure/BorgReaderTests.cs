using BorgStudio.Server.Application.Abstractions.Archives;
using BorgStudio.Server.Application.Abstractions.Storage;
using BorgStudio.Server.Infrastructure.Archives;

namespace BorgStudio.Server.Tests.Infrastructure;

/// <summary>What the server's borg says, read: archives, errors, addresses.</summary>
public sealed class BorgReaderTests
{
    [Fact]
    public void ListAndInfo_GiveTheArchives_NewestFirst()
    {
        // Trimmed output of borg 1.4 "list --json --format {comment}{hostname}{username}" and "info --json --last 1".
        var listed = BorgReader.ParseArchives(
            """
            {"archives": [
              {"name": "nb-1", "id": "aa11", "start": "2026-11-05T08:00:00.000000", "comment": "", "hostname": "nb", "username": "me"},
              {"name": "nb-2", "id": "bb22", "start": "2026-11-06T09:30:15.123456", "comment": "before the update", "hostname": "nb", "username": "me"}
            ], "repository": {"id": "r1"}}
            """);
        Assert.Equal(["nb-2", "nb-1"], listed.Select(a => a.Name));
        Assert.Equal(("bb22", "before the update", "nb", "me"), (listed[0].BorgId, listed[0].Comment, listed[0].Hostname, listed[0].Username));

        // borg 1.2 lists whole seconds: archives of the same second keep borg's order (oldest first), reversed.
        var sameSecond = BorgReader.ParseArchives(
            """{"archives": [{"name": "a", "id": "1", "start": "2026-11-06T09:30:15"}, {"name": "b", "id": "2", "start": "2026-11-06T09:30:15"}]}""");
        Assert.Equal(["b", "a"], sameSecond.Select(a => a.Name));
        Assert.Null(listed[1].Comment);
        Assert.Null(listed[0].OriginalBytes);

        var details = Assert.Single(BorgReader.ParseArchives(
            """
            {"archives": [{"name": "nb-2", "id": "bb22", "start": "2026-11-06T09:30:15.123456", "duration": 44.9, "hostname": "nb",
              "stats": {"original_size": 5000, "compressed_size": 3000, "deduplicated_size": 120, "nfiles": 42}}]}
            """));
        Assert.Equal((44.9, 5000L, 3000L, 42L), (details.DurationSeconds!.Value, details.OriginalBytes!.Value, details.CompressedBytes!.Value, details.Files!.Value));
    }

    [Theory]
    [InlineData("PassphraseWrong", BorgReadProblem.WrongPassphrase)]
    [InlineData("KeyfileNotFoundError", BorgReadProblem.KeyMissing)]
    [InlineData("Repository.DoesNotExist", BorgReadProblem.NotARepository)]
    [InlineData("Repository.InvalidRepository", BorgReadProblem.NotARepository)]
    [InlineData("LockTimeout", BorgReadProblem.Locked)]
    [InlineData("Something.Else", BorgReadProblem.Other)]
    public void Errors_AreToldApartByBorgsMessageId(string messageId, BorgReadProblem problem)
    {
        var log = $$"""
            {"type": "log_message", "levelname": "INFO", "message": "starting"}
            {"type": "log_message", "levelname": "ERROR", "msgid": "{{messageId}}", "message": "what borg says"}
            """;
        var result = BorgReader.ParseError(log, 2);
        Assert.Equal(problem, result.Problem);
        Assert.Equal("what borg says", result.Message);
    }

    [Fact]
    public void SshProblems_AreUnreachable_AndPlainTextIsKept()
    {
        var result = BorgReader.ParseError("u123@box.example: Permission denied (publickey).\nConnection closed by remote host. Is borg working on the server?", 2);
        Assert.Equal(BorgReadProblem.Unreachable, result.Problem);
        Assert.Contains("Permission denied", result.Message, StringComparison.Ordinal);
        Assert.Equal("borg ended with exit code 2", BorgReader.ParseError(string.Empty, 2).Message);
    }

    [Fact]
    public void Addresses_AreTheFolder_OrSshToTheDatastoresHome()
    {
        var id = Guid.NewGuid();
        Assert.Equal("/srv/repos/admin/laptop", BorgReader.Location(new BorgTarget(id, "/srv/repos/admin/laptop")));
        var remote = new RemoteTarget(Guid.NewGuid(), "u123.your-storagebox.de", 23, "u123", null, "borg-1.4");
        Assert.Equal($"ssh://u123@u123.your-storagebox.de:23/./{id:N}", BorgReader.Location(new BorgTarget(id, $"{id:N}", remote)));
    }

    [Fact]
    public void ShellQuoting_KeepsArgumentsWhole()
    {
        Assert.Equal("ssh -o UserKnownHostsFile=/data/known_hosts", Shell.Join(["ssh", "-o", "UserKnownHostsFile=/data/known_hosts"]));
        Assert.Equal("'/data dir/key' 'it'\"'\"'s'", Shell.Join(["/data dir/key", "it's"]));
        Assert.Equal("''", Shell.Quote(string.Empty));
    }
}
