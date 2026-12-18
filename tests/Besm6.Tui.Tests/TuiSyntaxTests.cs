using Besm6.Tui;
using SharpConsoleUI.Controls;

namespace Besm6.Tui.Tests;

[TestClass]
public sealed class TuiSyntaxTests
{
    [TestMethod]
    public void DetectLanguage_RecognizesJsonAndDub()
    {
        Assert.AreEqual("json", TuiSyntax.DetectLanguage("{\n  \"speed\": \"max\"\n}"));
        Assert.AreEqual("json", TuiSyntax.DetectLanguage("  [1, 2]"));
        Assert.AreEqual("dub", TuiSyntax.DetectLanguage("*name test\n*pascal\nprogram p;\n"));
    }

    [TestMethod]
    public void HighlightText_ColorsJsonKeysStringsAndNumbers()
    {
        List<string> lines = TuiSyntax.HighlightText("{\n  \"speed\": \"max\",\n  \"limit\": 10,\n  \"ok\": true\n}", "json");
        string text = string.Join('\n', lines);
        StringAssert.Contains(text, "[bold cyan]\"speed\"[/]");
        StringAssert.Contains(text, "[green]\"max\"[/]");
        StringAssert.Contains(text, "[yellow]10[/]");
        StringAssert.Contains(text, "[bold cyan]true[/]");
        StringAssert.Contains(text, "│");
    }

    [TestMethod]
    public void HighlightText_ColorsDubDirectivesCommentsKeywordsAndStrings()
    {
        const string source = "*name demo\n*pascal\nprogram hello;\n(* comment *)\nwriteln('Hi');\n";
        string text = string.Join('\n', TuiSyntax.HighlightText(source));
        StringAssert.Contains(text, "[bold magenta]*pascal[/]");
        StringAssert.Contains(text, "[bold cyan]program[/]");
        StringAssert.Contains(text, "[green]'Hi'[/]");
        StringAssert.Contains(text, "[dim](* comment *)[/]");
    }

    [TestMethod]
    public void HighlightDisassembly_ColorsMnemonicAndAddress()
    {
        string markup = TuiSyntax.HighlightDisassembly("XTA 1000,(2)");
        StringAssert.Contains(markup, "[bold cyan]XTA[/]");
        StringAssert.Contains(markup, "[yellow]1000[/]");
        StringAssert.Contains(markup, "[dim]([/]");
    }

    [TestMethod]
    public void EditorHighlighter_ReturnsColoredTokensAndState()
    {
        var highlighter = new TuiSyntaxHighlighter("dub");
        var pascal = new TuiSyntaxState("dub", "pascal", false);
        var (tokens, endState) = highlighter.Tokenize("(* open comment", 0, pascal);
        Assert.AreEqual(1, tokens.Count);
        Assert.IsInstanceOfType<TuiSyntaxState>(endState);
        Assert.IsTrue(((TuiSyntaxState)endState).InBlockComment);
        var (nextTokens, nextState) = highlighter.Tokenize("still comment *) begin", 1, endState);
        Assert.IsTrue(nextTokens.Count >= 2);
        Assert.IsFalse(((TuiSyntaxState)nextState).InBlockComment);
    }

    [TestMethod]
    public void HighlightInstructionLines_ColorsRadixLabelsAndMnemonics()
    {
        var lines = new List<string>
        {
            "OCT 00100000",
            "L: XTA 1000",
            "  M0 · short · op 10",
        };
        string text = string.Join('\n', TuiSyntax.HighlightInstructionLines(lines));
        StringAssert.Contains(text, "[bold cyan]OCT[/] [yellow]00100000[/]");
        StringAssert.Contains(text, "[bold cyan]XTA[/]");
        StringAssert.Contains(text, "[dim]  M0");
    }
}
