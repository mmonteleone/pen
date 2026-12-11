namespace Pen.Proxy.Platform;

/// <summary>How a rename on the host ended.</summary>
internal enum RenameOutcome
{
    /// <summary>The entry has its new name.</summary>
    Done,

    /// <summary>The entry or a directory is gone.</summary>
    NotFound,

    /// <summary>A directory is in the way that isn't empty.</summary>
    NotEmpty,

    /// <summary>Something has the new name, for a rename that mustn't replace it.</summary>
    Exists,

    /// <summary>A file would replace a directory.</summary>
    IsDirectory,

    /// <summary>A directory would replace something else, or a directory on the way isn't one.</summary>
    NotDirectory,

    /// <summary>A directory would move into itself.</summary>
    Invalid,

    /// <summary>The host refused access.</summary>
    AccessDenied,

    /// <summary>A name is too long for the host.</summary>
    NameTooLong,

    /// <summary>The two names are on different file systems.</summary>
    CrossDevice,

    /// <summary>The host failed it for another reason.</summary>
    Failed,
}
