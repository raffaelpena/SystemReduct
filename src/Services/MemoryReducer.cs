using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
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
        public int UserProcessesSkippedProtected { get; set; }
        public bool UsedIndividualWorkingSetFallback { get; set; }
        public bool SkippedBecauseBusy { get; set; }
        public bool IsElevated { get; set; }
        public string Summary { get; set; }
    }

    public class MemoryProcessCandidate
    {
        public int Pid { get; set; }
        public string Name { get; set; }
        public int SessionId { get; set; }
        public long CreationFileTimeUtc { get; set; }
        public bool MetadataReadable { get; set; }
    }

    public interface IMemoryReducerOperations
    {
        bool IsAdministrator();
        bool EnablePrivilege(string privilegeName, out int win32Error);
        int ExecuteMemoryListCommand(int command);
        int FlushSystemFileCache();
        int CombineMemoryLists(out ulong pagesCombined);
        int FlushRegistryCache();
        double GetUsedPhysicalMemoryMb();
        int GetForegroundPid();
        int GetCurrentProcessId();
        int GetCurrentSessionId();
        bool TryGetProcessMetadata(int pid, out string processName, out int sessionId, out long creationFileTimeUtc);
        List<MemoryProcessCandidate> EnumerateProcesses();
        bool TrimProcessWorkingSet(int pid, long expectedCreationFileTimeUtc, out int win32Error);
    }

    /// <summary>
    /// Motor de reducao de RAM baseado diretamente no funcionamento do Mem Reduct:
    /// 1) Ativa privilegios de token (SeProfileSingleProcessPrivilege / SeIncreaseQuotaPrivilege)
    /// 2) Executa NtSetSystemInformation em ntdll.dll (quando elevado como Administrador)
    /// 3) Usa fallback protegido de EmptyWorkingSet apenas quando o comando global de WorkingSets falhar,
    ///    excluindo processos criticos, protegidos, sem metadados confiaveis, de sessao de sistema e em primeiro plano.
    /// </summary>
    public class MemoryReducer
    {
        private readonly IMemoryReducerOperations _ops;
        private readonly object _privilegeSync = new object();
        private bool _privilegesInitialized;
        private int _cleanInProgress;

        public MemoryReducer()
            : this(null)
        {
        }

        public MemoryReducer(IMemoryReducerOperations operations)
        {
            _ops = operations ?? new DefaultMemoryReducerOperations();
        }

        public static bool IsAdministrator()
        {
            try
            {
                using (WindowsIdentity id = WindowsIdentity.GetCurrent())
                {
                    if (id == null) return false;
                    WindowsPrincipal principal = new WindowsPrincipal(id);
                    return principal.IsInRole(WindowsBuiltInRole.Administrator);
                }
            }
            catch
            {
                return false;
            }
        }

        public void EnsurePrivileges()
        {
            lock (_privilegeSync)
            {
                if (_privilegesInitialized) return;

                TryEnablePrivilege(Kernel32Api.SE_PROFILE_SINGLE_PROCESS_NAME);
                TryEnablePrivilege(Kernel32Api.SE_INCREASE_QUOTA_NAME);
                // Mantido na Subetapa 4.2/4.4 por criterio conservador: a remocao de SeDebugPrivilege
                // depende de comprovacao empirica em CI elevado de que todos os comandos NtSetSystemInformation
                // continuam retornando STATUS_SUCCESS sem esse privilegio.
                TryEnablePrivilege(Kernel32Api.SE_DEBUG_NAME);

                _privilegesInitialized = true;
            }
        }

        private void TryEnablePrivilege(string name)
        {
            int err;
            bool ok = _ops.EnablePrivilege(name, out err);
            ApiLogger.Log(
                "RAM",
                "AdjustTokenPrivileges(" + name + ")",
                ok ? "OK (Privilegio habilitado)" : "Nao atribuido (Win32=" + err + " - requer Admin)",
                ok);
        }

        public MemoryCleanResult CleanMemory(MemoryCleanOptions options)
        {
            if (options == null)
            {
                options = MemoryCleanOptions.Recommended();
            }

            if (Interlocked.CompareExchange(ref _cleanInProgress, 1, 0) != 0)
            {
                MemoryCleanResult busyResult = new MemoryCleanResult();
                busyResult.IsElevated = _ops.IsAdministrator();
                busyResult.SkippedBecauseBusy = true;
                busyResult.Summary = "Limpeza ignorada: outra limpeza de memoria ja esta em andamento.";
                ApiLogger.Log("RAM", "CleanMemory()", busyResult.Summary, false);
                return busyResult;
            }

            try
            {
                EnsurePrivileges();

                MemoryCleanResult result = new MemoryCleanResult();
                result.IsElevated = _ops.IsAdministrator();
                result.BeforeUsedMb = _ops.GetUsedPhysicalMemoryMb();

                // 1. Working Sets (Global via kernel; fallback individual SOMENTE se global falhar)
                if (options.WorkingSets)
                {
                    result.OperationsAttempted++;
                    bool globalWorkingSetsOk = ExecuteMemoryListCommand("MemoryEmptyWorkingSets", NtApi.MemoryEmptyWorkingSets);
                    if (globalWorkingSetsOk)
                    {
                        result.OperationsSucceeded++;
                        result.UsedIndividualWorkingSetFallback = false;
                        ApiLogger.Log(
                            "RAM",
                            "WorkingSets (Fallback Individual)",
                            "Ignorado (MemoryEmptyWorkingSets global no kernel concluido com sucesso)",
                            true);
                    }
                    else
                    {
                        result.UsedIndividualWorkingSetFallback = true;
                        ApiLogger.Log(
                            "RAM",
                            "WorkingSets (Fallback Individual)",
                            "Acionado apos falha do comando global MemoryEmptyWorkingSets",
                            true);

                        int skippedProtected;
                        result.UserProcessesTrimmed = TrimAccessibleUserProcesses(out skippedProtected);
                        result.UserProcessesSkippedProtected = skippedProtected;
                        if (result.UserProcessesTrimmed > 0)
                        {
                            result.OperationsSucceeded++;
                        }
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

                result.AfterUsedMb = _ops.GetUsedPhysicalMemoryMb();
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
            finally
            {
                Interlocked.Exchange(ref _cleanInProgress, 0);
            }
        }

        public bool TrimSingleProcess(int pid, string processName)
        {
            string displayName = string.IsNullOrEmpty(processName) ? "(desconhecido)" : processName;

            // 1. Validacao rapida contra PIDs criticos, autoprotecao e nome informado protegido
            int myPid = _ops.GetCurrentProcessId();
            if (pid <= 4 || pid == myPid || ProcessCatalog.IsProtectedSystemProcess(processName, pid))
            {
                ApiLogger.Log("RAM", "EmptyWorkingSet(" + displayName + " #" + pid + ")", "Bloqueado (processo critico/protegido)", false);
                return false;
            }

            // 2. Exclui processo em primeiro plano da reducao individual
            int fgPid = _ops.GetForegroundPid();
            if (fgPid > 0 && pid == fgPid)
            {
                ApiLogger.Log("RAM", "EmptyWorkingSet(" + displayName + " #" + pid + ")", "Ignorado (processo em primeiro plano)", false);
                return false;
            }

            // 3. Nao confiar apenas no nome informado: valida metadados reais e identidade (PID + CreationTime) no SO (fail-closed)
            string realName;
            int targetSessionId;
            long creationFt;
            if (!_ops.TryGetProcessMetadata(pid, out realName, out targetSessionId, out creationFt))
            {
                ApiLogger.Log("RAM", "EmptyWorkingSet(" + displayName + " #" + pid + ")", "Bloqueado (metadados do processo indisponiveis/inacessiveis)", false);
                return false;
            }

            string blockReason;
            if (!IsSafeToTrimIndividualProcess(pid, realName, targetSessionId, creationFt, true, myPid, _ops.GetCurrentSessionId(), fgPid, out blockReason))
            {
                ApiLogger.Log("RAM", "EmptyWorkingSet(" + (realName ?? displayName) + " #" + pid + ")", "Bloqueado (" + blockReason + ")", false);
                return false;
            }

            int win32Err;
            bool ok = _ops.TrimProcessWorkingSet(pid, creationFt, out win32Err);
            ApiLogger.Log(
                "RAM",
                "EmptyWorkingSet(" + realName + " #" + pid + ")",
                ok ? "OK (Working Set reduzido)" : "Falhou (Win32=" + win32Err + ")",
                ok);
            return ok;
        }

        private int TrimAccessibleUserProcesses(out int skippedProtected)
        {
            int count = 0;
            skippedProtected = 0;

            int myPid = _ops.GetCurrentProcessId();
            int mySession = _ops.GetCurrentSessionId();
            int fgPid = _ops.GetForegroundPid();

            List<MemoryProcessCandidate> candidates = _ops.EnumerateProcesses();
            if (candidates != null)
            {
                for (int i = 0; i < candidates.Count; i++)
                {
                    MemoryProcessCandidate cand = candidates[i];
                    if (cand == null) continue;

                    string reason;
                    if (!IsSafeToTrimIndividualProcess(
                        cand.Pid,
                        cand.Name,
                        cand.SessionId,
                        cand.CreationFileTimeUtc,
                        cand.MetadataReadable,
                        myPid,
                        mySession,
                        fgPid,
                        out reason))
                    {
                        skippedProtected++;
                        continue;
                    }

                    int win32Err;
                    if (_ops.TrimProcessWorkingSet(cand.Pid, cand.CreationFileTimeUtc, out win32Err))
                    {
                        count++;
                    }
                }
            }

            ApiLogger.Log(
                "RAM",
                "EmptyWorkingSet (Fallback Processos do Usuario)",
                string.Format("{0} processo(s) reduzidos ({1} protegidos/primeiro plano ignorados)", count, skippedProtected),
                count > 0);
            return count;
        }

        private static bool IsSafeToTrimIndividualProcess(
            int pid,
            string processName,
            int targetSessionId,
            long creationFileTimeUtc,
            bool metadataReadable,
            int currentPid,
            int currentSessionId,
            int foregroundPid,
            out string blockReason)
        {
            blockReason = null;

            if (pid <= 4)
            {
                blockReason = "PID critico do sistema";
                return false;
            }

            if (pid == currentPid)
            {
                blockReason = "autoprotecao do processo atual";
                return false;
            }

            if (foregroundPid > 0 && pid == foregroundPid)
            {
                blockReason = "processo em primeiro plano";
                return false;
            }

            if (!metadataReadable || string.IsNullOrEmpty(processName) || creationFileTimeUtc <= 0)
            {
                blockReason = "metadados ou identidade (CreationTime) do processo nao confiaveis";
                return false;
            }

            if (ProcessCatalog.IsProtectedSystemProcess(processName, pid))
            {
                blockReason = "processo protegido/critico (" + processName + ")";
                return false;
            }

            // Quando o app roda em sessao interativa (Session > 0), nunca reduzir servicos de sistema da Session 0
            if (currentSessionId > 0 && targetSessionId == 0)
            {
                blockReason = "servico em Session 0";
                return false;
            }

            return true;
        }

        private bool ExecuteMemoryListCommand(string cmdName, int command)
        {
            int status = _ops.ExecuteMemoryListCommand(command);
            bool ok = NtApi.IsSuccess(status);
            ApiLogger.Log(
                "RAM",
                "NtSetSystemInformation(SystemMemoryListInformation, " + cmdName + ")",
                NtApi.FormatNtStatus(status),
                ok);
            return ok;
        }

        private bool FlushSystemFileCache()
        {
            int status = _ops.FlushSystemFileCache();
            bool ok = NtApi.IsSuccess(status);
            ApiLogger.Log(
                "RAM",
                "NtSetSystemInformation(SystemFileCacheInformation, Min/Max=-1)",
                NtApi.FormatNtStatus(status),
                ok);
            return ok;
        }

        private bool CombineMemoryLists()
        {
            ulong pagesCombined;
            int status = _ops.CombineMemoryLists(out pagesCombined);
            bool ok = NtApi.IsSuccess(status);
            ApiLogger.Log(
                "RAM",
                "NtSetSystemInformation(SystemCombinePhysicalMemoryInformation)",
                ok ? string.Format("OK ({0} paginas mescladas)", pagesCombined) : NtApi.FormatNtStatus(status),
                ok);
            return ok;
        }

        private bool FlushRegistryCache()
        {
            int status = _ops.FlushRegistryCache();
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

        private sealed class DefaultMemoryReducerOperations : IMemoryReducerOperations
        {
            private static readonly int CachedCurrentPid;
            private static readonly int CachedCurrentSessionId;

            static DefaultMemoryReducerOperations()
            {
                using (Process self = Process.GetCurrentProcess())
                {
                    CachedCurrentPid = self.Id;
                    CachedCurrentSessionId = self.SessionId;
                }
            }

            public bool IsAdministrator()
            {
                return MemoryReducer.IsAdministrator();
            }

            public bool EnablePrivilege(string privilegeName, out int win32Error)
            {
                return Kernel32Api.EnablePrivilege(privilegeName, out win32Error);
            }

            public int ExecuteMemoryListCommand(int command)
            {
                IntPtr ptr = Marshal.AllocHGlobal(sizeof(int));
                try
                {
                    Marshal.WriteInt32(ptr, command);
                    return NtApi.NtSetSystemInformation(NtApi.SystemMemoryListInformation, ptr, sizeof(int));
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
            }

            public int FlushSystemFileCache()
            {
                NtApi.SYSTEM_FILECACHE_INFORMATION info = new NtApi.SYSTEM_FILECACHE_INFORMATION();
                info.MinimumWorkingSet = new UIntPtr(ulong.MaxValue);
                info.MaximumWorkingSet = new UIntPtr(ulong.MaxValue);

                int size = Marshal.SizeOf(typeof(NtApi.SYSTEM_FILECACHE_INFORMATION));
                IntPtr ptr = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(info, ptr, false);
                    return NtApi.NtSetSystemInformation(NtApi.SystemFileCacheInformation, ptr, size);
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
            }

            public int CombineMemoryLists(out ulong pagesCombined)
            {
                pagesCombined = 0;
                NtApi.MEMORY_COMBINE_INFORMATION_EX info = new NtApi.MEMORY_COMBINE_INFORMATION_EX();
                int size = Marshal.SizeOf(typeof(NtApi.MEMORY_COMBINE_INFORMATION_EX));
                IntPtr ptr = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(info, ptr, false);
                    int status = NtApi.NtSetSystemInformation(NtApi.SystemCombinePhysicalMemoryInformation, ptr, size);
                    if (NtApi.IsSuccess(status))
                    {
                        NtApi.MEMORY_COMBINE_INFORMATION_EX after = (NtApi.MEMORY_COMBINE_INFORMATION_EX)
                            Marshal.PtrToStructure(ptr, typeof(NtApi.MEMORY_COMBINE_INFORMATION_EX));
                        pagesCombined = after.PagesCombined.ToUInt64();
                    }
                    return status;
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
            }

            public int FlushRegistryCache()
            {
                return NtApi.NtSetSystemInformation(NtApi.SystemRegistryReconciliationInformation, IntPtr.Zero, 0);
            }

            public double GetUsedPhysicalMemoryMb()
            {
                return MemoryReducer.GetUsedPhysicalMemoryMb();
            }

            public int GetForegroundPid()
            {
                IntPtr hwnd = Kernel32Api.GetForegroundWindow();
                if (hwnd == IntPtr.Zero) return -1;
                int pid;
                Kernel32Api.GetWindowThreadProcessId(hwnd, out pid);
                return pid;
            }

            public int GetCurrentProcessId()
            {
                return CachedCurrentPid;
            }

            public int GetCurrentSessionId()
            {
                return CachedCurrentSessionId;
            }

            public bool TryGetProcessMetadata(int pid, out string processName, out int sessionId, out long creationFileTimeUtc)
            {
                processName = null;
                sessionId = -1;
                creationFileTimeUtc = 0;
                if (pid <= 4) return false;

                try
                {
                    using (Process p = Process.GetProcessById(pid))
                    {
                        if (p.HasExited) return false;
                        string name = p.ProcessName;
                        if (string.IsNullOrEmpty(name)) return false;
                        long startFt = p.StartTime.ToFileTimeUtc();
                        if (startFt <= 0 || p.HasExited) return false;
                        processName = name;
                        sessionId = p.SessionId;
                        creationFileTimeUtc = startFt;
                        return true;
                    }
                }
                catch
                {
                    return false;
                }
            }

            public List<MemoryProcessCandidate> EnumerateProcesses()
            {
                List<MemoryProcessCandidate> list = new List<MemoryProcessCandidate>();
                Process[] procs = Process.GetProcesses();
                for (int i = 0; i < procs.Length; i++)
                {
                    Process p = procs[i];
                    try
                    {
                        MemoryProcessCandidate cand = new MemoryProcessCandidate();
                        cand.Pid = p.Id;
                        try
                        {
                            if (!p.HasExited)
                            {
                                cand.Name = p.ProcessName;
                                cand.SessionId = p.SessionId;
                                cand.CreationFileTimeUtc = p.StartTime.ToFileTimeUtc();
                                cand.MetadataReadable = !string.IsNullOrEmpty(cand.Name) && cand.CreationFileTimeUtc > 0;
                            }
                            else
                            {
                                cand.MetadataReadable = false;
                            }
                        }
                        catch
                        {
                            cand.Name = null;
                            cand.SessionId = -1;
                            cand.CreationFileTimeUtc = 0;
                            cand.MetadataReadable = false;
                        }
                        list.Add(cand);
                    }
                    catch
                    {
                    }
                    finally
                    {
                        p.Dispose();
                    }
                }
                return list;
            }

            public bool TrimProcessWorkingSet(int pid, long expectedCreationFileTimeUtc, out int win32Error)
            {
                win32Error = 0;
                if (pid <= 4 || pid == CachedCurrentPid)
                {
                    win32Error = 5; // ERROR_ACCESS_DENIED
                    return false;
                }

                if (expectedCreationFileTimeUtc <= 0)
                {
                    win32Error = 87; // ERROR_INVALID_PARAMETER (identidade ausente/invalida - fail-closed)
                    return false;
                }

                IntPtr handle = Kernel32Api.OpenProcess(
                    Kernel32Api.PROCESS_SET_QUOTA | Kernel32Api.PROCESS_QUERY_LIMITED_INFORMATION,
                    false,
                    pid);

                if (handle == IntPtr.Zero)
                {
                    win32Error = Marshal.GetLastWin32Error();
                    return false;
                }

                try
                {
                    // Com o handle nativo aberto, o kernel impede reutilizacao do PID ate CloseHandle(handle):
                    // revalida identidade, protecao, Session 0 e primeiro plano eliminando janela TOCTOU.
                    string actualName;
                    int actualSession;
                    long actualCreationFt;
                    if (!TryGetProcessMetadata(pid, out actualName, out actualSession, out actualCreationFt))
                    {
                        win32Error = 87; // ERROR_INVALID_PARAMETER
                        return false;
                    }

                    if (actualCreationFt <= 0 || actualCreationFt != expectedCreationFileTimeUtc)
                    {
                        win32Error = 87; // Reutilizacao de PID ou identidade invalida detectada
                        return false;
                    }

                    int fgPid = GetForegroundPid();
                    string blockReason;
                    if (!IsSafeToTrimIndividualProcess(
                        pid,
                        actualName,
                        actualSession,
                        actualCreationFt,
                        true,
                        CachedCurrentPid,
                        CachedCurrentSessionId,
                        fgPid,
                        out blockReason))
                    {
                        win32Error = 5; // ERROR_ACCESS_DENIED
                        return false;
                    }

                    bool ok = Kernel32Api.EmptyWorkingSet(handle);
                    if (!ok)
                    {
                        ok = Kernel32Api.SetProcessWorkingSetSizeEx(handle, new IntPtr(-1), new IntPtr(-1), 0);
                    }
                    if (!ok)
                    {
                        win32Error = Marshal.GetLastWin32Error();
                    }
                    return ok;
                }
                finally
                {
                    Kernel32Api.CloseHandle(handle);
                }
            }
        }
    }
}
