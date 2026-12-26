using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Logs;
using MonoMod.Utils;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Threading;

#if NET9_0_OR_GREATER
using Lock = System.Threading.Lock;
#else
using Lock = object;
#endif

namespace MonoMod.Core.Platforms
{
    internal sealed partial class PlatformTripleDetourFactory
    {
        // dispatchers are never removed, calls may still be running through them
        private readonly Dictionary<IntPtr, SharedGenericDispatcher> dispatchers = new();
        private readonly Lock dispatchersLock = new();

        [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
            Justification = "The handle is owned by the box.")]
        private ManagedCoreDetour CreateSharedGenericDetour(MethodBase src, SharedGenericCode code, MethodBase dst,
            RuntimeMethodHandle srcAsyncVariant = default, MethodBase? asyncDst = null, RuntimeMethodHandle asyncDstVariant = default)
        {
            if (!triple.SupportedFeatures.Has(ArchitectureFeature.CreateAltEntryPoint))
            {
                // instantiations without a detour run the shared code through an alternate entrypoint
                throw new NotSupportedException("Current architecture does not support alternate " +
                    "entrypoints, which are required for shared generic detours.");
            }

            DisableInlining(src, triple.Runtime.GetMethodHandle(src));
            var realTarget = triple.GetRealDetourTarget(src, dst, GetArgumentMap(src, dst));

            SharedGenericDispatcher? dispatcher;
            lock (dispatchersLock)
            {
                if (!dispatchers.TryGetValue(code.Handle.Value, out dispatcher))
                {
                    DisableInlining(code.Method, code.Handle);
                    if (asyncDst is not null)
                    {
                        DisableInlining(code.Method, srcAsyncVariant);
                    }
                    dispatcher = new SharedGenericDispatcher(this, (IGenericSharingRuntime)triple.Runtime, code, srcAsyncVariant, src);
                    dispatchers.Add(code.Handle.Value, dispatcher);
                }
            }

            if (asyncDst is null)
            {
                return new ManagedCoreDetour(new SharedGenericDetourBox(this, src, dst, realTarget, dispatcher));
            }

            var (asyncRealTarget, _) = triple.Runtime.GetAsyncVariantRealDetourTarget(
                new(src, srcAsyncVariant, asyncDst, asyncDstVariant, dispatcher.AsyncOrigEntrySlot!.BaseAddress),
                GetArgumentMap(src, asyncDst), out var handle);

            var box = new SharedGenericDetourBox(this, src, dst, realTarget, dispatcher, asyncDst, asyncRealTarget);
            if (handle is not null)
            {
                box.AllocHandles.Add(handle);
            }
            return new ManagedCoreDetour(box);
        }

        private sealed class SharedGenericDetourBox(PlatformTripleDetourFactory factory,
            MethodBase src, MethodBase dst, MethodBase realDst, SharedGenericDispatcher dispatcher, MethodBase? asyncDst = null, MethodBase? asyncRealDst = null)
            : ManagedDetourBoxBase(factory, src, dst)
        {
            // may be a generated async wrapper, which the real target only calls through a pointer
            public readonly MethodBase? AsyncDst = asyncDst;

            protected override void ApplyCore()
            {
                MMDbgLog.Trace($"Applying detour from shared generic instantiation {SrcMethod} to {realDst}");

                dispatcher.EnsureApplied();
                dispatcher.SetEntry(SrcMethod, realDst, asyncRealDst);
            }

            protected override void OnBeforeUndo()
            {
                base.OnBeforeUndo();
                dispatcher.ClearEntry(SrcMethod);
            }

            // the code belongs to the dispatcher
            public override void OnRelatedMethodCompiled(MethodBase method, RuntimeMethodHandle handle, IntPtr codeStart, IntPtr codeRw, ulong codeSize) { }
        }

        // Detours shared generic code to a method which calls the entry of the calling instantiation, or the original code if it has none.
        private sealed class SharedGenericDispatcher : ManagedDetourBoxBase
        {
            private static readonly MethodInfo LookupMethod = typeof(SharedGenericDispatcher).GetMethod(nameof(Lookup))!;

            // resolving runs shared code which may be dispatched itself
            [ThreadStatic]
            private static bool resolving;

            private readonly IGenericSharingRuntime runtime;
            private readonly SharedGenericCode code;
            private readonly RuntimeMethodHandle targetHandle;
            private IntPtr origEntry;
            private bool walking;

