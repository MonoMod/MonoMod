using MonoMod.Core.Interop;
using System;
using System.ComponentModel;

namespace MonoMod.Core.Platforms.Systems
{
    internal sealed class UnixNativeLibraryDrop : PosixNativeLibraryDrop
    {
        public static readonly UnixNativeLibraryDrop Instance = new();

        protected override void CloseFileDescriptor(nint fd)
        {
            _ = Unix.Close((int)fd);
        }

        protected override unsafe nint Mkstemp(Span<byte> template)
        {
            int fd;
            fixed (byte* pTmpl = template)
                fd = Unix.MkSTemp(pTmpl);

            if (fd == -1)
            {
                var lastError = Unix.Errno;
                var ex = new Win32Exception(lastError);
                MMDbgLog.Error($"Could not create temp file: {lastError} {ex}");
                throw ex;
            }
            return fd;
        }
    }
}
