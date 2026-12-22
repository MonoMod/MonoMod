using MonoMod.Core.Platforms;
using System;
using System.Runtime.InteropServices;
using Xunit;
using Xunit.Abstractions;

namespace MonoMod.UnitTest.Core
{
    public class Arm64NativeDetourTests : TestBase
    {
        public Arm64NativeDetourTests(ITestOutputHelper helper) : base(helper)
        {
        }

        private const uint Ret = 0xD65F03C0;
        private static uint MovW0(int value) => 0x52800000u | ((uint)value << 5);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int IntFunc();

        private static readonly IntFunc FarTarget = () => 42;

        // Two 8-byte functions back to back, so a patch longer than one instruction would clobber the second,
        // and a target function further on in the same page.
        private static unsafe IAllocatedMemory AllocateFunctions(out IntPtr first, out IntPtr second, out IntPtr nearTarget)
        {
            var triple = PlatformTriple.Current;
            Assert.True(triple.System.MemoryAllocator.TryAllocate(new(0x40) { Executable = true }, out var mem));

            var code = new byte[0x40];
            void Put(int offset, uint insn) => BitConverter.GetBytes(insn).CopyTo(code, offset);
            Put(0x00, MovW0(1));
            Put(0x04, Ret);
            Put(0x08, MovW0(2));
            Put(0x0C, Ret);
            Put(0x20, MovW0(3));
            Put(0x24, Ret);
            triple.System.PatchData(PatchTargetKind.Executable, mem.BaseAddress, code, default);

            first = mem.BaseAddress;
            second = (nint)mem.BaseAddress + 0x08;
            nearTarget = (nint)mem.BaseAddress + 0x20;
            return mem;
        }

        private static unsafe int Call(IntPtr fn) => ((delegate* unmanaged[Cdecl]<int>)fn)();

        public static TheoryData<bool> Targets => new() { false, true };

        [Arm64Theory]
        [MemberData(nameof(Targets))]
        public void DetourOfShortFunctionIsOneInstruction(bool farTarget)
        {
            using var mem = AllocateFunctions(out var first, out var second, out var nearTarget);
            var target = farTarget ? Marshal.GetFunctionPointerForDelegate(FarTarget) : nearTarget;
            var expected = farTarget ? 42 : 3;

            var detour = PlatformTriple.Current.CreateNativeDetour(first, target);
            using (detour.Simple)
            using (detour.AltHandle)
            {
                Assert.Equal(4, detour.Simple.DetourBackup.Length);
                Assert.Equal(expected, Call(first));
                Assert.Equal(2, Call(second));
                Assert.True(detour.HasAltEntry);
                Assert.Equal(1, Call(detour.AltEntry));

                detour.Simple.Undo();
                Assert.Equal(1, Call(first));
            }
        }

        [Arm64Theory]
        [MemberData(nameof(Targets))]
        public void RetargetKeepsDetourOneInstruction(bool startFar)
        {
            using var mem = AllocateFunctions(out var first, out var second, out var nearTarget);
            var far = Marshal.GetFunctionPointerForDelegate(FarTarget);

            var detour = PlatformTriple.Current.CreateSimpleDetour(first, startFar ? far : nearTarget);
            using (detour)
            {
                Assert.Equal(startFar ? 42 : 3, Call(first));

                detour.ChangeTarget(startFar ? nearTarget : far);
                Assert.Equal(4, detour.DetourBackup.Length);
                Assert.Equal(startFar ? 3 : 42, Call(first));
                Assert.Equal(2, Call(second));

                detour.ChangeTarget(startFar ? far : nearTarget);
                Assert.Equal(startFar ? 42 : 3, Call(first));
                Assert.Equal(2, Call(second));
            }

            Assert.Equal(1, Call(first));
        }
    }
}
