using System.Security.Cryptography;
using System.Text.Json;
using Besm6.Architecture.Isa;
using Besm6.Architecture.Machine;
using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Architecture.State;
using Besm6.Architecture.Supervisor;
using Besm6.Jit;
using Besm6.Jit.Integration;
using Besm6.Processor.Memory;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;
using Besm6.Runtime.Modeling;
using Besm6.Runtime.Timing;
using Besm6.Runtime.Timing.Calendar;
using Besm6.Runtime.Timing.Devices;
using Besm6.Runtime.Timing.Memory;

namespace Besm6.Tests;

[TestClass]
[TestCategory("HardwareTiming")]
public sealed class HardwareJitIntegrationTests
{
    private static readonly JitCacheOptions FastOptions = new()
    {
        CompileThreshold = 1,
        MaxBlockInstructions = 16,
    };

    private static readonly MramPortConfiguration MemoryTiming = new(new(2000), new(900), new(1500),
        MramReadSampling.AtCycleStart, MramArbitration.FifoPerBank);

    private static HardwareMachineConfiguration Configuration(ulong control = 300)
    {
        var opcodes = Enum.GetValues<Opcode>()
            .Concat(Enumerable.Range(0x28, 24).Select(value => (Opcode)value))
            .Concat(new[] { (Opcode)0x80, (Opcode)0x88 })
            .Distinct();
        var controls = opcodes.ToDictionary(opcode => opcode, _ => new HardwareDuration(control));
        var arithmetic = Enum.GetValues<Opcode>().ToDictionary(opcode => opcode, _ => new HardwareDuration(1200));
        var devices = new SupervisorIoHardwareTiming(
            new(20_000), new(700), new(900), new(100), new(50), new(500), new(30), new(0));
        return new HardwareMachineConfiguration(MemoryTiming, new(100), new(100), controls, devices, arithmetic);
    }

    private static MachineCore CreateMachine(string code, ulong control = 300)
    {
        var machine = new MachineCore(ProcessorProfile.Supervisor);
        var supervisor = machine.Cpu.Supervisor!;
        supervisor.Status = new((ControlUnitFlags)0x403);
        machine.MappedMemory!.PhysicalMemory.WriteRaw(8,
            MemoryWord50.Form(new(Assembler.Legacy.Assembler.Asm(code)), false, false));
        for (uint address = 16; address < 48; address++)
            machine.MappedMemory.PhysicalMemory.WriteRaw(address,
                MemoryWord50.Form(Word48.FromDouble(0.75), true, true));
        machine.Cpu.StartAt(8);
        machine.Cpu.SetA(Word48.FromDouble(1.25).Value);
        machine.Cpu.SetY(0x12345);
        machine.Cpu.SetM(15, 24);
        machine.UseHardwareExecution(Configuration(control));
        return machine;
    }

    private static string Snapshot(MachineCore machine)
    {
        var mapped = machine.MappedMemory!;
        return JsonSerializer.Serialize(new
        {
            State = new ProcessorSnapshot(machine.Cpu.State),
            Supervisor = machine.Cpu.Supervisor!.Snapshot(),
            Cpu = machine.Cpu.A.Value + ":" + machine.Cpu.Y.Value + ":" + machine.Cpu.R + ":" +
                machine.Cpu.C + ":" + machine.Cpu.CActive,
            Time = machine.HardwareTimeline.Now.Nanoseconds,
            Model = machine.HardwareModel.CompletedInstructions,
            Clock = machine.Clock.Tick,
            Physical = HashPhysical(mapped.PhysicalMemory),
            Operands = mapped.GetOperandSnapshot(),
            Instructions = mapped.GetInstructionSnapshot(),
            PendingWrites = mapped.PendingWriteCount,
            LastFault = mapped.LastFault,
            Io = $"{machine.SupervisorIo!.ExternalInterrupts:X}:{machine.SupervisorIo.PendingPeripheralInterrupt}:" +
                $"{machine.SupervisorIo.CompletedTransfers}:{machine.SupervisorIo.CompletedDrumTransfers}",
        });
    }

