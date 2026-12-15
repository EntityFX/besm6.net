using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Assembler;
using Besm6.Assembler.Detection;
using Besm6.Processor.Memory;
using System.Globalization;

namespace Besm6.Runtime.Loading;

public readonly record struct B6LoadResult(int Words, uint? StartAddress);

/// <summary>
/// Loader for the textual .b6 memory-image format used by DISPAK and reference
/// (формат загрузчика): Cyrillic/Latin line codes set load address (в/b),
/// entry address (п/p), data words (с/c), instructions (к/k), or IEEE floating
/// point values (ч/f). Addresses are octal; words below 010 are panel switches.
/// </summary>
public static class B6ImageLoader
{
    public static B6LoadResult LoadFile(string path, MappedMemoryBackend memory)
    {
        ArgumentNullException.ThrowIfNull(path);
        return Load(File.ReadAllText(path), memory);
    }

    public static B6LoadResult Load(string source, MappedMemoryBackend memory)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(memory);
        var assembler = new AutoDetectingAssembler();
        int address = 1;
        uint? start = null;
        int words = 0;
        int lineNumber = 0;
        foreach (string raw in source.Split('\n'))
        {
            lineNumber++;
            string line = raw.TrimStart();
            if (line.Length == 0 || line[0] == ';' || line[0] == '\r') continue;
            char code = line[0];
            string rest = line[1..];
            if (code is 'в' or 'В' or 'b' or 'B')
            {
                address = checked((int)ParseOctalPrefix(rest));
            }
            else if (code is 'п' or 'П' or 'p' or 'P')
            {
                start = ParseOctalPrefix(rest);
            }
            else if (code is 'с' or 'С' or 'c' or 'C')
            {
                ulong word = ParseOctalWord(rest, lineNumber);
                Store(memory, address, word, instruction: false, lineNumber);
                address++;
                words++;
            }
            else if (code is 'к' or 'К' or 'k' or 'K')
            {
                string instructionText = StripComment(rest).Trim();
                if (instructionText.Length == 0)
                    throw new ArgumentException($"Empty instruction at .b6 line {lineNumber}.");
                ulong word;
                try { word = assembler.AssembleWord(instructionText); }
                catch (Exception error)
                {
                    throw new ArgumentException(
                        $"Cannot assemble .b6 line {lineNumber}: {instructionText}", error);
                }
                Store(memory, address, word, instruction: true, lineNumber);
                address++;
                words++;
            }
            else if (code is 'ч' or 'Ч' or 'f' or 'F')
            {
                string numeric = StripComment(rest).Trim();
                if (!double.TryParse(numeric, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                    throw new ArgumentException($"Invalid floating value at .b6 line {lineNumber}: {numeric}");
                Store(memory, address, Word48.FromDouble(value).Value, instruction: false, lineNumber);
                address++;
                words++;
            }
            // Unknown codes are ignored like reference comment/unrecognized lines only
            // when they do not start with whitespace; keep strict for real files.
            else
            {
                throw new ArgumentException($"Unsupported .b6 record code '{code}' at line {lineNumber}.");
            }
        }
        return new B6LoadResult(words, start);
    }

    private static void Store(MappedMemoryBackend memory, int address, ulong value,
        bool instruction, int lineNumber)
    {
        var word = instruction
            ? MemoryWord50.Form(new(value), false, false)
            : MemoryWord50.Form(new(value), true, true);
        if (address < 0)
            throw new ArgumentOutOfRangeException(nameof(address), $"Negative .b6 address at line {lineNumber}.");
        if (address < 8)
        {
            memory.SetPanel((uint)address, word);
            return;
        }
        if ((uint)address >= memory.PhysicalMemory.CapacityWords)
            throw new ArgumentOutOfRangeException(nameof(address),
                $"Address 0{(uint)address:X} exceeds physical memory at .b6 line {lineNumber}.");
        memory.PhysicalMemory.WriteRaw((uint)address, word);
    }

    private static string StripComment(string text)
    {
        int comment = text.IndexOf(';');
        return comment >= 0 ? text[..comment] : text;
    }

    private static uint ParseOctalPrefix(string text)
    {
        string clean = StripComment(text).Trim();
        int length = 0;
        while (length < clean.Length && clean[length] >= '0' && clean[length] <= '7') length++;
        if (length == 0) return 0;
        ulong value = 0;
        for (int i = 0; i < length; i++) value = (value << 3) | (uint)(clean[i] - '0');
        return (uint)value;
    }

    private static ulong ParseOctalWord(string text, int lineNumber)
    {
        string clean = StripComment(text);
        ulong value = 0;
        int digits = 0;
        foreach (char c in clean)
        {
            if (c is ' ' or '\t' or '\r') continue;
            if (c < '0' || c > '7') break;
            if (digits++ >= 16)
                throw new ArgumentException($"Too many octal digits at .b6 line {lineNumber}.");
            value = (value << 3) | (uint)(c - '0');
        }
        if (digits == 0)
            throw new ArgumentException($"Missing octal data word at .b6 line {lineNumber}.");
        return value;
    }
}
