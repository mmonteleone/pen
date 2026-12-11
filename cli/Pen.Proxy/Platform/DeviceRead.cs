namespace Pen.Proxy.Platform;

/// <summary>How one read of a device went (<see cref="Native.ReadDevice"/>).</summary>
internal enum DeviceRead
{
    /// <summary>It read some bytes.</summary>
    Read,

    /// <summary>Nothing was there to read yet.</summary>
    Empty,

    /// <summary>Nothing more will come: the device's connection is gone.</summary>
    Ended,
}
