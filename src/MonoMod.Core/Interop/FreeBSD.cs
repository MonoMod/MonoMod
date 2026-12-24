using MonoMod.Utils;
using System;
using System.Runtime.InteropServices;

namespace MonoMod.Core.Interop
{
    /// <summary>
    /// FreeBSD values which differ from the Linux ones in <see cref="Unix"/>, and FreeBSD specific imports.
    /// </summary>
    internal static unsafe class FreeBSD
    {
        public const string LibProcStat = "libprocstat.so.1";

        public const Unix.MmapFlags MapAnon = (Unix.MmapFlags)0x1000;
        // MAP_FIXED | MAP_EXCL fails instead of replacing an existing mapping
        public const Unix.MmapFlags MapFixedExcl = Unix.MmapFlags.Fixed | (Unix.MmapFlags)0x4000;
        public const Unix.SysconfName ScPageSize = (Unix.SysconfName)47;
        // Unix.PipeFlags.CloseOnExec is the Linux value
        public const Unix.OpenFlags PipeCloseOnExec = (Unix.OpenFlags)0x100000;

        public static byte* ShmAnon => (byte*)(nint)1;

        private const int KernProcPid = 1;
        public const int KvmeProtRead = 0x1;

        // off_t is always 64 bits wide on FreeBSD
        [DllImport(Unix.LibC, CallingConvention = CallingConvention.Cdecl, EntryPoint = "mmap")]
        public static extern nint Mmap(IntPtr addr, nuint length, Unix.Protection prot, Unix.MmapFlags flags, int fd, long offset);

        [DllImport(Unix.LibC, CallingConvention = CallingConvention.Cdecl, EntryPoint = "ftruncate")]
        public static extern int FTruncate(int fd, long length);

        // FreeBSD's dynamic linker exports don't actually exist in any real shared library, and instead only exist in the ambient 
        // global namespace. Trying to resolve them through libc or libdl only ever returns stubs that do not function.
        public const nint RTLD_DEFAULT = -2;

        // note: we can't use field here because we need the backing type to be IntPtr to not die on Mono
        private static IntPtr pDlerror;
        public static delegate* unmanaged[Cdecl]<byte*> Dlerror
        {
            get
            {
                if (pDlerror == IntPtr.Zero)
                {
                    // DynDll, on FreeBSD platforms, always forwards directly to NativeLibrary, which has
                    // the correct behavior for us. 

                    pDlerror = DynDll.GetExport(RTLD_DEFAULT, "dlerror");
                }

                return (delegate* unmanaged[Cdecl]<byte*>)pDlerror;
            }
        }
        private static IntPtr pFdlopen;
        public static delegate* unmanaged[Cdecl]<int, DlopenFlags, void*> Fdlopen
        {
            get
            {
                if (pFdlopen == IntPtr.Zero)
                {
                    // DynDll, on FreeBSD platforms, always forwards directly to NativeLibrary, which has
                    // the correct behavior for us. 

                    pFdlopen = DynDll.GetExport(RTLD_DEFAULT, "fdlopen");
                }

                return (delegate* unmanaged[Cdecl]<int, DlopenFlags, void*>)pFdlopen;
            }
        }

        public enum DlopenFlags : int
        {
            RTLD_LAZY = 0x0001,
            RTLD_NOW = 0x0002,
            RTLD_LOCAL = 0x0000,
            RTLD_GLOBAL = 0x0100,
        }