            private readonly RuntimeMethodHandle asyncHandle;
            private readonly MethodInfo? asyncTarget;
            private readonly RuntimeMethodHandle asyncTargetHandle;
            public readonly IAllocatedMemory? AsyncOrigEntrySlot;

            private unsafe ref IntPtr AsyncOrigEntry => ref *(IntPtr*)AsyncOrigEntrySlot!.BaseAddress;

            private readonly Lock entriesLock = new();
            private readonly Dictionary<MethodBase, IntPtr> entries = new();
            private readonly Dictionary<MethodBase, IntPtr> asyncEntries = new();
            private readonly Dictionary<IntPtr, MethodBase> instantiations = new();
            private Dictionary<IntPtr, IntPtr> table = new();
            private Dictionary<IntPtr, IntPtr> asyncTable = new();

            public SharedGenericDispatcher(PlatformTripleDetourFactory factory, IGenericSharingRuntime runtime, SharedGenericCode code,
                RuntimeMethodHandle asyncHandle, MethodBase instantiation)
                : base(factory, code.Method, CreateTarget(factory.triple, code, instantiation, out var cell))
            {
                this.runtime = runtime;
                this.code = code;
                DynamicReferenceManager.SetValue(cell, this);
                targetHandle = Triple.Runtime.GetMethodHandle(DstMethod);
                if (asyncHandle != default)
                {
                    this.asyncHandle = asyncHandle;
                    asyncTarget = CreateTarget(Triple, code with { Handle = asyncHandle }, instantiation, out var asyncCell);
                    DynamicReferenceManager.SetValue(asyncCell, this);
                    asyncTargetHandle = Triple.Runtime.GetMethodHandle(asyncTarget);
                    Helpers.Assert(Triple.System.MemoryAllocator.TryAllocate(new(IntPtr.Size), out var slot));
                    AsyncOrigEntrySlot = slot;
                }
            }

            public void EnsureApplied()
            {
                lock (Sync)
                {
                    if (!IsApplied)
                    {
                        Apply();
                    }
                }
            }

            protected override void ApplyCore()
            {
                MMDbgLog.Trace($"Applying dispatcher to shared generic code of {SrcMethod}");

                DetourCode(code.Handle, DstMethod, targetHandle, ref origEntry);
                if (asyncTarget is not null)
                {
                    DetourCode(asyncHandle, asyncTarget, asyncTargetHandle, ref AsyncOrigEntry);
                }
            }

            private void DetourCode(RuntimeMethodHandle handle, MethodBase target, RuntimeMethodHandle targetHandle, ref IntPtr orig)
            {
                Triple.Compile(target, targetHandle);
                Triple.Compile(SrcMethod, handle);
                walking = true;
                var from = Triple.GetNativeMethodBody(SrcMethod, handle);
                var detour = Triple.CreateNativeDetour(from, targetHandle.GetFunctionPointer(), ref orig);
                Detours.Add(detour.Simple);
                if (detour.AltHandle is { } altHandle)
                {
                    AllocHandles.Add(altHandle);
                }
            }

            [SuppressMessage("Design", "CA1031:Do not catch general exception types",
                Justification = "We don't want to bubble exceptions out of here, since we're running cooperatively with other handlers")]
            public override void OnRelatedMethodCompiled(MethodBase method, RuntimeMethodHandle handle, IntPtr codeStart, IntPtr codeRw, ulong codeSize)
            {
                // covariant overrides also have a return-dropping async thunk, which is reported as the same method
                if ((!IsApplied && !walking) || Triple.GetIdentifiable(method) != SrcMethod
                    || (handle != asyncHandle && Triple.Runtime.GetMethodAbiFlags(MethodAbiUsage.NormalEntry, method, handle).Has(MethodAbiFlags.HasAsyncContinuation)))
                {
                    return;
                }

                lock (Sync)
                {
                    if (!IsApplied || IsApplying)
                    {
                        return;
                    }

                    IsApplying = true;

                    try
                    {
                        // origEntry stays valid, it keeps running the code it was created from
                        var target = handle == asyncHandle ? asyncTargetHandle : targetHandle;
                        Detours.Add(Triple.CreateSimpleDetour(codeStart, target.GetFunctionPointer(), detourMaxSize: (int)codeSize, fromRw: codeRw));
                    }
                    catch (Exception e)
                    {
                        MMDbgLog.Error($"An exception occurred while updating the dispatcher of {SrcMethod}: {e}");
                    }
                    finally
                    {
                        IsApplying = false;
                    }
                }
            }

