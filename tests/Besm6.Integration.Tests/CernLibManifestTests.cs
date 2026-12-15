using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Besm6.Tests
{
    /// <summary>
    /// Task A1 (plans/SuperPlan.md): зафиксированная воспроизводимая CERN-матрица.
    /// Manifest — единственный источник списка активных тестов для CernLibTests.
    /// </summary>
    [TestClass]
    public class CernLibManifestTests
    {
        [TestMethod]
        public void ActiveCases_ContainsExactly397()
        {
            var cases = CernLibManifest.ActiveCases;
            Assert.AreEqual(397, cases.Count);

            int lib1 = 0, lib2 = 0;
            foreach (var c in cases)
            {
                if (c.Library == 1) lib1++;
                else if (c.Library == 2) lib2++;
                else Assert.Fail("Недопустимая библиотека: " + c);
            }
            Assert.AreEqual(183, lib1, "lib1 active");
            Assert.AreEqual(214, lib2, "lib2 active");
        }

        [TestMethod]
        public void ActiveCases_PairsAreUnique()
        {
            var seen = new HashSet<(int, string)>();
            foreach (var c in CernLibManifest.ActiveCases)
            {
                bool added = seen.Add((c.Library, c.Name));
                Assert.IsTrue(added, "Дубликат случая: " + c);
            }
        }

        [TestMethod]
        public void ActiveCases_NamesAreValid()
        {
            var re = new Regex("^[a-z0-9][a-z0-9._-]*$");
            foreach (var c in CernLibManifest.ActiveCases)
            {
                Assert.IsTrue(c.Library == 1 || c.Library == 2, "Библиотека вне {1,2}: " + c);
                Assert.IsTrue(re.IsMatch(c.Name), "Имя не похоже на имя CERNlib-теста: " + c);
            }
        }

        [TestMethod]
        public void ActiveCases_ContainsBeacons()
        {
            var cases = CernLibManifest.ActiveCases;
            Assert.IsTrue(cases.Contains(new CernLibCase(1, "a400")), "beacon lib1/a400 отсутствует");
            Assert.IsTrue(cases.Contains(new CernLibCase(2, "z005")), "beacon lib2/z005 отсутствует");
        }

    }
}
