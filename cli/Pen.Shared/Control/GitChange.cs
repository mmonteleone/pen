using System.Text.Json.Serialization;

namespace Pen.Shared.Control;

/// <summary>A change the agent asked the git filter for (<see cref="GitChangeRefused"/>), by its system call.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<GitChange>))]
internal enum GitChange
{
    /// <summary>Opening a file to write.</summary>
    [JsonStringEnumMemberName("open")]
    Open,

    /// <summary>Writing to a file.</summary>
    [JsonStringEnumMemberName("write")]
    Write,

    /// <summary>Changing a file's mode, size or times.</summary>
    [JsonStringEnumMemberName("setattr")]
    SetAttributes,

    /// <summary>Creating a file.</summary>
    [JsonStringEnumMemberName("create")]
    Create,

    /// <summary>Creating a directory.</summary>
    [JsonStringEnumMemberName("mkdir")]
    MakeDirectory,

    /// <summary>Creating a symlink.</summary>
    [JsonStringEnumMemberName("symlink")]
    MakeSymlink,

    /// <summary>Removing a file or symlink.</summary>
    [JsonStringEnumMemberName("unlink")]
    Remove,

    /// <summary>Removing a directory.</summary>
    [JsonStringEnumMemberName("rmdir")]
    RemoveDirectory,

    /// <summary>Renaming.</summary>
    [JsonStringEnumMemberName("rename")]
    Rename,

    /// <summary>Making a hard link.</summary>
    [JsonStringEnumMemberName("link")]
    Link,
}
