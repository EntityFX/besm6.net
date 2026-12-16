using Besm6.Architecture.Isa;
using Besm6.Jit;
using Besm6.Jit.Integration;
using Besm6.Processor.Memory;
using Besm6.Jit.Contracts;
using Besm6.Jit.Emit;
using Besm6.Jit.Memory;

namespace Besm6.Jit.Tests;

[TestClass]
public sealed class JitBlockCacheTests
{
    private sealed class NullBackend : IJitBackend
    {
        public CompiledJitBlock? Compile(JitBlockPlan plan) => null;
    }

    private sealed class ThrowingBackend : IJitBackend
    {
        public CompiledJitBlock? Compile(JitBlockPlan plan) =>
            throw new PlatformNotSupportedException("Reflection.Emit unavailable.");
    }

    private static CoreMemoryJitMemory MakeMemory(uint address)
    {
        var core = new CoreMemory();
        TestSupport.WriteWord(core, address, TestSupport.Long(Opcode.Vtm, 1, 5), TestSupport.Long(Opcode.Stop, 0, 0));
        TestSupport.WriteWord(core, address + 1, TestSupport.Long(Opcode.Utm, 2, 3), TestSupport.Long(Opcode.Stop, 0, 0));
        return new CoreMemoryJitMemory(core);
    }

    [TestMethod]
    public void UsesHotnessThresholdAndServesCachedBlock()
    {
        CoreMemoryJitMemory memory = MakeMemory(10);
        var cache = new JitBlockCache(new ReflectionEmitBackend(), new JitCacheOptions { CompileThreshold = 3 });
        var key = new JitBlockKey(10, false, TestSupport.Profile);

        Assert.AreEqual(JitObserveOutcome.Warming, cache.Observe(key, memory));
        Assert.IsFalse(cache.TryGetCompiled(key, memory, out _));
        Assert.AreEqual(JitObserveOutcome.Warming, cache.Observe(key, memory));
        Assert.IsFalse(cache.TryGetCompiled(key, memory, out _));
        Assert.AreEqual(JitObserveOutcome.Compiled, cache.Observe(key, memory));
        Assert.IsTrue(cache.TryGetCompiled(key, memory, out CompiledJitBlock? block));
        Assert.IsNotNull(block);
        Assert.AreEqual(2, block.Plan.InstructionCount);
        Assert.AreEqual(1, cache.Stats.Compilations);
        Assert.AreEqual(1, cache.Stats.Hits);
        Assert.IsTrue(cache.Stats.Misses >= 2);
        Assert.AreEqual(JitObserveOutcome.Compiled, cache.Observe(key, memory));
    }

    [TestMethod]
    public void SilentExternalWriteIsDetectedByFingerprint()
    {
        CoreMemoryJitMemory memory = MakeMemory(10);
        var cache = new JitBlockCache(new ReflectionEmitBackend(), new JitCacheOptions { CompileThreshold = 1 });
        var key = new JitBlockKey(10, false, TestSupport.Profile);
        Assert.AreEqual(JitObserveOutcome.Compiled, cache.Observe(key, memory));
        Assert.IsTrue(cache.TryGetCompiled(key, memory, out _));

        TestSupport.WriteWord(memory.Memory, 10, TestSupport.Long(Opcode.Vtm, 1, 7), TestSupport.Long(Opcode.Stop, 0, 0));
        Assert.IsFalse(cache.TryGetCompiled(key, memory, out _));
        Assert.AreEqual(1, cache.Stats.Invalidations);

        Assert.AreEqual(JitObserveOutcome.Compiled, cache.Observe(key, memory));
        Assert.IsTrue(cache.TryGetCompiled(key, memory, out CompiledJitBlock? recompiled));
        Assert.AreEqual(7, recompiled.Plan.Instructions[0].OperandAddress);
    }

    [TestMethod]
    public void ExplicitWriteNotificationInvalidatesOnlyOverlappingEntries()
    {
        CoreMemoryJitMemory memory = MakeMemory(10);
        TestSupport.WriteWord(memory.Memory, 20, TestSupport.Long(Opcode.Vtm, 1, 5), TestSupport.Long(Opcode.Stop, 0, 0));
        var cache = new JitBlockCache(new ReflectionEmitBackend(), new JitCacheOptions { CompileThreshold = 1 });
        var first = new JitBlockKey(10, false, TestSupport.Profile);
        var second = new JitBlockKey(20, false, TestSupport.Profile);
        Assert.AreEqual(JitObserveOutcome.Compiled, cache.Observe(first, memory));
        Assert.AreEqual(JitObserveOutcome.Compiled, cache.Observe(second, memory));

        Assert.AreEqual(1, cache.InvalidateRange(10, 1));
        Assert.IsFalse(cache.TryGetCompiled(first, memory, out _));
        Assert.IsTrue(cache.TryGetCompiled(second, memory, out _));
        Assert.AreEqual(1, cache.Stats.Invalidations);
        Assert.AreEqual(1, cache.InvalidateAll());
        Assert.IsFalse(cache.TryGetCompiled(second, memory, out _));
    }

