using Besm6.Assembler.Detection;
using Besm6.Processor.Memory;
using Besm6.Runtime.Loading;

namespace Besm6.Tests;

[TestClass]
public sealed class B6ImageLoaderTests
{
    [TestMethod]
    public void LoadsCyrillicAndLatinB6RecordsPanelDataAndInstructions()
    {
        const string text = """
            ; sample
            п 2000
            в 2
            с 0000 0303 0000 0000
            с 0
            в 02000
            к рег 101, уиа 2260(2)          ; 02000 - 0002 0101 1240 2260
            к уиа 2502(12), уиа -56(6)      ; 02001 - 5240 2502 3247 7722
            """;
        var memory = new MappedMemoryBackend();
        var result = B6ImageLoader.Load(text, memory);
        Assert.AreEqual(4, result.Words);
        Assert.AreEqual((uint)Convert.ToUInt32("2000", 8), result.StartAddress);
        Assert.AreEqual(Convert.ToUInt64("30300000000", 8), memory.GetPanel(2).Data.Value); // 0000 0303 0000 0000
        Assert.AreEqual(0UL, memory.GetPanel(3).Data.Value);
        Assert.AreEqual(Convert.ToUInt64("0002010112402260", 8),
            memory.PhysicalMemory.ReadRaw(Convert.ToUInt32("2000", 8)).Data.Value);
        Assert.AreEqual(Convert.ToUInt64("5240250232477722", 8),
            memory.PhysicalMemory.ReadRaw(Convert.ToUInt32("2001", 8)).Data.Value);
        Assert.IsTrue(memory.PhysicalMemory.ReadRaw(Convert.ToUInt32("2000", 8)).HasValidInstructionControl(false));
    }

    [TestMethod]
    public void BootDispakInstructionCommentsMatchAssemblerEncoding()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "TestData", "boot_dispak.b6");
        Assert.IsTrue(File.Exists(path), path);
        var assembler = new AutoDetectingAssembler();
        uint address = 0;
        int checkedLines = 0;
        var mismatches = new List<string>();
        foreach (string raw in File.ReadLines(path))
        {
            string line = raw.TrimStart();
            if (line.Length == 0 || line[0] == ';' || line[0] == '\r') continue;
            if (line[0] is 'в' or 'В' or 'b' or 'B') address = Convert.ToUInt32(line[1..].Trim(), 8);
            else if (line[0] is 'п' or 'П' or 'p' or 'P') { }
            else if (line[0] is 'к' or 'К' or 'k' or 'K')
            {
                int semi = line.IndexOf(';');
                string text = line[1..(semi >= 0 ? semi : line.Length)].Trim();
                string comment = semi >= 0 ? line[(semi + 1)..] : "";
                int dash = comment.IndexOf(" - ", StringComparison.Ordinal);
                if (dash >= 0)
                {
                    string encoded = comment[(dash + 3)..].Trim();
                    string digits = encoded.Replace(" ", "");
                    ulong expected = Convert.ToUInt64(digits, 8);
                    ulong actual = assembler.AssembleWord(text);
                    if (expected != actual)
                        mismatches.Add($"0o{Convert.ToString(address, 8)}: {text} expected=0o{Convert.ToString((long)expected, 8)} actual=0o{Convert.ToString((long)actual, 8)}");
                }
                address++;
                checkedLines++;
            }
            else if (line[0] is 'с' or 'С' or 'c' or 'C') address++;
        }
        Assert.IsTrue(checkedLines > 250, $"checked={checkedLines}");
        Assert.AreEqual(0, mismatches.Count, string.Join("\n", mismatches.Take(30)));
    }
}
