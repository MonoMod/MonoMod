using MonoMod.Cil;
using MonoMod.Utils;
using System.Reflection;
using Xunit;
using Xunit.Abstractions;

namespace MonoMod.UnitTest
{
    public sealed class ILPatternMatcherTests : TestBase
    {
        public ILPatternMatcherTests(ITestOutputHelper helper) : base(helper)
        {
        }

        [Fact]
        public void ILMatcherDoesNotThrowMatchingDynamicMethodRef()
        {
            MethodInfo dm;
            using (var dmd1 = new DynamicMethodDefinition("Test DM 1", typeof(void), []))
            {
                using var ilctx = new ILContext(dmd1.Definition);
                var il = new ILCursor(ilctx);

                il.EmitRet();

                dm = dmd1.Generate();
            }

            using (var dmd2 = new DynamicMethodDefinition("Test DM 2", typeof(void), []))
            {
                using var ilctx = new ILContext(dmd2.Definition);
                var il = new ILCursor(ilctx);

                il.EmitCall(dm);
                // also emit with ilprocessor directly
                ilctx.IL.Emit(Mono.Cecil.Cil.OpCodes.Call, dm);
                il.EmitRet();

                // now for the actual test: lets try to match that call against a Console.WriteLine
                il.Goto(0);
                Assert.False(il.TryGotoNext(i => i.MatchCallOrCallvirt(typeof(System.Console), "WriteLine")));

                // DM should also be compilable
                _ = dmd2.Generate();
            }
        }

        [Fact]
        public void IsByNameReturnsFalseForDynamicMethodRef()
        {
            var dm = new System.Reflection.Emit.DynamicMethod("Test DM", typeof(void), []);
            using var dmd = new DynamicMethodDefinition("Test DM caller", typeof(void), []);
            var instr = dmd.GetILProcessor().Create(Mono.Cecil.Cil.OpCodes.Call, dm);
            var method = (Mono.Cecil.MethodReference)instr.Operand;
            var member = (Mono.Cecil.MemberReference)instr.Operand;

            // a DynamicMethod has no declaring type, so no type name can match it
            Assert.False(instr.MatchCall("System.Console", "WriteLine"));
            Assert.False(method.Is("System.Console", "System.Void WriteLine()"));
            Assert.False(method.Is(typeof(System.Console), "WriteLine"));
            Assert.False(method.Is(typeof(System.Console), "System.Void WriteLine()"));
            Assert.False(member.Is("System.Console", "WriteLine"));
            Assert.False(member.Is(typeof(System.Console), "WriteLine"));
        }
    }
}
