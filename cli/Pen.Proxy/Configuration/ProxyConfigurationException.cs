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
}
