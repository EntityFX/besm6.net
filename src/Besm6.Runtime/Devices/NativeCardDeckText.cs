using System.Text;

namespace Besm6.Runtime.Devices;

/// <summary>
/// Normalizes textual .dub card decks to characters representable by the
/// BESM-6 UPP punch-card code (GOST 10859 has no ASCII ?, &amp;, @, $, {, }, #, ^, `, \).
/// </summary>
public static class NativeCardDeckText
{
    private const string EndOfDeck = "``````";

    public static string NormalizeLine(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        var builder = new StringBuilder(line.Length);
        foreach (char value in line)
        {
            builder.Append(value switch
            {
                '\t' => ' ',
                '?' => '!',
                '&' => '+',
                '@' => 'A',
                '$' => 'S',
                '{' => '(',
                '}' => ')',
                '#' => 'N',
                '^' => '↑',
                '`' => '\u2019',
                '\\' => '/',
                '~' => '―',
                _ => value,
            });
        }
        return builder.ToString();
    }

    /// <summary>Returns a human-readable error when the deck cannot be punched in UPP.</summary>
    public static string? ValidateDeck(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        for (int index = 0; index < lines.Length; index++)
        {
            string line = lines[index];
            if (line.Trim() == EndOfDeck) return null;
            string trimmed = line.Length > 120 ? line[..120] : line;
            string normalized = NormalizeLine(trimmed).Replace('\'', '\u2019');
            try
            {
                PunchCardCodec.Encode(normalized, PunchCardEncoding.Upp);
            }
            catch (ArgumentException error)
            {
                string message = error.Message.Replace(" (Parameter 'text')", "", StringComparison.Ordinal);
                return $"строка {index + 1}: {message}";
            }
        }
        return null;
    }
}
