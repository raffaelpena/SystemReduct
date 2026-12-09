using System;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SystemReduct.Native
{
    /// <summary>
    /// APIs Win32 (kernel32, advapi32, psapi, user32) para:
    /// - Privilegios de token (SeProfileSingleProcessPrivilege, SeIncreaseQuotaPrivilege, SeDebugPrivilege)
    /// - Limite de CPU por Job Objects (JobObjectCpuRateControlInformation)
    /// - EcoQoS / Modo Eficiencia do Windows 11 (ProcessPowerThrottling)
    /// - Limpeza de Working Set por processo (EmptyWorkingSet)
    /// - Leitura de memoria global e janela em primeiro plano
    /// </summary>
    public static class Kernel32Api
    {
        // Privilegios necessarios para chamadas de kernel (igual ao Mem Reduct)
        public const string SE_PROFILE_SINGLE_PROCESS_NAME = "SeProfileSingleProcessPrivilege";
        public const string SE_INCREASE_QUOTA_NAME = "SeIncreaseQuotaPrivilege";
        public const string SE_DEBUG_NAME = "SeDebugPrivilege";

        public const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
        public const uint TOKEN_QUERY = 0x0008;
        public const uint SE_PRIVILEGE_ENABLED = 0x00000002;
        public const int TokenIntegrityLevel = 25;
        public const uint SECURITY_MANDATORY_LOW_RID = 0x00001000;
        public const uint SECURITY_MANDATORY_MEDIUM_RID = 0x00002000;
        public const uint SECURITY_MANDATORY_HIGH_RID = 0x00003000;
        public const uint SECURITY_MANDATORY_SYSTEM_RID = 0x00004000;
        public const int ERROR_ALREADY_EXISTS = 183;

        // Access flags para OpenProcess
        public const uint PROCESS_SET_INFORMATION = 0x0200;
        public const uint PROCESS_QUERY_INFORMATION = 0x0400;
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint PROCESS_SET_QUOTA = 0x0100;
        public const uint PROCESS_TERMINATE = 0x0001;

        // EcoQoS (Windows 10 1709+ / Windows 11 Efficiency Mode)
        public const int ProcessPowerThrottling = 4;
        public const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
        public const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;

        // Job Objects CPU Rate Control
        public const int JobObjectCpuRateControlInformation = 15;
        public const uint JOB_OBJECT_CPU_RATE_CONTROL_ENABLE = 0x1;
        public const uint JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP = 0x4;

        // Prioridades de processo
        public const uint IDLE_PRIORITY_CLASS = 0x00000040;
        public const uint BELOW_NORMAL_PRIORITY_CLASS = 0x00004000;
        public const uint NORMAL_PRIORITY_CLASS = 0x00000020;
        public const uint ABOVE_NORMAL_PRIORITY_CLASS = 0x00008000;
        public const uint HIGH_PRIORITY_CLASS = 0x00000080;

        // Constantes seguras de manipulacao de arquivos/handles (protecao contra ReparsePoint/TOCTOU)
        public static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);
        public const uint GENERIC_READ = 0x80000000;
        public const uint DELETE_ACCESS = 0x00010000;
        public const uint READ_CONTROL = 0x00020000;
        public const uint FILE_LIST_DIRECTORY = 0x00000001;
        public const uint FILE_READ_ATTRIBUTES = 0x00000080;
        public const int SE_FILE_OBJECT = 1;
        public const int SE_KERNEL_OBJECT = 6;
        public const uint OWNER_SECURITY_INFORMATION = 0x00000001;
        public const uint DACL_SECURITY_INFORMATION = 0x00000004;
        public const uint LABEL_SECURITY_INFORMATION = 0x00000010;
        public const uint FILE_SHARE_READ = 0x00000001;
        public const uint FILE_SHARE_WRITE = 0x00000002;
        public const uint FILE_SHARE_DELETE = 0x00000004;
        public const uint OPEN_EXISTING = 3;
        public const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
        public const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400;
        public const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
        public const uint FILE_FLAG_OPEN_REPARSE_POINT = 0x00200000;
        public const uint FILE_NAME_NORMALIZED = 0x0;
        public const int FileDispositionInfo = 4;

        [StructLayout(LayoutKind.Sequential)]
        public struct LUID
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct TOKEN_PRIVILEGES
        {
            public uint PrivilegeCount;
            public LUID Luid;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PROCESS_POWER_THROTTLING_STATE
        {
            public uint Version;
            public uint ControlMask;
            public uint StateMask;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
        {
            public uint ControlFlags;
            public uint CpuRate; // 1 a 10000 (ex: 2500 = 25% de CPU)
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct FILETIME
        {
            public uint dwLowDateTime;
            public uint dwHighDateTime;

            public ulong ToUInt64()
            {
                return ((ulong)dwHighDateTime << 32) | dwLowDateTime;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct PERFORMANCE_INFORMATION
        {
            public uint cb;
            public UIntPtr CommitTotal;
            public UIntPtr CommitLimit;
            public UIntPtr CommitPeak;
            public UIntPtr PhysicalTotal;
            public UIntPtr PhysicalAvailable;
            public UIntPtr SystemCache;
            public UIntPtr KernelTotal;
            public UIntPtr KernelPaged;
            public UIntPtr KernelNonpaged;
            public UIntPtr PageSize;
            public uint HandleCount;
            public uint ProcessCount;
            public uint ThreadCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BY_HANDLE_FILE_INFORMATION
        {
            public uint FileAttributes;
            public FILETIME CreationTime;
            public FILETIME LastAccessTime;
            public FILETIME LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct FILE_DISPOSITION_INFO
        {
            public byte DeleteFile;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SECURITY_ATTRIBUTES
        {
            public int nLength;
            public IntPtr lpSecurityDescriptor;
            [MarshalAs(UnmanagedType.Bool)]
            public bool bInheritHandle;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern IntPtr CreateMutexW(
            ref SECURITY_ATTRIBUTES lpMutexAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool bInitialOwner,
            string lpName);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern IntPtr CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern uint GetFinalPathNameByHandleW(
            IntPtr hFile,
            StringBuilder lpszFilePath,
            uint cchFilePath,
            uint dwFlags);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern bool GetFileInformationByHandle(
            IntPtr hFile,
            out BY_HANDLE_FILE_INFORMATION lpFileInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern bool SetFileInformationByHandle(
            IntPtr hFile,
            int FileInformationClass,
            ref FILE_DISPOSITION_INFO lpFileInformation,
            uint dwBufferSize);

        [DllImport("advapi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern uint GetSecurityInfo(
            IntPtr handle,
            int objectType,
            uint securityInfo,
            out IntPtr sidOwner,
            out IntPtr sidGroup,
            out IntPtr dacl,
            out IntPtr sacl,
            out IntPtr securityDescriptor);

        [DllImport("advapi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern uint GetSecurityDescriptorLength(IntPtr pSecurityDescriptor);

        [DllImport("advapi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern uint SetSecurityInfo(
            IntPtr handle,
            int objectType,
            uint securityInfo,
            IntPtr sidOwner,
            IntPtr sidGroup,
            IntPtr dacl,
            IntPtr sacl);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
            string stringSecurityDescriptor,
            uint stringSDRevision,
            out IntPtr securityDescriptor,
            out uint securityDescriptorSize);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern bool ConvertSecurityDescriptorToStringSecurityDescriptorW(
            IntPtr securityDescriptor,
            uint requestedStringSDRevision,
            uint securityInformation,
            out IntPtr stringSecurityDescriptor,
            out uint stringSecurityDescriptorLen);

        [DllImport("advapi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern bool GetSecurityDescriptorSacl(
            IntPtr pSecurityDescriptor,
            out bool lpbSaclPresent,
            out IntPtr pSacl,
            out bool lpbSaclDefaulted);

        [DllImport("advapi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern bool GetTokenInformation(
            IntPtr TokenHandle,
            int TokenInformationClass,
            IntPtr TokenInformation,
            uint TokenInformationLength,
            out uint ReturnLength);

        [DllImport("advapi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern IntPtr GetSidSubAuthorityCount(IntPtr pSid);

        [DllImport("advapi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern IntPtr GetSidSubAuthority(IntPtr pSid, uint nSubAuthority);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern bool LookupPrivilegeValue(string lpSystemName, string lpName, out LUID lpLuid);

        [DllImport("advapi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern bool AdjustTokenPrivileges(
            IntPtr TokenHandle,
            bool DisableAllPrivileges,
            ref TOKEN_PRIVILEGES NewState,
            uint BufferLength,
            IntPtr PreviousState,
            IntPtr ReturnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

        [DllImport("psapi.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern bool EmptyWorkingSet(IntPtr hProcess);

        [DllImport("psapi.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern bool GetPerformanceInfo(out PERFORMANCE_INFORMATION pPerformanceInformation, uint cb);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern bool GetProcessIoCounters(IntPtr hProcess, out IO_COUNTERS lpIoCounters);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern bool SetProcessWorkingSetSizeEx(
            IntPtr hProcess,
            IntPtr dwMinimumWorkingSetSize,
            IntPtr dwMaximumWorkingSetSize,
            uint Flags);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern bool SetPriorityClass(IntPtr hProcess, uint dwPriorityClass);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern bool SetProcessInformation(
            IntPtr hProcess,
            int ProcessInformationClass,
            ref PROCESS_POWER_THROTTLING_STATE ProcessInformation,
            int ProcessInformationSize);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern bool SetInformationJobObject(
            IntPtr hJob,
            int JobObjectInfoClass,
            ref JOBOBJECT_CPU_RATE_CONTROL_INFORMATION lpJobObjectInfo,
            uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern IntPtr LocalFree(IntPtr hMem);

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int lpdwProcessId);

        [DllImport("user32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern bool DestroyIcon(IntPtr handle);

        /// <summary>
        /// Le Owner e DACL diretamente de um handle de arquivo/diretorio ja aberto (via GetSecurityInfo),
        /// eliminando re-resolucao de caminho textual (TOCTOU). Requer READ_CONTROL no handle.
        /// </summary>
        public static bool TryGetSecurityDescriptorFromHandle(
            IntPtr handle,
            bool isDirectory,
            out FileSystemSecurity security,
            out int win32Error)
        {
            security = null;
            win32Error = 0;

            if (handle == IntPtr.Zero || handle == INVALID_HANDLE_VALUE)
            {
                win32Error = 6; // ERROR_INVALID_HANDLE
                return false;
            }

            IntPtr sidOwner;
            IntPtr sidGroup;
            IntPtr dacl;
            IntPtr sacl;
            IntPtr pSd = IntPtr.Zero;

            uint rc = GetSecurityInfo(
                handle,
                SE_FILE_OBJECT,
                OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION,
                out sidOwner,
                out sidGroup,
                out dacl,
                out sacl,
                out pSd);

            if (rc != 0 || pSd == IntPtr.Zero)
            {
                win32Error = unchecked((int)rc);
                if (pSd != IntPtr.Zero) LocalFree(pSd);
                return false;
            }

            try
            {
                uint sdLen = GetSecurityDescriptorLength(pSd);
                if (sdLen == 0 || sdLen > 1024 * 1024)
                {
                    win32Error = 1338; // ERROR_INVALID_SECURITY_DESCR
                    return false;
                }

                byte[] sdBytes = new byte[sdLen];
                Marshal.Copy(pSd, sdBytes, 0, (int)sdLen);

                FileSystemSecurity result = isDirectory
                    ? (FileSystemSecurity)new DirectorySecurity()
                    : (FileSystemSecurity)new FileSecurity();

                result.SetSecurityDescriptorBinaryForm(sdBytes, AccessControlSections.Owner | AccessControlSections.Access);
                security = result;
                return true;
            }
            catch
            {
                win32Error = 1338;
                return false;
            }
            finally
            {
                LocalFree(pSd);
            }
        }

        /// <summary>
        /// Aplica Mandatory Integrity Label Medium com NO_WRITE_UP (S:(ML;;NW;;;ME)) a um objeto kernel
        /// (como um Mutex nomeado) usando LABEL_SECURITY_INFORMATION (nao requer SeSecurityPrivilege),
        /// permitindo compartilhamento entre processos elevados (High) e padrao (Medium) do mesmo usuario.
        /// </summary>
        public static bool TryApplyMediumIntegrityLabelToKernelObject(IntPtr handle, out int win32Error)
        {
            win32Error = 0;
            if (handle == IntPtr.Zero || handle == INVALID_HANDLE_VALUE)
            {
                win32Error = 6; // ERROR_INVALID_HANDLE
                return false;
            }

            IntPtr pSd = IntPtr.Zero;
            uint sdSize;
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW("S:(ML;;NW;;;ME)", 1, out pSd, out sdSize) || pSd == IntPtr.Zero)
            {
                win32Error = Marshal.GetLastWin32Error();
                return false;
            }

            try
            {
                bool saclPresent;
                IntPtr pSacl;
                bool saclDefaulted;
                if (!GetSecurityDescriptorSacl(pSd, out saclPresent, out pSacl, out saclDefaulted) || !saclPresent || pSacl == IntPtr.Zero)
                {
                    win32Error = 1338; // ERROR_INVALID_SECURITY_DESCR
                    return false;
                }

                uint rc = SetSecurityInfo(
                    handle,
                    SE_KERNEL_OBJECT,
                    LABEL_SECURITY_INFORMATION,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    pSacl);

                win32Error = unchecked((int)rc);
                return rc == 0;
            }
            finally
            {
                LocalFree(pSd);
            }
        }

        /// <summary>
        /// Consulta diretamente no kernel o SDDL de DACL e Mandatory Integrity Label de um objeto kernel
        /// (ex.: Mutex nomeado) para confirmar as permissoes efetivamente aplicadas.
        /// </summary>
        public static bool TryGetKernelObjectSddl(IntPtr handle, out string sddl, out int win32Error)
        {
            byte[] sdBinary;
            return TryGetKernelObjectSecurityInfo(handle, out sdBinary, out sddl, out win32Error);
        }

        /// <summary>
        /// Consulta diretamente no kernel o descritor binario (DACL + Mandatory Integrity Label) e o SDDL
        /// de um objeto kernel em uma unica chamada a GetSecurityInfo, permitindo comparacao binaria de SIDs
        /// independente de aliases SDDL (como LA, LG, SY, LS, NS).
        /// </summary>
        public static bool TryGetKernelObjectSecurityInfo(
            IntPtr handle,
            out byte[] sdBinary,
            out string sddl,
            out int win32Error)
        {
            sdBinary = null;
            sddl = null;
            win32Error = 0;
            if (handle == IntPtr.Zero || handle == INVALID_HANDLE_VALUE)
            {
                win32Error = 6; // ERROR_INVALID_HANDLE
                return false;
            }

            IntPtr sidOwner;
            IntPtr sidGroup;
            IntPtr dacl;
            IntPtr sacl;
            IntPtr pSd = IntPtr.Zero;

            uint secInfo = DACL_SECURITY_INFORMATION | LABEL_SECURITY_INFORMATION;
            uint rc = GetSecurityInfo(
                handle,
                SE_KERNEL_OBJECT,
                secInfo,
                out sidOwner,
                out sidGroup,
                out dacl,
                out sacl,
                out pSd);

            if (rc != 0 || pSd == IntPtr.Zero)
            {
                win32Error = unchecked((int)rc);
                if (pSd != IntPtr.Zero) LocalFree(pSd);
                return false;
            }

            try
            {
                uint sdLen = GetSecurityDescriptorLength(pSd);
                if (sdLen == 0 || sdLen > 1024 * 1024)
                {
                    win32Error = 1338; // ERROR_INVALID_SECURITY_DESCR
                    return false;
                }

                byte[] copied = new byte[sdLen];
                Marshal.Copy(pSd, copied, 0, (int)sdLen);

                IntPtr pStr = IntPtr.Zero;
                uint strLen;
                if (!ConvertSecurityDescriptorToStringSecurityDescriptorW(pSd, 1, secInfo, out pStr, out strLen) || pStr == IntPtr.Zero)
                {
                    win32Error = Marshal.GetLastWin32Error();
                    return false;
                }

                try
                {
                    sddl = Marshal.PtrToStringUni(pStr);
                    if (string.IsNullOrEmpty(sddl))
                    {
                        win32Error = 1338;
                        return false;
                    }
                    sdBinary = copied;
                    return true;
                }
                finally
                {
                    LocalFree(pStr);
                }
            }
            finally
            {
                LocalFree(pSd);
            }
        }

        /// <summary>
        /// Inspeciona a DACL binaria (RawSecurityDescriptor) e a Mandatory Integrity Label de um Mutex:
        /// - Compara SIDs via SecurityIdentifier.Equals() (imune a aliases SDDL como LA/LG/SY/LS/NS).
        /// - Avalia ACEs Allow e Deny (explicitas e herdadas) na ordem canonica da DACL.
        /// - Exige SYNCHRONIZE | MUTEX_MODIFY_STATE efetivos para expectedUserSid.
        /// - Rejeita DACL nula, ACEs desconhecidas e permissoes amplas nao autorizadas (WD/AU/BU/outros usuarios).
        /// - Rejeita Mandatory Integrity Label acima de Medium (HI/SI) ou ausente (fail-closed).
        /// </summary>
        public static bool EvaluateMutexSecurityDescriptor(
            byte[] sdBinary,
            string sddl,
            SecurityIdentifier expectedUserSid,
            out bool grantsExpectedUser,
            out bool hasUnauthorizedAccess,
            out bool labelBlocksMedium,
            out string diagnostic)
        {
            grantsExpectedUser = false;
            hasUnauthorizedAccess = false;
            labelBlocksMedium = true;
            diagnostic = null;

            if (expectedUserSid == null)
            {
                diagnostic = "SID de usuario esperado e nulo.";
                return false;
            }

            if (sdBinary == null || sdBinary.Length == 0)
            {
                diagnostic = "Descritor binario do Mutex vazio ou nulo.";
                return false;
            }

            const int SYNCHRONIZE = 0x00100000;
            const int MUTEX_MODIFY_STATE = 0x00000001;
            const int REQUIRED_MUTEX_RIGHTS = SYNCHRONIZE | MUTEX_MODIFY_STATE;

            try
            {
                RawSecurityDescriptor rsd = new RawSecurityDescriptor(sdBinary, 0);

                // DACL ausente/nula no Windows concede acesso irrestrito a Everyone -> fail-closed
                if ((rsd.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0 || rsd.DiscretionaryAcl == null)
                {
                    hasUnauthorizedAccess = true;
                    diagnostic = "DACL ausente ou nula no descritor do Mutex (acesso irrestrito).";
                    return false;
                }

                SecurityIdentifier worldSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
                SecurityIdentifier authUsersSid = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
                SecurityIdentifier localSystemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);

                int allowedForUser = 0;
                int deniedForUser = 0;

                for (int i = 0; i < rsd.DiscretionaryAcl.Count; i++)
                {
                    GenericAce rawAce = rsd.DiscretionaryAcl[i];
                    if (rawAce == null) continue;
                    if ((rawAce.AceFlags & AceFlags.InheritOnly) != 0) continue;

                    CommonAce ace = rawAce as CommonAce;
                    if (ace == null)
                    {
                        hasUnauthorizedAccess = true;
                        diagnostic = "ACE nao-padrao encontrada na DACL do Mutex; recusado em modo fail-closed.";
                        return false;
                    }

                    if (ace.AceQualifier != AceQualifier.AccessAllowed && ace.AceQualifier != AceQualifier.AccessDenied)
                    {
                        continue;
                    }

                    int effectiveMask = MapMutexGenericRights(ace.AccessMask);
                    if (effectiveMask == 0) continue;

                    SecurityIdentifier aceSid = ace.SecurityIdentifier;
                    if (aceSid == null)
                    {
                        hasUnauthorizedAccess = true;
                        diagnostic = "ACE sem SID valido na DACL do Mutex.";
                        return false;
                    }

                    bool appliesToExpectedUser =
                        aceSid.Equals(expectedUserSid) ||
                        (ace.AceQualifier == AceQualifier.AccessDenied &&
                         (aceSid.Equals(worldSid) || aceSid.Equals(authUsersSid)));

                    if (ace.AceQualifier == AceQualifier.AccessDenied)
                    {
                        if (appliesToExpectedUser)
                        {
                            deniedForUser |= (effectiveMask & ~allowedForUser);
                        }
                    }
                    else if (ace.AceQualifier == AceQualifier.AccessAllowed)
                    {
                        if (aceSid.Equals(expectedUserSid))
                        {
                            allowedForUser |= (effectiveMask & ~deniedForUser);
                        }
                        else if (!IsAllowedAuxiliaryMutexSid(aceSid, localSystemSid))
                        {
                            hasUnauthorizedAccess = true;
                            diagnostic = "DACL do Mutex concede permissao nao autorizada para SID " + aceSid.Value + " (mask=0x" + effectiveMask.ToString("X") + ").";
                        }
                    }
                }

                grantsExpectedUser = ((allowedForUser & REQUIRED_MUTEX_RIGHTS) == REQUIRED_MUTEX_RIGHTS);

                // Avaliacao da Mandatory Integrity Label: exige Medium (ME) ou Low (LW), rejeita HI/SI ou ausente
                if (string.IsNullOrEmpty(sddl))
                {
                    labelBlocksMedium = true;
                }
                else
                {
                    bool hasBlockingLabel =
                        sddl.IndexOf(";HI)", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        sddl.IndexOf(";SI)", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        sddl.IndexOf("S-1-16-12288", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        sddl.IndexOf("S-1-16-16384", StringComparison.OrdinalIgnoreCase) >= 0;

                    bool hasAccessibleLabel =
                        sddl.IndexOf(";ME)", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        sddl.IndexOf(";LW)", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        sddl.IndexOf("S-1-16-8192", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        sddl.IndexOf("S-1-16-4096", StringComparison.OrdinalIgnoreCase) >= 0;

                    labelBlocksMedium = hasBlockingLabel || !hasAccessibleLabel;
                }

                if (!grantsExpectedUser && string.IsNullOrEmpty(diagnostic))
                {
                    diagnostic = "DACL efetiva do Mutex nao concede SYNCHRONIZE|MUTEX_MODIFY_STATE ao SID " + expectedUserSid.Value + ".";
                }
                else if (labelBlocksMedium && string.IsNullOrEmpty(diagnostic))
                {
                    diagnostic = "Mandatory Integrity Label do Mutex bloqueia processos Medium ou esta ausente (SDDL=" + (sddl ?? "") + ").";
                }

                return grantsExpectedUser && !hasUnauthorizedAccess && !labelBlocksMedium;
            }
            catch (Exception ex)
            {
                hasUnauthorizedAccess = true;
                labelBlocksMedium = true;
                diagnostic = "Falha ao analisar descritor binario do Mutex: " + ex.Message;
                return false;
            }
        }

        private static int MapMutexGenericRights(int accessMask)
        {
            const int GENERIC_ALL = unchecked((int)0x10000000);
            const int GENERIC_EXECUTE = 0x20000000;
            const int GENERIC_WRITE = 0x40000000;
            const int GENERIC_READ = unchecked((int)0x80000000);

            const int STANDARD_RIGHTS_READ = 0x00020000;
            const int SYNCHRONIZE = 0x00100000;
            const int MUTEX_MODIFY_STATE = 0x00000001;
            const int MUTEX_ALL_ACCESS = 0x001F0001;

            int mapped = accessMask & 0x0FFFFFFF;
            if ((accessMask & GENERIC_ALL) != 0) mapped |= MUTEX_ALL_ACCESS;
            if ((accessMask & GENERIC_READ) != 0) mapped |= (STANDARD_RIGHTS_READ | SYNCHRONIZE);
            if ((accessMask & GENERIC_WRITE) != 0) mapped |= (STANDARD_RIGHTS_READ | MUTEX_MODIFY_STATE);
            if ((accessMask & GENERIC_EXECUTE) != 0) mapped |= (STANDARD_RIGHTS_READ | SYNCHRONIZE);
            return mapped;
        }

        private static bool IsAllowedAuxiliaryMutexSid(SecurityIdentifier sid, SecurityIdentifier localSystemSid)
        {
            if (sid == null) return false;
            if (sid.Equals(localSystemSid)) return true;

            // Permite apenas SIDs auxiliares de sessao/sandbox herdados pelo proprio kernel (Logon SID S-1-5-5-* e AppContainer S-1-15-2-*)
            string s = sid.Value;
            if (s.StartsWith("S-1-5-5-", StringComparison.OrdinalIgnoreCase)) return true;
            if (s.StartsWith("S-1-15-2-", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        /// <summary>
        /// Consulta o nivel real de Mandatory Integrity do processo atual diretamente no token do Windows
        /// (Low=0x1000, Medium=0x2000, High=0x3000, System=0x4000), sem depender de strings localizadas.
        /// </summary>
        public static bool TryGetCurrentProcessIntegrityLevel(out uint integrityRid, out string levelName)
        {
            integrityRid = 0;
            levelName = "Unknown";

            IntPtr hToken = IntPtr.Zero;
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out hToken) || hToken == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                uint needed = 0;
                GetTokenInformation(hToken, TokenIntegrityLevel, IntPtr.Zero, 0, out needed);
                if (needed == 0 || needed > 65536)
                {
                    return false;
                }

                IntPtr buf = Marshal.AllocHGlobal((int)needed);
                try
                {
                    if (!GetTokenInformation(hToken, TokenIntegrityLevel, buf, needed, out needed))
                    {
                        return false;
                    }

                    IntPtr pSid = Marshal.ReadIntPtr(buf, 0);
                    if (pSid == IntPtr.Zero) return false;

                    IntPtr pCount = GetSidSubAuthorityCount(pSid);
                    if (pCount == IntPtr.Zero) return false;

                    byte count = Marshal.ReadByte(pCount);
                    if (count == 0) return false;

                    IntPtr pRid = GetSidSubAuthority(pSid, (uint)(count - 1));
                    if (pRid == IntPtr.Zero) return false;

                    integrityRid = unchecked((uint)Marshal.ReadInt32(pRid));
                    if (integrityRid >= SECURITY_MANDATORY_SYSTEM_RID) levelName = "System";
                    else if (integrityRid >= SECURITY_MANDATORY_HIGH_RID) levelName = "High";
                    else if (integrityRid >= SECURITY_MANDATORY_MEDIUM_RID) levelName = "Medium";
                    else if (integrityRid >= SECURITY_MANDATORY_LOW_RID) levelName = "Low";
                    else levelName = "Untrusted";
                    return true;
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
            finally
            {
                CloseHandle(hToken);
            }
        }

        /// <summary>
        /// AUD3.4-LOW-01: Cria atomicamente um Mutex nomeado via CreateMutexW com SECURITY_ATTRIBUTES
        /// contendo DACL exclusiva do usuario atual (FullControl) e Mandatory Integrity Label Medium
        /// (S:(ML;;NW;;;ME)) em processos Medium/High (ou Low em sandbox Low Integrity), eliminando a
        /// janela de corrida entre criacao do objeto e aplicacao posterior do label.
        /// </summary>
        public static bool TryCreateCrossProcessMutexAtomic(
            string mutexName,
            string userSid,
            out SafeWaitHandle handle,
            out bool createdNew,
            out int win32Error)
        {
            handle = null;
            createdNew = false;
            win32Error = 0;

            if (string.IsNullOrEmpty(mutexName) || string.IsNullOrEmpty(userSid))
            {
                win32Error = 87; // ERROR_INVALID_PARAMETER
                return false;
            }

            uint currentRid;
            string currentLevel;
            bool gotIntegrity = TryGetCurrentProcessIntegrityLevel(out currentRid, out currentLevel);
            // Em processos Low Integrity (ex.: sandbox AppContainer), o kernel nao permite criar
            // objeto com label superior (ME); usa LW apenas quando comprovadamente abaixo de Medium.
            string targetLabel = (gotIntegrity && currentRid < SECURITY_MANDATORY_MEDIUM_RID) ? "LW" : "ME";
            string sddl = "D:(A;;FA;;;" + userSid + ")S:(ML;;NW;;;" + targetLabel + ")";

            IntPtr pSd = IntPtr.Zero;
            uint sdSize;
            if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out pSd, out sdSize) || pSd == IntPtr.Zero)
            {
                win32Error = Marshal.GetLastWin32Error();
                if (pSd != IntPtr.Zero) LocalFree(pSd);
                return false;
            }

            try
            {
                SECURITY_ATTRIBUTES sa = new SECURITY_ATTRIBUTES();
                sa.nLength = Marshal.SizeOf(typeof(SECURITY_ATTRIBUTES));
                sa.lpSecurityDescriptor = pSd;
                sa.bInheritHandle = false;

                IntPtr hMutex = CreateMutexW(ref sa, false, mutexName);
                int lastErr = Marshal.GetLastWin32Error();

                if (hMutex == IntPtr.Zero || hMutex == INVALID_HANDLE_VALUE)
                {
                    win32Error = lastErr;
                    return false;
                }

                handle = new SafeWaitHandle(hMutex, true);
                createdNew = (lastErr != ERROR_ALREADY_EXISTS);
                win32Error = 0;
                return true;
            }
            finally
            {
                LocalFree(pSd);
            }
        }

        /// <summary>
        /// Resolve o caminho canonico final de um handle aberto diretamente pelo kernel do Windows.
        /// Retorna null em caso de erro.
        /// </summary>
        public static string GetFinalPathFromHandle(IntPtr handle)
        {
            if (handle == IntPtr.Zero || handle == INVALID_HANDLE_VALUE) return null;

            StringBuilder sb = new StringBuilder(512);
            uint len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, FILE_NAME_NORMALIZED);
            if (len == 0 || len > 32768) return null;

            if (len >= (uint)sb.Capacity)
            {
                sb = new StringBuilder((int)len + 1);
                len = GetFinalPathNameByHandleW(handle, sb, (uint)sb.Capacity, FILE_NAME_NORMALIZED);
                if (len == 0 || len >= (uint)sb.Capacity) return null;
            }

            return sb.ToString();
        }

        public static bool EnablePrivilege(string privilegeName, out int lastError)
        {
            lastError = 0;
            IntPtr token = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out token))
                {
                    lastError = Marshal.GetLastWin32Error();
                    return false;
                }

                LUID luid;
                if (!LookupPrivilegeValue(null, privilegeName, out luid))
                {
                    lastError = Marshal.GetLastWin32Error();
                    return false;
                }

                TOKEN_PRIVILEGES tp = new TOKEN_PRIVILEGES();
                tp.PrivilegeCount = 1;
                tp.Luid = luid;
                tp.Attributes = SE_PRIVILEGE_ENABLED;

                if (!AdjustTokenPrivileges(token, false, ref tp, (uint)Marshal.SizeOf(typeof(TOKEN_PRIVILEGES)), IntPtr.Zero, IntPtr.Zero))
                {
                    lastError = Marshal.GetLastWin32Error();
                    return false;
                }

                lastError = Marshal.GetLastWin32Error();
                // ERROR_NOT_ALL_ASSIGNED (1300) significa que o usuario nao tem esse privilegio (ex: sem Admin)
                return lastError == 0;
            }
            finally
            {
                if (token != IntPtr.Zero) CloseHandle(token);
            }
        }
    }
}
