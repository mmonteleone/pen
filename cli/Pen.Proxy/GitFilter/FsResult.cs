namespace Pen.Proxy.GitFilter;

/// <summary>How an operation on an export ended, and what it found.</summary>
/// <typeparam name="T">What the operation returns.</typeparam>
/// <param name="Status">How it ended.</param>
/// <param name="Value">What it found, when the status is <see cref="FsStatus.Ok"/>; an empty value otherwise.</param>
internal readonly record struct FsResult<T>(FsStatus Status, T Value);
