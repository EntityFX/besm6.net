namespace Besm6.Jit.Contracts;

/// <summary>
/// Optional hook-side callback for hardware timing adapters. The generated
/// block invokes it after each successfully completed instruction.
/// </summary>
public interface IHardwareJitMemory : IJitMemory
{
    Action HardwareInstructionCompleted { get; }
    /// <summary>Supervisor Vtm/Utm register 00 address-control update.</summary>
    void ApplySupervisorAddressControls(uint address);
    /// <summary>Supervisor M17/PSW control update through modifier register 17.</summary>
    void ApplySupervisorStatus(uint value);
    /// <summary>Reads a JIT-safe supervisor special modifier (23, 26, 27).</summary>
    bool TryReadSupervisorModifier(int register, out uint value);
    /// <summary>Writes a JIT-safe supervisor special modifier (23, 26, 27).</summary>
    bool TryWriteSupervisorModifier(int register, uint value);
}
