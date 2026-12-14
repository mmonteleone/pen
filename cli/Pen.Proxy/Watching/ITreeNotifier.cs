namespace Pen.Proxy.Watching;

/// <summary>Reports changes in a working tree: the file-system notifications the watcher acts on.</summary>
/// <remarks>The I/O seam tests replace, to report a failure, or nothing at all, when they choose.</remarks>
internal interface ITreeNotifier
{
    /// <summary>Starts reporting changes under <paramref name="rules"/>' tree to <paramref name="notices"/>.</summary>
    /// <param name="rules">The tree and what it keeps.</param>
    /// <param name="notices">Where to report: changes to <see cref="TreeNotices.Offer"/>, or to
    /// <see cref="TreeNotices.Appeared"/> and <see cref="TreeNotices.Changed"/> by path; failures to
    /// <see cref="TreeNotices.Failed"/>; and each canary that came through to <see cref="TreeNotices.Echoed"/>.</param>
    /// <returns>The watch, which stops the reports once disposed.</returns>
    /// <exception cref="IOException">Watching couldn't start.</exception>
    public ITreeWatch Watch(TreeRules rules, TreeNotices notices);
}
