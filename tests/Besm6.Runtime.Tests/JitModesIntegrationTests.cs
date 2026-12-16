using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Besm6.Architecture.Isa;
using Besm6.Architecture.Machine;
using Besm6.Architecture.Memory;
using Besm6.Architecture.Numerics;
using Besm6.Architecture.State;
using Besm6.Architecture.Supervisor;
using Besm6.Jit;
using Besm6.Jit.Integration;
using Besm6.Processor.Cpu;
using Besm6.Processor.Memory;
using Besm6.Runtime.Configuration;
using Besm6.Runtime.Execution;
using Besm6.Runtime.Loading;
using Besm6.Runtime.Machine;
using Besm6.Runtime.Timing;
using Besm6.Runtime.Timing.Calendar;

namespace Besm6.Tests;

[TestClass]
public sealed class JitModesIntegrationTests
{
    private static readonly JitCacheOptions FastOptions = new()
    {
        CompileThreshold = 1,
        MaxBlockInstructions = 16,
    };

    private static DecodedInstruction D(Opcode opcode, int register, int address) =>
        new((byte)register, opcode, (ushort)address,
            (uint)opcode >= 0x80 ? InstructionFormat.Long : InstructionFormat.Short);

    private static Word48 Pair(DecodedInstruction left, DecodedInstruction right) =>
        new(InstructionCodec.EncodeWord(left, right));

    private static Word48[] LoopProgram() =>
    [
        Pair(D(Opcode.Xta, 0, 20), D(Opcode.Atx, 0, 21)),
        Pair(D(Opcode.APlusX, 0, 21), D(Opcode.Uj, 0, 8)),
    ];

    private static void LoadLoop(MachineCore machine, uint hostCodeBase, uint hostDataBase, uint cpuStart)
    {
        Word48[] program = LoopProgram();
        for (int i = 0; i < program.Length; i++)
            machine.Memory.Write(hostCodeBase + (uint)i, program[i]);
        machine.Memory.Write(hostDataBase, Word48.FromDouble(1.25));
        machine.Memory.Write(hostDataBase + 1, Word48.Zero);
        machine.Cpu.SetM(15, 100);
        machine.Cpu.StartAt(cpuStart);
    }

    private static string Snapshot(MachineCore machine)
    {
        var sb = new StringBuilder();
        void Add(string name, object? value) => sb.Append(name).Append('=').Append(value).Append(';');
        Add("K", machine.Cpu.K);
        Add("H", machine.Cpu.RightInstruction);
        Add("A", machine.Cpu.A.Value);
        Add("Y", machine.Cpu.Y.Value);
        Add("R", machine.Cpu.R);
        Add("C", machine.Cpu.C);
        Add("CA", machine.Cpu.CActive);
        Add("EA", machine.Cpu.EffectiveAddress);
        Add("IC", machine.Cpu.InterceptCount);
        Add("IA", machine.Cpu.InterceptAddr);
        Add("LSC", machine.Cpu.LastStepCompleted);
        Add("M", string.Join(",", Enumerable.Range(0, 16).Select(machine.Cpu.GetM)));
        Add("SC", machine.Cpu.MutableState.StackCorrection);
        Add("RAW", machine.Cpu.MutableState.RawInstruction);
        Add("tick", machine.Clock.Tick);
        Add("next", (machine.Scheduler as EventScheduler)?.NextEventTick);
        Add("hw", machine.HardwareTimeline.Now.Nanoseconds);
        if (machine.Cpu.Supervisor is { } supervisor)
        {
            Add("S", JsonSerializer.Serialize(new
            {
                Snapshot = supervisor.Snapshot(),
                supervisor.Mode,
                supervisor.Status,
                supervisor.InternalInterrupts,
                supervisor.SavedFlags,
                supervisor.ArithmeticStopBlocked,
                supervisor.PanelStopEnabled,
            }));
        }
        if (machine.SupervisorIo is { } io)
        {
            Add("IO", $"{io.ExternalInterrupts:X}:{io.ExternalInterruptMask:X}:{io.PendingPeripheralInterrupt}:" +
                $"{io.CompletedTransfers}:{io.CompletedDrumTransfers}:{io.IsSerialIdle}");
        }
        if (machine.MappedMemory is { } mapped)
        {
            Add("MPH", HashPhysical(mapped.PhysicalMemory));
            Add("MOP", JsonSerializer.Serialize(mapped.GetOperandSnapshot()));
            Add("MIN", JsonSerializer.Serialize(mapped.GetInstructionSnapshot()));
            Add("MPW", mapped.PendingWriteCount);
            Add("MF", mapped.LastFault);
            Add("MODE", $"{mapped.Supervisor}:{mapped.AssignmentBlocked}:{mapped.ProtectionBlocked}:" +
                $"{mapped.InvertLeftStoreControl}:{mapped.InvertRightStoreControl}");
        }
        if (machine.BufferedMemory is { } buffered)
        {
            Add("BPH", HashPhysical(buffered.PhysicalMemory));
            Add("BOP", JsonSerializer.Serialize(buffered.Buffers.GetOperandSnapshot()));
            Add("BIN", JsonSerializer.Serialize(buffered.Buffers.GetInstructionSnapshot()));
            Add("BPW", buffered.Buffers.PendingWriteCount);
        }
        if (machine.MemoryModel == MemoryModel.Dubna && machine.MappedMemory is null)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> bytes = stackalloc byte[8];
            for (uint address = 0; address < ArchitectureConstants.WordCount; address++)
            {
                BitConverter.TryWriteBytes(bytes, machine.Memory.Read(address).Value);
                hash.AppendData(bytes);
            }
            Add("CPH", Convert.ToHexString(hash.GetHashAndReset()));
        }
        return sb.ToString();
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

