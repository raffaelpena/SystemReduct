using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SystemReduct.Native;

namespace SystemReduct.Services
{
    /// <summary>
    /// Motor de "CPU Reduct":
    /// - EcoQoS / Modo Eficiencia do Windows 11 (SetProcessInformation -> ProcessPowerThrottling)
    /// - Teto rigido de % de CPU por processo via Windows Job Objects (JobObjectCpuRateControlInformation)
    /// - Controle de Prioridade (SetPriorityClass) e Afinidade de Nucleos (ProcessorAffinity)
    /// - ProBalance automatico: detecta processos em segundo plano consumindo muita CPU e rebaixa temporariamente
    /// - Troca de Planos de Energia (powrprof.dll)
    /// </summary>
    public class CpuReducer : IDisposable
    {
        private readonly object _sync = new object();
        private readonly Dictionary<int, IntPtr> _jobHandles = new Dictionary<int, IntPtr>();
        private readonly Dictionary<int, int> _jobCaps = new Dictionary<int, int>();
        private readonly HashSet<int> _ecoQosPids = new HashSet<int>();
        private readonly Dictionary<int, ProcessPriorityClass> _proBalanceRestores = new Dictionary<int, ProcessPriorityClass>();

        public bool ProBalanceEnabled { get; set; }
        public double ProBalanceThresholdPercent { get; set; }
        public int ProBalanceActiveCount
        {
            get
            {
                lock (_sync) { return _proBalanceRestores.Count; }
            }
        }

        public CpuReducer()
        {
            ProBalanceEnabled = false;
            ProBalanceThresholdPercent = 22.0;
        }

        public int GetCpuCapPercent(int pid)
        {
            lock (_sync)
            {
                int cap;
                if (_jobCaps.TryGetValue(pid, out cap)) return cap;
                return 0;
            }
        }

        public bool IsEcoQoSActive(int pid)
        {
            lock (_sync) { return _ecoQosPids.Contains(pid); }
        }

        public bool IsProBalanceActive(int pid)
        {
            lock (_sync) { return _proBalanceRestores.ContainsKey(pid); }
        }

        /// <summary>
        /// Ativa ou desativa o Modo Eficiencia (EcoQoS) no processo usando ProcessPowerThrottling.
        /// </summary>
        public bool SetEfficiencyMode(int pid, string processName, bool enable)
        {
            if (ProcessCatalog.IsProtectedSystemProcess(processName, pid))
            {
                ApiLogger.Log("CPU", "EcoQoS(" + processName + " #" + pid + ")", "Bloqueado (processo critico do Windows)", false);
                return false;
            }

            IntPtr hProc = Kernel32Api.OpenProcess(Kernel32Api.PROCESS_SET_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero)
            {
                ApiLogger.Log("CPU", "SetProcessInformation(EcoQoS, " + processName + " #" + pid + ")", "Acesso negado (Win32=" + Marshal.GetLastWin32Error() + ")", false);
                return false;
            }

            try
            {
                Kernel32Api.PROCESS_POWER_THROTTLING_STATE state = new Kernel32Api.PROCESS_POWER_THROTTLING_STATE();
                state.Version = Kernel32Api.PROCESS_POWER_THROTTLING_CURRENT_VERSION;
                state.ControlMask = Kernel32Api.PROCESS_POWER_THROTTLING_EXECUTION_SPEED;
                state.StateMask = enable ? Kernel32Api.PROCESS_POWER_THROTTLING_EXECUTION_SPEED : 0;

                bool ok = Kernel32Api.SetProcessInformation(
                    hProc,
                    Kernel32Api.ProcessPowerThrottling,
                    ref state,
                    Marshal.SizeOf(typeof(Kernel32Api.PROCESS_POWER_THROTTLING_STATE)));

                // No Windows 11, combinar EcoQoS com IDLE_PRIORITY_CLASS ativa o icone verde "Modo Eficiencia" no Gerenciador de Tarefas
                if (ok)
                {
                    Kernel32Api.SetPriorityClass(hProc, enable ? Kernel32Api.IDLE_PRIORITY_CLASS : Kernel32Api.NORMAL_PRIORITY_CLASS);
                    lock (_sync)
                    {
                        if (enable) _ecoQosPids.Add(pid);
                        else _ecoQosPids.Remove(pid);
                    }
                }

                ApiLogger.Log(
                    "CPU",
                    string.Format("SetProcessInformation(ProcessPowerThrottling={0}, {1} #{2})", enable ? "EcoQoS ON" : "OFF", processName, pid),
                    ok ? "OK" : "Falhou (Win32=" + Marshal.GetLastWin32Error() + ")",
                    ok);
                return ok;
            }
            finally
            {
                Kernel32Api.CloseHandle(hProc);
            }
        }

