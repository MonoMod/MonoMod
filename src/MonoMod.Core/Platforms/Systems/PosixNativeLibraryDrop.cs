using MonoMod.Utils;
using System;
using System.Buffers;
using System.IO;
using System.Text;

namespace MonoMod.Core.Platforms.Systems;

internal abstract class PosixNativeLibraryDrop
{
    /// <summary>
    /// Follows POSIX <c>mkstemp(3)</c> rules.
    /// </summary>
    /// <param name="template">The UTF-8 template buffer to fill. This buffer is guaranteed to have at least 1 trailing null byte.</param>
    /// <returns>A file descriptor.</returns>
    protected abstract nint Mkstemp(Span<byte> template);

    /// <summary>
    /// Follows POSIX <c>mkdtemp(3)</c> rules.
    /// </summary>
    /// <param name="template">The UTF-8 template buffer to fill. This buffer is guaranteed to have at least 1 trailing null byte.</param>
    protected abstract void Mkdtemp(Span<byte> template);

    // note: returns path always suffixed with /.
    private static string GetDropDirRoot()
    {
        // first check the user-configured drop path
        if (Switches.TryGetSwitchValue(Switches.HelperDropPath, out var value) && value is string dropPath)
        {
            dropPath = Path.GetFullPath(dropPath);
            if (dropPath[dropPath.Length - 1] is not '/')
            {
                dropPath += "/";
            }
            return dropPath;
        }
        // then check the POSIX TMPDIR
        if (Environment.GetEnvironmentVariable("TMPDIR") is { Length: > 0 } tmpdir)
        {
            tmpdir = Path.GetFullPath(tmpdir);
            if (tmpdir[tmpdir.Length - 1] is not '/')
            {
                tmpdir += "/";
            }
            return tmpdir;
        }
        // otherwise, assume /tmp/
        return "/tmp/";
    }

    /// <summary>
    /// Creates a file descriptor to a tempoarary file.
    /// </summary>
    /// <param name="fileName">The name to associate with the file.</param>
    /// <param name="filePath">The path to the file, if applicable. If this is returned, this will be passed to <see cref="OpenLibrary(nint, string?)"/>,
    /// then deleted with <see cref="File.Delete(string)"/>.</param>
    /// <returns>The created file handle. This file handle has read/write permissions.</returns>
    protected unsafe virtual nint CreateTempFd(string fileName, out string? filePath)
    {
        // our default implementation will use mkdtemp() + mkstemp() opening an ordinary file which is available on all relevant platforms, even
        // if its suboptimal. Derived implementations override this to provide better implementations, only falling back
        // to this one.

        var tmpRoot = GetDropDirRoot();
        _ = Directory.CreateDirectory(tmpRoot);

        // we want to use mkdtemp to create a relatively isolated temp folder we can use.
        // this should prevent other users from abusing a toctou, when one must be present.

        const string MkdTmpDirName = "MonoMod-XXXXXX";

        var needBufferCount = Encoding.UTF8.GetByteCount(tmpRoot) + MkdTmpDirName.Length + 1 + Encoding.UTF8.GetByteCount(fileName) + 7 + 1;
        var buffer = ArrayPool<byte>.Shared.Rent(needBufferCount);
        buffer.AsSpan().Clear();

        // now populate the buffer for mkdtemp
        int pos;
        fixed (byte* pBuffer = buffer)
        {
            fixed (char* pChars = tmpRoot.AsSpan())
            {
                pos = Encoding.UTF8.GetBytes(pChars, tmpRoot.Length, pBuffer, buffer.Length);
            }

            Helpers.DAssert(tmpRoot[tmpRoot.Length - 1] == '/');
            fixed (char* pChars = MkdTmpDirName.AsSpan())
            {
                pos += Encoding.UTF8.GetBytes(pChars, MkdTmpDirName.Length, pBuffer + pos, buffer.Length - pos);
            }
        }
        buffer[pos] = 0;

        // mkdtemp is now ready, prepare it
        Mkdtemp(buffer);

        // now we extend the buffer, this time for mkstemp
        buffer[pos++] = (byte)'/';
        // append the filename
        fixed (byte* pBuffer = buffer)
        fixed (char* pChars = fileName.AsSpan())
        {
            pos += Encoding.UTF8.GetBytes(pChars, fileName.Length, pBuffer + pos, buffer.Length - pos);
        }
        // then .XXXXXX
        buffer[pos++] = (byte)'.';
        buffer.AsSpan(pos, 6).Fill((byte)'X');
        pos += 6;
        buffer[pos] = 0;

        // mkstemp is ready
        var fd = Mkstemp(buffer);

        try
        {
            // populate the output file path
            filePath = Encoding.UTF8.GetString(buffer, 0, pos);
            ArrayPool<byte>.Shared.Return(buffer);
        }
        catch
        {
            CloseFileDescriptor(fd);
            throw;
        }

        MMDbgLog.Trace($"Dropped library at {filePath}");

        return fd;
    }