    private static MachineCore CreateMappedMath()
    {
        var machine = new MachineCore(MemoryModel.Mapped);
        var memory = machine.MappedMemory!;
        memory.Supervisor = memory.AssignmentBlocked = memory.ProtectionBlocked = false;
        memory.Assignment.SetPhysicalPage(0, 8);
        return machine;
    }

    private static void PrepareSupervisorLoop(MachineCore machine, uint physicalPage = 1)
    {
        var supervisor = machine.Cpu.Supervisor!;
        supervisor.Status = new ControlUnitStatus(ControlUnitFlags.None);
        supervisor.Mode = SupervisorMode.Mathematical;
        machine.MappedMemory!.Assignment.SetPhysicalPage(0, physicalPage);
        uint physicalBase = physicalPage * PageAssignment.PageSize;
        LoadLoop(machine, physicalBase + 8, physicalBase + 20, 8);
    }

    [TestMethod]
    [DataRow(ExecutionSpeed.Original)]
    [DataRow(ExecutionSpeed.Max)]
    [DataRow(ExecutionSpeed.Virtual)]
    public void HostedDubnaJitMatchesInterpreterAcrossSpeeds(ExecutionSpeed speed)
    {
        static MachineCore Create()
        {
            var machine = new MachineCore();
            LoadLoop(machine, 8, 20, 8);
            return machine;
        }

        MachineCore reference = Create();
        MachineCore jitMachine = Create();
        using JitProcessorHook hook = JitProcessorHook.Attach(jitMachine.Cpu, FastOptions);
        MachineExecutionResult expected = reference.RunInstructions(20, speed, true);
        MachineExecutionResult actual = jitMachine.RunInstructions(20, speed, true);

        Assert.AreEqual(expected.Outcome.Instructions, actual.Outcome.Instructions);
        Assert.AreEqual(expected.Statistics!.ModelCycles, actual.Statistics!.ModelCycles);
        Assert.AreEqual(Snapshot(reference), Snapshot(jitMachine));
        Assert.IsTrue(hook.Stats.JitInstructionsExecuted > 0);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void BufferedMemoryJitMatchesInterpreter(bool hosted)
    {
        MachineCore Create()
        {
            if (hosted)
                return MachineFactory.CreateMachine(new Config { BufferedMemory = true });
            return new MachineCore(MemoryModel.Buffered);
        }

        MachineCore reference = Create();
        MachineCore jitMachine = Create();
        LoadLoop(reference, 8, 20, 8);
        LoadLoop(jitMachine, 8, 20, 8);
        using JitProcessorHook hook = JitProcessorHook.Attach(jitMachine.Cpu, FastOptions);

        var referenceLoader = new DubnaLoader(reference) { InstructionLimit = 20 };
        var jitLoader = new DubnaLoader(jitMachine) { InstructionLimit = 20 };
        var expected = referenceLoader.RunLoaded();
        var actual = jitLoader.RunLoaded();

        Assert.AreEqual(expected.Instructions, actual.Instructions);
        Assert.AreEqual(expected.ErrorMessage, actual.ErrorMessage);
        Assert.AreEqual(expected.Stopped, actual.Stopped);
        Assert.AreEqual(Snapshot(reference), Snapshot(jitMachine));
        Assert.IsTrue(hook.Stats.JitInstructionsExecuted > 0);
        Assert.IsTrue(hook.Stats.JitBlocksExecuted > 0);
    }

    [TestMethod]
    public void MappedMathematicalJitMatchesInterpreterAcrossRemapEvent()
    {
        static MachineCore Create()
        {
            var machine = CreateMappedMath();
            var memory = machine.MappedMemory!;
            memory.Assignment.SetPhysicalPage(1, 9);
            // Program at mathematical 8, data at mathematical 1024 (page 1).
            machine.Memory.Write(8 * PageAssignment.PageSize + 8,
                Pair(D(Opcode.Xta, 0, 1024), D(Opcode.Atx, 0, 1025)));
            machine.Memory.Write(8 * PageAssignment.PageSize + 9,
                Pair(D(Opcode.Xta, 0, 1025), D(Opcode.Stop, 0, 0)));
            machine.Memory.Write(9 * PageAssignment.PageSize + 0, Word48.FromDouble(123.5));
            machine.Memory.Write(9 * PageAssignment.PageSize + 1, Word48.Zero);
            machine.Cpu.StartAt(8);
            machine.Scheduler.Schedule(2, () =>
            {
                memory.SetPhysicalPage(1, 10);
                machine.Memory.Write(10 * PageAssignment.PageSize + 1, Word48.FromDouble(456.25));
            });
            return machine;
        }

        MachineCore reference = Create();
        MachineCore jitMachine = Create();
        using JitProcessorHook hook = JitProcessorHook.Attach(jitMachine.Cpu, FastOptions);
        MachineExecutionResult expected = reference.RunInstructions(10, ExecutionSpeed.Max, true);
        MachineExecutionResult actual = jitMachine.RunInstructions(10, ExecutionSpeed.Max, true);

        Assert.AreEqual(expected.Outcome.Stopped, actual.Outcome.Stopped);
        Assert.AreEqual(expected.Outcome.Instructions, actual.Outcome.Instructions);
        Assert.AreEqual(expected.Statistics!.ModelCycles, actual.Statistics!.ModelCycles);
        Assert.AreEqual(Snapshot(reference), Snapshot(jitMachine));
        Assert.AreEqual(456.25, jitMachine.Cpu.A.ToDouble(), 1e-12);
        Assert.IsTrue(hook.Stats.JitInstructionsExecuted > 0);
    }

    [TestMethod]
    public void HostedBufferedJitPreservesSelfModificationAndPendingBrz()
    {
        static MachineCore Create()
        {
            var machine = MachineFactory.CreateMachine(new Config { BufferedMemory = true });
            Word48 replacement = Pair(D(Opcode.Vtm, 2, 7), D(Opcode.Stop, 0, 0));
            machine.Memory.Write(8, Pair(D(Opcode.Xta, 0, 20), D(Opcode.Atx, 0, 9)));
            machine.Memory.Write(9, Pair(D(Opcode.Vtm, 2, 1), D(Opcode.Stop, 0, 0)));
            machine.Memory.Write(20, replacement);
            machine.Cpu.StartAt(8);
            return machine;
        }

        MachineCore reference = Create();
        MachineCore jitMachine = Create();
        using JitProcessorHook hook = JitProcessorHook.Attach(jitMachine.Cpu, FastOptions);
        MachineExecutionResult expected = reference.RunInstructions(20, ExecutionSpeed.Max, true);
        MachineExecutionResult actual = jitMachine.RunInstructions(20, ExecutionSpeed.Max, true);

        Assert.IsTrue(actual.Outcome.Stopped);
        Assert.AreEqual(expected.Outcome.Instructions, actual.Outcome.Instructions);
        Assert.AreEqual(expected.Statistics!.ModelCycles, actual.Statistics!.ModelCycles);
        Assert.AreEqual(Snapshot(reference), Snapshot(jitMachine));
        Assert.AreEqual(7u, jitMachine.Cpu.GetM(2));
        Assert.IsTrue(hook.Stats.JitInstructionsExecuted > 0);
        Assert.IsTrue(hook.Stats.CodeModifiedExits > 0);
    }

    [TestMethod]
    public void HostedSupervisorJitHookFallsBackThroughBridgeAndMatchesInterpreter()
    {
        static MachineCore Create()
        {
            var machine = MachineCore.CreateHostedSupervisor();
            machine.LoadProgram(
            [
                Pair(D(Opcode.Ntr, 6, 0), D(Opcode.Xta, 0, 1010)),
                Pair(D(Opcode.Atx, 0, 1011), D(Opcode.Xta, 0, 1011)),
                Pair(D(Opcode.APlusX, 0, 1010), D(Opcode.Atx, 0, 1011)),
                Pair(D(Opcode.Stop, 0, 0), D(Opcode.Stop, 0, 0)),
            ], 512);
            machine.Memory.Write(520, Word48.FromDouble(3));
            return machine;
        }

        MachineCore reference = Create();
        MachineCore jitMachine = Create();
        using JitProcessorHook hook = JitProcessorHook.Attach(jitMachine.Cpu, FastOptions);
        var expectedLoader = new DubnaLoader(reference) { InstructionLimit = 100 };
        var actualLoader = new DubnaLoader(jitMachine) { InstructionLimit = 100 };
        LoadResult expected = expectedLoader.RunLoaded();
        LoadResult actual = actualLoader.RunLoaded();

        Assert.IsTrue(actual.Stopped);
        Assert.AreEqual(expected.Instructions, actual.Instructions);
        Assert.AreEqual(Snapshot(reference), Snapshot(jitMachine));
        Assert.IsTrue(hook.Stats.JitInstructionsExecuted > 0);
    }

    [TestMethod]
    public void HostedSupervisorJitPublishesGeneratedCommandAndMatchesInterpreter()
    {
        static MachineCore Create()
        {
            var machine = MachineCore.CreateHostedSupervisor();
            machine.LoadProgram(
            [
                new Word48(Assembler.Legacy.Assembler.Asm("xta 1010, atx 1002")),
                new Word48(Assembler.Legacy.Assembler.Asm("uj 1002, stop")),
                new Word48(Assembler.Legacy.Assembler.Asm("stop")),
            ], 512);
            machine.Memory.Write(520, new Word48(Assembler.Legacy.Assembler.Asm("vtm 7(1), stop")));
            return machine;
        }

        MachineCore reference = Create();
        MachineCore jitMachine = Create();
        using JitProcessorHook hook = JitProcessorHook.Attach(jitMachine.Cpu, FastOptions);
        var expectedLoader = new DubnaLoader(reference) { InstructionLimit = 100 };
        var actualLoader = new DubnaLoader(jitMachine) { InstructionLimit = 100 };
        LoadResult expected = expectedLoader.RunLoaded();
        LoadResult actual = actualLoader.RunLoaded();

        Assert.IsTrue(actual.Stopped);
        Assert.AreEqual(expected.Instructions, actual.Instructions);
        Assert.AreEqual(Snapshot(reference), Snapshot(jitMachine));
        Assert.AreEqual(7u, jitMachine.Cpu.GetM(1));
        Assert.IsTrue(hook.Stats.JitInstructionsExecuted > 0);
    }

    [TestMethod]
    public void MappedMathematicalJitControlFaultMatchesInterpreter()
    {
        static MachineCore Create()
        {
            var machine = CreateMappedMath();
            var memory = machine.MappedMemory!;
            machine.Memory.Write(8 * PageAssignment.PageSize + 8,
                Pair(D(Opcode.Xta, 0, 16), D(Opcode.Stop, 0, 0)));
            memory.PhysicalMemory.WriteRaw(8 * PageAssignment.PageSize + 16, new MemoryWord50(0));
            machine.Cpu.StartAt(8);
            return machine;
        }

        MachineCore reference = Create();
        MachineCore jitMachine = Create();
        using JitProcessorHook hook = JitProcessorHook.Attach(jitMachine.Cpu, FastOptions);
        Exception? expected = null, actual = null;
        try { reference.RunInstructions(10, ExecutionSpeed.Max, true); }
        catch (Exception exception) { expected = exception; }
        try { jitMachine.RunInstructions(10, ExecutionSpeed.Max, true); }
        catch (Exception exception) { actual = exception; }
        Assert.IsNotNull(expected);
        Assert.IsNotNull(actual);
        Assert.AreEqual(expected.GetType(), actual.GetType());
        Assert.AreEqual(expected.Message, actual.Message);
        Assert.AreEqual(Snapshot(reference), Snapshot(jitMachine));
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void MappedMathematicalJitWatchpointAbortMatchesBatchInterpreter(bool jit)
    {
        static MachineCore Create()
        {
            var machine = CreateMappedMath();
            machine.Memory.Write(8 * PageAssignment.PageSize + 8,
                Pair(D(Opcode.Xta, 0, 16), D(Opcode.Atx, 0, 17)));
            machine.Memory.Write(8 * PageAssignment.PageSize + 16, Word48.FromDouble(7.5));
            machine.Memory.Write(8 * PageAssignment.PageSize + 12,
                Pair(D(Opcode.Stop, 0, 0), D(Opcode.Stop, 0, 0)));
            machine.Cpu.MemoryWatchpointBatchingEnabled = true;
            machine.Cpu.ArmDebugWatch(8, false, 2, 16, 12);
            return machine;
        }

        MachineCore machine = Create();
        using JitProcessorHook? hook = jit ? JitProcessorHook.Attach(machine.Cpu, FastOptions) : null;
        long completed = 0;
        bool stopped = machine.ExecuteBlock(32, ref completed);
        string snapshot = Snapshot(machine);

        MachineCore reference = Create();
        long expectedCompleted = 0;
        bool expectedStopped = reference.ExecuteBlock(32, ref expectedCompleted);
        Assert.AreEqual(expectedStopped, stopped);
        Assert.AreEqual(expectedCompleted, completed);
        Assert.AreEqual(Snapshot(reference), snapshot);
        Assert.AreEqual(12u, machine.Cpu.K);
        if (jit)
            Assert.IsTrue(hook!.Stats.WatchAborts > 0);
    }

    [TestMethod]
    public void SupervisorMappedJitMatchesInterpreterLoopAndAccounting()
    {
        MachineCore reference = MachineCore.CreateNativeDubna128K();
        PrepareSupervisorLoop(reference);
        MachineCore jitMachine = MachineCore.CreateNativeDubna128K();
        PrepareSupervisorLoop(jitMachine);
        using JitProcessorHook hook = JitProcessorHook.Attach(jitMachine.Cpu, FastOptions);

        MachineExecutionResult expected = reference.RunInstructions(20, ExecutionSpeed.Max, true);
        MachineExecutionResult actual = jitMachine.RunInstructions(20, ExecutionSpeed.Max, true);

        Assert.AreEqual(expected.Outcome.Instructions, actual.Outcome.Instructions);
        Assert.AreEqual(20L, actual.Outcome.Instructions);
        Assert.AreEqual(expected.Statistics!.ModelCycles, actual.Statistics!.ModelCycles);
        Assert.AreEqual(Snapshot(reference), Snapshot(jitMachine));
        Assert.IsTrue(hook.Stats.JitInstructionsExecuted > 0);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void SupervisorMappedJitPreservesFailedStepPrefixAndAttemptAccounting(bool jit)
    {
        static MachineCore Create()
        {
            var machine = MachineCore.CreateNativeDubna128K();
            var supervisor = machine.Cpu.Supervisor!;
            supervisor.Status = new ControlUnitStatus(ControlUnitFlags.None);
            supervisor.Mode = SupervisorMode.Mathematical;
            var memory = machine.MappedMemory!;
            memory.Assignment.SetPhysicalPage(0, 1);
            // Left VTM succeeds, right A+X reads invalid operand control and faults.
            memory.PhysicalMemory.WriteRaw(1024 + 8, MemoryWord50.Form(
                Pair(D(Opcode.Vtm, 1, 99), D(Opcode.APlusX, 0, 20)), false, false));
            memory.PhysicalMemory.WriteRaw(1024 + 20, new MemoryWord50(0));
            machine.Cpu.StartAt(8);
            return machine;
        }

        MachineCore machine = Create();
        using JitProcessorHook? hook = jit
            ? JitProcessorHook.Attach(machine.Cpu, new JitCacheOptions { CompileThreshold = 1, MaxBlockInstructions = 2 })
            : null;
        MachineExecutionResult result = machine.RunInstructions(2, ExecutionSpeed.Max, true);
        string snapshot = Snapshot(machine);

        MachineCore reference = Create();
        MachineExecutionResult expected = reference.RunInstructions(2, ExecutionSpeed.Max, true);
        Assert.AreEqual(expected.Outcome.Instructions, result.Outcome.Instructions);
        Assert.AreEqual(1L, result.Outcome.Instructions);
        Assert.AreEqual(expected.Statistics!.ModelCycles, result.Statistics!.ModelCycles);
        Assert.AreEqual(Snapshot(reference), snapshot);
        Assert.AreEqual(0x140u, machine.Cpu.K);
        Assert.AreEqual(SupervisorMode.Interrupt, machine.Cpu.Supervisor!.Mode);
        if (jit)
        {
            Assert.IsTrue(hook!.Stats.JitInstructionsExecuted > 0);
        }
    }

    [TestMethod]
    public void SupervisorMappedJitPreservesArithmeticFaultInterruptEntry()
    {
        static MachineCore Create()
        {
            var machine = MachineCore.CreateNativeDubna128K();
            var supervisor = machine.Cpu.Supervisor!;
            supervisor.Status = new ControlUnitStatus(ControlUnitFlags.None);
            supervisor.Mode = SupervisorMode.Mathematical;
            var memory = machine.MappedMemory!;
            memory.Assignment.SetPhysicalPage(0, 1);
            memory.PhysicalMemory.WriteRaw(1024 + 8, MemoryWord50.Form(
                Pair(D(Opcode.ADivX, 0, 20), D(Opcode.Stop, 0, 0)), false, false));
            memory.PhysicalMemory.WriteRaw(1024 + 20,
                MemoryWord50.Form(Word48.Zero, false, false));
            memory.PhysicalMemory.WriteRaw(0x140, MemoryWord50.Form(
                Pair(D(Opcode.Stop, 0, 0), D(Opcode.Stop, 0, 0)), false, false));
            machine.Cpu.SetA(Word48.FromDouble(1.5).Value);
            machine.Cpu.StartAt(8);
            return machine;
        }

        MachineCore reference = Create();
        MachineCore jitMachine = Create();
        using JitProcessorHook hook = JitProcessorHook.Attach(jitMachine.Cpu, FastOptions);
        MachineExecutionResult expected = reference.RunInstructions(2, ExecutionSpeed.Max, true);
        MachineExecutionResult actual = jitMachine.RunInstructions(2, ExecutionSpeed.Max, true);

        Assert.AreEqual(expected.Outcome.Instructions, actual.Outcome.Instructions);
        Assert.AreEqual(expected.Statistics!.ModelCycles, actual.Statistics!.ModelCycles);
        Assert.AreEqual(Snapshot(reference), Snapshot(jitMachine));
        Assert.IsTrue((jitMachine.Cpu.Supervisor!.InternalInterrupts & (1UL << 22)) != 0);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void SupervisorMappedJitPreservesConsecutiveFaultDoubleInterrupt(bool jit)
    {
        static MachineCore Create()
        {
            var machine = new MachineCore(ProcessorProfile.Supervisor);
            machine.Cpu.Supervisor!.Status = new(ControlUnitFlags.None);
            machine.Cpu.Supervisor.Mode = SupervisorMode.Mathematical;
            machine.Cpu.StartAt(8);
            return machine;
        }

        MachineCore machine = Create();
        using JitProcessorHook? hook = jit ? JitProcessorHook.Attach(machine.Cpu, FastOptions) : null;
        MachineExecutionResult first = machine.RunInstructions(1, ExecutionSpeed.Max, true);
        Assert.AreEqual(0L, first.Outcome.Instructions);
        Assert.AreEqual(0UL, machine.Clock.Tick);
        Assert.AreEqual(0x140u, machine.Cpu.K);
        Exception? failure = null;
        try { machine.RunInstructions(1, ExecutionSpeed.Max, true); }
        catch (Exception exception) { failure = exception; }
        Assert.IsInstanceOfType(failure, typeof(ProcessorException));
        Assert.AreEqual("Double interrupt", failure!.Message);
        Assert.AreEqual(0UL, machine.Clock.Tick);
        Assert.AreEqual((1UL << 13) | (1UL << 14), machine.Cpu.Supervisor!.InternalInterrupts);
    }

    [TestMethod]
    public void SupervisorMappedJitPreservesExternalInterruptTiming()
    {
        static MachineCore Create()
        {
            var machine = MachineCore.CreateNativeDubna128K();
            var supervisor = machine.Cpu.Supervisor!;
            supervisor.Status = new(ControlUnitFlags.None);
            supervisor.Mode = SupervisorMode.Mathematical;
            var memory = machine.MappedMemory!;
            memory.Assignment.SetPhysicalPage(0, 1);
            memory.PhysicalMemory.WriteRaw(1024 + 8, MemoryWord50.Form(
                Pair(D(Opcode.Vtm, 1, 99), D(Opcode.Uj, 0, 8)), false, false));
            memory.PhysicalMemory.WriteRaw(0x141, MemoryWord50.Form(
                Pair(D(Opcode.Stop, 0, 0), D(Opcode.Stop, 0, 0)), false, false));
            machine.SupervisorIo!.WriteRegister(30, new Word48(SupervisorIoController.TimerInterrupt));
            machine.Cpu.StartAt(8);
            machine.Scheduler.Schedule(3,
                () => machine.SupervisorIo.RaiseInterrupts(SupervisorIoController.TimerInterrupt));
            return machine;
        }

        MachineCore reference = Create();
        MachineCore jitMachine = Create();
        using JitProcessorHook hook = JitProcessorHook.Attach(jitMachine.Cpu, FastOptions);
        MachineExecutionResult expected = reference.RunInstructions(50, ExecutionSpeed.Max, true);
        MachineExecutionResult actual = jitMachine.RunInstructions(50, ExecutionSpeed.Max, true);

        Assert.IsTrue(actual.Outcome.Stopped);
        Assert.AreEqual(expected.Outcome.Instructions, actual.Outcome.Instructions);
        Assert.AreEqual(5L, actual.Outcome.Instructions);
        Assert.AreEqual(expected.Statistics!.ModelCycles, actual.Statistics!.ModelCycles);
        Assert.AreEqual(Snapshot(reference), Snapshot(jitMachine));
        Assert.IsTrue(hook.Stats.JitInstructionsExecuted > 0);
        Assert.IsTrue(hook.Stats.FallbackInstructionsExecuted > 0);
    }

    [TestMethod]
    public void SupervisorMappedJitPreservesInstructionWatch()
    {
        static MachineCore Create()
        {
            var machine = MachineCore.CreateNativeDubna128K();
            var supervisor = machine.Cpu.Supervisor!;
            supervisor.Status = new(ControlUnitFlags.None);
            supervisor.Mode = SupervisorMode.Extracode;
            // Watch command fetches at mathematical/logical address 8.
            supervisor.WriteModifier(28, 8);
            supervisor.Mode = SupervisorMode.Mathematical;
            var memory = machine.MappedMemory!;
            memory.Assignment.SetPhysicalPage(0, 1);
            memory.PhysicalMemory.WriteRaw(1024 + 8, MemoryWord50.Form(
                Pair(D(Opcode.Vtm, 1, 99), D(Opcode.Uj, 0, 8)), false, false));
            memory.PhysicalMemory.WriteRaw(0x140, MemoryWord50.Form(
                Pair(D(Opcode.Stop, 0, 0), D(Opcode.Stop, 0, 0)), false, false));
            machine.Cpu.StartAt(8);
            return machine;
        }

        MachineCore reference = Create();
        MachineCore jitMachine = Create();
        using JitProcessorHook hook = JitProcessorHook.Attach(jitMachine.Cpu, FastOptions);
        MachineExecutionResult expected = reference.RunInstructions(20, ExecutionSpeed.Max, true);
        MachineExecutionResult actual = jitMachine.RunInstructions(20, ExecutionSpeed.Max, true);

        Assert.AreEqual(expected.Outcome.Instructions, actual.Outcome.Instructions);
        Assert.AreEqual(expected.Statistics!.ModelCycles, actual.Statistics!.ModelCycles);
        Assert.AreEqual(Snapshot(reference), Snapshot(jitMachine));
        Assert.IsTrue((jitMachine.Cpu.Supervisor!.InternalInterrupts & (1UL << 11)) != 0);
        Assert.IsTrue(hook.Stats.JitInstructionsExecuted > 0);
    }

    [TestMethod]
    public void FunctionalDubnaIdleSkipWithHookMatchesInterpreter()
    {
        static MachineCore Create()
        {
            var machine = MachineCore.CreateNativeDubna128K();
            var supervisor = machine.Cpu.Supervisor!;
            supervisor.Status = new ControlUnitStatus(ControlUnitFlags.None);
            supervisor.Mode = SupervisorMode.Extracode;
            machine.MappedMemory!.PhysicalMemory.WriteRaw(0x920, MemoryWord50.Form(
                Pair(D(Opcode.Vlm, 13, 0x920), D(Opcode.Stop, 0, 0)), false, false));
            machine.Cpu.SetM(13, 1);
            machine.Cpu.StartAt(0x920);
            machine.Simulation.EnableDubnaIdleSkip = true;
            machine.Scheduler.Schedule(100, static () => { });
            return machine;
        }

        MachineCore reference = Create();
        MachineCore jitMachine = Create();
        using JitProcessorHook hook = JitProcessorHook.Attach(jitMachine.Cpu, FastOptions);
        MachineExecutionResult expected = reference.RunInstructions(4, ExecutionSpeed.Max, true);
        MachineExecutionResult actual = jitMachine.RunInstructions(4, ExecutionSpeed.Max, true);

        Assert.AreEqual(expected.Outcome.Instructions, actual.Outcome.Instructions);
        Assert.AreEqual(expected.Statistics!.ModelCycles, actual.Statistics!.ModelCycles);
        Assert.AreEqual(Snapshot(reference), Snapshot(jitMachine));
        Assert.AreEqual(103UL, jitMachine.Clock.Tick);
    }

    [TestMethod]
    [TestCategory("HardwareTiming")]
    [Timeout(180000)]
    public void NativeOsDubnaHardwareHelloCardJobWithHookCompletesWithExpectedOutputAndState()
    {
        string? media = NativeDubnaBoot.FindOsDubnaMediaDirectory();
        string cardDeck = Path.Combine(FindRepositoryRoot(), "examples", "decks", "hello.dub");
        if (media is null || !File.Exists(cardDeck))
            Assert.Inconclusive("os-dubna pristine media are not available; set BESM6_OSDUBNA_IMAGES.");
        string temp = Path.Combine(Path.GetTempPath(), "besm6-jit-card-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            foreach (string name in new[] { "disk11.bin", "disk9.bin", "dubdrum1.bin", "dubdrum2.bin" })
                File.Copy(Path.Combine(media!, name), Path.Combine(temp, name));
            string Media(string name) => Path.Combine(temp, name);
            var configuration = new MachineJobConfiguration
            {
                ExecutionModel = "hardware",
                NativeOs = "dubna",
                Drum25 = true,
                MemoryConfiguration = "dubna128k",
                EntryAddress = 512,
                ControlFlags = 1027,
                Devices = new MachineDeviceConfiguration
                {
                    Media =
                    [
                        new() { Role = "dd-drum0", Kind = "drum", Unit = 1, VolumeId = 20,
                            File = Media("dubdrum2.bin"), ReadOnly = false, AllowUnwritten = true },
                        new() { Role = "ms-drums-21-22", Kind = "drum", Unit = 0, VolumeId = 21,
                            File = Media("dubdrum1.bin"), ReadOnly = false, AllowUnwritten = true },
                        new() { Role = "job-drum1", Kind = "drum", Unit = 0, VolumeId = 10,
                            File = Media("dubdrum1.bin"), ReadOnly = false, AllowUnwritten = true },
                        new() { Role = "disk0-ms-and-catalogs", Kind = "disk", Unit = 0, VolumeId = 0,
                            File = Media("disk9.bin"), ReadOnly = false, AllowUnwritten = true },
                        new() { Role = "disk4-libraries", Kind = "disk", Unit = 4, VolumeId = 4,
                            File = Media("disk11.bin"), ReadOnly = false, AllowUnwritten = true },
                        new() { Role = "card-deck-hello", Kind = "card", Unit = 0, VolumeId = 0,
                            File = cardDeck, ReadOnly = true, AllowUnwritten = true },
                    ]
                }
            };
            var session = NativeOsBootSession.Create(configuration, new NativeOsBootOptions
            {
                ExecutionModel = MachineExecutionModel.Hardware,
                Speed = ExecutionSpeed.Max,
                InstructionBudget = 50_000_000,
            });
            using JitProcessorHook hook = JitProcessorHook.Attach(session.Machine.Cpu, FastOptions);
            Assert.IsTrue(session.HasCardDeck);
            Assert.IsTrue(session.Prepare().All(step => step.Success));
            LoadResult result = session.RunOperator();

            Assert.IsNull(result.ErrorMessage);
            Assert.IsTrue(session.PlannerReached);
            Assert.IsTrue(session.CardJobStarted);
            Assert.IsTrue(session.CardJobCompleted);
            Assert.AreEqual(NativeOsBootPhase.Completed, session.Phase);
            Assert.IsTrue(session.PrinterLines.Any(line => line.Contains("HELLO FROM OS DUBNA")));
            Assert.IsTrue(session.ConsoleText.Contains("W23"));
            Assert.IsTrue(session.ConsoleText.Contains("040489D"));
            Assert.IsTrue(session.Instructions > 20_000_000);
            Assert.IsTrue(session.Machine.HardwareTimeline.Now.Nanoseconds > 0);
            Assert.AreEqual(0UL, session.Machine.Clock.Tick);
            Assert.IsTrue(session.Machine.HardwareModel.CompletedInstructions > 20_000_000);
            Assert.IsTrue(session.Machine.SupervisorIo!.CompletedDrumTransfers >= 32);
            Assert.IsTrue(session.Machine.SupervisorIo.CompletedTransfers > 0);
            Assert.IsTrue(session.Machine.Cpu.K != 0);
            Assert.IsTrue(hook.Stats.HookCalls > 0);
            Assert.IsTrue(hook.Stats.JitBlocksExecuted > 0);
            Assert.IsTrue(hook.Stats.JitInstructionsExecuted > 0);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    private static string FindRepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Besm6.sln")))
                return directory.FullName;
        }
        return Directory.GetCurrentDirectory();
    }

    [TestMethod]
    public void HardwareIdleSkipTimelineWithHookMatchesInterpreter()
    {
        static MachineCore Create()
        {
            var machine = MachineCore.CreateNativeDubna128K();
            var job = HardwareSupervisorDefaults.CreateNativeDubnaOs(ExecutionSpeed.Max, 100);
            machine.UseHardwareExecution(job.Timing!.Create());
            machine.Simulation.EnableDubnaIdleSkip = true;
            machine.Cpu.Supervisor!.Status = new ControlUnitStatus(ControlUnitFlags.None);
            machine.HardwareTimeline.ScheduleAt(new HardwareInstant(5_000_000), static () => { });
            machine.SupervisorIo!.WriteRegister(30, new Word48(SupervisorIoController.TimerInterrupt));
            // Idle loop program at physical 0x100.
            var load = D(Opcode.Xta, 0, 0x200);
            var arx = D(Opcode.Arx, 0, 0x1EF);
            var atx = D(Opcode.Atx, 0, 0x200);
            var aex = D(Opcode.Aex, 0, 0x201);
            var branch = new DecodedInstruction(0, Opcode.U1a, 0x100, InstructionFormat.Long);
            machine.Memory.Write(0x1EF, new Word48(1));
            machine.Memory.Write(0x200, new Word48(1));
            machine.Memory.Write(0x201, new Word48(1));
            machine.LoadProgram(
            [
                Pair(load, arx),
                Pair(atx, aex),
                new Word48((ulong)InstructionCodec.EncodeHalf(branch) << 24),
            ], 0x100);
            machine.Memory.Write(0x141, new Word48(
                (ulong)InstructionCodec.EncodeHalf(D(Opcode.Stop, 0, 0)) << 24));
            return machine;
        }

        MachineCore reference = Create();
        MachineCore jitMachine = Create();
        using JitProcessorHook hook = JitProcessorHook.Attach(jitMachine.Cpu, FastOptions);
        var expected = reference.RunInstructions(5, ExecutionSpeed.Max, true);
        var actual = jitMachine.RunInstructions(5, ExecutionSpeed.Max, true);

        Assert.AreEqual(expected.Outcome.Instructions, actual.Outcome.Instructions);
        Assert.AreEqual(expected.Statistics?.ModelCycles, actual.Statistics?.ModelCycles);
        Assert.AreEqual(Snapshot(reference), Snapshot(jitMachine));
        Assert.AreEqual(5_000_000UL, jitMachine.HardwareTimeline.Now.Nanoseconds);
        Assert.IsTrue(hook.Stats.JitInstructionsExecuted > 0);
    }

    [TestMethod]
    public void HardwareIdleSkipWithHookDoesNotBypassPendingInterrupt()
    {
        static MachineCore Create()
        {
            var machine = MachineCore.CreateNativeDubna128K();
            var job = HardwareSupervisorDefaults.CreateNativeDubnaOs(ExecutionSpeed.Max, 100);
            machine.UseHardwareExecution(job.Timing!.Create());
            machine.Simulation.EnableDubnaIdleSkip = true;
            machine.Cpu.Supervisor!.Status = new ControlUnitStatus(ControlUnitFlags.None);
            var load = D(Opcode.Xta, 0, 0x200);
            var arx = D(Opcode.Arx, 0, 0x1EF);
            var atx = D(Opcode.Atx, 0, 0x200);
            var aex = D(Opcode.Aex, 0, 0x201);
            var branch = new DecodedInstruction(0, Opcode.U1a, 0x100, InstructionFormat.Long);
            machine.Memory.Write(0x1EF, new Word48(1));
            machine.Memory.Write(0x200, new Word48(1));
            machine.Memory.Write(0x201, new Word48(1));
            machine.LoadProgram(
            [
                Pair(load, arx),
                Pair(atx, aex),
                new Word48((ulong)InstructionCodec.EncodeHalf(branch) << 24),
            ], 0x100);
            machine.Memory.Write(0x141, new Word48(
                (ulong)InstructionCodec.EncodeHalf(D(Opcode.Stop, 0, 0)) << 24));
            machine.SupervisorIo!.WriteRegister(30, new Word48(SupervisorIoController.TimerInterrupt));
            machine.HardwareTimeline.ScheduleAt(new HardwareInstant(5_000_000),
                () => machine.SupervisorIo.RaiseInterrupts(SupervisorIoController.TimerInterrupt));
            return machine;
        }

        MachineCore reference = Create();
        MachineCore jitMachine = Create();
        using JitProcessorHook hook = JitProcessorHook.Attach(jitMachine.Cpu, FastOptions);
        var expected = reference.RunInstructions(20, ExecutionSpeed.Max, true);
        var actual = jitMachine.RunInstructions(20, ExecutionSpeed.Max, true);

        Assert.AreEqual(expected.Outcome.Stopped, actual.Outcome.Stopped);
        Assert.AreEqual(expected.Outcome.Instructions, actual.Outcome.Instructions);
        Assert.AreEqual(Snapshot(reference), Snapshot(jitMachine));
        Assert.AreEqual(reference.HardwareTimeline.Now.Nanoseconds, jitMachine.HardwareTimeline.Now.Nanoseconds);
        Assert.IsTrue(jitMachine.HardwareTimeline.Now.Nanoseconds >= 5_000_000UL);
        Assert.IsTrue(hook.Stats.JitInstructionsExecuted > 0);
    }
}
