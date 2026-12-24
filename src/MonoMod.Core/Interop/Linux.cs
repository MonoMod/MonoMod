using System;
using System.Runtime.InteropServices;

namespace MonoMod.Core.Interop;

internal static partial class Linux
{
    [DllImport(Unix.LibC, CallingConvention = CallingConvention.Cdecl, EntryPoint = "memfd_create")]
    public static extern unsafe int MemfdCreate(byte* name, MemfdFlags flags);

    [Flags]
    public enum MemfdFlags : uint
    {
        CloExec = 1,
        AllowSealing = 2,
        Exec = 0x10,
    }
}
