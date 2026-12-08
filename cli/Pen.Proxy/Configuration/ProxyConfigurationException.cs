namespace Pen.Proxy.Configuration;

/// <summary>proxy.json is missing, unreadable or invalid, so pen-proxy can't start.</summary>
internal sealed class ProxyConfigurationException : Exception
{
    /// <summary>Creates the exception with a message saying what is wrong.</summary>
    /// <param name="message">What is wrong, naming the file.</param>
    public ProxyConfigurationException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message saying what is wrong and the failure behind it.</summary>
    /// <param name="message">What is wrong, naming the file.</param>
    /// <param name="inner">The failure that found it.</param>
    public ProxyConfigurationException(string message, Exception inner)
        : base(message, inner)
    {
    }

    /// <summary>Gets whether a proxy.json being replaced can cause this for a moment: the file was missing, a read
    /// failed, or it wasn't whole JSON.</summary>
    /// <remarks>pen replaces proxy.json through a rename, and a file shared into a VM (Docker Desktop, OrbStack) can
    /// briefly read as missing or torn there.</remarks>
    public bool MayBeTransient { get; init; }
}
