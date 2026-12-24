using MonoMod.Core.Interop;
using System;
using System.Buffers;
using System.ComponentModel;
using System.IO;

namespace MonoMod.Core.Platforms.Systems
{
    internal class UnixNativeLibraryDrop : PosixNativeLibraryDrop
    {
        public static readonly UnixNativeLibraryDrop Instance = new();

        protected override void CloseFileDescriptor(nint fd)
        {
            _ = Unix.Close((int)fd);
        }

        protected override unsafe void CopyToFd(Stream sourceStream, nint fd)
        {
            // write loop
            var buf = ArrayPool<byte>.Shared.Rent(8192);

            int read;
            while (true)
            {
                read = sourceStream.Read(buf, 0, buf.Length);
                if (read == 0) break;

                var offs = 0;
                while (offs < read)
                {
                    nint wrote;
                    fixed (byte* pBuf = buf)
                    {
                        wrote = Unix.Write((int)fd, (IntPtr)(pBuf + offs), read - offs);
                    }
                    if (wrote == -1)
                    {
                        var errno = Unix.Errno;
                        var ex = new Win32Exception(errno);
                        MMDbgLog.Error($"write({fd}) failed with errno={errno}: {ex}");
                        throw ex;
                    }
                    if (wrote == 0)
                    {
                        throw new Win32Exception("zero-length write!");
                    }
                    offs += (int)wrote;
                }
            }

            ArrayPool<byte>.Shared.Return(buf);
        }

        protected override unsafe void Mkdtemp(Span<byte> template)
        {
            bool succeeded;
            fixed (byte* pTmpl = template)
            {
                var result = Unix.MkDTemp(pTmpl);
                succeeded = result != null;
            }

            if (!succeeded)
            {
                var lastError = Unix.Errno;
                var ex = new Win32Exception(lastError);
                MMDbgLog.Error($"Could not create temp dir: {lastError} {ex}");
                throw ex;
            }
        }

        protected override unsafe nint Mkstemp(Span<byte> template)
        {
            int fd;
            fixed (byte* pTmpl = template)
            {
                fd = Unix.MkSTemp(pTmpl);
            }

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
