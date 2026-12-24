using MonoMod.Core.Interop;
using MonoMod.Core.Platforms.Memory;
using MonoMod.Core.Utils;
using MonoMod.Utils;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MonoMod.Core.Platforms.Systems
{
    internal sealed class FreeBSDSystem : ISystem, IInitialize<IArchitecture>
    {
        public OSKind Target => OSKind.FreeBSD;

        public SystemFeature Features => SystemFeature.RWXPages | SystemFeature.RXPages;

        private readonly Abi defaultAbi;
        public Abi? DefaultAbi => defaultAbi;

        private readonly nint pageSize;
        private readonly QueryingPagedMemoryAllocator allocator;
        public IMemoryAllocator MemoryAllocator => allocator;

        private readonly int probeReadFd;
        private readonly int probeWriteFd;

        public unsafe FreeBSDSystem()
        {
            if (PlatformDetection.Architecture is not ArchitectureKind.x86_64)
                throw new PlatformNotSupportedException("Only x86_64 is supported on FreeBSD");

            pageSize = (nint)Unix.Sysconf(FreeBSD.ScPageSize);
            allocator = new QueryingPagedMemoryAllocator(new PageAllocator((uint)pageSize));

            var pipefd = stackalloc int[2];
            if (Unix.Pipe2(pipefd, FreeBSD.PipeCloseOnExec) == -1)
            {
                throw new Win32Exception(Unix.Errno);
            }
            probeReadFd = pipefd[0];
            probeWriteFd = pipefd[1];

            defaultAbi = new Abi(
                new[] { SpecialArgumentKind.ReturnBuffer, SpecialArgumentKind.ThisPointer, SpecialArgumentKind.UserArguments },
                SystemVABI.ClassifyAMD64,
                true
            );
        }

        // procfs is usually not mounted, so ask the runtime linker instead
        public unsafe IEnumerable<LoadedModule> EnumerateLoadedModules()
        {
            var modules = new List<LoadedModule>();

            FreeBSD.DlIteratePhdrCallback callback = (info, size, data) =>
            {
                modules.Add(new LoadedModule(info->Addr, info->Name.ToString(), null));
                return 0;
            };

            // runtime marshalling is disabled, so the delegate cannot be passed to the P/Invoke directly
            _ = FreeBSD.DlIteratePhdr(Marshal.GetFunctionPointerForDelegate((Delegate)callback), IntPtr.Zero);
            GC.KeepAlive(callback);

            return modules;
        }

        public IEnumerable<string?> EnumerateLoadedModuleFiles()
        {
            foreach (var module in EnumerateLoadedModules())
            {
                yield return module.FileName;
            }
        }

        // Probe pages with a pipe, like LinuxSystem. Reading the whole vmmap is
        // slow, and this runs for every thunk of every detoured method.
        public nint GetSizeOfReadableMemory(IntPtr start, nint guess)
        {
            var currentPage = start & ~(pageSize - 1);
            if (!PageReadable(currentPage))
            {
                return 0;
            }
            currentPage += pageSize;

            var known = currentPage - start;

            while (known < guess)
            {
                if (!PageReadable(currentPage))
                {
                    return known;
                }
                known += pageSize;
                currentPage += pageSize;
            }

            return known;
        }

        // write(2) fails with EFAULT if the source buffer is not readable
        private unsafe bool PageReadable(nint page)
        {
            if (Unix.Write(probeWriteFd, page, 1) == -1)
            {
                var lastError = Unix.Errno;
                if (lastError == 14)
                { // EFAULT
                    return false;
                }
                throw new Win32Exception(lastError);
            }

            byte garbage;
            if (Unix.Read(probeReadFd, new IntPtr(&garbage), 1) == -1)
            {
                throw new Win32Exception(Unix.Errno);
            }

            return true;
        }

        // Returns the index of the first region ending above the address, or the length if there is none.
        // The regions are sorted and do not overlap. The man pages don't promise this, but
        // the vm_map is ordered by address:
        // https://github.com/freebsd/freebsd-src/blob/96841ea08dcfa84b954a32dc5ae1a26c28966cf4/sys/vm/vm_map.h#L180-L182
        // and the sysctl walks it in that order:
        // https://github.com/freebsd/freebsd-src/blob/96841ea08dcfa84b954a32dc5ae1a26c28966cf4/sys/kern/kern_proc.c#L2651
        private static int FindRegion(FreeBSD.VmRegion[] vmmap, nint address)
        {
            var low = 0;
            var high = vmmap.Length;
            while (low < high)
            {
                var mid = low + (high - low) / 2;
                if (vmmap[mid].End <= address)
                    low = mid + 1;
                else
                    high = mid;
            }

            return low;
        }

        public unsafe void PatchData(PatchTargetKind patchKind, IntPtr patchTarget, ReadOnlySpan<byte> data, Span<byte> backup)
        {
            var prot = Unix.Protection.Read | Unix.Protection.Write;
            if (patchKind == PatchTargetKind.Executable)
            {
                prot |= Unix.Protection.Execute;
            }
            Protect(patchTarget, data.Length, prot);

            var target = new Span<byte>((void*)patchTarget, data.Length);
            _ = target.TryCopyTo(backup);
            data.CopyTo(target);

            if (patchKind is PatchTargetKind.Executable)
            {
                FlushInstructionCache(patchTarget, (nuint)target.Length);
            }
        }

        private void Protect(nint addr, nint size, Unix.Protection prot)
        {
            var start = addr & ~(pageSize - 1);
            if (Unix.Mprotect(start, (nuint)(size + (addr - start)), prot) != 0)
            {
                throw new Win32Exception(Unix.Errno);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void FlushInstructionCache(IntPtr address, nuint size)
        {
            // nothing to do on x86_64, having made the call is enough
        }

        private sealed class PageAllocator : QueryingMemoryPageAllocatorBase
        {
            public override uint PageSize { get; }

            public PageAllocator(uint pageSize)
            {
                PageSize = pageSize;
            }

            public override bool TryQueryPage(IntPtr pageAddr, out bool isFree, out IntPtr allocBase, out nint allocSize)
            {
                var vmmap = FreeBSD.GetVmMap();
                if (vmmap is null)
                {
                    isFree = false;
                    allocBase = IntPtr.Zero;
                    allocSize = 0;
                    return false;
                }

                nint address = pageAddr;
                var index = FindRegion(vmmap, address);
                if (index < vmmap.Length && vmmap[index].Start <= address)
                {
                    isFree = false;
                    allocBase = vmmap[index].Start;
                    allocSize = vmmap[index].End - vmmap[index].Start;
                    return true;
                }

                // free space spans from the end of the prior region to the start of the next one
                var freeStart = index > 0 ? vmmap[index - 1].End : 0;
                var freeEnd = index < vmmap.Length ? vmmap[index].Start : (nint)(IntPtr.Size == 8 ? long.MaxValue : int.MaxValue);
                isFree = true;
                allocBase = freeStart;
                allocSize = freeEnd - freeStart;
                return true;
            }

            public override bool TryAllocatePage(nint size, bool executable, out IntPtr allocated)
                => TryMap(IntPtr.Zero, size, executable, FreeBSD.MapAnon, out allocated);

            public override bool TryAllocatePage(IntPtr pageAddr, nint size, bool executable, out IntPtr allocated)
                => TryMap(pageAddr, size, executable, FreeBSD.MapAnon | FreeBSD.MapFixedExcl, out allocated);

            private static bool TryMap(IntPtr addr, nint size, bool executable, Unix.MmapFlags flags, out IntPtr allocated)
            {
                var prot = Unix.Protection.Read | Unix.Protection.Write;
                if (executable)
                    prot |= Unix.Protection.Execute;

                allocated = FreeBSD.Mmap(addr, (nuint)size, prot, Unix.MmapFlags.Private | flags, -1, 0);
                if (allocated != (IntPtr)(-1))
                    return true;

                allocated = IntPtr.Zero;
                return false;
            }

            public override bool TryFreePage(IntPtr pageAddr, [NotNullWhen(false)] out string? errorMsg)
            {
                if (Unix.Munmap(pageAddr, PageSize) != 0)
                {
                    errorMsg = new Win32Exception(Unix.Errno).Message;
                    return false;
                }

                errorMsg = null;
                return true;
            }
        }

        private IArchitecture? arch;
        void IInitialize<IArchitecture>.Initialize(IArchitecture value)
        {
            arch = value;
        }

        private readonly object nehInitLock = new();
        private PosixExceptionHelper? lazyNativeExceptionHelper;
        public INativeExceptionHelper? NativeExceptionHelper
            => Helpers.GetOrInitWithLock(ref lazyNativeExceptionHelper, nehInitLock, static self => self.CreateNativeExceptionHelper(), this);

        private static ReadOnlySpan<byte> NEHTempl => "/tmp/mm-exhelper.so.XXXXXX"u8;

        private PosixExceptionHelper CreateNativeExceptionHelper()
        {
            Helpers.Assert(arch is not null);

            // The Linux helper only needs the System V ABI, the libgcc_s unwinder and unversioned
            // libc/pthread symbols, all of which FreeBSD's base system provides.
            const string soname = "exhelper_linux_x86_64.so";

            IntPtr lib;
            using (var embedded = Assembly.GetExecutingAssembly().GetManifestResourceStream(soname))
            {
                Helpers.Assert(embedded is not null);
                lib = FreeBSDNativeLibraryDrop.Instance.DropLibrary(embedded, soname);
            }

            return PosixExceptionHelper.CreateHelper(arch, lib);
        }

        private sealed class FreeBSDNativeLibraryDrop : UnixNativeLibraryDrop
        {
            public new static readonly FreeBSDNativeLibraryDrop Instance = new();

            protected unsafe override nint CreateTempFd(string fileName, out string? filePath)
            {
                // FreeBSD has SHM_ANON which lets us create a shared memory object a la Linux's memfd
                MMDbgLog.Trace($"Trying shm_open(SHM_ANON) to drop {fileName}");
                var fd = Unix.ShmOpen(FreeBSD.ShmAnon, Unix.OpenFlags.ReadWrite, 0x180);
                if (fd != -1)
                {
                    // we succeeded
                    filePath = null;
                    return fd;
                }

                MMDbgLog.Warning($"shm_open failed with errno={Unix.Errno}, using normal tempfs");
                return base.CreateTempFd(fileName, out filePath);
            }

            protected override void CopyToFd(Stream sourceStream, nint fd)
            {
                // update the size before using the base class's write loop
                if (FreeBSD.FTruncate((int)fd, sourceStream.Length) != 0)
                {
                    var errno = Unix.Errno;
                    var ex = new Win32Exception(errno);
                    MMDbgLog.Error($"ftruncate({fd}, {sourceStream.Length}) failed with errno={errno}: {ex}");
                    throw ex;
                }

                base.CopyToFd(sourceStream, fd);
            }

            protected unsafe override nint OpenLibrary(nint fd, string? filePath)
            {
                // FreeBSD has fdlopen that just does this for us
                var result = FreeBSD.Fdlopen((int)fd, FreeBSD.DlopenFlags.RTLD_NOW | FreeBSD.DlopenFlags.RTLD_LOCAL);
                if (result == null)
                {
                    var pMessage = FreeBSD.Dlerror();
                    var message = Marshal.PtrToStringAnsi((IntPtr)pMessage);
                    MMDbgLog.Error($"fdlopen({fd}) failed with '{message}'");
                    throw new Win32Exception(message);
                }

                return (nint)result;
            }
        }

        public IntPtr GetNativeJitHookConfig(uint runtimeId, int runtimeMajMin)
        {
            throw new NotImplementedException();
        }
    }
}
