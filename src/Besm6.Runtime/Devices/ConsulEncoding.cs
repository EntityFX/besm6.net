namespace Besm6.Runtime.Devices;

/// <summary>
/// Plain Consul-254 conversions ported from reference <c>reference model</c>:
/// <c>koi7_to_consul()</c> for keyboard input and <c>consul_putc()</c> for
/// output. A Videoton (VIDI) line never uses these tables: it passes KOI-7
/// through <c>vt_fix()</c> and adds even parity instead.
/// </summary>
internal static class ConsulEncoding
{
    // reference model: CONSUL_LF 020, CONSUL_CR 037, CONSUL_CANCEL 0141,
    // CONSUL_NOGLYPH 0172 (octal).
    internal const int LineFeed = 0x10;
    internal const int CarriageReturn = 0x1F;
    internal const int Cancel = 0x61;
    internal const int NoGlyph = 0x7A;
    private const int Nothing = 0x80;

    /// <summary>
    /// A KOI-7 keystroke as the Consul key that produces it, or -1 when the
    /// Consul has no such key (reference <c>koi7_to_consul</c>).
    /// </summary>
    internal static int Koi7ToConsul(int c)
    {
        switch (c)
        {
            case '\r':
            case '\n':
            case 0x03:
                return LineFeed;
            case '\b':
            case 0x7F:
                return NoGlyph;
            case 'U' & 0x1F:
                return Cancel;
        }
        if (c < ' ') return -1;
        int gost = UnicodeToGost((ushort)(c < 0x60 ? c : Koi7CyrUnicode[c - 0x60]));
        // unicode_to_gost() answers a space for anything it does not know.
        if (gost == 0x0F && c != ' ') return -1;
        if (gost >= 0x60 || GostToConsul[gost] == Nothing) return -1;
        return GostToConsul[gost];
    }

    /// <summary>
    /// Consul output code as the KOI-7 bytes the host console stream carries.
    /// reference <c>consul_putc</c> writes Unicode directly; this keeps the C#
    /// <c>ConsoleOutput</c> contract by converting the same GOST glyph to KOI-7.
    /// </summary>
    internal static IEnumerable<byte> Putc(int c)
    {
        c &= 0x7F;
        switch (c)
        {
            case LineFeed:
                yield return 0x0D;
                yield return 0x0A;
                yield break;
            case CarriageReturn:
                yield return 0x0D;
                yield break;
            case NoGlyph:
                yield return (byte)'?';
                yield break;
        }
        int gost = ConsulToGost[c];
        if (gost == Nothing) yield break;
        if (gost == 0x0F)
        {
            yield return (byte)' ';
            yield break;
        }
        int unicode = GostToUnicodeCyr[gost];
        int koi7 = SupervisorIoController.UnicodeToKoi7(unicode);
        yield return (byte)(koi7 < 0 ? '?' : koi7 & 0x7F);
    }

    /// <summary>reference <c>unicode_to_gost</c> from <c>reference model</c>.</summary>
    internal static int UnicodeToGost(ushort value)
    {
        switch (value >> 8)
        {
            case 0x00:
                return UnicodeToGostTab0[value];
            case 0x04:
                switch ((byte)value)
                {
                    case 0x2A:
                    case 0x4A:
                        return 0x5D; // 0135
                    case >= 0x10 and <= 0x2F:
                        return 0x20 + ((byte)value - 0x10);
                    case >= 0x30 and <= 0x4F:
                        return 0x20 + ((byte)value - 0x30);
                }
                break;
            case 0x20:
                switch ((byte)value)
                {
                    case 0x15: return 0x59; // 0131
                    case 0x18: return 0x1A; // 0032
                    case 0x19: return 0x1B; // 0033
                    case 0x32: return 0x5F; // 0137
                    case 0x3E: return 0x4D; // 0115
                }
                break;
            case 0x21:
                switch ((byte)value)
                {
                    case 0x2F: return 0x10; // 0020
                    case 0x91: return 0x11; // 0021
                }
                break;
            case 0x22:
                switch ((byte)value)
                {
                    case 0x27: return 0x51; // 0121
                    case 0x28: return 0x50; // 0120
                    case 0x60: return 0x1C; // 0034
                    case 0x61: return 0x55; // 0125
                    case 0x64: return 0x4E; // 0116
                    case 0x65: return 0x4F; // 0117
                    case 0x83: return 0x52; // 0122
                }
                break;
            case 0x23:
                if ((byte)value == 0xE8) return 0x10; // 0020
                break;
            case 0x25:
                if ((byte)value is 0xC7 or 0xCA) return 0x57; // 0127
                break;
            case 0x2A:
                switch ((byte)value)
                {
                    case 0x7D: return 0x4E; // 0116
                    case 0x7E: return 0x4F; // 0117
                }
                break;
        }
        return 0x0F; // 017, space
    }

