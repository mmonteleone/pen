namespace Pen.GitProtection;

/// <summary>What the .git check does with a repo it finds inside the project.</summary>
internal enum NestedChoice
{
    /// <summary>Moves it aside: its config and hooks may be the sandbox's.</summary>
    Move,

    /// <summary>Leaves it: a clone the git filter serves, or would.</summary>
    Keep,

    /// <summary>
    /// Leaves it, and fails the check: it looks like the user's own clone, but a session wouldn't serve it as it is,
    /// and moving it aside would take the user's repo from them.
    /// </summary>
    Leave,
}
