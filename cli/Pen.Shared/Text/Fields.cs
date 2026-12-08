using System.Globalization;
using System.Text;

namespace Pen.Shared.Text;

/// <summary>Formats values the agent can influence for messages, so they can't forge a line of output.</summary>
internal static class Fields
{
    /// <summary>
    /// Checks whether a terminal could act on this character: C0, DEL, C1, or one that reorders or breaks lines.
    /// </summary>
    public static bool IsControl(char character) => character is < ' ' or (>= '\x7f' and <= '\x9f')
        or '\u061c' or '\u200e' or '\u200f' or (>= '\u2028' and <= '\u202e') or (>= '\u2066' and <= '\u2069');

    /// <summary>
    /// Formats a value the agent can influence (a path, branch, host, subject) for putting in a message: control
    /// characters show as escapes, newlines among them.
    /// </summary>
    /// <remarks>
    /// The escapes mean the value can't forge a line of Pen's output. Not for text a shell will read, which has to keep
    /// the real name.
    /// </remarks>
    public static string Escape(string value)
    {
        if (!value.Any(IsControl))
            return value;
        var builder = new StringBuilder(value.Length + 8);
        foreach (var character in value)
        {
            if (!IsControl(character))
                builder.Append(character);
            else if (character == '\n')
                builder.Append("\\n");
            else if (character == '\t')
                builder.Append("\\t");
            else if (character == '\r')
                builder.Append("\\r");
            else if (character <= '\xff')
                builder.Append("\\x").Append(((int)character).ToString("x2", CultureInfo.InvariantCulture));
            else
                builder.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
        }
        return builder.ToString();
    }
}
