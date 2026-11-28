namespace Pen.Tests;

/// <summary>
/// Native.GetAccountHome reads pw_dir at the right offset of struct passwd: it matches what the system's own
/// tools print for the process's user. Read-only.
/// </summary>
public class AccountHomeTests
{
    [Fact]
    public void TheAccountHome_IsTheUserDatabasesHomeForTheUid()
    {
        // getent on Linux prints name:passwd:uid:gid:gecos:dir:shell; id -P on macOS prints
        // name:passwd:uid:gid:class:change:expire:gecos:dir:shell. Either way pw_dir is the second-last field.
        var r = Proc.Capture("sh", ["-c", "getent passwd \"$(id -u)\" 2>/dev/null || id -P"]);
        Assert.SkipWhen(r.ExitStatus.ExitCode != 0, "the process's user has no user database entry");
        var fields = r.StandardOutput.TrimEnd('\n').Split(':');

        Assert.Equal(new AccountHomeLookup.Found(fields[^2]), Native.GetAccountHome());
    }
}
