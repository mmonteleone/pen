using System.Security.Cryptography;
using System.Text;

namespace Pen.Tests;

/// <summary>
/// The ACL files Squid enforces, rendered from many generated allow, deny and tool lists, must stay byte for byte
/// what they are: the SHA-256 below is of the files every case renders.
/// </summary>
public class AclFilesEquivalenceTests
{
    // Valid entries once trimmed and lowercased, overlapping on purpose: duplicates, wildcards over names and over
    // other wildcards, case, padding and the star.
    private static readonly string[] AllowPool =
    [
        "github.com", ".github.com", "api.github.com", "GitHub.COM", " codeload.github.com ", ".api.github.com",
        "gist.github.com", "nuget.org", ".nuget.org", "api.nuget.org", "127.0.0.1.nip.io", ".nip.io", "a.pen.example",
        ".pen.example", "x.a.pen.example", ".a.pen.example", "b.pen.example", "pypi.org", "files.pythonhosted.org",
        "*", " * ", "notgithub.com", ".hub.com", "",
    ];

    private static readonly string[] DenyPool =
    [
        "gist.github.com", ".github.com", "pastebin.com", ".evil.example", "a.evil.example", "Pastebin.COM",
        " x.a.pen.example ", ".pen.example", "api.nuget.org", "",
    ];

    private const int CaseCount = 3000;

    // Recorded from the files Pen rendered for these cases while Squid enforced them. A change here changes what
    // Squid enforces.
    private const string ExpectedSha256 = "d9d4d41c84ab094556bbf49f7aa19babe5dea0c1c66fc10498b31d04a5697889";

    /// <summary>A deterministic xorshift generator, so the cases never depend on System.Random's algorithm.</summary>
    private sealed class Cases(ulong seed)
    {
        private ulong _state = seed;

        public int Next(int bound)
        {
            _state ^= _state << 13;
            _state ^= _state >> 7;
            _state ^= _state << 17;
            return (int)(_state % (ulong)bound);
        }

        public string[] Pick(string[] pool, int max)
        {
            var count = Next(max + 1);
            var picked = new string[count];
            for (var i = 0; i < count; i++)
                picked[i] = pool[Next(pool.Length)];
            return picked;
        }
    }

    /// <summary>Renders the files as a session's start does: sources to a policy, the policy to the files.</summary>
    private static AclFiles Render(string[][] allowSources, string[] userDeny, string[] projectDeny, string[] tools)
    {
        var policy = EgressPolicyResolver.FromSources([.. allowSources, tools],
            EgressDomains.Merge(userDeny, projectDeny), tools);
        return Allowlist.RenderFiles(policy.NamedAllow, policy.IsOpen, policy.Deny);
    }

    [Fact]
    public void TheAclFilesForGeneratedInputsAreUnchanged()
    {
        var cases = new Cases(0x9E3779B97F4A7C15);
        var text = new StringBuilder();
        for (var i = 0; i < CaseCount; i++)
        {
            string[][] allow = [cases.Pick(AllowPool, 6), cases.Pick(AllowPool, 4), cases.Pick(AllowPool, 4)];
            var tools = cases.Pick(AllowPool.Where(e => e.Trim() != "*").ToArray(), 3);
            var files = Render(allow, cases.Pick(DenyPool, 3), cases.Pick(DenyPool, 3), tools);
            text.Append(i).Append("\n[allow]\n").Append(files.AllowlistText).Append("[deny]\n")
                .Append(files.DenylistText).Append("[open]\n").Append(files.OpenEgressText);
        }
        Assert.Equal(ExpectedSha256, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))));
    }
}
