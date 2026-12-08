using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Jobs;
using BenchmarkDotNet.Running;
using BenchmarkDotNet.Toolchains.InProcess.Emit;

namespace Pen.Proxy.Benchmarks;

/// <summary>Runs the benchmarks the arguments select (BenchmarkDotNet's switcher).</summary>
internal static class Program
{
    public static void Main(string[] args)
    {
        // In process: BenchmarkDotNet's project-generating toolchain doesn't recognize net11.0.
        var config = DefaultConfig.Instance.AddJob(Job.Default.WithToolchain(InProcessEmitToolchain.Instance));
        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args, config);
    }
}
