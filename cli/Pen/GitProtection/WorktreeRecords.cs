using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using Pen.Platform;
using Pen.Projects;
using Pen.Shared.Git;
using Pen.Shared.Text;

namespace Pen.GitProtection;

/// <summary>
/// The records pen worktree add keeps in a runtime dir, one per worktree entry it made, that vouch for the
/// config.worktree Git copied into the entry. pen worktree remove deletes a worktree's record.
/// </summary>
/// <param name="runtimeDir">The project's runtime dir; the records are in its worktrees/.</param>
/// <remarks>
/// <para>
/// A record is &lt;runtime dir&gt;/worktrees/&lt;hash of the entry's path&gt;, written while the repo's sessions
/// are paused, so the hash it holds is of Git's own copy. It's keyed by the entry's full path, since module repos
/// have their own worktrees/. A session-end check (<see cref="PromptHazardScan"/>) and a session start's adoption of
/// a config.worktree (<see cref="ProtectedFiles"/>) leave alone a config.worktree whose entry and content match a
/// record; any other is quarantined as before.
/// </para>
/// <para>
/// A config.worktree that includes other files isn't vouched for: a relative include.path in it names a file in the
/// entry, which a running session can write, and nothing protects it.
/// </para>
/// </remarks>
internal sealed class WorktreeRecords(string runtimeDir)
{
    private const int Version = 1;
    private const UnixFileMode Dir700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    /// <summary>Gets the directory holding the records.</summary>
    public string Dir => Path.Combine(runtimeDir, "worktrees");

    /// <summary>Gets the path of the record for the worktree entry <paramref name="entry"/>.</summary>
    public string GetFile(string entry) => Path.Combine(Dir, Project.HashPath(entry));

    /// <summary>Records the entry pen worktree add just made, with the hash of its config.worktree.</summary>
    /// <param name="entry">The entry's real path, &lt;common git dir&gt;/worktrees/&lt;name&gt;.</param>
    /// <param name="worktree">The worktree's real path.</param>
    /// <param name="created">When it was made.</param>
    /// <returns>
    /// Why its config.worktree isn't vouched for, or null if there's none or it is: it's then the hash of what's
    /// there now, so call this while nothing else can write the entry.
    /// </returns>
    /// <remarks>Written through a temp file and a rename, so a record is never read part-written.</remarks>
    public string? Write(string entry, string worktree, DateTimeOffset created)
    {
        var (hash, notVouched) = HashConfig(Path.Combine(entry, "config.worktree"));
        Directory.CreateDirectory(Dir, Dir700);
        var path = GetFile(entry);
        var tmp = path + "." + Environment.ProcessId + ".tmp";
        File.WriteAllText(tmp, Serialize(new(entry, worktree, created, hash)));
        File.Move(tmp, path, overwrite: true);
        return notVouched;
    }

    /// <summary>
    /// Tells whether a record vouches for the config.worktree at <paramref name="path"/>: one for its entry holds the
    /// hash of exactly <paramref name="bytes"/>, or of what's at the path now when that's null.
    /// </summary>
    /// <remarks>
    /// Never throws: a record or file that can't be read, a symlink, or a damaged record vouches for nothing. A path
    /// is matched exactly, as the entry's real path.
    /// </remarks>
    public bool Vouches(string path, byte[]? bytes = null)
    {
        try
        {
            var entry = Path.GetDirectoryName(path);
            if (entry is null || PathChecks.IsLink(path))
                return false;
            if (Read(entry) is not { ConfigSha256: { } expected })
                return false;
            bytes ??= Native.ReadProtected(path)?.Bytes;
            return bytes is not null && Hash(bytes) == expected;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Reads the record for <paramref name="entry"/>.</summary>
    /// <returns>The record, or null if there's none, it can't be read, or it's for another entry.</returns>
    internal WorktreeRecord? Read(string entry)
    {
        var file = GetFile(entry);
        try
        {
            if (Native.ReadProtected(file) is not { } read || StrictUtf8.DecodeOrNull(read.Bytes) is not { } text)
                return null;
            var record = Parse(text);
            return record.Entry == entry ? record : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Hashes what's at <paramref name="config"/>, a config.worktree Git may have copied.</summary>
    /// <returns>
    /// Its hash, or null with why it isn't vouched for; both null if there's nothing there.
    /// </returns>
    private static (string? Hash, string? NotVouched) HashConfig(string config)
    {
        if (!PathChecks.ExistsOrIsLink(config))
            return (null, null);
        RegularFile? file;
        try
        {
            file = Native.ReadProtected(config);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return (null, $"pen can't read it ({Out.Describe(exception)})");
        }
        if (file is null)
            return (null, "it isn't a regular file of at most 1 MB");
        try
        {
            if (GitConfigReader.Parse(file.Bytes, "config.worktree").Any(IsInclude))
                return (null, "it includes other files, which sessions can write");
        }
        catch (PenException)
        {
            return (null, "pen can't parse it");
        }
        return (Hash(file.Bytes), null);
    }

    /// <summary>Tells whether a setting is in an include or includeIf section, which name other files.</summary>
    private static bool IsInclude(GitConfigFile.Entry entry) =>
        entry.Section.Equals("include", StringComparison.OrdinalIgnoreCase)
            || entry.Section.Equals("includeif", StringComparison.OrdinalIgnoreCase);

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>Writes a record as indented JSON with a trailing newline.</summary>
    internal static string Serialize(WorktreeRecord record)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", Version);
            writer.WriteString("entry", record.Entry);
            writer.WriteString("worktree", record.Worktree);
            writer.WriteString("created", record.Created);
            if (record.ConfigSha256 is { } hash)
                writer.WriteString("configWorktreeSha256", hash);
            else
                writer.WriteNull("configWorktreeSha256");
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }

    /// <summary>Reads a record written by <see cref="Serialize"/>.</summary>
    /// <exception cref="FormatException">It's from another version of Pen, or not in the shape written.</exception>
    internal static WorktreeRecord Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.GetProperty("version").GetInt32() != Version)
            throw new FormatException("a worktree record from another version of pen");
        var hash = root.GetProperty("configWorktreeSha256");
        return new(
            root.GetProperty("entry").GetString() ?? throw new FormatException("a worktree record without its entry"),
            root.GetProperty("worktree").GetString() ?? throw new FormatException("a worktree record without its path"),
            root.GetProperty("created").GetDateTimeOffset(),
            hash.ValueKind == JsonValueKind.Null ? null : hash.GetString());
    }
}

/// <summary>A worktree entry pen worktree add made.</summary>
/// <param name="Entry">The entry's real path, &lt;common git dir&gt;/worktrees/&lt;name&gt;.</param>
/// <param name="Worktree">The worktree's real path.</param>
/// <param name="Created">When it was made.</param>
/// <param name="ConfigSha256">
/// The SHA-256 of the config.worktree Git copied into it, in lowercase hex, or null if it had none or it isn't
/// vouched for.
/// </param>
internal sealed record WorktreeRecord(string Entry, string Worktree, DateTimeOffset Created, string? ConfigSha256);
