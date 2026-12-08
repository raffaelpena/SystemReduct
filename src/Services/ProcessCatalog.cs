using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace SystemReduct.Services
{
    public class ProcessItem
    {
        public int Pid { get; set; }
        public string Name { get; set; }
        public double CpuPercent { get; set; }
        public double RamMb { get; set; }
        public string PriorityText { get; set; }
        public int CpuCapPercent { get; set; }
        public bool EcoQoS { get; set; }
        public bool LowIo { get; set; }
        public bool ProBalanced { get; set; }
        public bool HasSavedRule { get; set; }
        public bool IsProtected { get; set; }

        public string StatusBadges
        {
            get
            {
                List<string> tags = new List<string>();
                if (IsProtected) tags.Add("Sistema");
                if (HasSavedRule) tags.Add("Regra");
                if (EcoQoS) tags.Add("EcoQoS");
                if (CpuCapPercent > 0) tags.Add("Cap " + CpuCapPercent + "%");
                if (LowIo) tags.Add("I/O Baixo");
                if (ProBalanced) tags.Add("ProBalance");
                return tags.Count == 0 ? "-" : string.Join(" | ", tags.ToArray());
            }
        }
    }

    /// <summary>
    /// Lista processos em tempo real com calculo preciso de % de CPU por delta de TotalProcessorTime
    /// e lista de protecao para nunca mexer em processos criticos do kernel/sistema.
    /// </summary>
    public class ProcessCatalog
    {
        private class CpuSample
        {
            public TimeSpan TotalCpu;
            public DateTime Time;
        }

        private readonly Dictionary<int, CpuSample> _prevSamples = new Dictionary<int, CpuSample>();

        private static readonly HashSet<string> ProtectedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "System", "Idle", "Registry", "Memory Compression",
            "smss", "csrss", "wininit", "winlogon", "services",
            "lsass", "svchost", "dwm", "audiodg", "fontdrvhost",
            "sihost", "taskhostw", "explorer", "SystemReduct"
        };

        public static bool IsProtectedSystemProcess(string name, int pid)
        {
            if (pid <= 4) return true;
            if (string.IsNullOrEmpty(name)) return true;
            return ProtectedNames.Contains(name);
        }

        public List<ProcessItem> Capture(CpuReducer cpuReducer, DiskNetworkReducer diskReducer, RuleEngine ruleEngine)
        {
            DateTime now = DateTime.UtcNow;
            int coreCount = Math.Max(1, Environment.ProcessorCount);
            List<ProcessItem> list = new List<ProcessItem>();
            HashSet<int> seen = new HashSet<int>();

            Process[] procs = Process.GetProcesses();
            foreach (Process p in procs)
            {
                try
                {
                    int pid = p.Id;
                    if (pid == 0) continue;
                    seen.Add(pid);

                    string name = p.ProcessName;
                    double ramMb = p.WorkingSet64 / (1024.0 * 1024.0);
                    double cpuPct = 0;
                    string prioText = "Normal";

                    try
                    {
                        TimeSpan totalCpu = p.TotalProcessorTime;
                        CpuSample prev;
                        if (_prevSamples.TryGetValue(pid, out prev))
                        {
                            double wallMs = (now - prev.Time).TotalMilliseconds;
                            if (wallMs > 100)
                            {
                                double cpuMs = (totalCpu - prev.TotalCpu).TotalMilliseconds;
                                cpuPct = (cpuMs / (wallMs * coreCount)) * 100.0;
                                if (cpuPct < 0) cpuPct = 0;
                                if (cpuPct > 100) cpuPct = 100;
                            }
                        }
                        CpuSample nextSample = new CpuSample();
                        nextSample.TotalCpu = totalCpu;
                        nextSample.Time = now;
                        _prevSamples[pid] = nextSample;
                    }
                    catch
                    {
                    }

                    try
                    {
                        prioText = TranslatePriority(p.PriorityClass);
                    }
                    catch
                    {
                        prioText = "Restrito";
                    }

                    ProcessItem item = new ProcessItem();
                    item.Pid = pid;
                    item.Name = name;
                    item.CpuPercent = Math.Round(cpuPct, 1);
                    item.RamMb = Math.Round(ramMb, 1);
                    item.PriorityText = prioText;
                    item.CpuCapPercent = cpuReducer.GetCpuCapPercent(pid);
                    item.EcoQoS = cpuReducer.IsEcoQoSActive(pid);
                    item.LowIo = diskReducer.IsLowIoActive(pid);
                    item.ProBalanced = cpuReducer.IsProBalanceActive(pid);
                    item.HasSavedRule = ruleEngine != null && ruleEngine.HasActiveRule(name);
                    item.IsProtected = IsProtectedSystemProcess(name, pid);

                    list.Add(item);
                }
                catch
                {
                }
                finally
                {
                    p.Dispose();
                }
            }

            // Remove processos encerrados do cache
            List<int> stale = new List<int>();
            foreach (int pid in _prevSamples.Keys)
            {
                if (!seen.Contains(pid)) stale.Add(pid);
            }
            foreach (int pid in stale) _prevSamples.Remove(pid);

            list.Sort(delegate(ProcessItem a, ProcessItem b)
            {
                int cmp = b.CpuPercent.CompareTo(a.CpuPercent);
                if (cmp != 0) return cmp;
                return b.RamMb.CompareTo(a.RamMb);
            });

            return list;
        }

        private static string TranslatePriority(ProcessPriorityClass prio)
        {
            switch (prio)
            {
                case ProcessPriorityClass.Idle: return "Baixa (Idle)";
                case ProcessPriorityClass.BelowNormal: return "Abaixo Normal";
                case ProcessPriorityClass.Normal: return "Normal";
                case ProcessPriorityClass.AboveNormal: return "Acima Normal";
                case ProcessPriorityClass.High: return "Alta";
                case ProcessPriorityClass.RealTime: return "Tempo Real";
                default: return prio.ToString();
            }
        }
    }
}
