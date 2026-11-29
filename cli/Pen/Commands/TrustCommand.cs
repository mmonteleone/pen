using Pen.CommandLine;
using Pen.Platform;
using Pen.Projects;
using Pen.Tools;
using Pen.Trust;

namespace Pen.Commands;

/// <summary>Runs pen trust: reviews and approves what the project's .pen/ asks for, or lists it.</summary>
/// <param name="context">The project and both configs.</param>
/// <param name="answers">Where the user's approval comes from.</param>
/// <param name="catalog">The recipes that say which domains a tool brings.</param>
/// <param name="clock">The clock that says when an abandoned review copy is old enough to delete.</param>
internal sealed class TrustCommand(ProjectContext context, Answers answers, RecipeCatalog catalog, TimeProvider clock)
{
    private const string NothingNew = "nothing new to approve in .pen/";

    private readonly TrustGate _gate = new(context, answers, catalog, clock);

    /// <summary>Approves what .pen/ asks for, or lists it, as <paramref name="mode"/> says.</summary>
    /// <returns>0, or 1 when the user declines; a refusal throws.</returns>
    public int Run(TrustMode mode)
    {
        ProjectRuntime.EnsureRuntimeDir(context.Host, context.Project);
        var store = TrustStore.For(context.Host, context.Project);
        var request = _gate.FindUnapproved(store, []);
        if (request.IsEmpty)
        {
            Out.WriteLine(NothingNew);
            return 0;
        }
        return mode == TrustMode.List
            ? ListAll(request, store)
            : Approve(request, store, yes: mode == TrustMode.ApproveAll);
    }

    /// <summary>Writes every item in <paramref name="request"/> to stdout, with no limit.</summary>
    /// <returns>0.</returns>
    /// <remarks>
    /// It approves nothing, so it needs no copy kept for an answer: only the text of one, when there's a
    /// hash to show the Dockerfile for. What another directory of the repo approved is said apart, on stderr, and left
    /// out, since a session copies it in without asking.
    /// </remarks>
    private int ListAll(TrustRequest request, TrustStore store)
    {
        using var look = request.Layer is LayerRequest.Unapproved
            ? LayerContext.TakeForReviewRemovingAbandoned(context.Host, context.Project, clock)
            : null;
        if (look is not null)
            request = TrustGate.WithReviewedLayer(request, look, store, showCopy: false);
        var rest = _gate.TakeInherited(request, store, look).Rest;
        foreach (var line in rest.FormatAllLines())
            Out.WriteStdout(line + "\n");
        return 0;
    }

    /// <summary>
    /// Shows <paramref name="request"/> and approves it if the user agrees, or with --yes, copying in first what
    /// another directory of the repo approved.
    /// </summary>
    /// <returns>0 once approved, or when the private copy needs nothing; 1 when the user declines.</returns>
    /// <remarks>
    /// What's approved is exactly what was shown or said to be approved elsewhere: the layer comes from a private
    /// copy, kept until the answer, and the request is checked again on it. What's said to be approved elsewhere is
    /// checked again on this directory's store as it is when it's recorded (<see cref="TrustGate.Record"/>).
    /// </remarks>
    private int Approve(TrustRequest request, TrustStore store, bool yes)
    {
        TrustGate.RequireCheckable(request);
        using var review = request.Layer is not null
            ? LayerContext.TakeForReviewRemovingAbandoned(context.Host, context.Project, clock)
            : null;
        if (review is not null)
            request = TrustGate.WithReviewedLayer(request, review, store, showCopy: !yes);
        if (request.IsEmpty)
        {
            Out.WriteLine(NothingNew);
            return 0;
        }
        TrustGate.RequireCheckable(request);

        var inheritance = _gate.TakeInherited(request, store, review);
        var rest = inheritance.Rest;
        if (rest.IsEmpty)
        {
            TrustGate.Record(store, inheritance);
            Out.WriteLine("approved");
            return 0;
        }
        if (!yes && !answers.IsTerminal)
        {
            throw new PenException(TrustGate.DescribeUnapproved(rest, "no " +
                "terminal to ask on: use pen trust --yes to approve them"));
        }

        TrustGate.WriteRequest(rest);
        if (!yes && !Out.Confirm(rest.Question, answers))
        {
            Out.WriteLine("nothing approved");
            return 1;
        }
        TrustGate.Record(store, inheritance);
        Out.WriteLine("approved");
        return 0;
    }
}
