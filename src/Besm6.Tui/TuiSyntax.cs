using System.Text;
using Besm6.Assembler.Disassembly;
using SharpConsoleUI;
using SharpConsoleUI.Controls;
using SharpConsoleUI.Parsing;

namespace Besm6.Tui;

public enum TuiTokenKind
{
    Plain,
    Directive,
    Keyword,
    Mnemonic,
    String,
    Number,
    Label,
    Comment,
    Punctuation,
}

public readonly record struct TuiToken(int Start, int Length, TuiTokenKind Kind);

/// <summary>Opaque line state carried between lines by the editor syntax highlighter.</summary>
public sealed record TuiSyntaxState(string Language, string Section, bool InBlockComment) : SyntaxLineState;

/// <summary>
/// Lightweight syntax highlighting for BESM-6 .dub sources (assembler, Pascal, Fortran,
/// Algol/Bemsh/Madlen) and machine JSON. Shared by the editor highlighter and the
/// read-only previews (examples, memory disassembly, instruction codec output).
/// </summary>
public static class TuiSyntax
{
    private static readonly HashSet<string> PascalKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "program", "begin", "end", "var", "const", "type", "procedure", "function", "if", "then",
        "else", "for", "to", "do", "while", "repeat", "until", "case", "of", "array", "record",
        "packed", "real", "integer", "boolean", "char", "string", "with", "goto", "label", "div",
        "mod", "and", "or", "not", "nil",
    };

    private static readonly HashSet<string> FortranKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "program", "print", "format", "stop", "end", "subroutine", "function", "integer", "real",
        "double", "precision", "common", "dimension", "data", "do", "if", "then", "else", "goto",
        "call", "return", "continue", "read", "write", "implicit", "none", "equivalence", "logical",
        "complex", "character", "encode", "decode",
    };

    private static readonly HashSet<string> AlgolKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "begin", "end", "if", "then", "else", "for", "step", "until", "while", "do", "switch",
        "procedure", "own", "array", "integer", "real", "boolean", "string", "comment", "goto", "eop",
    };

    private static readonly HashSet<string> AssemblerDirectives = new(StringComparer.OrdinalIgnoreCase)
    {
        "gost", "text", "name", "execute", "end", "library", "main",
    };

    private static readonly HashSet<string> Mnemonics = CreateMnemonics();

    public static TuiSyntaxState InitialState { get; } = new("dub", "", false);

    private static HashSet<string> CreateMnemonics()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (InstructionOperation operation in InstructionEditor.Operations)
        {
            set.Add(operation.Madlen);
            set.Add(operation.Bemsh);
            set.Add(operation.Autocode);
        }
        return set;
    }

    public static string DetectLanguage(string text)
    {
        foreach (char character in text)
        {
            if (char.IsWhiteSpace(character) || character == '\uFEFF') continue;
            return character is '{' or '[' ? "json" : "dub";
        }
        return "dub";
    }

    public static (List<TuiToken> Tokens, TuiSyntaxState EndState) Tokenize(string line, TuiSyntaxState state)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (state.Language == "json") return TokenizeJson(line, state);
        return TokenizeDub(line, state);
    }

    private static (List<TuiToken> Tokens, TuiSyntaxState EndState) TokenizeJson(string line, TuiSyntaxState state)
    {
        var tokens = new List<TuiToken>();
        int index = 0;
        while (index < line.Length)
        {
            char character = line[index];
            if (char.IsWhiteSpace(character)) { index++; continue; }
            if (character == '/' && index + 1 < line.Length && line[index + 1] == '/')
            {
                tokens.Add(new TuiToken(index, line.Length - index, TuiTokenKind.Comment));
                break;
            }
            if (character == '"')
            {
                int start = index++;
                bool escaped = false;
                while (index < line.Length)
                {
                    char current = line[index++];
                    if (escaped) { escaped = false; continue; }
                    if (current == '\\') { escaped = true; continue; }
                    if (current == '"') break;
                }
                bool isKey = false;
                int lookahead = index;
                while (lookahead < line.Length && char.IsWhiteSpace(line[lookahead])) lookahead++;
                if (lookahead < line.Length && line[lookahead] == ':') isKey = true;
                tokens.Add(new TuiToken(start, index - start, isKey ? TuiTokenKind.Keyword : TuiTokenKind.String));
                continue;
            }
            if (character == '-' || char.IsDigit(character))
            {
                int start = index++;
                while (index < line.Length && (char.IsDigit(line[index]) || line[index] is '.' or 'e' or 'E' or '+' or '-'))
                    index++;
                tokens.Add(new TuiToken(start, index - start, TuiTokenKind.Number));
                continue;
            }
            if (char.IsLetter(character))
            {
                int start = index++;
                while (index < line.Length && (char.IsLetterOrDigit(line[index]) || line[index] == '_')) index++;
                string word = line[start..index];
                if (word is "true" or "false" or "null")
                    tokens.Add(new TuiToken(start, word.Length, TuiTokenKind.Keyword));
                continue;
            }
            index++;
        }
        return (tokens, state);
    }

    private static (List<TuiToken> Tokens, TuiSyntaxState EndState) TokenizeDub(string line, TuiSyntaxState state)
    {
        var tokens = new List<TuiToken>();
        string trimmed = line.TrimStart();
        int leading = line.Length - trimmed.Length;
        if (trimmed.StartsWith('*'))
        {
            tokens.Add(new TuiToken(leading, trimmed.Length, TuiTokenKind.Directive));
            string section = state.Section;
            string word = trimmed[1..].TrimStart();
            int end = word.IndexOfAny([' ', '\t', ':']);
            string directive = (end < 0 ? word : word[..end]).ToLowerInvariant();
            section = directive switch
            {
                "assem" or "asm" => "asm",
                "bemsh" => "bemsh",
                "madlen" => "madlen",
                "ftn" or "fortran" => "ftn",
                "pascal" => "pascal",
                "algol" => "algol",
                "simula" => "pascal",
                "refal" => "refal",
                _ => section,
            };
            return (tokens, state with { Section = section, InBlockComment = false });
        }
        if (state.Section == "ftn" && line.Length > 0 && line[0] is 'c' or 'C')
        {
            tokens.Add(new TuiToken(0, line.Length, TuiTokenKind.Comment));
            return (tokens, state);
        }

        bool inBlockComment = state.InBlockComment;
        int i = 0;
        while (i < line.Length)
        {
            if (inBlockComment)
            {
                int start = i;
                while (i < line.Length)
                {
                    if (line[i] == '*' && i + 1 < line.Length && line[i + 1] == ')') { i += 2; inBlockComment = false; break; }
                    i++;
                }
                if (i > start) tokens.Add(new TuiToken(start, i - start, TuiTokenKind.Comment));
                continue;
            }
            char character = line[i];
            if (char.IsWhiteSpace(character)) { i++; continue; }
            if (character == '/' && i + 1 < line.Length && line[i + 1] == '/')
            {
                tokens.Add(new TuiToken(i, line.Length - i, TuiTokenKind.Comment));
                break;
            }
            if (character == '(' && i + 1 < line.Length && line[i + 1] == '*')
            {
                int start = i;
                i += 2;
                inBlockComment = true;
                while (i < line.Length)
                {
                    if (line[i] == '*' && i + 1 < line.Length && line[i + 1] == ')') { i += 2; inBlockComment = false; break; }
                    i++;
                }
                tokens.Add(new TuiToken(start, i - start, TuiTokenKind.Comment));
                continue;
            }
            if (character is '\'' or '"')
            {
                int start = i;
                char quote = character;
                i++;
                while (i < line.Length)
                {
                    if (line[i] == quote)
                    {
                        if (i + 1 < line.Length && line[i + 1] == quote) { i += 2; continue; }
                        i++;
                        break;
                    }
                    i++;
                }
                tokens.Add(new TuiToken(start, i - start, TuiTokenKind.String));
                continue;
            }
            if (char.IsDigit(character))
            {
                int start = i++;
                while (i < line.Length && (char.IsLetterOrDigit(line[i]) || line[i] == '.')) i++;
                tokens.Add(new TuiToken(start, i - start, TuiTokenKind.Number));
                continue;
            }
            if (char.IsLetter(character) || character == '_')
            {
                int start = i++;
                while (i < line.Length && (char.IsLetterOrDigit(line[i]) || line[i] == '_')) i++;
                string word = line[start..i];
                TuiTokenKind kind = ClassifyDubWord(word, state.Section);
                if (kind == TuiTokenKind.Plain)
                {
                    int lookahead = i;
                    while (lookahead < line.Length && char.IsWhiteSpace(line[lookahead])) lookahead++;
                    if (lookahead < line.Length && line[lookahead] == ':') kind = TuiTokenKind.Label;
                }
                if (kind != TuiTokenKind.Plain) tokens.Add(new TuiToken(start, i - start, kind));
                continue;
            }
            i++;
        }
        return (tokens, state with { InBlockComment = inBlockComment });
    }

    private static TuiTokenKind ClassifyDubWord(string word, string section)
    {
        if (section == "pascal" && PascalKeywords.Contains(word)) return TuiTokenKind.Keyword;
        if (section == "ftn" && FortranKeywords.Contains(word)) return TuiTokenKind.Keyword;
        if (section == "algol" && AlgolKeywords.Contains(word)) return TuiTokenKind.Keyword;
        if (section is "asm" or "madlen" or "bemsh")
        {
            if (AssemblerDirectives.Contains(word)) return TuiTokenKind.Directive;
            if (Mnemonics.Contains(word)) return TuiTokenKind.Mnemonic;
        }
        if (Mnemonics.Contains(word)) return TuiTokenKind.Mnemonic;
        if (AssemblerDirectives.Contains(word)) return TuiTokenKind.Directive;
        return TuiTokenKind.Plain;
    }

    public static string FormatMarkup(string line, TuiSyntaxState state, out TuiSyntaxState endState)
    {
        (List<TuiToken> tokens, endState) = Tokenize(line, state);
        if (tokens.Count == 0) return MarkupParser.Escape(line);
        var builder = new StringBuilder(line.Length * 2);
        int position = 0;
        foreach (TuiToken token in tokens)
        {
            if (token.Start > position)
                builder.Append(MarkupParser.Escape(line[position..token.Start]));
            string tag = MarkupTag(token.Kind);
            string text = MarkupParser.Escape(line.Substring(token.Start, Math.Min(token.Length, line.Length - token.Start)));
            builder.Append('[').Append(tag).Append(']').Append(text).Append("[/]");
            position = token.Start + token.Length;
        }
        if (position < line.Length) builder.Append(MarkupParser.Escape(line[position..]));
        return builder.ToString();
    }

    /// <summary>Highlights source text for read-only previews; returns markup lines.</summary>
    public static List<string> HighlightText(string text, string? language = null, int maxLines = 200, bool lineNumbers = true)
    {
        string[] lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        string resolved = language ?? DetectLanguage(text);
        var state = new TuiSyntaxState(resolved, "", false);
        int count = Math.Min(lines.Length, maxLines);
        var result = new List<string>(count);
        for (int index = 0; index < count; index++)
        {
            string rendered = FormatMarkup(lines[index], state, out state);
            result.Add(lineNumbers ? $"[dim]{index + 1,4} │[/] {rendered}" : rendered);
        }
        return result;
    }

    /// <summary>Highlights one disassembler line such as <c>XTA 1000,(2)</c>.</summary>
    public static string HighlightDisassembly(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var builder = new StringBuilder(text.Length * 2);
        int index = 0;
        bool expectMnemonic = true;
        while (index < text.Length)
        {
            char character = text[index];
            if (char.IsWhiteSpace(character))
            {
                int start = index++;
                while (index < text.Length && char.IsWhiteSpace(text[index])) index++;
                builder.Append(MarkupParser.Escape(text[start..index]));
                continue;
            }
            if (character == ',')
            {
                builder.Append("[dim],[/]");
                index++;
                expectMnemonic = true;
                continue;
            }
            if (character is '(' or ')' or ':' or ';')
            {
                builder.Append("[dim]").Append(character).Append("[/]");
                index++;
                continue;
            }
            if (expectMnemonic && char.IsLetter(character))
            {
                int start = index++;
                while (index < text.Length && char.IsLetterOrDigit(text[index])) index++;
                builder.Append("[bold cyan]").Append(MarkupParser.Escape(text[start..index])).Append("[/]");
                expectMnemonic = false;
                continue;
            }
            if (character == '-' || char.IsDigit(character))
            {
                int start = index++;
                while (index < text.Length && (char.IsDigit(text[index]) || text[index] is 'A' or 'B' or 'C' or 'D' or 'E' or 'F'))
                    index++;
                builder.Append("[yellow]").Append(MarkupParser.Escape(text[start..index])).Append("[/]");
                expectMnemonic = false;
                continue;
            }
            if (char.IsLetter(character))
            {
                int start = index++;
                while (index < text.Length && (char.IsLetterOrDigit(text[index]) || text[index] == '_')) index++;
                builder.Append(MarkupParser.Escape(text[start..index]));
                expectMnemonic = false;
                continue;
            }
            builder.Append(MarkupParser.Escape(character.ToString()));
            index++;
        }
        return builder.ToString();
    }

    /// <summary>Highlights the instruction codec output (<c>OCT ...</c>, mnemonics, field details).</summary>
    public static List<string> HighlightInstructionLines(IReadOnlyList<string> lines)
    {
        var result = new List<string>(lines.Count);
        foreach (string line in lines)
        {
            if (line.StartsWith("OCT ", StringComparison.Ordinal) || line.StartsWith("HEX ", StringComparison.Ordinal) ||
                line.StartsWith("DEC ", StringComparison.Ordinal) || line.StartsWith("BIN ", StringComparison.Ordinal))
            {
                int space = line.IndexOf(' ');
                result.Add($"[bold cyan]{line[..space]}[/] [yellow]{MarkupParser.Escape(line[(space + 1)..])}[/]");
            }
            else if (line.StartsWith("  ", StringComparison.Ordinal))
            {
                result.Add("[dim]" + MarkupParser.Escape(line) + "[/]");
            }
            else
            {
                string prefix = "";
                string body = line;
                if (line.StartsWith("L: ", StringComparison.Ordinal) || line.StartsWith("R: ", StringComparison.Ordinal))
                {
                    prefix = "[dim]" + line[..3] + "[/]";
                    body = line[3..];
                }
                result.Add(prefix + HighlightDisassembly(body));
            }
        }
        return result;
    }

    public static Color? ColorFor(TuiTokenKind kind) => kind switch
    {
        TuiTokenKind.Directive => Color.Magenta1,
        TuiTokenKind.Keyword => Color.Cyan1,
        TuiTokenKind.Mnemonic => Color.Cyan1,
        TuiTokenKind.String => Color.Khaki1,
        TuiTokenKind.Number => Color.Orange1,
        TuiTokenKind.Label => Color.SkyBlue1,
        TuiTokenKind.Comment => Color.Grey50,
        TuiTokenKind.Punctuation => Color.Grey58,
        _ => null,
    };

    private static string MarkupTag(TuiTokenKind kind) => kind switch
    {
        TuiTokenKind.Directive => "bold magenta",
        TuiTokenKind.Keyword => "bold cyan",
        TuiTokenKind.Mnemonic => "bold cyan",
        TuiTokenKind.String => "green",
        TuiTokenKind.Number => "yellow",
        TuiTokenKind.Label => "blue",
        TuiTokenKind.Comment => "dim",
        TuiTokenKind.Punctuation => "dim",
        _ => "",
    };
}

/// <summary>Adapter that feeds <see cref="TuiSyntax"/> into SharpConsoleUI's editor control.</summary>
public sealed class TuiSyntaxHighlighter : ISyntaxHighlighter
{
    private readonly string _defaultLanguage;

    public TuiSyntaxHighlighter(string language = "dub")
    {
        _defaultLanguage = language;
    }

    public (IReadOnlyList<SyntaxToken> Tokens, SyntaxLineState EndState) Tokenize(
        string line, int lineIndex, SyntaxLineState startState)
    {
        TuiSyntaxState state = startState as TuiSyntaxState
            ?? new TuiSyntaxState(_defaultLanguage, "", false);
        (List<TuiToken> tokens, TuiSyntaxState endState) = TuiSyntax.Tokenize(line, state);
        var result = new List<SyntaxToken>(tokens.Count);
        foreach (TuiToken token in tokens)
        {
            Color? color = TuiSyntax.ColorFor(token.Kind);
            if (color is { } value)
                result.Add(new SyntaxToken(token.Start, token.Length, value));
        }
        return (result, endState);
    }
}