            public void SetEntry(MethodBase instantiation, MethodBase realTarget, MethodBase? asyncRealTarget)
            {
                Triple.Compile(realTarget);
                var entry = Triple.Runtime.GetMethodHandle(realTarget).GetFunctionPointer();
                var asyncEntry = IntPtr.Zero;
                if (asyncRealTarget is not null)
                {
                    Triple.Compile(asyncRealTarget);
                    asyncEntry = Triple.Runtime.GetMethodHandle(asyncRealTarget).GetFunctionPointer();
                }
                lock (entriesLock)
                {
                    entries[instantiation] = entry;
                    asyncEntries[instantiation] = asyncEntry;
                    UpdateTable();
                }
            }

            public void ClearEntry(MethodBase instantiation)
            {
                lock (entriesLock)
                {
                    if (entries.Remove(instantiation))
                    {
                        asyncEntries.Remove(instantiation);
                        UpdateTable();
                    }
                }
            }

            // NOTE: requires entriesLock being held
            private void UpdateTable()
            {
                var newTable = new Dictionary<IntPtr, IntPtr>(instantiations.Count);
                var newAsyncTable = asyncTarget is null ? null : new Dictionary<IntPtr, IntPtr>(instantiations.Count);
                foreach (var pair in instantiations)
                {
                    newTable[pair.Key] = entries.TryGetValue(pair.Value, out var entry) ? entry : origEntry;
                    if (newAsyncTable is not null)
                    {
                        newAsyncTable[pair.Key] = asyncEntries.TryGetValue(pair.Value, out entry) ? entry : AsyncOrigEntry;
                    }
                }
                Volatile.Write(ref table, newTable);
                if (newAsyncTable is not null)
                {
                    Volatile.Write(ref asyncTable, newAsyncTable);
                }
            }

            public IntPtr Lookup(object? self, IntPtr context, bool async)
            {
                var key = code.ContextIsThis ? self?.GetType().TypeHandle.Value ?? IntPtr.Zero : context;
                return Volatile.Read(ref async ? ref asyncTable : ref table).TryGetValue(key, out var entry) ? entry : Resolve(key, async);
            }

            private IntPtr Resolve(IntPtr key, bool async)
            {
                // key is zero for a null this
                if (key == IntPtr.Zero || resolving)
                {
                    return async ? AsyncOrigEntry : origEntry;
                }

                resolving = true;
                try
                {
                    var instantiation = Triple.GetIdentifiable(runtime.ResolveInstantiation(code, key));
                    lock (entriesLock)
                    {
                        instantiations[key] = instantiation;
                        UpdateTable();
                        return (async ? asyncTable : table)[key];
                    }
                }
                finally
                {
                    resolving = false;
                }
            }

            private static MethodInfo CreateTarget(PlatformTriple triple, SharedGenericCode code, MethodBase instantiation, out DynamicReferenceCell dispatcher)
            {
                // every instantiation running the code has the same ABI
                var abi = triple.GetMethodAbi(MethodAbiUsage.RealMethodBody, instantiation, code.Handle);
                var args = abi.Arguments.Span;
                var argTypes = new Type[args.Length];
                for (var i = 0; i < args.Length; i++)
                {
                    argTypes[i] = args[i].Type;
                }

                using var dmd = new DynamicMethodDefinition(DebugFormatter.Format($"SharedGenericDispatcher<{code.Method}>"), abi.AbiReturn, argTypes);
                var module = dmd.Module!;
                var il = dmd.GetILProcessor();

                var site = new CallSite(module.ImportReference(abi.AbiReturn));
                for (var i = 0; i < argTypes.Length; i++)
                {
                    il.Emit(OpCodes.Ldarg, i);
                    site.Parameters.Add(new ParameterDefinition(module.ImportReference(argTypes[i])));
                }

                _ = il.EmitNewTypedReference<SharedGenericDispatcher>(null, out dispatcher);
                if (code.ContextIsThis)
                {
                    il.Emit(OpCodes.Ldarg, abi.ThisArgument);
                    il.Emit(OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Conv_I);
                }
                else
                {
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Ldarg, abi.GenericContextArgument);
                }
                il.Emit(abi.AsyncContinuationArgument >= 0 ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Call, module.ImportReference(LookupMethod));
                if (abi.AsyncContinuationArgument >= 0)
                {
                    // only a tail call passes the continuation the callee returns on to our caller
                    il.Emit(OpCodes.Tail);
                }
                il.Emit(OpCodes.Calli, site);
                il.Emit(OpCodes.Ret);

                return dmd.Generate();
            }
        }
    }
}