    private static string HashPhysical(PhysicalMemory memory)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> bytes = stackalloc byte[8];
        for (uint address = 0; address < memory.CapacityWords; address++)
        {
            BitConverter.TryWriteBytes(bytes, memory.ReadRaw(address).RawValue);
            hash.AppendData(bytes);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    [TestMethod]
    [DataRow("xta 20")]
    [DataRow("atx 20")]
    [DataRow("stx 20")]
    [DataRow("xts 20")]
    [DataRow("arx 20")]
    [DataRow("acx 20")]
    [DataRow("anx 20")]
    [DataRow("asx 20")]
    [DataRow("xtr 20")]
    [DataRow("wtc 20")]
    [DataRow("a+x 20")]
    [DataRow("a-x 20")]
    [DataRow("x-a 20")]
    [DataRow("amx 20")]
    [DataRow("aax 20")]
    [DataRow("aex 20")]
    [DataRow("aox 20")]
    [DataRow("avx 20")]
    [DataRow("a/x 20")]
    [DataRow("a*x 20")]
    [DataRow("apx 20")]
    [DataRow("aux 20")]
    [DataRow("e+x 20")]
    [DataRow("e-x 20")]
    [DataRow("e+n 100")]
    [DataRow("e-n 100")]
    [DataRow("ntr 3")]
    [DataRow("asn 100")]
    [DataRow("rte 77")]
    [DataRow("yta")]
    [DataRow("utc 1")]
    [DataRow("vtm 2(7)")]
    [DataRow("utm 2(7)")]
    [DataRow("uza 20")]
    [DataRow("u1a 20")]
    [DataRow("uj 20")]
    [DataRow("vjm 20(7)")]
    [DataRow("vzm 20(7)")]
    [DataRow("v1m 20(7)")]
    [DataRow("vlm 20(7)")]
    public void HardwareJitSingleInstructionMatchesReferenceTimelineAndState(string code)
    {
        var expected = CreateMachine(code + ", stop");
        var actual = CreateMachine(code + ", stop");
        using var hook = JitProcessorHook.Attach(actual.Cpu, FastOptions);

        var referenceResult = expected.RunInstructions(1, ExecutionSpeed.Max, true);
        var jitResult = actual.RunInstructions(1, ExecutionSpeed.Max, true);

        Assert.AreEqual(referenceResult.Outcome.Instructions, jitResult.Outcome.Instructions, code);
        Assert.AreEqual(Snapshot(expected), Snapshot(actual), code);
        Assert.IsTrue(hook.Stats.HookCalls > 0, code + " hook not consulted");
        Assert.IsTrue(hook.Stats.JitInstructionsExecuted > 0, code + " did not execute JIT instruction");
        Assert.AreEqual(1L, jitResult.Outcome.Instructions, code);
    }

    [TestMethod]
    [DataRow("ati 2(1)")]
    [DataRow("ita 2(1)")]
    [DataRow("mtj 2(1)")]
    [DataRow("j+m 2(1)")]
    [DataRow("sti 2(1)")]
    [DataRow("sti 15(1)")]
    [DataRow("sti 21")]
    [DataRow("its 2(1)")]
    [DataRow("its 33")]
    [DataRow("ati 20")]
    [DataRow("ati 21")]
    [DataRow("ati 27")]
    [DataRow("ita 27")]
    [DataRow("mtj 27(1)")]
    [DataRow("j+m 27(1)")]
    [DataRow("vtm 0(0)")]
    [DataRow("utm 0(0)")]
    public void HardwareJitSupervisorPrivilegedInstructionMatchesReference(string code)
    {
        var expected = CreateMachine(code + ", stop");
        var actual = CreateMachine(code + ", stop");
        expected.Cpu.Supervisor!.Mode = SupervisorMode.Extracode;
        actual.Cpu.Supervisor!.Mode = SupervisorMode.Extracode;
        using var hook = JitProcessorHook.Attach(actual.Cpu, FastOptions);

        var referenceResult = expected.RunInstructions(1, ExecutionSpeed.Max, true);
        var jitResult = actual.RunInstructions(1, ExecutionSpeed.Max, true);

        Assert.AreEqual(referenceResult.Outcome.Instructions, jitResult.Outcome.Instructions, code);
        Assert.AreEqual(Snapshot(expected), Snapshot(actual), code);
        Assert.IsTrue(hook.Stats.HookCalls > 0, code + " hook not consulted");
        Assert.IsTrue(hook.Stats.JitInstructionsExecuted > 0, code + " did not execute JIT instruction");
        Assert.AreEqual(1L, jitResult.Outcome.Instructions, code);
    }

    [TestMethod]
    [DataRow("ati 34")]
    [DataRow("ita 21")]
    [DataRow("sti 35")]
    public void HardwareJitUnsupportedPrivilegedTargetFallsBackAndMatchesReference(string code)
    {
        var expected = CreateMachine(code + ", stop");
        var actual = CreateMachine(code + ", stop");
        expected.Cpu.Supervisor!.Mode = SupervisorMode.Extracode;
        actual.Cpu.Supervisor!.Mode = SupervisorMode.Extracode;
        using var hook = JitProcessorHook.Attach(actual.Cpu, FastOptions);

        var referenceResult = expected.RunInstructions(1, ExecutionSpeed.Max, true);
        var jitResult = actual.RunInstructions(1, ExecutionSpeed.Max, true);

        Assert.AreEqual(referenceResult.Outcome.Instructions, jitResult.Outcome.Instructions, code);
        Assert.AreEqual(Snapshot(expected), Snapshot(actual), code);
        Assert.IsTrue(hook.Stats.HookCalls > 0, code + " hook not consulted");
    }

    [TestMethod]
    public void HardwareJitPrivilegedSpecialPrefixRollsBackOnUnsupportedTarget()
    {
        var expected = CreateMachine("ati 27, ati 34, stop");
        var actual = CreateMachine("ati 27, ati 34, stop");
        expected.Cpu.Supervisor!.Mode = SupervisorMode.Extracode;
        actual.Cpu.Supervisor!.Mode = SupervisorMode.Extracode;
        using var hook = JitProcessorHook.Attach(actual.Cpu, FastOptions);

        var referenceResult = expected.RunInstructions(2, ExecutionSpeed.Max, true);
        var jitResult = actual.RunInstructions(2, ExecutionSpeed.Max, true);

        Assert.AreEqual(referenceResult.Outcome.Instructions, jitResult.Outcome.Instructions);
        Assert.AreEqual(Snapshot(expected), Snapshot(actual));
        Assert.IsTrue(hook.Stats.HookCalls > 0);
    }

    [TestMethod]
    public void HardwareJitDecodedFallbackPlanMatchesCompiledAndReference()
    {
        static DecodedInstruction D(Opcode opcode, int register, int address) =>
            new((byte)register, opcode, (ushort)address,
                (uint)opcode >= 0x80 ? InstructionFormat.Long : InstructionFormat.Short);
        static Word48 Pair(DecodedInstruction left, DecodedInstruction right) =>
            new(InstructionCodec.EncodeWord(left, right));
        static MachineCore Create()
        {
            var machine = CreateMachine("stop, stop");
            machine.MappedMemory!.PhysicalMemory.WriteRaw(8,
                MemoryWord50.Form(Pair(D(Opcode.Xta, 0, 20), D(Opcode.APlusX, 0, 21)), false, false));
            machine.MappedMemory.PhysicalMemory.WriteRaw(9,
                MemoryWord50.Form(Pair(D(Opcode.Atx, 0, 22), D(Opcode.APlusX, 0, 20)), false, false));
            machine.MappedMemory.PhysicalMemory.WriteRaw(10,
                MemoryWord50.Form(Pair(D(Opcode.EPlusN, 0, 100), D(Opcode.Uj, 0, 8)), false, false));
            return machine;
        }

        const long limit = 200;
        var reference = Create();
        var decoded = Create();
        using var decodedHook = JitProcessorHook.Attach(decoded.Cpu,
            new JitCacheOptions { CompileThreshold = 10_000, MaxBlockInstructions = 16 });
        var referenceResult = reference.RunInstructions(limit, ExecutionSpeed.Max, true);
        var decodedResult = decoded.RunInstructions(limit, ExecutionSpeed.Max, true);
        Assert.AreEqual(referenceResult.Outcome.Instructions, decodedResult.Outcome.Instructions);
        Assert.AreEqual(Snapshot(reference), Snapshot(decoded));
        Assert.IsTrue(decodedHook.Stats.FallbackInstructionsExecuted > 0);
        Assert.AreEqual(0L, decodedHook.Stats.JitInstructionsExecuted);

        var warmed = Create();
        using var warmedHook = JitProcessorHook.Attach(warmed.Cpu,
            new JitCacheOptions { CompileThreshold = 4, MaxBlockInstructions = 16 });
        var warmedResult = warmed.RunInstructions(limit, ExecutionSpeed.Max, true);
        Assert.AreEqual(referenceResult.Outcome.Instructions, warmedResult.Outcome.Instructions);
        Assert.AreEqual(Snapshot(reference), Snapshot(warmed));
        Assert.IsTrue(warmedHook.Stats.JitInstructionsExecuted > 0);
        Assert.IsTrue(warmedHook.Stats.FallbackInstructionsExecuted > 0);
    }

    [TestMethod]
    public void HardwareJitVtmZeroUnblocksPendingExternalInterruptAtNextFetch()
    {
        static MachineCore Create()
        {
            var machine = new MachineCore(ProcessorProfile.Supervisor);
            machine.Cpu.Supervisor!.Status = new((ControlUnitFlags)0x403);
            machine.MappedMemory!.PhysicalMemory.WriteRaw(8, MemoryWord50.Form(
                new(Assembler.Legacy.Assembler.Asm("vtm 0, stop")), false, false));
            machine.MappedMemory.PhysicalMemory.WriteRaw(0x141, MemoryWord50.Form(
                new(Assembler.Legacy.Assembler.Asm("vtm 11(2), stop")), false, false));
            machine.Cpu.StartAt(8);
            machine.UseHardwareExecution(Configuration());
            machine.SupervisorIo!.WriteRegister(30, new Word48(SupervisorIoController.TimerInterrupt));
            machine.SupervisorIo.RaiseInterrupts(SupervisorIoController.TimerInterrupt);
            return machine;
        }

        var expected = Create();
        var actual = Create();
        using var hook = JitProcessorHook.Attach(actual.Cpu, FastOptions);
        var referenceResult = expected.RunInstructions(100, ExecutionSpeed.Max, true);
        var jitResult = actual.RunInstructions(100, ExecutionSpeed.Max, true);

        Assert.AreEqual(referenceResult.Outcome.Stopped, jitResult.Outcome.Stopped);
        Assert.AreEqual(referenceResult.Outcome.Instructions, jitResult.Outcome.Instructions);
        Assert.AreEqual(Snapshot(expected), Snapshot(actual));
        Assert.IsTrue(hook.Stats.JitInstructionsExecuted > 0);
    }

    [TestMethod]
    public void HardwareJitMultiInstructionLoopMatchesReferenceTimelineAndState()
    {
        static DecodedInstruction D(Opcode opcode, int register, int address) =>
            new((byte)register, opcode, (ushort)address,
                (uint)opcode >= 0x80 ? InstructionFormat.Long : InstructionFormat.Short);
        static Word48 Pair(DecodedInstruction left, DecodedInstruction right) =>
            new(InstructionCodec.EncodeWord(left, right));
        static MachineCore Create()
        {
            var machine = CreateMachine("stop, stop");
            machine.MappedMemory!.PhysicalMemory.WriteRaw(8,
                MemoryWord50.Form(Pair(D(Opcode.Xta, 0, 20), D(Opcode.APlusX, 0, 21)), false, false));
            machine.MappedMemory.PhysicalMemory.WriteRaw(9,
                MemoryWord50.Form(Pair(D(Opcode.Atx, 0, 22), D(Opcode.APlusX, 0, 20)), false, false));
            machine.MappedMemory.PhysicalMemory.WriteRaw(10,
                MemoryWord50.Form(Pair(D(Opcode.EPlusN, 0, 100), D(Opcode.Uj, 0, 8)), false, false));
            return machine;
        }

        var expected = Create();
        var actual = Create();
        using var hook = JitProcessorHook.Attach(actual.Cpu, FastOptions);
        const long limit = 48;
        var referenceResult = expected.RunInstructions(limit, ExecutionSpeed.Max, true);
        var jitResult = actual.RunInstructions(limit, ExecutionSpeed.Max, true);

        Assert.AreEqual(referenceResult.Outcome.Instructions, jitResult.Outcome.Instructions);
        Assert.AreEqual(limit, jitResult.Outcome.Instructions);
        Assert.AreEqual(Snapshot(expected), Snapshot(actual));
        Assert.IsTrue(hook.Stats.JitBlocksExecuted > 0);
        Assert.AreEqual(limit, hook.Stats.JitInstructionsExecuted);
    }

    [TestMethod]
    public void HardwareJitRespectsExternalCalendarEventBoundary()
    {
        static DecodedInstruction D(Opcode opcode, int register, int address) =>
            new((byte)register, opcode, (ushort)address,
                (uint)opcode >= 0x80 ? InstructionFormat.Long : InstructionFormat.Short);
        static Word48 Pair(DecodedInstruction left, DecodedInstruction right) =>
            new(InstructionCodec.EncodeWord(left, right));
        static MachineCore Create()
        {
            var machine = CreateMachine("stop, stop");
            machine.MappedMemory!.PhysicalMemory.WriteRaw(8,
                MemoryWord50.Form(Pair(D(Opcode.Xta, 0, 20), D(Opcode.APlusX, 0, 21)), false, false));
            machine.MappedMemory.PhysicalMemory.WriteRaw(9,
                MemoryWord50.Form(Pair(D(Opcode.Atx, 0, 22), D(Opcode.Uj, 0, 8)), false, false));
            machine.HardwareTimeline.ScheduleAt(new HardwareInstant(4_000),
                static () => { });
            machine.SupervisorIo!.WriteRegister(30, new Word48(SupervisorIoController.TimerInterrupt));
            return machine;
        }

        var expected = Create();
        var actual = Create();
        using var hook = JitProcessorHook.Attach(actual.Cpu, FastOptions);
        var referenceResult = expected.RunInstructions(40, ExecutionSpeed.Max, true);
        var jitResult = actual.RunInstructions(40, ExecutionSpeed.Max, true);

        Assert.AreEqual(referenceResult.Outcome.Instructions, jitResult.Outcome.Instructions);
        Assert.AreEqual(Snapshot(expected), Snapshot(actual));
        Assert.IsTrue(hook.Stats.JitInstructionsExecuted > 0);
    }

    [TestMethod]
    public void HardwareJitTimerInterruptAndVectorEntryMatchReference()
    {
        static DecodedInstruction D(Opcode opcode, int register, int address) =>
            new((byte)register, opcode, (ushort)address,
                (uint)opcode >= 0x80 ? InstructionFormat.Long : InstructionFormat.Short);
        static Word48 Pair(DecodedInstruction left, DecodedInstruction right) =>
            new(InstructionCodec.EncodeWord(left, right));
        static MachineCore Create()
        {
            var machine = new MachineCore(ProcessorProfile.Supervisor);
            machine.Cpu.Supervisor!.Status = new((ControlUnitFlags)0x003);
            machine.MappedMemory!.PhysicalMemory.WriteRaw(8, MemoryWord50.Form(
                Pair(D(Opcode.Vtm, 1, 7), D(Opcode.Vtm, 1, 3)), false, false));
            machine.MappedMemory.PhysicalMemory.WriteRaw(9, MemoryWord50.Form(
                Pair(D(Opcode.Uj, 0, 8), D(Opcode.Stop, 0, 0)), false, false));
            machine.MappedMemory.PhysicalMemory.WriteRaw(0x141, MemoryWord50.Form(
                new(Assembler.Legacy.Assembler.Asm("vtm 11(2), stop")), false, false));
            machine.Cpu.StartAt(8);
            machine.UseHardwareExecution(Configuration());
            machine.SupervisorIo!.WriteRegister(30, new Word48(SupervisorIoController.TimerInterrupt));
            machine.HardwareTimeline.ScheduleAt(new HardwareInstant(20_000),
                () => machine.SupervisorIo.RaiseInterrupts(SupervisorIoController.TimerInterrupt));
            return machine;
        }

        var expected = Create();
        var actual = Create();
        using var hook = JitProcessorHook.Attach(actual.Cpu, FastOptions);
        var referenceResult = expected.RunInstructions(100, ExecutionSpeed.Max, true);
        var jitResult = actual.RunInstructions(100, ExecutionSpeed.Max, true);

        Assert.AreEqual(referenceResult.Outcome.Stopped, jitResult.Outcome.Stopped);
        Assert.AreEqual(referenceResult.Outcome.Instructions, jitResult.Outcome.Instructions);
        Assert.AreEqual(Snapshot(expected), Snapshot(actual));
        Assert.IsTrue(hook.Stats.JitInstructionsExecuted > 0);
        Assert.AreEqual(9U, actual.Cpu.GetM(2));
    }

    [TestMethod]
    public void HardwareJitMemoryControlFaultFallsBackAndMatchesReference()
    {
        static MachineCore Create()
        {
            var machine = CreateMachine("xta 20, stop");
            machine.MappedMemory!.PhysicalMemory.WriteRaw(20, new MemoryWord50(0));
            return machine;
        }

        var expected = Create();
        var actual = Create();
        using var hook = JitProcessorHook.Attach(actual.Cpu, FastOptions);
        var referenceResult = expected.RunInstructions(1, ExecutionSpeed.Max, true);
        var jitResult = actual.RunInstructions(1, ExecutionSpeed.Max, true);

        Assert.AreEqual(referenceResult.Outcome.Instructions, jitResult.Outcome.Instructions);
        Assert.AreEqual(Snapshot(expected), Snapshot(actual));
        Assert.IsTrue(hook.Stats.HookCalls > 0);
    }
}
