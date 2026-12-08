using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using SystemReduct.Native;

namespace SystemReduct.Services
{
    public class MemoryCleanOptions
    {
        public bool WorkingSets { get; set; }
        public bool SystemFileCache { get; set; }
        public bool StandbyList { get; set; }
        public bool LowPriorityStandbyList { get; set; }
        public bool ModifiedPageList { get; set; }
        public bool CombineMemory { get; set; }
        public bool RegistryCache { get; set; }

        public static MemoryCleanOptions Recommended()
        {
            MemoryCleanOptions opt = new MemoryCleanOptions();
            opt.WorkingSets = true;
            opt.SystemFileCache = true;
            opt.StandbyList = true;
            opt.LowPriorityStandbyList = false;
            opt.ModifiedPageList = false;
            opt.CombineMemory = true;
            opt.RegistryCache = true;
            return opt;
        }
    }

    public class MemoryCleanResult
    {
        public double BeforeUsedMb { get; set; }
        public double AfterUsedMb { get; set; }
        public double FreedMb { get; set; }
        public int OperationsSucceeded { get; set; }
        public int OperationsAttempted { get; set; }
        public int UserProcessesTrimmed { get; set; }
        public bool IsElevated { get; set; }
        public string Summary { get; set; }
    }

    /// <summary>
    /// Motor de reducao de RAM baseado diretamente no funcionamento do Mem Reduct:
    /// 1) Ativa privilegios de token (SeProfileSingleProcessPrivilege / SeIncreaseQuotaPrivilege)
    /// 2) Executa NtSetSystemInformation em ntdll.dll (quando elevado como Administrador)
    /// 3) Tambem reduz Working Sets dos processos do usuario via EmptyWorkingSet (funciona mesmo sem Admin).
    /// </summary>
    public class MemoryReducer
    {
        private bool _privilegesRequested;

