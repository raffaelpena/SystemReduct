using System;
using System.Runtime.InteropServices;

namespace SystemReduct.Native
{
    /// <summary>
    /// Wrapper educativo das APIs nativas nao documentadas do kernel do Windows (ntdll.dll),
    /// exatamente a mesma base utilizada pelo Mem Reduct para limpar listas de memoria
    /// e tambem usada para controlar prioridade de I/O de disco por processo.
    /// </summary>
    public static class NtApi
    {
        // Classes de NtQuerySystemInformation / NtSetSystemInformation
        public const int SystemProcessorPerformanceInformation = 8;        // 0x08 (CPU por nucleo)
        public const int SystemFileCacheInformation = 21;                  // 0x15
        public const int SystemMemoryListInformation = 80;                 // 0x50
        public const int SystemCombinePhysicalMemoryInformation = 130;     // 0x82 (Win10+)
        public const int SystemRegistryReconciliationInformation = 155;    // 0x9B (Win8.1+)

        // Classe de NtSetInformationProcess / NtQueryInformationProcess para Disco (I/O)
        public const int ProcessIoPriority = 33;                           // 0x21

        // Comandos de SystemMemoryListInformation (SYSTEM_MEMORY_LIST_COMMAND)
        public const int MemoryCaptureAccessedBits = 0;
        public const int MemoryCaptureAndResetAccessedBits = 1;
        public const int MemoryEmptyWorkingSets = 2;
        public const int MemoryFlushModifiedList = 3;
        public const int MemoryPurgeStandbyList = 4;
        public const int MemoryPurgeLowPriorityStandbyList = 5;

        // Niveis de prioridade de I/O (IO_PRIORITY_HINT)
        public const int IoPriorityVeryLow = 0;
        public const int IoPriorityLow = 1;
        public const int IoPriorityNormal = 2;
        public const int IoPriorityHigh = 3;

        [StructLayout(LayoutKind.Sequential)]
        public struct SYSTEM_FILECACHE_INFORMATION
        {
            public UIntPtr CurrentSize;
            public UIntPtr PeakSize;
            public uint PageFaultCount;
            public UIntPtr MinimumWorkingSet;
            public UIntPtr MaximumWorkingSet;
            public UIntPtr CurrentSizeIncludingTransitionInPages;
            public UIntPtr PeakSizeIncludingTransitionInPages;
            public uint TransitionRePurposeCount;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MEMORY_COMBINE_INFORMATION_EX
        {
            public IntPtr Handle;
            public UIntPtr PagesCombined;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION
        {
            public long IdleTime;
            public long KernelTime;
            public long UserTime;
            public long DpcTime;
            public long InterruptTime;
            public uint InterruptCount;
            public uint Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SYSTEM_MEMORY_LIST_INFORMATION
        {
            public UIntPtr ZeroPageCount;
            public UIntPtr FreePageCount;
            public UIntPtr ModifiedPageCount;
            public UIntPtr ModifiedNoWritePageCount;
            public UIntPtr BadPageCount;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
            public UIntPtr[] PageCountByPriority;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
            public UIntPtr[] RepurposedPagesByPriority;
            public UIntPtr ModifiedPageCountPageFile;
        }

        [DllImport("ntdll.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern int NtQuerySystemInformation(
            int SystemInformationClass,
            IntPtr SystemInformation,
            int SystemInformationLength,
            out int ReturnLength);

        [DllImport("ntdll.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern int NtSetSystemInformation(
            int SystemInformationClass,
            IntPtr SystemInformation,
            int SystemInformationLength);

        [DllImport("ntdll.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern int NtSetInformationProcess(
            IntPtr ProcessHandle,
            int ProcessInformationClass,
            ref int ProcessInformation,
            int ProcessInformationLength);

        [DllImport("ntdll.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern int NtQueryInformationProcess(
            IntPtr ProcessHandle,
            int ProcessInformationClass,
            out int ProcessInformation,
            int ProcessInformationLength,
            out int ReturnLength);

        public static bool IsSuccess(int ntStatus)
        {
            return ntStatus >= 0;
        }

        public static string FormatNtStatus(int ntStatus)
        {
            uint code = unchecked((uint)ntStatus);
            if (ntStatus == 0) return "0x00000000 (STATUS_SUCCESS)";
            if (code == 0xC0000061) return "0xC0000061 (STATUS_PRIVILEGE_NOT_HELD - Execute como Admin)";
            if (code == 0xC0000022) return "0xC0000022 (STATUS_ACCESS_DENIED)";
            if (code == 0xC0000003) return "0xC0000003 (STATUS_INVALID_INFO_CLASS)";
            if (code == 0xC0000002) return "0xC0000002 (STATUS_NOT_IMPLEMENTED)";
            return string.Format("0x{0:X8}", code);
        }
    }
}