    [TestMethod]
    public void UnsupportedNegativeEntryIsResetWhenCodeChanges()
    {
        var core = new CoreMemory();
        TestSupport.WriteWord(core, 30, TestSupport.Short(Opcode.Mod, 1, 2), TestSupport.Long(Opcode.Stop, 0, 0));
        var memory = new CoreMemoryJitMemory(core);
        var cache = new JitBlockCache(new ReflectionEmitBackend(), new JitCacheOptions { CompileThreshold = 1 });
        var key = new JitBlockKey(30, false, TestSupport.Profile);

        Assert.AreEqual(JitObserveOutcome.Unsupported, cache.Observe(key, memory));
        Assert.AreEqual(JitObserveOutcome.Unsupported, cache.Observe(key, memory));
        Assert.AreEqual(1, cache.Stats.Unsupported);

        TestSupport.WriteWord(core, 30, TestSupport.Long(Opcode.Vtm, 1, 5), TestSupport.Long(Opcode.Stop, 0, 0));
        Assert.AreEqual(JitObserveOutcome.Compiled, cache.Observe(key, memory));
    }

    [TestMethod]
    public void BackendFailureAndExceptionAreSafeFallbacks()
    {
        CoreMemoryJitMemory memory = MakeMemory(10);
        var key = new JitBlockKey(10, false, TestSupport.Profile);

        var nullCache = new JitBlockCache(new NullBackend(), new JitCacheOptions { CompileThreshold = 1 });
        Assert.AreEqual(JitObserveOutcome.CompilationFailed, nullCache.Observe(key, memory));
        Assert.AreEqual(1, nullCache.Stats.CompilationFailures);
        Assert.IsFalse(nullCache.TryGetCompiled(key, memory, out _));
        var runner = new JitBlockRunner(nullCache);
        var context = new JitExecutionContext(memory) { K = 10 };
        JitRunResult result = runner.TryRun(key, context, memory);
        Assert.AreEqual(JitRunOutcome.Fallback, result.Outcome);

        var throwingCache = new JitBlockCache(new ThrowingBackend(), new JitCacheOptions { CompileThreshold = 1 });
        Assert.AreEqual(JitObserveOutcome.CompilationFailed, throwingCache.Observe(key, memory));
        Assert.AreEqual(1, throwingCache.Stats.CompilationFailures);
    }

    [TestMethod]
    public void CacheCapacityEvictsOldestCompiledEntry()
    {
        CoreMemoryJitMemory memory = MakeMemory(10);
        TestSupport.WriteWord(memory.Memory, 20, TestSupport.Long(Opcode.Vtm, 1, 5), TestSupport.Long(Opcode.Stop, 0, 0));
        TestSupport.WriteWord(memory.Memory, 30, TestSupport.Long(Opcode.Vtm, 1, 5), TestSupport.Long(Opcode.Stop, 0, 0));
        var cache = new JitBlockCache(
            new ReflectionEmitBackend(),
            new JitCacheOptions { CompileThreshold = 1, MaxCachedBlocks = 2 });
        var first = new JitBlockKey(10, false, TestSupport.Profile);
        var second = new JitBlockKey(20, false, TestSupport.Profile);
        var third = new JitBlockKey(30, false, TestSupport.Profile);
        Assert.AreEqual(JitObserveOutcome.Compiled, cache.Observe(first, memory));
        Assert.IsTrue(cache.TryGetCompiled(first, memory, out _));
        Assert.AreEqual(JitObserveOutcome.Compiled, cache.Observe(second, memory));
        Assert.AreEqual(JitObserveOutcome.Compiled, cache.Observe(third, memory));

        Assert.AreEqual(3, cache.Stats.Compilations);
        Assert.IsFalse(cache.TryGetCompiled(first, memory, out _));
        Assert.IsTrue(cache.TryGetCompiled(second, memory, out _));
        Assert.IsTrue(cache.TryGetCompiled(third, memory, out _));
    }
}