        public static bool IsAdministrator()
        {
            try
            {
                WindowsIdentity id = WindowsIdentity.GetCurrent();
                WindowsPrincipal principal = new WindowsPrincipal(id);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        public void EnsurePrivileges()
        {
            if (_privilegesRequested) return;
            _privilegesRequested = true;

            TryEnablePrivilege(Kernel32Api.SE_PROFILE_SINGLE_PROCESS_NAME);
            TryEnablePrivilege(Kernel32Api.SE_INCREASE_QUOTA_NAME);
            TryEnablePrivilege(Kernel32Api.SE_DEBUG_NAME);
        }

        private void TryEnablePrivilege(string name)
        {
            int err;
            bool ok = Kernel32Api.EnablePrivilege(name, out err);
            ApiLogger.Log(
                "RAM",
                "AdjustTokenPrivileges(" + name + ")",
                ok ? "OK (Privilegio habilitado)" : "Nao atribuido (Win32=" + err + " - requer Admin)",
                ok);
        }

        public MemoryCleanResult CleanMemory(MemoryCleanOptions options)
        {
            EnsurePrivileges();

            MemoryCleanResult result = new MemoryCleanResult();
            result.IsElevated = IsAdministrator();
            result.BeforeUsedMb = GetUsedPhysicalMemoryMb();

            // 1. Working Sets (Global via kernel + fallback por processo de usuario)
            if (options.WorkingSets)
            {
                result.OperationsAttempted++;
                if (ExecuteMemoryListCommand("MemoryEmptyWorkingSets", NtApi.MemoryEmptyWorkingSets))
                {
                    result.OperationsSucceeded++;
                }

                // Tambem reduz Working Set de cada processo acessivel (funciona mesmo sem Admin!)
                result.UserProcessesTrimmed = TrimAccessibleUserProcesses();
                if (!result.IsElevated && result.UserProcessesTrimmed > 0)
                {
                    result.OperationsSucceeded++;
                }
            }

            // 2. System File Cache
            if (options.SystemFileCache)
            {
                result.OperationsAttempted++;
                if (FlushSystemFileCache())
                {
                    result.OperationsSucceeded++;
                }
            }

            // 3. Modified Page List
            if (options.ModifiedPageList)
            {
                result.OperationsAttempted++;
                if (ExecuteMemoryListCommand("MemoryFlushModifiedList", NtApi.MemoryFlushModifiedList))
                {
                    result.OperationsSucceeded++;
                }
            }

            // 4. Standby List (completa ou baixa prioridade)
            if (options.StandbyList)
            {
                result.OperationsAttempted++;
                if (ExecuteMemoryListCommand("MemoryPurgeStandbyList", NtApi.MemoryPurgeStandbyList))
                {
                    result.OperationsSucceeded++;
                }
            }
            else if (options.LowPriorityStandbyList)
            {
                result.OperationsAttempted++;
                if (ExecuteMemoryListCommand("MemoryPurgeLowPriorityStandbyList", NtApi.MemoryPurgeLowPriorityStandbyList))
                {
                    result.OperationsSucceeded++;
                }
            }

            // 5. Combine Physical Memory (Win10+)
            if (options.CombineMemory)
            {
                result.OperationsAttempted++;
                if (CombineMemoryLists())
                {
                    result.OperationsSucceeded++;
                }
            }

            // 6. Registry Cache (Win8.1+)
            if (options.RegistryCache)
            {
                result.OperationsAttempted++;
                if (FlushRegistryCache())
                {
                    result.OperationsSucceeded++;
                }
            }

            result.AfterUsedMb = GetUsedPhysicalMemoryMb();
            result.FreedMb = Math.Max(0, result.BeforeUsedMb - result.AfterUsedMb);

            if (result.IsElevated)
            {
                result.Summary = string.Format(
                    "Limpeza concluida (Admin): {0:F1} MB liberados ({1}/{2} comandos de kernel OK).",
                    result.FreedMb, result.OperationsSucceeded, result.OperationsAttempted);
            }
            else
            {
                result.Summary = string.Format(
                    "Limpeza em modo Usuario: {0:F1} MB liberados ({1} processos reduzidos). Execute como Admin para limpar Standby List e File Cache.",
                    result.FreedMb, result.UserProcessesTrimmed);
            }

            return result;
        }

        public bool TrimSingleProcess(int pid, string processName)
        {
            IntPtr handle = Kernel32Api.OpenProcess(
                Kernel32Api.PROCESS_SET_QUOTA | Kernel32Api.PROCESS_QUERY_INFORMATION,
                false,
                pid);

            if (handle == IntPtr.Zero)
            {
                ApiLogger.Log("RAM", "EmptyWorkingSet(" + processName + " #" + pid + ")", "Acesso negado", false);
                return false;
            }

            try
            {
                bool ok = Kernel32Api.EmptyWorkingSet(handle);
                if (!ok)
                {
                    ok = Kernel32Api.SetProcessWorkingSetSizeEx(handle, new IntPtr(-1), new IntPtr(-1), 0);
                }
                ApiLogger.Log(
                    "RAM",
                    "EmptyWorkingSet(" + processName + " #" + pid + ")",
                    ok ? "OK (Working Set reduzido)" : "Falhou (Win32=" + Marshal.GetLastWin32Error() + ")",
                    ok);
                return ok;
            }
            finally
            {
                Kernel32Api.CloseHandle(handle);
            }
        }

        private int TrimAccessibleUserProcesses()
        {
            int count = 0;
            int myPid = Process.GetCurrentProcess().Id;
            Process[] procs = Process.GetProcesses();
            foreach (Process p in procs)
            {
                try
                {
                    if (p.Id <= 4 || p.Id == myPid) continue;
                    IntPtr h = Kernel32Api.OpenProcess(
                        Kernel32Api.PROCESS_SET_QUOTA | Kernel32Api.PROCESS_QUERY_LIMITED_INFORMATION,
                        false,
                        p.Id);
                    if (h != IntPtr.Zero)
                    {
                        try
                        {
                            if (Kernel32Api.EmptyWorkingSet(h)) count++;
                        }
                        finally
                        {
                            Kernel32Api.CloseHandle(h);
                        }
                    }
                }
                catch
                {
                }
                finally
                {
                    p.Dispose();
                }
            }

            ApiLogger.Log("RAM", "EmptyWorkingSet (Processos do Usuario)", count + " processos reduzidos", count > 0);
            return count;
        }

        private bool ExecuteMemoryListCommand(string cmdName, int command)
        {
            IntPtr ptr = Marshal.AllocHGlobal(sizeof(int));
            try
            {
                Marshal.WriteInt32(ptr, command);
                int status = NtApi.NtSetSystemInformation(NtApi.SystemMemoryListInformation, ptr, sizeof(int));
                bool ok = NtApi.IsSuccess(status);
                ApiLogger.Log(
                    "RAM",
                    "NtSetSystemInformation(SystemMemoryListInformation, " + cmdName + ")",
                    NtApi.FormatNtStatus(status),
                    ok);
                return ok;
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }

        private bool FlushSystemFileCache()
        {
            NtApi.SYSTEM_FILECACHE_INFORMATION info = new NtApi.SYSTEM_FILECACHE_INFORMATION();
            info.MinimumWorkingSet = new UIntPtr(ulong.MaxValue);
            info.MaximumWorkingSet = new UIntPtr(ulong.MaxValue);

            int size = Marshal.SizeOf(typeof(NtApi.SYSTEM_FILECACHE_INFORMATION));
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                int status = NtApi.NtSetSystemInformation(NtApi.SystemFileCacheInformation, ptr, size);
                bool ok = NtApi.IsSuccess(status);
                ApiLogger.Log(
                    "RAM",
                    "NtSetSystemInformation(SystemFileCacheInformation, Min/Max=-1)",
                    NtApi.FormatNtStatus(status),
                    ok);
                return ok;
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }

        private bool CombineMemoryLists()
        {
            NtApi.MEMORY_COMBINE_INFORMATION_EX info = new NtApi.MEMORY_COMBINE_INFORMATION_EX();
            int size = Marshal.SizeOf(typeof(NtApi.MEMORY_COMBINE_INFORMATION_EX));
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, ptr, false);
                int status = NtApi.NtSetSystemInformation(NtApi.SystemCombinePhysicalMemoryInformation, ptr, size);
                bool ok = NtApi.IsSuccess(status);
                NtApi.MEMORY_COMBINE_INFORMATION_EX after = (NtApi.MEMORY_COMBINE_INFORMATION_EX)
                    Marshal.PtrToStructure(ptr, typeof(NtApi.MEMORY_COMBINE_INFORMATION_EX));
                ApiLogger.Log(
                    "RAM",
                    "NtSetSystemInformation(SystemCombinePhysicalMemoryInformation)",
                    ok ? string.Format("OK ({0} paginas mescladas)", after.PagesCombined) : NtApi.FormatNtStatus(status),
                    ok);
                return ok;
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }
        }

        private bool FlushRegistryCache()
        {
            int status = NtApi.NtSetSystemInformation(NtApi.SystemRegistryReconciliationInformation, IntPtr.Zero, 0);
            bool ok = NtApi.IsSuccess(status);
            ApiLogger.Log(
                "RAM",
                "NtSetSystemInformation(SystemRegistryReconciliationInformation)",
                NtApi.FormatNtStatus(status),
                ok);
            return ok;
        }

        public static double GetUsedPhysicalMemoryMb()
        {
            Kernel32Api.MEMORYSTATUSEX mem = new Kernel32Api.MEMORYSTATUSEX();
            mem.dwLength = (uint)Marshal.SizeOf(typeof(Kernel32Api.MEMORYSTATUSEX));
            if (Kernel32Api.GlobalMemoryStatusEx(ref mem))
            {
                return (mem.ullTotalPhys - mem.ullAvailPhys) / (1024.0 * 1024.0);
            }
            return 0;
        }
    }
}
