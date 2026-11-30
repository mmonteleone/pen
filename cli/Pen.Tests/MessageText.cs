namespace Pen.Tests;

/// <summary>Formats messages as Pen prints them, without color, for assertions on their text.</summary>
internal static class MessageText
{
    /// <summary>
    /// Formats <paramref name="exception"/> as Pen prints a caught one: an error with its details and hint.
    /// </summary>
    public static string Text(this PenException exception) =>
        OutputStyle.FormatMessage(
            MessageLevel.Error, exception.Message, exception.Details, exception.Hint, color: false);
}