        /// <summary>
        /// Aplica um teto rigido de % de CPU (1% a 95%) usando Windows Job Objects (controlado pelo kernel!).
        /// </summary>
        public bool SetCpuCap(int pid, string processName, int maxPercent)
        {
            if (ProcessCatalog.IsProtectedSystemProcess(processName, pid))
            {
                ApiLogger.Log("CPU", "JobObjectCpuCap(" + processName + " #" + pid + ")", "Bloqueado (processo critico do Windows)", false);
                return false;
            }

            if (maxPercent <= 0 || maxPercent >= 100)
            {
                return RemoveCpuCap(pid, processName);
            }

            IntPtr hJob = IntPtr.Zero;
            bool newlyCreated = false;

            lock (_sync)
            {
                if (_jobHandles.ContainsKey(pid))
                {
                    hJob = _jobHandles[pid];
                }
            }

            if (hJob == IntPtr.Zero)
            {
                IntPtr hProc = Kernel32Api.OpenProcess(
                    Kernel32Api.PROCESS_SET_QUOTA | Kernel32Api.PROCESS_TERMINATE,
                    false,
                    pid);

                if (hProc == IntPtr.Zero)
                {
                    ApiLogger.Log("CPU", "OpenProcess(JobObject, " + processName + " #" + pid + ")", "Acesso negado (Win32=" + Marshal.GetLastWin32Error() + ")", false);
                    return false;
                }

                try
                {
                    hJob = Kernel32Api.CreateJobObject(IntPtr.Zero, null);
                    if (hJob == IntPtr.Zero)
                    {
                        ApiLogger.Log("CPU", "CreateJobObject(" + processName + ")", "Falhou (Win32=" + Marshal.GetLastWin32Error() + ")", false);
                        return false;
                    }

                    if (!Kernel32Api.AssignProcessToJobObject(hJob, hProc))
                    {
                        int err = Marshal.GetLastWin32Error();
                        Kernel32Api.CloseHandle(hJob);
                        ApiLogger.Log("CPU", "AssignProcessToJobObject(" + processName + " #" + pid + ")", "Falhou (Win32=" + err + ")", false);
                        return false;
                    }
                    newlyCreated = true;
                }
                finally
                {
                    Kernel32Api.CloseHandle(hProc);
                }
            }

            Kernel32Api.JOBOBJECT_CPU_RATE_CONTROL_INFORMATION info = new Kernel32Api.JOBOBJECT_CPU_RATE_CONTROL_INFORMATION();
            info.ControlFlags = Kernel32Api.JOB_OBJECT_CPU_RATE_CONTROL_ENABLE | Kernel32Api.JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP;
            info.CpuRate = (uint)(maxPercent * 100);

            bool ok = Kernel32Api.SetInformationJobObject(
                hJob,
                Kernel32Api.JobObjectCpuRateControlInformation,
                ref info,
                (uint)Marshal.SizeOf(typeof(Kernel32Api.JOBOBJECT_CPU_RATE_CONTROL_INFORMATION)));

            if (ok)
            {
                lock (_sync)
                {
                    _jobHandles[pid] = hJob;
                    _jobCaps[pid] = maxPercent;
                }
            }
            else if (newlyCreated)
            {
                Kernel32Api.CloseHandle(hJob);
            }

            ApiLogger.Log(
                "CPU",
                string.Format("SetInformationJobObject(HardCap={0}%, {1} #{2})", maxPercent, processName, pid),
                ok ? "OK (Limite ativo pelo Kernel)" : "Falhou (Win32=" + Marshal.GetLastWin32Error() + ")",
                ok);

            return ok;
        }

