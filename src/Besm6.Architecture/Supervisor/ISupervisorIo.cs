using Besm6.Architecture.Numerics;

namespace Besm6.Architecture.Supervisor;

/// <summary>Guest supervisor register and peripheral exchanges.</summary>
public interface ISupervisorIo
{
    Word48 ReadRegister(uint register);
    void WriteRegister(uint register, Word48 value);
    Word48 ReadDevice(uint address);
    void WriteDevice(uint address, Word48 value);
    ulong PendingExternalInterrupts { get; }
    /// <summary>PRP request pending against its mask; a separate external source.</summary>
    bool PendingPeripheralInterrupt { get; }
    /// <summary>Latch GRP_SLAVE when the CPU accepts the external interrupt.</summary>
    void LatchPeripheralInterrupt();
    /// <summary>reference cpu ext32: when true, opcode 032 is routed as EXT (033).</summary>
    bool Ext32Enabled => true;
    /// <summary>Opcode 032 read (KADOPAM/DKS) when Ext32Enabled is false; returns the accumulator result.</summary>
    Word48 ReadKadopam(uint address) => new(0);
    /// <summary>Opcode 032 write (KADOPAM/DKS) when Ext32Enabled is false.</summary>
    void WriteKadopam(uint address, Word48 value) { }
}