        /// <summary>
        /// <c>struct dl_phdr_info</c>
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct DlPhdrInfo
        {
            public nuint Addr;
            public PCSTR Name;
            public IntPtr Phdr;
            public ushort Phnum;
            public ulong Adds;
            public ulong Subs;
            public nuint TlsModid;
            public IntPtr TlsData;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int DlIteratePhdrCallback(DlPhdrInfo* info, nuint size, IntPtr data);

        [DllImport(Unix.LibC, CallingConvention = CallingConvention.Cdecl, EntryPoint = "dl_iterate_phdr")]
        public static extern int DlIteratePhdr(IntPtr callback, IntPtr data);

        /// <summary>
        /// <c>struct kinfo_vmentry</c>
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct KinfoVmEntry
        {
            public int StructSize;
            public int Type;
            public ulong Start;
            public ulong End;
            public ulong Offset;
            public ulong VnFileId;
            public uint VnFsidFreeBSD11;
            public int Flags;
            public int Resident;
            public int PrivateResident;
            public int Protection;
            public int RefCount;
            public int ShadowCount;
            public int VnType;
            public ulong VnSize;
            public uint VnRdevFreeBSD11;
            public ushort VnMode;
            public ushort Status;
            public ulong VnFsidOrObject;
            public ulong VnRdev;
            public fixed int Spare[8];
            public fixed byte Path[1024];
        }

        /// <summary>
        /// The parts of <see cref="KinfoVmEntry"/> which are used, as the full struct is large.
        /// </summary>
        public readonly struct VmRegion
        {
            public readonly nint Start;
            public readonly nint End;
            public readonly int Protection;

            public VmRegion(in KinfoVmEntry entry)
            {
                Start = (nint)entry.Start;
                End = (nint)entry.End;
                Protection = entry.Protection;
            }
        }

        [DllImport(Unix.LibC, CallingConvention = CallingConvention.Cdecl, EntryPoint = "getpid")]
        private static extern int GetPid();

        [DllImport(LibProcStat, CallingConvention = CallingConvention.Cdecl, EntryPoint = "procstat_open_sysctl")]
        private static extern IntPtr ProcStatOpenSysctl();

        [DllImport(LibProcStat, CallingConvention = CallingConvention.Cdecl, EntryPoint = "procstat_close")]
        private static extern void ProcStatClose(IntPtr procstat);

        [DllImport(LibProcStat, CallingConvention = CallingConvention.Cdecl, EntryPoint = "procstat_getprocs")]
        private static extern IntPtr ProcStatGetProcs(IntPtr procstat, int what, int arg, uint* count);

        [DllImport(LibProcStat, CallingConvention = CallingConvention.Cdecl, EntryPoint = "procstat_freeprocs")]
        private static extern void ProcStatFreeProcs(IntPtr procstat, IntPtr procs);

        [DllImport(LibProcStat, CallingConvention = CallingConvention.Cdecl, EntryPoint = "procstat_getvmmap")]
        private static extern KinfoVmEntry* ProcStatGetVmMap(IntPtr procstat, IntPtr proc, uint* count);

        [DllImport(LibProcStat, CallingConvention = CallingConvention.Cdecl, EntryPoint = "procstat_freevmmap")]
        private static extern void ProcStatFreeVmMap(IntPtr procstat, KinfoVmEntry* vmmap);

        /// <summary>
        /// Gets the memory map of the current process, sorted by address, or <see langword="null"/> on failure.
        /// </summary>
        public static VmRegion[]? GetVmMap()
        {
            var procstat = ProcStatOpenSysctl();
            if (procstat == IntPtr.Zero)
                return null;

            try
            {
                uint count;
                var proc = ProcStatGetProcs(procstat, KernProcPid, GetPid(), &count);
                if (proc == IntPtr.Zero)
                    return null;

                try
                {
                    var vmmap = ProcStatGetVmMap(procstat, proc, &count);
                    if (vmmap == null)
                        return null;

                    try
                    {
                        var regions = new VmRegion[count];
                        for (var i = 0; i < regions.Length; i++)
                            regions[i] = new VmRegion(in vmmap[i]);
                        return regions;
                    }
                    finally
                    {
                        ProcStatFreeVmMap(procstat, vmmap);
                    }
                }
                finally
                {
                    ProcStatFreeProcs(procstat, proc);
                }
            }
            finally
            {
                ProcStatClose(procstat);
            }
        }
    }
}