        public bool RemoveCpuCap(int pid, string processName)
        {
            IntPtr hJob = IntPtr.Zero;
            lock (_sync)
            {
                if (_jobHandles.ContainsKey(pid))
                {
                    hJob = _jobHandles[pid];
                    _jobHandles.Remove(pid);
                    _jobCaps.Remove(pid);
                }
            }

            if (hJob == IntPtr.Zero) return true;

            Kernel32Api.JOBOBJECT_CPU_RATE_CONTROL_INFORMATION info = new Kernel32Api.JOBOBJECT_CPU_RATE_CONTROL_INFORMATION();
            info.ControlFlags = 0;
            info.CpuRate = 0;

            Kernel32Api.SetInformationJobObject(
                hJob,
                Kernel32Api.JobObjectCpuRateControlInformation,
                ref info,
                (uint)Marshal.SizeOf(typeof(Kernel32Api.JOBOBJECT_CPU_RATE_CONTROL_INFORMATION)));

            Kernel32Api.CloseHandle(hJob);
            ApiLogger.Log("CPU", "RemoveJobObjectCpuCap(" + processName + " #" + pid + ")", "OK (Limite removido)", true);
            return true;
        }

        public bool SetPriority(int pid, string processName, uint priorityClass, string label)
        {
            if (ProcessCatalog.IsProtectedSystemProcess(processName, pid))
            {
                ApiLogger.Log("CPU", "SetPriorityClass(" + processName + ")", "Bloqueado (processo critico)", false);
                return false;
            }

            IntPtr hProc = Kernel32Api.OpenProcess(Kernel32Api.PROCESS_SET_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero)
            {
                ApiLogger.Log("CPU", "SetPriorityClass(" + processName + ", " + label + ")", "Acesso negado", false);
                return false;
            }

            try
            {
                bool ok = Kernel32Api.SetPriorityClass(hProc, priorityClass);
                ApiLogger.Log("CPU", "SetPriorityClass(" + processName + " #" + pid + ", " + label + ")", ok ? "OK" : "Falhou", ok);
                return ok;
            }
            finally
            {
                Kernel32Api.CloseHandle(hProc);
            }
        }