    /// <summary>
    /// Copies the data in <paramref name="sourceStream"/> to the file referred to 
    /// </summary>
    /// <param name="sourceStream"></param>
    /// <param name="fd"></param>
    protected abstract void CopyToFd(Stream sourceStream, nint fd);

    /// <summary>
    /// Locks the content of the file at <paramref name="fd"/>. This may involve creating a new file handle,
    /// in which case the new file handle is returned and <paramref name="fd"/> is closed. If no new handle
    /// is created, returns <paramref name="fd"/>.
    /// </summary>
    /// <param name="fd">The file handle to lock.</param>
    /// <returns>The created file handle.</returns>
    protected virtual nint LockFileContent(nint fd) => fd;

    /// <summary>
    /// Opens the shared library at <paramref name="fd"/> and <paramref name="filePath"/>.
    /// </summary>
    /// <remarks>
    /// The implementation may require <paramref name="filePath"/> be non null. This path is the same one
    /// </remarks>
    /// <param name="fd">The file descriptor of the file to open.</param>
    /// <param name="filePath">The path of the file to open.</param>
    /// <returns>The handle to the loaded library.</returns>
    protected virtual nint OpenLibrary(nint fd, string? filePath)
    {
        // by default, we require filePath, igornig fd and directly opening it.
        Helpers.Assert(filePath is not null);
        return DynDll.OpenLibrary(filePath);
    }

    /// <summary>
    /// Follows POSIX <c>close(2)</c> rules. Closes the provided OS file descriptor.
    /// </summary>
    /// <param name="fd">The file descriptor to close.</param>
    protected abstract void CloseFileDescriptor(nint fd);

    /// <summary>
    /// Drops the library contained in <paramref name="sourceStream"/> and load the result as a shared library.
    /// </summary>
    /// <param name="sourceStream">The source data to drop.</param>
    /// <param name="fileName">A name to associate with the dropped library.</param>
    /// <returns>The newly loaded library.</returns>
    public nint DropLibrary(Stream sourceStream, string fileName)
    {
        var fd = CreateTempFd(fileName, out var filePath);
        MMDbgLog.Trace($"Opened fd {fd:X}@{filePath} to drop {fileName}");

        try
        {
            // load the data into the fd
            CopyToFd(sourceStream, fd);
            MMDbgLog.Spam($"Native library {fileName} written into {fd:X}@{filePath}");

            // lock it
            var oldFd = fd;
            fd = LockFileContent(fd);
            MMDbgLog.Trace($"Handle {oldFd:X} reopened as {fd:X}");

            // load it
            var lib = OpenLibrary(fd, filePath);
            try
            {
                MMDbgLog.Trace($"Opened {fd:X}@{filePath} as library 0x{lib:X}");

                // then delete it
                if (filePath is not null)
                {
                    File.Delete(filePath);
                }
            }
            catch
            {
                DynDll.CloseLibrary(lib);
                throw;
            }

            return lib;
        }
        finally
        {
            CloseFileDescriptor(fd);
        }
    }

}
