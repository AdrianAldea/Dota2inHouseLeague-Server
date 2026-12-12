using System.Globalization;
using System.Text;

namespace IHLDota2Bot.Auth;

/// <summary>
/// Rules for the display name a desktop player picks when they create their league
/// account. Names are posted to the league's Discord channel ("X joined the queue"),
/// so they must not be able to ping people (<c>@everyone</c>, <c>&lt;@id&gt;</c>,
/// role mentions) or break a message with code blocks or line breaks, and must fit
/// the database column.
/// </summary>
public static class PlayerNames
{
    public const int MinLength = 2;

    /// <summary>Discord's own display-name limit, well inside the 128-character column.</summary>
    public const int MaxLength = 32;

    /// <summary>Characters that start a Discord mention or a code span.</summary>
    private static readonly char[] Forbidden = ['@', '<', '>', '`'];

    public const string Rules =
        "Display names must be 2 to 32 characters and can't contain @, <, >, ` or line breaks.";

    /// <summary>
    /// Trims the name and collapses inner whitespace. Returns false, with
    /// <paramref name="error"/> set, when the result breaks <see cref="Rules"/>.
    /// </summary>
    public static bool TryNormalize(string? raw, out string name, out string? error)
    {
        name = Collapse(raw ?? string.Empty);
        error = null;

        if (name.Length is < MinLength or > MaxLength)
            error = Rules;
        else if (name.IndexOfAny(Forbidden) >= 0)
            error = Rules;
        else if (name.Any(IsInvisible))
            error = Rules;

        return error is null;
    }

    private static string Collapse(string value)
    {
        var builder = new StringBuilder(value.Length);
        var pendingSpace = false;
        foreach (var c in value.Trim())
        {
            if (char.IsWhiteSpace(c) && c is not ('\r' or '\n'))
            {
                pendingSpace = true;
                continue;
            }
            if (pendingSpace)
                builder.Append(' ');
            pendingSpace = false;
            builder.Append(c);
        }
        return builder.ToString();
    }

    // Control characters (line breaks included) and invisible formatting characters
    // such as zero-width joiners or right-to-left overrides, which can disguise a name.
    private static bool IsInvisible(char c) =>
        char.IsControl(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.Format;
}