        /// <summary>
        /// Restringe um processo a metade dos nucleos logicos (ou restaura para todos).
        /// </summary>
        public bool SetAffinityMask(int pid, string processName, bool halfCoresOnly)
        {
            if (ProcessCatalog.IsProtectedSystemProcess(processName, pid)) return false;

            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    int cores = Math.Min(Environment.ProcessorCount, 63);
                    long mask;
                    if (halfCoresOnly && cores >= 2)
                    {
                        int half = Math.Max(1, cores / 2);
                        // Usa a segunda metade dos nucleos (deixa nucleos 0..half-1 livres para o app principal)
                        mask = 0;
                        for (int i = half; i < cores; i++) mask |= (1L << i);
                    }
                    else
                    {
                        mask = (1L << cores) - 1;
                    }

                    p.ProcessorAffinity = new IntPtr(mask);
                    ApiLogger.Log(
                        "CPU",
                        string.Format("SetProcessAffinityMask({0} #{1}, 0x{2:X})", processName, pid, mask),
                        halfCoresOnly ? "OK (Restrito a 50% dos nucleos)" : "OK (Todos os nucleos)",
                        true);
                    return true;
                }
            }
            catch (Exception ex)
            {
                ApiLogger.Log("CPU", "SetProcessAffinityMask(" + processName + ")", "Falhou: " + ex.Message, false);
                return false;
            }
        }

        /// <summary>
        /// Aplica EcoQoS e prioridade reduzida em processos de segundo plano que estejam usando CPU.
        /// </summary>
        public int OptimizeBackgroundCpu(List<ProcessItem> processes)
        {
            int fgPid = GetForegroundPid();
            int myPid = Process.GetCurrentProcess().Id;
            int affected = 0;

            foreach (ProcessItem item in processes)
            {
                if (item.Pid == fgPid || item.Pid == myPid) continue;
                if (item.IsProtected) continue;
                if (item.CpuPercent < 2.0) continue;

                if (SetEfficiencyMode(item.Pid, item.Name, true))
                {
                    affected++;
                }
            }

            ApiLogger.Log("CPU", "Otimizar CPU em Segundo Plano", affected + " processo(s) colocados em Modo Eficiencia", true);
            return affected;
        }

        /// <summary>
        /// ProBalance: monitora picos de CPU em processos de segundo plano, rebaixa prioridade automaticamente
        /// e restaura quando o uso normaliza. Nunca toca na janela em primeiro plano.
        /// </summary>
        public void TickProBalance(List<ProcessItem> processes)
        {
            if (!ProBalanceEnabled) return;

            int fgPid = GetForegroundPid();
            int myPid = Process.GetCurrentProcess().Id;

            HashSet<int> alivePids = new HashSet<int>();

            foreach (ProcessItem item in processes)
            {
                alivePids.Add(item.Pid);

                bool alreadyRestrained;
                lock (_sync) { alreadyRestrained = _proBalanceRestores.ContainsKey(item.Pid); }

                if (alreadyRestrained)
                {
                    // Restaura se voltou para primeiro plano ou caiu abaixo de 40% do limite
                    if (item.Pid == fgPid || item.CpuPercent < ProBalanceThresholdPercent * 0.4)
                    {
                        RestoreFromProBalance(item.Pid, item.Name);
                    }
                    continue;
                }

                if (item.Pid == fgPid || item.Pid == myPid || item.IsProtected) continue;

                if (item.CpuPercent >= ProBalanceThresholdPercent)
                {
                    try
                    {
                        using (Process p = Process.GetProcessById(item.Pid))
                        {
                            ProcessPriorityClass prev = p.PriorityClass;
                            if (prev == ProcessPriorityClass.Normal || prev == ProcessPriorityClass.AboveNormal)
                            {
                                p.PriorityClass = ProcessPriorityClass.BelowNormal;
                                lock (_sync) { _proBalanceRestores[item.Pid] = prev; }
                                ApiLogger.Log(
                                    "CPU",
                                    string.Format("ProBalance -> BelowNormal({0} #{1}, CPU={2:F1}%)", item.Name, item.Pid, item.CpuPercent),
                                    "Rebaixado temporariamente",
                                    true);
                            }
                        }
                    }
                    catch
                    {
                    }
                }
            }

            // Limpa PIDs encerrados
            lock (_sync)
            {
                List<int> dead = new List<int>();
                foreach (int pid in _proBalanceRestores.Keys)
                {
                    if (!alivePids.Contains(pid)) dead.Add(pid);
                }
                foreach (int pid in dead) _proBalanceRestores.Remove(pid);
            }
        }

        private void RestoreFromProBalance(int pid, string name)
        {
            ProcessPriorityClass original = ProcessPriorityClass.Normal;
            lock (_sync)
            {
                if (!_proBalanceRestores.TryGetValue(pid, out original)) return;
                _proBalanceRestores.Remove(pid);
            }

            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    p.PriorityClass = original;
                    ApiLogger.Log("CPU", "ProBalance -> Restaurar(" + name + " #" + pid + ")", "Prioridade " + original, true);
                }
            }
            catch
            {
            }
        }

        public void RestoreAllProBalance()
        {
            List<int> pids;
            lock (_sync) { pids = new List<int>(_proBalanceRestores.Keys); }
            foreach (int pid in pids)
            {
                RestoreFromProBalance(pid, "PID " + pid);
            }
        }

        public bool SwitchPowerPlan(Guid schemeGuid)
        {
            uint err;
            bool ok = PowerApi.SetPowerScheme(schemeGuid, out err);
            string name = PowerApi.GetPowerSchemeName(schemeGuid);
            ApiLogger.Log(
                "CPU",
                "PowerSetActiveScheme(" + name + ")",
                ok ? "OK" : "Falhou (Erro=" + err + ")",
                ok);
            return ok;
        }

        public static int GetForegroundPid()
        {
            IntPtr hwnd = Kernel32Api.GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return -1;
            int pid;
            Kernel32Api.GetWindowThreadProcessId(hwnd, out pid);
            return pid;
        }

        public void Dispose()
        {
            RestoreAllProBalance();

            List<int> pids;
            lock (_sync) { pids = new List<int>(_jobHandles.Keys); }
            foreach (int pid in pids)
            {
                RemoveCpuCap(pid, "PID " + pid);
            }
        }
    }
}