    private static readonly byte[] UnicodeToGostTab0 =
    [
        // 00 - 07
        0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F,
        // 08 - 0f
        0x0F, 0x0F, 0x8C, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F,
        // 10 - 17
        0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F,
        // 18 - 1f
        0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x7C, 0x0F,
        //  !"#$%&'
        0x0F, 0x5B, 0x5C, 0x1C, 0x57, 0x56, 0x51, 0x1B,
        // ()*+,-./
        0x12, 0x13, 0x19, 0x0A, 0x0D, 0x0B, 0x0E, 0x0C,
        // 01234567
        0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07,
        // 89:;<=>?
        0x08, 0x09, 0x1F, 0x16, 0x1D, 0x15, 0x1E, 0x5E,
        // @ABCDEFG
        0x11, 0x20, 0x22, 0x31, 0x3F, 0x25, 0x40, 0x41,
        // HIJKLMNO
        0x2D, 0x42, 0x43, 0x2A, 0x44, 0x2C, 0x45, 0x2E,
        // PQRSTUVW
        0x30, 0x46, 0x47, 0x48, 0x32, 0x49, 0x4A, 0x4B,
        // XYZ[\]^_
        0x35, 0x33, 0x4C, 0x17, 0x0F, 0x18, 0x4D, 0x5A,
        // `abcdefg
        0x35, 0x20, 0x22, 0x31, 0x3F, 0x25, 0x40, 0x41,
        // hijklmno
        0x2D, 0x42, 0x43, 0x2A, 0x44, 0x2C, 0x45, 0x2E,
        // pqrstuvw
        0x30, 0x46, 0x47, 0x48, 0x32, 0x49, 0x4A, 0x4B,
        // xyz{|}~
        0x35, 0x33, 0x4C, 0x0F, 0x58, 0x0F, 0x53, 0x0F,
        // 80 - 9f
        0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F,
        0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F,
        0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F,
        0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F,
        // a0 - af
        0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F,
        0x0F, 0x0F, 0x0F, 0x0F, 0x53, 0x0F, 0x0F, 0x0F,
        // b0 - bf
        0x5E, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F,
        0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F,
        // c0 - cf
        0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F,
        0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F,
        // d0 - df
        0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x14,
        0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F,
        // e0 - ef
        0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F,
        0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F,
        // f0 - ff
        0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x54,
        0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F, 0x0F,
    ];

    private static readonly ushort[] Koi7CyrUnicode =
    [
        0x042E, 0x0410, 0x0411, 0x0426, 0x0414, 0x0415, 0x0424, 0x0413,
        0x0425, 0x0418, 0x0419, 0x041A, 0x041B, 0x041C, 0x041D, 0x041E,
        0x041F, 0x042F, 0x0420, 0x0421, 0x0422, 0x0423, 0x0416, 0x0412,
        0x042C, 0x042B, 0x0417, 0x0428, 0x042D, 0x0429, 0x0427,
    ];

