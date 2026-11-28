namespace Pen.Platform;

/// <summary>The home the user database records for the process's user (<see cref="Native.GetAccountHome"/>).</summary>
internal abstract record AccountHomeLookup
{
    private AccountHomeLookup()
    {
    }

    /// <summary>The home as recorded (pw_dir), which isn't empty.</summary>
    internal sealed record Found(string Home) : AccountHomeLookup;

    /// <summary>The user has no entry, or the entry records no home.</summary>
    internal sealed record None : AccountHomeLookup;

    /// <summary>The lookup failed, or the home it found can't be read as text, so the home is unknown.</summary>
    /// <param name="Problem">What went wrong, as a clause that can follow a colon.</param>
    internal sealed record Failed(string Problem) : AccountHomeLookup;
}
