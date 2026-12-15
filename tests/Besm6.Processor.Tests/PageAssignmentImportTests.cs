using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Processor.Memory;

namespace Besm6.Tests;

/// <summary>
/// RP/RZ accumulator import and the protection panel exemption. The privileged
/// register encoding is not inferred here: raw group words go in, physical
/// pages and protection masks come out.
/// </summary>
[TestClass]
[TestCategory("Architecture")]
public sealed class PageAssignmentImportTests
{
    [TestMethod]
    public void ClassicalRnPacksFourFiveBitPageFields()
    {
        var assignment = new PageAssignment();
        ulong group = 1UL | (2UL << 5) | (3UL << 10) | (4UL << 15);
        assignment.ImportAssignmentGroup(0, new(group));
        CollectionAssert.AreEqual(new uint[] { 1, 2, 3, 4 }, assignment.GetAssignmentGroup(0));
        Assert.AreEqual(2u, assignment.GetPhysicalPage(1));
    }

    [TestMethod]
    public void Dubna128KInterleavesPageBitsAboveTheLowFive()
    {
        var assignment = new PageAssignment(MemoryConfiguration.Dubna128K);
        // Pages 33, 39, 63, 96: low five bits 1, 7, 31, 0 plus page bit 5 for
        // every field and page bit 6 for field 3. reference mmu_setrp places those
        // bits at 28 + (bit - 5) * 4 + field.
        ulong group = 1UL | (7UL << 5) | (31UL << 10) |
            (1UL << 28) | (1UL << 29) | (1UL << 30) | (1UL << 31) |
            (1UL << 35);
        assignment.ImportAssignmentGroup(0, new(group));
        CollectionAssert.AreEqual(new uint[] { 33, 39, 63, 96 }, assignment.GetAssignmentGroup(0));
    }

    [TestMethod]
    public void RzImportUsesBits21To28OfTheAccumulator()
    {
        var assignment = new PageAssignment();
        assignment.ImportProtectionGroup(2, new(0xA5UL << 20));
        Assert.AreEqual(0xA5u, assignment.GetProtectionGroup(2));
        Assert.AreEqual(0u, assignment.GetProtectionGroup(0));
        Assert.AreEqual(0xA5u << 16, assignment.OperandProtectionMask);
    }

    [TestMethod]
    public void PanelRegistersAreExemptFromProtectionInSupervisorMmapDisabledMode()
    {
        var assignment = new PageAssignment();
        assignment.OperandProtectionMask = 1u; // mathematical page 0 protected
        // reference mmu_protection_check: PROT_DISABLE || (SUPERVISOR && MMAP_DISABLE && addr < 010).
        var resolved = assignment.ResolveOperand(7, write: false, assignmentBlocked: true,
            protectionBlocked: false, supervisor: true);
        Assert.AreEqual(MemoryAddressKind.PanelRegister, resolved.Kind);
        Assert.AreEqual(7u, resolved.Address);
    }

    [TestMethod]
    public void AddressEightIsOutsideThePanelExemption()
    {
        var assignment = new PageAssignment();
        assignment.OperandProtectionMask = 1u;
        Assert.ThrowsExactly<MemoryProtectionException>(() =>
            assignment.ResolveOperand(8, write: false, assignmentBlocked: true,
                protectionBlocked: false, supervisor: true));
    }

    [TestMethod]
    public void PanelExemptionRequiresMmapDisabled()
    {
        var assignment = new PageAssignment();
        assignment.OperandProtectionMask = 1u;
        // reference mmu_protection_check requires PSW_MMAP_DISABLE for the panel
        // exemption; with MMAP enabled address 7 is an ordinary protected operand.
        Assert.ThrowsExactly<MemoryProtectionException>(() =>
            assignment.ResolveOperand(7, write: false, assignmentBlocked: false,
                protectionBlocked: false, supervisor: true));
        // The same operand is exempt when MMAP is disabled, and address 8 is
        // never in the panel range.
        var exempt = assignment.ResolveOperand(7, write: false, assignmentBlocked: true,
            protectionBlocked: false, supervisor: true);
        Assert.AreEqual(MemoryAddressKind.PanelRegister, exempt.Kind);
        Assert.ThrowsExactly<MemoryProtectionException>(() =>
            assignment.ResolveOperand(7, write: false, assignmentBlocked: true,
                protectionBlocked: false, supervisor: false));
    }
}
