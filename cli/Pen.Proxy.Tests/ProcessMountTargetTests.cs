using System.Diagnostics;
using System.Text;
using Pen.Proxy.GitFilter;
using Pen.Proxy.Platform;
using Pen.TestSupport;

namespace Pen.Proxy.Tests;

public class ProcessMountTargetTests
{
    /// <summary>A process whose main thread exits while another thread runs on, in the same mount namespace.</summary>
    private const string LeaderExitsSource = """
        #include <pthread.h>
        #include <sys/syscall.h>
        #include <unistd.h>

        static void *run_on(void *unused) {
          (void)unused;
          for (;;)
            pause();
          return 0;
        }

        int main(void) {
          pthread_t thread;
          if (pthread_create(&thread, 0, run_on, 0) != 0)
            return 1;
          // Ends this thread alone, where exit() would end them all.
          syscall(SYS_exit, 0);
          return 0;
        }
        """;

    [Fact]
    public void ReadsAProcesssMountsAsItsMountInfoListsThem()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "pen-proxy reads its target from Linux's /proc");

        var table = MountTable.Parse(
            Encoding.UTF8.GetString(new ProcessMountTarget(Environment.ProcessId).ReadMounts()));

        Assert.NotNull(table.TopAt("/"));
        Assert.Equal("proc", table.TopAt("/proc")?.FileSystemType);
    }

    /// <summary>A table larger than the buffer is read whole, the buffer growing to hold it, and each read gives the
    /// table as it is then.</summary>
    [Fact]
    public void ReadsATableLargerThanItsBufferWhole_AgainAndAgain()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "pen-proxy reads its target from Linux's /proc");
        var target = new ProcessMountTarget(Environment.ProcessId, initialBufferSize: 16);

        var first = target.ReadMounts().ToArray();
        var second = target.ReadMounts().ToArray();

        var expected = File.ReadAllBytes($"/proc/{Environment.ProcessId}/mountinfo");
        Assert.True(expected.Length > 16);
        Assert.Equal(expected, first);
        Assert.Equal(expected, second);
    }

    [Fact]
    public void ALiveProcessIsntGone()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "pen-proxy reads its target from Linux's /proc");

        Assert.False(new ProcessMountTarget(Environment.ProcessId).IsGone());
    }

    [Fact]
    public void AProcessThatIsntThereIsGone()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "pen-proxy reads its target from Linux's /proc");

        // Above the largest pid_max Linux allows (2^22).
        Assert.True(new ProcessMountTarget(int.MaxValue).IsGone());
    }

    [Fact]
    public void AProcessWhoseMainThreadExitedWhileAnotherRunsIsntGone_UntilThatOneEndsToo()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "pen-proxy reads its target from Linux's /proc");
        Assert.SkipUnless(IsOnPath("cc"), "the helper process is built with cc");

        using var temp = new TempDir();
        var source = Path.Combine(temp.Path, "leader-exits.c");
        var program = Path.Combine(temp.Path, "leader-exits");
        File.WriteAllText(source, LeaderExitsSource);
        using (var build = Process.Start(new ProcessStartInfo("cc", ["-pthread", "-o", program, source]))!)
        {
            build.WaitForExit();
            Assert.Equal(0, build.ExitCode);
        }

        using var helper = Process.Start(new ProcessStartInfo(program))!;
        try
        {
            var pid = helper.Id;
            WaitUntil(() => LeaderState(pid) == 'Z' && Directory.GetDirectories($"/proc/{pid}/task").Length == 2);
            // What the target's own entries show now: a zombie with no mount namespace to read.
            Assert.NotEqual(0, Native.ReadLinkError($"/proc/{pid}/ns/mnt"));

            Assert.False(new ProcessMountTarget(pid).IsGone());

            helper.Kill();
            helper.WaitForExit();
            Assert.True(new ProcessMountTarget(pid).IsGone());
        }
        finally
        {
            if (!helper.HasExited)
                helper.Kill();
        }
    }

    /// <summary>The state in <c>/proc/&lt;pid&gt;/stat</c>, after the name's last ')'.</summary>
    private static char LeaderState(int pid)
    {
        var stat = File.ReadAllText($"/proc/{pid}/stat");
        return stat[stat.LastIndexOf(')') + 2];
    }

    private static void WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "the helper's main thread didn't exit in time");
            Thread.Sleep(10);
        }
    }

    private static bool IsOnPath(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries)
            .Any(dir => File.Exists(Path.Combine(dir, name)));
}
