using MacRunner.Agent;
using MacRunner.Core;

namespace MacRunner.Tests;

public sealed class BackupTests(AgentFixture agent) : IClassFixture<AgentFixture>
{
    private static string NewName() => "bk-" + Guid.NewGuid().ToString("N")[..8];

    private string ProjectFolder()
    {
        string local = agent.NewLocalFolder();
        Directory.CreateDirectory(Path.Combine(local, ".git"));
        Directory.CreateDirectory(Path.Combine(local, "src", "build"));
        Directory.CreateDirectory(Path.Combine(local, "bin"));
        File.WriteAllText(Path.Combine(local, ".git", "HEAD"), "ref: refs/heads/main");
        File.WriteAllText(Path.Combine(local, "src", "build", "script.sh"), "echo hi");
        File.WriteAllText(Path.Combine(local, "bin", "big.dll"), "binary");
        return local;
    }

    [Fact]
    public async Task BackupThenRestore_KeepsHistoryAndSource_AndLeavesBuildOutputBehind()
    {
        using var client = agent.Client();
        string name = NewName(), back = Path.Combine(agent.NewLocalFolder(), "restored");

        var (backup, sent, leftOut) = await client.BackupAsync(ProjectFolder(), name, everything: false);
        int restored = await client.RestoreAsync(name, null, back);

        Assert.Equal(2, sent);
        Assert.Equal(2, restored);
        Assert.Equal(name, backup.Name);
        Assert.Equal(["bin"], leftOut);
        Assert.InRange(backup.Saved, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
        Assert.Equal("ref: refs/heads/main", File.ReadAllText(Path.Combine(back, ".git", "HEAD")));
        Assert.Equal("echo hi", File.ReadAllText(Path.Combine(back, "src", "build", "script.sh")));
        Assert.False(Directory.Exists(Path.Combine(back, "bin")));
    }

    [Fact]
    public async Task Backup_LeavesNothingOut_WhenEverythingIsAsked()
    {
        using var client = agent.Client();
        string name = NewName(), back = agent.NewLocalFolder();

        var (_, sent, leftOut) = await client.BackupAsync(ProjectFolder(), name, everything: true);
        await client.RestoreAsync(name, null, back);

        Assert.Equal(3, sent);
        Assert.Empty(leftOut);
        Assert.True(File.Exists(Path.Combine(back, "bin", "big.dll")));
    }

    [Fact]
    public async Task Backups_AreListedNewestFirst_AndAnEarlierVersionCanBeRestored()
    {
        using var client = agent.Client();
        string name = NewName(), local = agent.NewLocalFolder(), back = agent.NewLocalFolder();
        File.WriteAllText(Path.Combine(local, "notes.txt"), "first");
        var (first, _, _) = await client.BackupAsync(local, name, everything: false);
        File.WriteAllText(Path.Combine(local, "notes.txt"), "second");
        var (second, _, _) = await client.BackupAsync(local, name, everything: false);

        var listed = (await client.BackupsAsync()).Where(b => b.Name == name).ToList();
        await client.RestoreAsync(name, first.Version, back);

        Assert.Equal([second.Version, first.Version], listed.Select(b => b.Version));
        Assert.All(listed, b => Assert.True(b.Bytes > 0));
        Assert.Equal("first", File.ReadAllText(Path.Combine(back, "notes.txt")));
    }

    [Fact]
    public async Task Restore_IsRefused_WhenTheLocalFolderHoldsFilesOrTheBackupIsUnknown()
    {
        using var client = agent.Client();
        string name = NewName(), local = agent.NewLocalFolder(), busy = agent.NewLocalFolder();
        File.WriteAllText(Path.Combine(local, "notes.txt"), "saved");
        File.WriteAllText(Path.Combine(busy, "newer.txt"), "newer work");
        await client.BackupAsync(local, name, everything: false);

        await Assert.ThrowsAsync<InvalidRequestException>(() => client.RestoreAsync(name, null, busy));
        var unknown = await Assert.ThrowsAsync<RunnerException>(() => client.RestoreAsync("never-saved", null, agent.NewLocalFolder()));
        var noVersion = await Assert.ThrowsAsync<RunnerException>(() => client.RestoreAsync(name, "20000101-000000", agent.NewLocalFolder()));

        Assert.Equal("newer work", File.ReadAllText(Path.Combine(busy, "newer.txt")));
        Assert.False(File.Exists(Path.Combine(busy, "notes.txt")));
        Assert.Contains("no backup", unknown.Message);
        Assert.Contains("no backup", noVersion.Message);
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("..")]
    [InlineData(".hidden")]
    [InlineData("")]
    public async Task Store_RefusesANameThatIsNotAPlainName(string name)
    {
        var store = new Backups(Path.Combine(agent.Folder, "store-" + Guid.NewGuid().ToString("N")), kept: 5);
        using var empty = new MemoryStream();

        await Assert.ThrowsAsync<InvalidRequestException>(() => store.SaveAsync(name, empty, CancellationToken.None));
        Assert.Throws<InvalidRequestException>(() => store.Find(name, null));
        Assert.False(Directory.Exists(store.Root));
    }

    [Theory]
    [InlineData("../../agent.key.pem")]
    [InlineData("20261208-141500/../x")]
    [InlineData("20261208-141500.zip")]
    [InlineData("not-a-version")]
    public void Store_RefusesAVersionThatIsNotAVersion(string version)
    {
        var store = new Backups(Path.Combine(agent.Folder, "store-" + Guid.NewGuid().ToString("N")), kept: 5);

        var error = Assert.Throws<InvalidRequestException>(() => store.Find("project", version));

        Assert.Contains("looks like", error.Message);
    }

    [Fact]
    public async Task Agent_RefusesABadNameOrVersion_WithItsOwnMessage()
    {
        using var client = agent.Client();
        string local = agent.NewLocalFolder();
        File.WriteAllText(Path.Combine(local, "notes.txt"), "x");

        var name = await Assert.ThrowsAsync<RunnerException>(() => client.BackupAsync(local, "bad name!", everything: false));
        var version = await Assert.ThrowsAsync<RunnerException>(() => client.RestoreAsync("project", "not-a-version", Path.Combine(agent.NewLocalFolder(), "out")));

        Assert.Contains("1 to 64 letters", name.Message);
        Assert.Contains("looks like", version.Message);
    }

    [Fact]
    public async Task Restore_LeavesNothingBehind_WhenItFails()
    {
        using var client = agent.Client();
        string parent = agent.NewLocalFolder(), target = Path.Combine(parent, "out");

        await Assert.ThrowsAsync<RunnerException>(() => client.RestoreAsync("never-saved", null, target));

        Assert.Empty(Directory.GetFileSystemEntries(parent));
    }

    [Fact]
    public async Task BackupThenRestore_KeepsEmptyFolders_AndCopiesAFileAnotherProgramHoldsOpen()
    {
        using var client = agent.Client();
        string name = NewName(), local = agent.NewLocalFolder(), back = Path.Combine(agent.NewLocalFolder(), "out");
        Directory.CreateDirectory(Path.Combine(local, ".git", "refs", "tags"));
        string open = Path.Combine(local, "open.log");
        File.WriteAllText(open, "still being written");

        using (new FileStream(open, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            await client.BackupAsync(local, name, everything: false);
        }
        await client.RestoreAsync(name, null, back);

        Assert.True(Directory.Exists(Path.Combine(back, ".git", "refs", "tags")));
        Assert.Equal("still being written", File.ReadAllText(Path.Combine(back, "open.log")));
    }

    [Fact]
    public async Task Backup_IsRefused_WhenTheFolderIsEmpty()
    {
        using var client = agent.Client();

        await Assert.ThrowsAsync<InvalidRequestException>(() => client.BackupAsync(agent.NewLocalFolder(), NewName(), everything: false));
    }

    [Fact]
    public async Task Store_RefusesWhatIsNotAZip_AndLeavesNothingBehind()
    {
        var store = new Backups(Path.Combine(agent.Folder, "store-" + Guid.NewGuid().ToString("N")), kept: 5);
        using var notAZip = new MemoryStream("this is not a zip"u8.ToArray());

        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync("project", notAZip, CancellationToken.None));

        Assert.Empty(store.List());
        Assert.Empty(Directory.GetFiles(Path.Combine(store.Root, "project")));
    }

    [Fact]
    public async Task Store_KeepsOnlyTheNewestCopies_WhenALimitIsSet()
    {
        var store = new Backups(Path.Combine(agent.Folder, "store-" + Guid.NewGuid().ToString("N")), kept: 2);
        string local = agent.NewLocalFolder();
        File.WriteAllText(Path.Combine(local, "notes.txt"), "x");
        var saved = new List<BackupView>();

        for (int i = 0; i < 3; i++)
        {
            using var zip = new MemoryStream();
            FolderZip.Create(local, zip);
            zip.Position = 0;
            saved.Add(await store.SaveAsync("project", zip, CancellationToken.None));
        }

        Assert.Equal([saved[2].Version, saved[1].Version], store.List().Select(b => b.Version));
        Assert.Equal(3, saved.Select(b => b.Version).Distinct().Count());
    }

    [Fact]
    public async Task Info_SaysWhereBackupsAreKept_OutsideTheWorkspaces()
    {
        using var client = agent.Client();

        var info = await client.InfoAsync();

        Assert.False(string.IsNullOrEmpty(info.BackupRoot));
        Assert.DoesNotContain(info.WorkspaceRoot + Path.DirectorySeparatorChar, info.BackupRoot + Path.DirectorySeparatorChar);
    }
}
