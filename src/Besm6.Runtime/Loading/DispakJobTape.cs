using System.Text;

namespace Besm6.Runtime.Loading;

/// <summary>
/// Encodes a prepared .dub job deck as the paper-tape text stream accepted by
/// DISPAK's FS0 reader. The preamble/trailer envelope is the verified reference
/// punch-tape header from the BESM-6 DISPAK batch driver (input.txt); the job
/// body between the two GS separators is a sequence of 120-column virtual cards.
/// </summary>
public static class DispakJobTape
{
    // GS (0x1D) switches FS between running text and 120-column virtual cards.
    private const string Preamble = "ШИФР 419999 ЗС5^\r\nEEВ1А3\r\n\u001D";
    private const string Trailer = "\u001DЕКОНЕЦ\r\n";

    /// <summary>Wrap a .dub deck in the DISPAK tape envelope, dropping the OS
    /// Dubna card-deck terminator line and normalizing line endings.</summary>
    public static string Encode(string dubText)
    {
        ArgumentNullException.ThrowIfNull(dubText);
        string text = dubText.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
        string[] lines = text.Split('\n');
        int end = lines.Length;
        while (end > 0)
        {
            string line = lines[end - 1].Trim();
            if (line.Length == 0 || line.Length >= 3 && line.All(ch => ch == '`'))
            {
                end--;
                continue;
            }
            break;
        }
        if (end == 0) throw new ArgumentException("DISPAK job deck is empty.", nameof(dubText));

        var builder = new StringBuilder(Preamble);
        for (int index = 0; index < end; index++)
            builder.Append(lines[index]).Append("\r\n");
        builder.Append(Trailer);
        return builder.ToString();
    }
}
