namespace Pen.Platform;

/// <summary>One group of a listing (<see cref="Out.WriteListing"/>): its title, then its items.</summary>
/// <param name="Title">
/// The title, shown in the heading style, or null for a listing of one group that needs none. A newline in it starts
/// another line of the title.
/// A title is written at column 0 as given, so it must be Pen's own text: text an agent can influence belongs in
/// the items or their nested lines, escaped with <see cref="Out.Field"/>.
/// </param>
/// <param name="Items">The items, in order.</param>
/// <param name="Note">
/// What the section means or what to do about it, written plainly under the title, or null for none. It keeps the
/// title short, since the heading style capitalizes it. Like the title it's written at column 0, so it must be Pen's
/// own text; a newline in it starts another line.
/// </param>
internal sealed record ListingSection(string? Title, IReadOnlyList<ListingItem> Items, string? Note = null);

/// <summary>One item of a <see cref="ListingSection"/>.</summary>
/// <param name="Columns">
/// The item's columns: each but the last is padded to the widest of its column in the section, so they line up.
/// </param>
/// <param name="Nested">Lines under the item, indented 2 spaces more than it, or null for none.</param>
internal sealed record ListingItem(IReadOnlyList<string> Columns, IReadOnlyList<string>? Nested = null);
