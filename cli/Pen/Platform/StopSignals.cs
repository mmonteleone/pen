using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Pen.Platform;

/// <summary>Turns SIGINT, SIGTERM and SIGHUP into a request to stop, for a command that runs until asked to, from
/// creation until disposed.</summary>
/// <remarks>None of them ends Pen at once: the command sees <see cref="Stopping"/> at its next look and ends its own
/// way, closing what it holds open.</remarks>
internal sealed class StopSignals : IDisposable
{
    private readonly PosixSignalRegistration[] _registrations;
    private volatile bool _stopping;

    /// <summary>Starts handling the signals.</summary>
    [SuppressMessage("Reliability", "CA2000", Justification = "Kept in a field that Dispose disposes")]
    public StopSignals()
    {
        _registrations =
        [
            PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop),
            PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop),
            PosixSignalRegistration.Create(PosixSignal.SIGHUP, Stop),
        ];
    }

    /// <summary>Gets whether one of the signals has come.</summary>
    public bool Stopping => _stopping;

    /// <summary>Stops handling the signals.</summary>
    public void Dispose()
    {
        foreach (var registration in _registrations)
            registration.Dispose();
    }

    private void Stop(PosixSignalContext context)
    {
        context.Cancel = true;
        _stopping = true;
    }
}
