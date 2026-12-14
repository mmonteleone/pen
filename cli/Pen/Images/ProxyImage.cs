using System.Reflection;
using Pen.Platform;

namespace Pen.Images;

/// <summary>Names Pen's proxy image and makes sure Docker has it.</summary>
/// <remarks>
/// The image runs with the privileges to filter the agent's files and network, so only the CLI's build and the host
/// user's own environment choose it: never .pen/ or anything else the agent can write.
/// </remarks>
internal static class ProxyImage
{
    /// <summary>The host environment variable that overrides <see cref="Baked"/>.</summary>
    public const string Variable = "PEN_PROXY_IMAGE";

    private const string MetadataKey = "PenProxyImage";
    private const int MaxReferenceLength = 512;

    /// <summary>Gets the image reference baked in at build (the PenProxyImage MSBuild property).</summary>
    public static string Baked { get; } =
        typeof(ProxyImage).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == MetadataKey)?.Value
        ?? throw new InvalidOperationException($"no {MetadataKey} was baked into pen");

    /// <summary>Resolves the image to run: <see cref="Variable"/> from the host's environment, or else
    /// <see cref="Baked"/>.</summary>
    /// <exception cref="PenException">The reference to use isn't a valid image reference.</exception>
    public static string Resolve(HostEnv host) => Resolve(host.GetVariable(Variable), Baked);

    /// <summary>Resolves the image to run from an override and the baked-in reference.</summary>
    /// <param name="overrideValue">The override, or null when it isn't set. An empty one counts as unset, the shell's
    /// way of clearing a variable; anything else that isn't a valid reference is refused, rather than run a different
    /// image than the one asked for.</param>
    /// <param name="baked">The reference baked in at build.</param>
    /// <exception cref="PenException">The reference to use isn't a valid image reference.</exception>
    internal static string Resolve(string? overrideValue, string baked)
    {
        if (string.IsNullOrEmpty(overrideValue))
        {
            return IsValidReference(baked)
                ? baked
                : throw new PenException(
                    $"the proxy image built into pen isn't a valid reference (\"{Out.Field(baked)}\")");
        }
        return IsValidReference(overrideValue)
            ? overrideValue
            : throw new PenException($"{Variable} isn't a valid image reference (it's \"{Out.Field(overrideValue)}\")",
                hint: "set it to an image such as ghcr.io/owner/pen-proxy:tag, or unset it to use pen's own");
    }

    /// <summary>Checks that <paramref name="reference"/> looks like an image reference that is safe to pass to docker
    /// as one argument.</summary>
    /// <remarks>
    /// Only the characters references use, starting with a letter or digit, so it's never read as an option, and with
    /// no whitespace or control characters. Docker checks the rest of the syntax.
    /// </remarks>
    internal static bool IsValidReference(string reference) =>
        reference.Length is > 0 and <= MaxReferenceLength
            && char.IsAsciiLetterOrDigit(reference[0])
            && reference.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '/' or ':' or '@');

    /// <summary>Checks whether <paramref name="reference"/> names a local build rather than a registry's image.
    /// </summary>
    /// <remarks>A reference without a '/' (pen-proxy:dev) would mean Docker Hub's official images, which hold no
    /// proxy image, so it's only ever built here (cli/install.sh).</remarks>
    internal static bool IsLocalBuild(string reference) => !reference.Contains('/', StringComparison.Ordinal);

    /// <summary>Makes sure Docker has <paramref name="reference"/>, pulling it if it doesn't.</summary>
    /// <exception cref="PenException">
    /// Docker can't be asked, a local build is missing, or the pull failed. The message says which.
    /// </exception>
    public static void EnsurePresent(string reference)
    {
        var inspected = Proc.Capture("docker", ["image", "inspect", "--format", "{{.Id}}", reference]);
        if (inspected.ExitStatus.ExitCode == 0)
            return;
        if (!IsMissing(inspected.StandardError))
        {
            throw new PenException(
                Docker.DescribeFailure($"image inspect {reference}", inspected.StandardError, daemonQuery: true));
        }
        if (IsLocalBuild(reference))
        {
            throw new PenException($"Pen's proxy image {Out.Field(reference)} isn't here, and it's built locally",
                hint: $"build it with cli/install.sh, or set {Variable} to a published one");
        }

        Out.Note($"pulling Pen's proxy image {Out.Field(reference)}");
        var pulled = Proc.Capture("docker", ["pull", "--quiet", reference]);
        if (pulled.ExitStatus.ExitCode != 0)
            throw new PenException(Docker.DescribeFailure($"pull {reference}", pulled.StandardError));
    }

    /// <summary>Checks whether docker image inspect failed because there is no such image.</summary>
    private static bool IsMissing(string standardError) =>
        standardError.Contains("no such image", StringComparison.OrdinalIgnoreCase);
}
