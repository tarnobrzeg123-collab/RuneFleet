using System.Security.Principal;
using RuneFleet.Models;
using RuneFleet.Services;

namespace RuneFleet.Tests;

[CollectionDefinition("Working directory", DisableParallelization = true)]
public class WorkingDirectoryCollection { }

[Collection("Working directory")]
public class ControlCommandLineTests
{
    [Fact]
    public void NoArgumentsStartsNormally()
    {
        Assert.True(ControlCommandLine.TryParse([], out var request));
        Assert.Null(request);
    }

    [Fact]
    public void LaunchOptionsPreserveNamesWithSpaces()
    {
        Assert.True(ControlCommandLine.TryParse(["--launch", "Example Name"], out var account));
        Assert.Equal(new ControlRequest("launch", Name: "Example Name"), account);
        Assert.True(ControlCommandLine.TryParse(["--launch-group", "Example Group"], out var group));
        Assert.Equal(new ControlRequest("launchGroup", Group: "Example Group"), group);
        Assert.True(ControlCommandLine.TryParse(["--launch-group", "--Example"], out group));
        Assert.Equal(new ControlRequest("launchGroup", Group: "--Example"), group);
    }

    [Theory]
    [InlineData("--launch")]
    [InlineData("--launch", " ")]
    [InlineData("--launch", "Account", "--launch-group", "Group")]
    [InlineData("--focus", "Account")]
    public void InvalidArgumentsNeverProduceARequest(params string[] args)
    {
        Assert.False(ControlCommandLine.TryParse(args, out var request));
        Assert.Null(request);
    }

    [Fact]
    public void ProcessOwnerCheckRequiresAVerifiedMatchingSid()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = Assert.IsType<SecurityIdentifier>(identity.User);
        var differentSid = new SecurityIdentifier(WellKnownSidType.NullSid, null);

        Assert.True(Program.IsProcessOwnedBy(Environment.ProcessId, user));
        Assert.False(Program.IsProcessOwnedBy(Environment.ProcessId, differentSid));
        Assert.False(Program.IsProcessOwnedBy(0, user));
    }

    [Fact]
    public void ColdStartUsesTheExecutableDirectoryForAccountsAndSettings()
    {
        var originalDirectory = Directory.GetCurrentDirectory();
        var workingDirectory = Directory.CreateTempSubdirectory("runefleet-cli-test-");
        try
        {
            Directory.SetCurrentDirectory(workingDirectory.FullName);

            var guiManager = new AccountManager();
            var cliManager = new AccountManager(useExecutableDirectory: true);

            Assert.Equal(Path.Combine(workingDirectory.FullName, "accounts.csv"), guiManager.FilePath);
            Assert.Equal(Path.Combine(AppContext.BaseDirectory, "accounts.csv"), cliManager.FilePath);
            Assert.Equal(Path.Combine(AppContext.BaseDirectory, "local-control.enabled"), LocalControlHost.SettingPath);
        }
        finally
        {
            Directory.SetCurrentDirectory(originalDirectory);
            workingDirectory.Delete();
        }
    }

    [Fact]
    public async Task LaunchGroupForwardsToThePipeAndUsesApiNameMatching()
    {
        var account = new Account { Group = ["Example Group"], Client = Environment.ProcessPath };
        var launched = new TaskCompletionSource<Account[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new LocalControlApi([account], _ => null, _ => false,
            _ => throw new InvalidOperationException(),
            members =>
            {
                launched.SetResult(members);
                return ControlResponse.Accepted;
            }, CancellationToken.None);
        var name = NewPipeName();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new LocalControlPipe(name, (request, _) => Task.FromResult(api.Handle(request)));

        Assert.True(ControlCommandLine.TryParse(["--launch-group", "EXAMPLE group"], out var request));
        var reply = await ControlCommandLine.SendAsync(name, Assert.IsType<ControlRequest>(request), timeout.Token);

        Assert.True(reply.Ok);
        Assert.Same(account, Assert.Single(await launched.Task.WaitAsync(timeout.Token)));
    }

    [Fact]
    public async Task CliRejectsAnOversizedResponse()
    {
        var name = NewPipeName();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var server = new LocalControlPipe(name,
            (_, _) => Task.FromResult(new ControlResponse(true, new string('x', 1024 * 1024))));

        var reply = await ControlCommandLine.SendAsync(name, new("ping"), timeout.Token);

        Assert.Equal(ControlResponse.Fail("RuneFleet's response exceeded 1 MiB."), reply);
    }

    [Fact]
    public async Task CliReportsAnUnavailableListener()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        var reply = await ControlCommandLine.SendAsync(NewPipeName(), new("ping"), timeout.Token);

        Assert.False(reply.Ok);
        Assert.Contains("not running or local control is not enabled", reply.Error);
    }

    private static string NewPipeName() => "RuneFleet.Control.Test." + Guid.NewGuid().ToString("N");
}
