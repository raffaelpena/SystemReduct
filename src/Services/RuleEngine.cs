using System;
using System.Collections.Generic;
using SystemReduct.Native;

namespace SystemReduct.Services
{
    /// <summary>
    /// Motor de Regras Permanentes por Processo:
    /// Monitora os processos ativos/novos e aplica automaticamente EcoQoS, teto de CPU (Job Object),
    /// prioridade de I/O de Disco, afinidade de nucleos e limpeza de Working Set conforme as regras salvas.
    /// Tambem reverte processos quando uma regra e editada, pausada ou removida.
    /// </summary>
    public class RuleEngine
    {
        private readonly object _sync = new object();
        private readonly Dictionary<string, ProcessRule> _rulesByName = new Dictionary<string, ProcessRule>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<int, string> _appliedFingerprints = new Dictionary<int, string>();
        private readonly Dictionary<int, string> _enforcedProcessNames = new Dictionary<int, string>();

        public bool Enabled { get; set; }

        public int EnforcedPidCount
        {
            get
            {
                lock (_sync) { return _appliedFingerprints.Count; }
            }
        }

        public int ActiveRuleCount
        {
            get
            {
                lock (_sync)
                {
                    int count = 0;
                    foreach (ProcessRule r in _rulesByName.Values)
                    {
                        if (r.Enabled) count++;
                    }
                    return count;
                }
            }
        }

        public RuleEngine()
        {
            Enabled = true;
        }

        public void LoadRules(List<ProcessRule> rules)
        {
            lock (_sync)
            {
                _rulesByName.Clear();
                if (rules == null) return;

                foreach (ProcessRule rule in rules)
                {
                    string key = ConfigService.NormalizeProcessName(rule.ProcessName);
                    if (string.IsNullOrEmpty(key)) continue;
                    if (ProcessCatalog.IsProtectedSystemProcess(key, 9999)) continue;

                    ProcessRule copy = rule.Clone();
                    copy.ProcessName = key;
                    _rulesByName[key] = copy;
                }
            }
        }

        public List<ProcessRule> GetRulesSnapshot()
        {
            lock (_sync)
            {
                List<ProcessRule> list = new List<ProcessRule>();
                foreach (ProcessRule r in _rulesByName.Values)
                {
                    list.Add(r.Clone());
                }
                list.Sort(delegate(ProcessRule a, ProcessRule b)
                {
                    return string.Compare(a.ProcessName, b.ProcessName, StringComparison.OrdinalIgnoreCase);
                });
                return list;
            }
        }

        public bool HasActiveRule(string processName)
        {
            if (string.IsNullOrEmpty(processName)) return false;
            lock (_sync)
            {
                ProcessRule r;
                return _rulesByName.TryGetValue(processName, out r) && r.Enabled;
            }
        }

        public ProcessRule GetRule(string processName)
        {
            string key = ConfigService.NormalizeProcessName(processName);
            if (string.IsNullOrEmpty(key)) return null;
            lock (_sync)
            {
                ProcessRule r;
                if (_rulesByName.TryGetValue(key, out r)) return r.Clone();
                return null;
            }
        }

        public bool UpsertRule(ProcessRule rule, out string error)
        {
            error = null;
            if (rule == null)
            {
                error = "Regra invalida.";
                return false;
            }

            string key = ConfigService.NormalizeProcessName(rule.ProcessName);
            if (string.IsNullOrEmpty(key))
            {
                error = "Informe o nome do processo (ex: chrome, discord).";
                return false;
            }

            if (ProcessCatalog.IsProtectedSystemProcess(key, 9999))
            {
                error = "Nao e permitido criar regra para o processo critico do Windows '" + key + "'.";
                return false;
            }

            ProcessRule copy = rule.Clone();
            copy.ProcessName = key;

            lock (_sync)
            {
                _rulesByName[key] = copy;
            }

            ApiLogger.Log("REGRA", "SalvarRegra(" + key + ")", copy.Enabled ? copy.Summary : "Pausada", true);
            return true;
        }

        public bool DeleteRule(string processName, List<ProcessItem> runningProcesses, CpuReducer cpu, DiskNetworkReducer disk)
        {
            string key = ConfigService.NormalizeProcessName(processName);
            bool removed;
            lock (_sync)
            {
                removed = _rulesByName.Remove(key);
            }

            if (!removed) return false;

            // Reverte processos atualmente rodando que estavam sob essa regra
            if (runningProcesses != null)
            {
                foreach (ProcessItem p in runningProcesses)
                {
                    if (string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase))
                    {
                        RevertProcess(p.Pid, p.Name, cpu, disk);
                    }
                }
            }

            ApiLogger.Log("REGRA", "ExcluirRegra(" + key + ")", "Regra removida e processos revertidos", true);
            return true;
        }