    // reference gost_to_consul[0140] (96 entries).
    private static readonly int[] GostToConsul =
    [
        // 000-007
        0, 1, 2, 3, 4, 5, 6, 7,
        // 010-017
        8, 9, 10, 11, 12, 65, 66, 23,
        // 020-027
        67, 68, 69, 70, 71, 75, 72, 73,
        // 030-037
        64, 25, 120, 121, 118, 117, 76, 101,
        // 040-047
        32, 33, 34, 35, 36, 37, 38, 39,
        // 050-057
        40, 41, 42, 43, 44, 45, 46, 47,
        // 060-067
        48, 49, 50, 51, 52, 53, 54, 55,
        // 070-077
        56, 57, 58, 59, 60, 61, 62, 100,
        // 100-107
        116, 99, 104, 105, 107, 109, 126, 112,
        // 110-117
        113, 115, 102, 98, 103, 24, 106, 124,
        // 120-127
        114, 123, 128, 110, 119, 128, 97, 125,
        // 130-137
        89, 96, 88, 128, 128, 128, 128, 128,
    ];

    // reference consul_to_gost[128].
    private static readonly int[] ConsulToGost =
    [
        // 000-007
        0, 1, 2, 3, 4, 5, 6, 7,
        // 010-017
        8, 9, 10, 11, 12, 128, 128, 128,
        // 020-027
        128, 128, 128, 128, 128, 128, 128, 15,
        // 030-037
        77, 25, 128, 128, 128, 128, 128, 128,
        // 040-047
        32, 33, 34, 35, 36, 37, 38, 39,
        // 050-057
        40, 41, 42, 43, 44, 45, 46, 47,
        // 060-067
        48, 49, 50, 51, 52, 53, 54, 55,
        // 070-077
        56, 57, 58, 59, 60, 61, 62, 128,
        // 100-107
        24, 13, 14, 16, 17, 18, 19, 20,
        // 110-117
        22, 23, 15, 21, 30, 128, 128, 128,
        // 120-127
        128, 128, 128, 128, 128, 128, 128, 15,
        // 130-137
        90, 88, 128, 128, 128, 128, 128, 128,
        // 140-147
        89, 86, 75, 65, 63, 31, 74, 76,
        // 150-157
        66, 67, 78, 68, 85, 69, 83, 82,
        // 160-167
        71, 72, 80, 73, 64, 29, 28, 84,
        // 170-177
        26, 27, 128, 81, 79, 87, 70, 128,
    ];

    // reference gost_to_unicode_cyr[256] (reference model); only the first 96 entries
    // are assigned, the remainder are zero. Cyrillic is the printer default.
    private static readonly ushort[] GostToUnicodeCyr =
    [
        // 000-007
        0x30, 0x31, 0x32, 0x33, 0x34, 0x35, 0x36, 0x37,
        // 010-017
        0x38, 0x39, 0x2B, 0x2D, 0x2F, 0x2C, 0x2E, 0x2423,
        // 020-027
        0x23E8, 0x2191, 0x28, 0x29, 0xD7, 0x3D, 0x3B, 0x5B,
        // 030-037
        0x5D, 0x2A, 0x2018, 0x2019, 0x2260, 0x3C, 0x3E, 0x3A,
        // 040-047
        0x0410, 0x0411, 0x0412, 0x0413, 0x0414, 0x0415, 0x0416, 0x0417,
        // 050-057
        0x0418, 0x0419, 0x041A, 0x041B, 0x041C, 0x041D, 0x041E, 0x041F,
        // 060-067
        0x0420, 0x0421, 0x0422, 0x0423, 0x0424, 0x0425, 0x0426, 0x0427,
        // 070-077
        0x0428, 0x0429, 0x042B, 0x042C, 0x042D, 0x042E, 0x042F, 0x44,
        // 100-107
        0x46, 0x47, 0x49, 0x4A, 0x4C, 0x4E, 0x51, 0x52,
        // 110-117
        0x53, 0x55, 0x56, 0x57, 0x5A, 0x203E, 0x2A7D, 0x2A7E,
        // 120-127
        0x2228, 0x2227, 0x2283, 0xAC, 0xF7, 0x2261, 0x25, 0x25C7,
        // 130-137
        0x7C, 0x2015, 0x5F, 0x21, 0x22, 0x042A, 0xB0, 0x2032,
        // 140-177 (printer.c leaves the rest zero)
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        // 200-237
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        // 240-277
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        // 300-337
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        // 340-377
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0,
    ];
}
