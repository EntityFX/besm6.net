using Besm6.Runtime.Loading;

namespace Besm6.Tests;

[TestClass]
public sealed class DispakJobTapeTests
{
    [TestMethod]
    public void EncodeWrapsDubDeckInReferenceTapeEnvelope()
    {
        const string deck = "*NAME HELLO\n*FORTRAN\n      STOP\n      END\n*EXECUTE\n*END FILE\n``````\n\n";
        string encoded = DispakJobTape.Encode(deck);

        StringAssert.StartsWith(encoded, "ШИФР 419999 ЗС5^\r\nEEВ1А3\r\n\u001D");
        StringAssert.Contains(encoded, "*NAME HELLO\r\n*FORTRAN\r\n");
        StringAssert.EndsWith(encoded, "\u001DЕКОНЕЦ\r\n");
        Assert.IsFalse(encoded.Contains('`'));
        Assert.AreEqual(2, encoded.Count(ch => ch == '\u001D'));
        Assert.IsFalse(encoded.Replace("\r\n", "").Contains('\n'));
    }

    [TestMethod]
    public void EncodeRejectsEmptyDeck()
    {
        Assert.Throws<ArgumentException>(() => DispakJobTape.Encode("\uFEFF\n``````\r\n"));
    }
}
