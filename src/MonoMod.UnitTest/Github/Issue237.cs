using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.Utils;
using System;
using Xunit;
using Xunit.Abstractions;

namespace MonoMod.UnitTest.Github
{
    public class Issue237 : TestBase
    {
        public Issue237(ITestOutputHelper helper) : base(helper)
        {
        }

        [Fact]
        public void EmitWithNextAsTargetKeepsTheTarget()
        {
            using var dmd = new DynamicMethodDefinition("Issue237", typeof(void), Type.EmptyTypes);
            dmd.GetILProcessor().Emit(OpCodes.Ret);

            using (var context = new ILContext(dmd.Definition))
            {
                context.Invoke(il =>
                {
                    var c = new ILCursor(il);
                    var ret = c.Next!;

                    c.EmitBr(ret);
                    Assert.Same(ret, ((ILLabel)c.Prev.Operand).Target);

                    c.EmitLdcI4(0);
                    c.EmitSwitch(new[] { ret });
                    Assert.Same(ret, Assert.Single((ILLabel[])c.Prev.Operand).Target);
                });
            }

            ((Action)dmd.Generate().CreateDelegate(typeof(Action)))();
        }
    }
}
