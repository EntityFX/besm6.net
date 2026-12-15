using System;
using System.IO;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Besm6.Tests
{
    /// <summary>
    /// Изолированные тесты CERNlib-раннера (SuperPlan Task A2):
    /// нормализация строк, раздельные артефакты lib/name, восстановление консоли
    /// после исключения лоадера, классификация лимитов (instruction / wall-clock),
    /// артефакты при неудаче, batch-разбиение.
    /// Все тесты герметичны: используют изолированный синтетический root и не
    /// меняют импортированный корпус данных.
    /// </summary>
    [TestClass]
    [DoNotParallelize]
    public class CernLibFixtureTests
    {
        private const string LoopingSource =
            "      PROGRAM T1\r\n" +
            "  100 CONTINUE\r\n" +
            "      GO TO 100\r\n" +
            "      END\r\n";

        // -------------------------------------------------------------------
        // Нормализация: переписываются ТОЛЬКО переводы строк
        // -------------------------------------------------------------------
        [TestMethod]
        public void NormalizeLineEndings_OnlyNewlines_WhitespaceAndControlCharsPreserved()
        {
            // Табы, пробелы, пустые строки, NUL, form feed — сохраняются; \r\n и \r → \n.
            Assert.AreEqual("a\tb\nc\0d\ne\f", CernLibFixture.NormalizeLineEndings("a\tb\r\nc\0d\re\f"));
            Assert.AreEqual("x\n\ny", CernLibFixture.NormalizeLineEndings("x\r\n\r\ny"));
            Assert.AreEqual("  z", CernLibFixture.NormalizeLineEndings("  z"));
            Assert.AreEqual(string.Empty, CernLibFixture.NormalizeLineEndings(string.Empty));
        }

        // -------------------------------------------------------------------
        // Раздельные каталоги артефактов: lib1/x и lib2/x не конфликтуют
        // -------------------------------------------------------------------
        [TestMethod]
        public void CaseDirectory_PrefersCompleteCommittedPair()
        {
            using var tr = new TempRoot(lib1Source: "old source", lib1Expect: "old expected");
            string committed = System.IO.Path.Combine(tr.Path, "examples", "cernlib", "lib1");
            Directory.CreateDirectory(committed);
            File.WriteAllText(System.IO.Path.Combine(committed, "t1.f"), "current source");
            File.WriteAllText(System.IO.Path.Combine(committed, "expect_t1.txt"), "current expected");

            var fx = new CernLibFixture(tr.Path);
            Assert.AreEqual(committed, fx.ResolveCaseDirectory(1, "t1"));
            Assert.AreEqual(System.IO.Path.Combine(tr.Path, "ref", "tests", "lib1"),
                fx.ResolveCaseDirectory(1, "other"));
        }

        [TestMethod]
        [DataRow(false)]
        [DataRow(true)]
        public void CaseDirectory_DoesNotMixIncompleteCommittedPairWithReference(bool sourceOnly)
        {
            using var tr = new TempRoot(lib1Source: "old source", lib1Expect: "old expected");
            string committed = System.IO.Path.Combine(tr.Path, "examples", "cernlib", "lib1");
            Directory.CreateDirectory(committed);
            File.WriteAllText(System.IO.Path.Combine(committed, sourceOnly ? "t1.f" : "expect_t1.txt"), "partial");

            Assert.AreEqual(System.IO.Path.Combine(tr.Path, "ref", "tests", "lib1"),
                new CernLibFixture(tr.Path).ResolveCaseDirectory(1, "t1"));
        }

        [TestMethod]
        public void CaseDirectory_ExplicitDatasetWinsIncludingMissingCases()
        {
            using var tr = new TempRoot(lib1Source: "source", lib1Expect: "expected");
            string committed = System.IO.Path.Combine(tr.Path, "examples", "cernlib", "lib1");
            Directory.CreateDirectory(committed);
            File.WriteAllText(System.IO.Path.Combine(committed, "t1.f"), "committed source");
            File.WriteAllText(System.IO.Path.Combine(committed, "expect_t1.txt"), "committed expected");
            string explicitData = System.IO.Path.Combine(tr.Path, "explicit");
            Directory.CreateDirectory(explicitData);
            string? saved = Environment.GetEnvironmentVariable("BESM6_CERN_DATA");
            try
            {
                Environment.SetEnvironmentVariable("BESM6_CERN_DATA", explicitData);
                Assert.AreEqual(System.IO.Path.Combine(explicitData, "lib1"),
                    new CernLibFixture(tr.Path).ResolveCaseDirectory(1, "t1"));
            }
            finally
            {
                Environment.SetEnvironmentVariable("BESM6_CERN_DATA", saved);
            }
        }

        [TestMethod]
        public void ArtifactDir_SeparatePerLibraryAndName()
        {
            using var tr = new TempRoot();
            var fx = new CernLibFixture(tr.Path);
            string lib1x = fx.ArtifactDir(1, "x");
            string lib2x = fx.ArtifactDir(2, "x");
            string lib1x1 = fx.ArtifactDir(1, "x1");

            Assert.IsTrue(lib1x.EndsWith(Path.Combine("cernlib", "lib1", "x"), StringComparison.Ordinal), lib1x);
            Assert.IsTrue(lib2x.EndsWith(Path.Combine("cernlib", "lib2", "x"), StringComparison.Ordinal), lib2x);
            Assert.AreNotEqual(lib1x, lib2x, "одинаковые имена в lib1/lib2 не должны перезаписывать друг друга");
            Assert.AreNotEqual(lib1x, lib1x1, "соседние имена в одной библиотеке не должны пересекаться");
        }

        // -------------------------------------------------------------------
        // Классификации
        // -------------------------------------------------------------------
        [TestMethod]
        public void Run_MissingSource_DistinctClassification_WithArtifacts()
        {
            using var tr = new TempRoot(lib1Source: LoopingSource, lib1Expect: "x\r\n");
            var fx = new CernLibFixture(tr.Path);
            fx.Setup();
            try
            {
                CernLibRunResult r = fx.Run(1, "no_such_case");
                Assert.AreEqual(CernLibClassification.MissingSource, r.Classification);
                Assert.IsFalse(r.Success);
                Assert.AreEqual(string.Empty, r.ActualText);
                Assert.IsNotNull(r.ActualPath);
                Assert.IsTrue(File.Exists(r.ActualPath));
                Assert.IsTrue(File.Exists(r.DiffPath));
                Assert.IsTrue(File.Exists(r.RunInfoPath));
                StringAssert.Contains(File.ReadAllText(r.RunInfoPath), "MissingSource");
                StringAssert.Contains(r.LoaderMessage ?? string.Empty, "нет исходника/expect");
            }
            finally { fx.Cleanup(); }
        }

        [TestMethod]
        public void Run_LoaderException_ConsoleRestored_AndLoaderErrorClassification()
        {
            using var tr = new TempRoot(lib1Source: "C synthetic\r\n", lib1Expect: "x\r\n");
            var fx = new CernLibFixture(tr.Path);
            TextWriter original = Console.Out;
            fx.Setup();
            try
            {
                fx.TestHookBeforeRunScript = () => throw new InvalidOperationException("synthetic loader failure");
                CernLibRunResult r = fx.Run(1, "t1");
                Assert.AreEqual(CernLibClassification.LoaderError, r.Classification);
                StringAssert.Contains(r.LoaderMessage ?? string.Empty, "synthetic loader failure");
                Assert.AreSame(original, Console.Out, "редирекция консоли должна восстановиться после исключения лоадера");
                Assert.IsTrue(File.Exists(r.ActualPath));
                Assert.IsTrue(File.Exists(r.DiffPath));
                Assert.IsTrue(File.Exists(r.RunInfoPath));
                StringAssert.Contains(File.ReadAllText(r.RunInfoPath), "LoaderError");
            }
            finally { fx.Cleanup(); }
        }

        [TestMethod]
        public void Run_InstructionLimitExceeded_LimitExceededClassification_WithArtifacts()
        {
            using var tr = new TempRoot(lib1Source: LoopingSource, lib1Expect: "x\r\n");
            var fx = new CernLibFixture(tr.Path)
            {
                InstructionLimit = 200,
                WallClockLimitMs = 60_000,
            };
            fx.Setup();
            try
            {
                CernLibRunResult r = fx.Run(1, "t1");
                Assert.AreEqual(CernLibClassification.LimitExceeded, r.Classification,
                    "превышение instruction-лимита — отдельный класс, не OutputMismatch: " + r.LoaderMessage);
                Assert.IsTrue(r.InstructionLimitExceeded);
                Assert.IsFalse(r.WallClockLimitExceeded);
                Assert.IsTrue(r.Instructions > 0);

                string dir = fx.ArtifactDir(1, "t1");
                Assert.IsTrue(File.Exists(Path.Combine(dir, "actual.txt")), "actual.txt обязан быть создан");
                Assert.IsTrue(File.Exists(Path.Combine(dir, "diff.txt")), "diff.txt обязан быть создан");
                string runJson = File.ReadAllText(Path.Combine(dir, "run.json"));
                StringAssert.Contains(runJson, "LimitExceeded");
                StringAssert.Contains(runJson, "\"instructions\"");
                StringAssert.Contains(runJson, "lib1/t1");
            }
            finally { fx.Cleanup(); }
        }

        [TestMethod]
        public void Run_WallClockLimitExceeded_LimitExceededClassification()
        {
            using var tr = new TempRoot(lib1Source: LoopingSource, lib1Expect: "x\r\n");
            var fx = new CernLibFixture(tr.Path)
            {
                InstructionLimit = 10_000_000,
                WallClockLimitMs = 1, // 10M инструкций исполняется дольше 1 мс
            };
            fx.Setup();
            try
            {
                CernLibRunResult r = fx.Run(1, "t1");
                Assert.AreEqual(CernLibClassification.LimitExceeded, r.Classification, r.LoaderMessage);
                Assert.IsTrue(r.WallClockLimitExceeded);
            }
            finally { fx.Cleanup(); }
        }

        // -------------------------------------------------------------------
        // Batch-разбиение (BESM6_CERN_BATCH): детерминированно, без изменения manifest
        // -------------------------------------------------------------------
        [TestMethod]
        public void BatchFilter_DefaultIsAllAndPreservesOrder()
        {
            var all = CernLibManifest.ActiveCases.ToList();
            CollectionAssert.AreEqual(all, CernLibBatchFilter.Filter(all, null).ToList());
            CollectionAssert.AreEqual(all, CernLibBatchFilter.Filter(all, "all").ToList());
        }

        [TestMethod]
        public void TraceCase_ParsesLibraryAndName_WithStableDefault()
        {
            Assert.AreEqual(new CernLibCase(1, "a400"), CernLibTests.ParseTraceCase(null));
            Assert.AreEqual(new CernLibCase(2, "j531a"), CernLibTests.ParseTraceCase("lib2/j531a"));
            Assert.Throws<ArgumentException>(() => CernLibTests.ParseTraceCase("j531a"));
        }

        [TestMethod]
        public void CernPerformance_UsesElapsedMilliseconds_AndHandlesZero()
        {
            Assert.AreEqual(250_000d, CernLibTests.InstructionsPerSecond(500_000, 2_000), 0.001);
            Assert.AreEqual(0d, CernLibTests.InstructionsPerSecond(500_000, 0));
        }

        [TestMethod]
        public void BatchFilter_Libraries_CoverAllWithoutOverlap()
        {
            var all = CernLibManifest.ActiveCases;
            var lib1 = CernLibBatchFilter.Filter(all, "lib1").ToList();
            var lib2 = CernLibBatchFilter.Filter(all, "lib2").ToList();
            Assert.IsTrue(lib1.All(c => c.Library == 1));
            Assert.IsTrue(lib2.All(c => c.Library == 2));
            Assert.AreEqual(all.Count, lib1.Count + lib2.Count);
        }

        [TestMethod]
        public void BatchFilter_Range_IsPrefixOfLibraryInManifestOrder()
        {
            var all = CernLibManifest.ActiveCases;
            var expected = all.Where(c => c.Library == 2).Take(5).ToList();
            CollectionAssert.AreEqual(expected, CernLibBatchFilter.Filter(all, "lib2:0-4").ToList());
        }

        [TestMethod]
        public void BatchFilter_Names_MatchesBothLibraries()
        {
            var all = CernLibManifest.ActiveCases;
            var r = CernLibBatchFilter.Filter(all, "names:d302,j531a").ToList();
            CollectionAssert.AreEquivalent(
                new[] { new CernLibCase(1, "d302"), new CernLibCase(2, "j531a") }, r);
        }

        [TestMethod]
        public void BatchFilter_UnknownToken_FailsFast()
        {
            Assert.Throws<InvalidDataException>(() =>
                CernLibBatchFilter.Filter(CernLibManifest.ActiveCases, "lib3"));
        }

        [TestMethod]
        public void BatchFilter_BadRange_FailsFast()
        {
            Assert.Throws<InvalidDataException>(() =>
                CernLibBatchFilter.Filter(CernLibManifest.ActiveCases, "lib1:5-2"));
        }

        // -------------------------------------------------------------------
        // Синтетический корень: tests/lib1/{t1.f,expect_t1.txt}
        // -------------------------------------------------------------------
        private sealed class TempRoot : IDisposable
        {
            public string Path { get; }

            public TempRoot(string? lib1Source = null, string? lib1Expect = null)
            {
                Path = System.IO.Directory.CreateTempSubdirectory("besm6_cernlib_fixture_").FullName;
                string lib1 = System.IO.Path.Combine(Path, "ref", "tests", "lib1");
                System.IO.Directory.CreateDirectory(lib1);
                if (lib1Source != null)
                    System.IO.File.WriteAllText(System.IO.Path.Combine(lib1, "t1.f"), lib1Source);
                if (lib1Expect != null)
                    System.IO.File.WriteAllText(System.IO.Path.Combine(lib1, "expect_t1.txt"), lib1Expect);
            }

            public void Dispose()
            {
                try { System.IO.Directory.Delete(Path, true); }
                catch { /* best effort: временный каталог */ }
            }
        }
    }
}