        public bool ToggleRule(string processName, List<ProcessItem> runningProcesses, CpuReducer cpu, DiskNetworkReducer disk)
        {
            string key = ConfigService.NormalizeProcessName(processName);
            bool nowEnabled;
            lock (_sync)
            {
                ProcessRule r;
                if (!_rulesByName.TryGetValue(key, out r)) return false;
                r.Enabled = !r.Enabled;
                nowEnabled = r.Enabled;
            }

            if (!nowEnabled && runningProcesses != null)
            {
                foreach (ProcessItem p in runningProcesses)
                {
                    if (string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase))
                    {
                        RevertProcess(p.Pid, p.Name, cpu, disk);
                    }
                }
            }

            ApiLogger.Log("REGRA", "AlternarRegra(" + key + ")", nowEnabled ? "Ativada" : "Pausada (revertida)", true);
            return true;
        }

        /// <summary>
        /// Verifica todos os processos ativos e aplica/atualiza/reverte conforme as regras configuradas.
        /// Retorna quantos processos receberam aplicacao neste ciclo.
        /// </summary>
        public int Enforce(List<ProcessItem> processes, CpuReducer cpu, DiskNetworkReducer disk, MemoryReducer ram, bool forceReapply)
        {
            if (processes == null) return 0;

            HashSet<int> alivePids = new HashSet<int>();
            int appliedCount = 0;

            foreach (ProcessItem proc in processes)
            {
                alivePids.Add(proc.Pid);
                if (proc.IsProtected) continue;

                ProcessRule rule = null;
                lock (_sync)
                {
                    _rulesByName.TryGetValue(proc.Name, out rule);
                }

                bool shouldApply = Enabled && rule != null && rule.Enabled;
                bool wasEnforced;
                string prevFingerprint;

                lock (_sync)
                {
                    wasEnforced = _appliedFingerprints.TryGetValue(proc.Pid, out prevFingerprint);
                }

                if (!shouldApply)
                {
                    if (wasEnforced)
                    {
                        RevertProcess(proc.Pid, proc.Name, cpu, disk);
                    }
                    continue;
                }

                string nextFingerprint = rule.GetFingerprint();
                if (!forceReapply && wasEnforced && prevFingerprint == nextFingerprint)
                {
                    continue;
                }

                ApplyRuleToProcess(proc.Pid, proc.Name, rule, cpu, disk, ram);
                lock (_sync)
                {
                    _appliedFingerprints[proc.Pid] = nextFingerprint;
                    _enforcedProcessNames[proc.Pid] = proc.Name;
                }
                appliedCount++;
            }

            // Limpa PIDs encerrados
            lock (_sync)
            {
                List<int> dead = new List<int>();
                foreach (int pid in _appliedFingerprints.Keys)
                {
                    if (!alivePids.Contains(pid)) dead.Add(pid);
                }
                foreach (int pid in dead)
                {
                    _appliedFingerprints.Remove(pid);
                    _enforcedProcessNames.Remove(pid);
                }
            }

            return appliedCount;
        }

        private void ApplyRuleToProcess(int pid, string name, ProcessRule rule, CpuReducer cpu, DiskNetworkReducer disk, MemoryReducer ram)
        {
            // EcoQoS
            if (rule.EcoQoS)
            {
                cpu.SetEfficiencyMode(pid, name, true);
            }
            else if (cpu.IsEcoQoSActive(pid))
            {
                cpu.SetEfficiencyMode(pid, name, false);
            }

            // Job Object CPU Cap
            if (rule.CpuCapPercent > 0)
            {
                cpu.SetCpuCap(pid, name, rule.CpuCapPercent);
            }
            else if (cpu.GetCpuCapPercent(pid) > 0)
            {
                cpu.RemoveCpuCap(pid, name);
            }

            // I/O Priority
            if (rule.LowIoPriority)
            {
                disk.SetProcessIoPriority(pid, name, NtApi.IoPriorityVeryLow);
            }
            else if (disk.IsLowIoActive(pid))
            {
                disk.SetProcessIoPriority(pid, name, NtApi.IoPriorityNormal);
            }

            // CPU Affinity
            if (rule.HalfCoresAffinity)
            {
                cpu.SetAffinityMask(pid, name, true);
            }

            // Auto Trim RAM
            if (rule.AutoTrimRam)
            {
                ram.TrimSingleProcess(pid, name);
            }

            ApiLogger.Log("REGRA", string.Format("AutoAplicar({0} #{1})", name, pid), rule.Summary, true);
        }

        private void RevertProcess(int pid, string name, CpuReducer cpu, DiskNetworkReducer disk)
        {
            lock (_sync)
            {
                _appliedFingerprints.Remove(pid);
                _enforcedProcessNames.Remove(pid);
            }

            if (cpu.GetCpuCapPercent(pid) > 0) cpu.RemoveCpuCap(pid, name);
            if (cpu.IsEcoQoSActive(pid)) cpu.SetEfficiencyMode(pid, name, false);
            if (disk.IsLowIoActive(pid)) disk.SetProcessIoPriority(pid, name, NtApi.IoPriorityNormal);
            cpu.SetAffinityMask(pid, name, false);
        }
    }
}
