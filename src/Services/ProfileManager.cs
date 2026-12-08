using System;
using System.Collections.Generic;
using System.Diagnostics;
using SystemReduct.Native;

namespace SystemReduct.Services
{
    public enum SystemProfile
    {
        Normal = 0,
        Game = 1,
        Eco = 2
    }

    public class ProfileSwitchResult
    {
        public SystemProfile ActiveProfile { get; set; }
        public double RamFreedMb { get; set; }
        public int ProcessesAdjusted { get; set; }
        public string PowerPlanApplied { get; set; }
        public string Summary { get; set; }
    }

    /// <summary>
    /// Gerenciador de Perfis de 1 Clique (Padrao, Modo Jogo, Modo Economia/Silencioso).
    /// Coordena Plano de Energia, ProBalance, limpeza de RAM e reducao de apps em segundo plano,
    /// guardando o estado anterior para restaurar tudo de forma limpa ao voltar ao Modo Padrao.
    /// </summary>
    public class ProfileManager
    {
        private readonly object _sync = new object();
        private readonly HashSet<int> _profileTouchedPids = new HashSet<int>();

        private Guid _savedPowerPlanGuid = Guid.Empty;
        private bool _savedProBalanceEnabled;
        private double _savedProBalanceThreshold = 22.0;
        private bool _hasSavedBaseline;

        private static readonly HashSet<string> BackgroundHeavyApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "chrome", "msedge", "firefox", "opera", "brave", "vivaldi",
            "OneDrive", "Teams", "ms-teams", "Discord", "Spotify",
            "steamwebhelper", "EpicWebHelper", "Dropbox", "GoogleDriveFS",
            "SearchIndexer", "PhoneExperienceHost", "Widgets", "WidgetService",
            "Slack", "WhatsApp", "Telegram"
        };

        public SystemProfile ActiveProfile { get; private set; }

        public ProfileManager()
        {
            ActiveProfile = SystemProfile.Normal;
        }

        public static string GetProfileLabel(SystemProfile profile)
        {
            switch (profile)
            {
                case SystemProfile.Game: return "Modo Jogo";
                case SystemProfile.Eco: return "Modo Economia";
                default: return "Padrao";
            }
        }

        public ProfileSwitchResult ApplyProfile(
            SystemProfile target,
            List<ProcessItem> runningProcesses,
            CpuReducer cpu,
            MemoryReducer ram,
            DiskNetworkReducer disk,
            MemoryCleanOptions ramOptions)
        {
            ProfileSwitchResult result = new ProfileSwitchResult();
            result.ActiveProfile = target;

            if (target == SystemProfile.Normal)
            {
                return RestoreNormal(cpu, disk);
            }

            // Salva baseline antes de sair do Modo Padrao
            if (ActiveProfile == SystemProfile.Normal && !_hasSavedBaseline)
            {
                _savedPowerPlanGuid = PowerApi.GetActivePowerScheme();
                _savedProBalanceEnabled = cpu.ProBalanceEnabled;
                _savedProBalanceThreshold = cpu.ProBalanceThresholdPercent;
                _hasSavedBaseline = true;
            }
            else
            {
                // Se estava em outro perfil especial, limpa overrides anteriores primeiro
                RevertTouchedProcesses(cpu, disk);
            }

            ActiveProfile = target;

            if (target == SystemProfile.Game)
            {
                // 1. Plano de Energia -> Alto Desempenho
                cpu.SwitchPowerPlan(PowerApi.HighPerformanceGuid);
                result.PowerPlanApplied = "Alto Desempenho";

                // 2. ProBalance ativo para segurar processos em 2o plano durante jogos
                cpu.ProBalanceThresholdPercent = 18.0;
                cpu.ProBalanceEnabled = true;

                // 3. Limpeza rapida de RAM antes de jogar
                MemoryCleanResult ramRes = ram.CleanMemory(ramOptions ?? MemoryCleanOptions.Recommended());
                result.RamFreedMb = ramRes.FreedMb;

                // 4. EcoQoS + I/O VeryLow em apps pesados em segundo plano (nunca na janela ativa)
                result.ProcessesAdjusted = ThrottleBackgroundApps(runningProcesses, cpu, disk, true);

                result.Summary = string.Format(
                    "Modo Jogo ATIVO: Alto Desempenho | ProBalance ON | {0:F1} MB RAM liberados | {1} app(s) em 2o plano contidos.",
                    result.RamFreedMb, result.ProcessesAdjusted);

                ApiLogger.Log("PERFIL", "ProfileManager.Apply(Modo Jogo)", result.Summary, true);
                return result;
            }
            else // SystemProfile.Eco
            {
                // 1. Plano de Energia -> Economia de Energia (reduz clock, calor e ventoinha)
                cpu.SwitchPowerPlan(PowerApi.PowerSaverGuid);
                result.PowerPlanApplied = "Economia de Energia";

                // 2. ProBalance mais sensivel para evitar picos
                cpu.ProBalanceThresholdPercent = 15.0;
                cpu.ProBalanceEnabled = true;

                // 3. EcoQoS em processos de segundo plano que estejam usando CPU ou na lista de background
                result.ProcessesAdjusted = ThrottleBackgroundApps(runningProcesses, cpu, disk, false);

                result.Summary = string.Format(
                    "Modo Economia ATIVO: Economia de Energia | ProBalance (15%) | {0} app(s) em Modo Eficiencia (EcoQoS).",
                    result.ProcessesAdjusted);

                ApiLogger.Log("PERFIL", "ProfileManager.Apply(Modo Economia)", result.Summary, true);
                return result;
            }
        }

        private ProfileSwitchResult RestoreNormal(CpuReducer cpu, DiskNetworkReducer disk)
        {
            ProfileSwitchResult result = new ProfileSwitchResult();
            result.ActiveProfile = SystemProfile.Normal;

            int reverted = RevertTouchedProcesses(cpu, disk);
            result.ProcessesAdjusted = reverted;

            if (_hasSavedBaseline)
            {
                Guid restoreGuid = _savedPowerPlanGuid != Guid.Empty ? _savedPowerPlanGuid : PowerApi.BalancedGuid;
                cpu.SwitchPowerPlan(restoreGuid);
                result.PowerPlanApplied = PowerApi.GetPowerSchemeName(restoreGuid);

                cpu.ProBalanceThresholdPercent = _savedProBalanceThreshold;
                cpu.ProBalanceEnabled = _savedProBalanceEnabled;
                if (!_savedProBalanceEnabled)
                {
                    cpu.RestoreAllProBalance();
                }
                _hasSavedBaseline = false;
            }
            else
            {
                cpu.SwitchPowerPlan(PowerApi.BalancedGuid);
                result.PowerPlanApplied = "Equilibrado";
            }

            ActiveProfile = SystemProfile.Normal;
            result.Summary = string.Format(
                "Modo Padrao restaurado: Plano {0} | {1} processo(s) revertidos.",
                result.PowerPlanApplied, reverted);

            ApiLogger.Log("PERFIL", "ProfileManager.Apply(Padrao)", result.Summary, true);
            return result;
        }

        private int ThrottleBackgroundApps(List<ProcessItem> processes, CpuReducer cpu, DiskNetworkReducer disk, bool alsoLowIo)
        {
            if (processes == null) return 0;

            int fgPid = CpuReducer.GetForegroundPid();
            int myPid = Process.GetCurrentProcess().Id;
            int count = 0;

            foreach (ProcessItem p in processes)
            {
                if (p.Pid == fgPid || p.Pid == myPid || p.IsProtected) continue;

                bool isKnownBg = BackgroundHeavyApps.Contains(p.Name);
                bool isActiveBg = !alsoLowIo && p.CpuPercent >= 1.5;

                if (!isKnownBg && !isActiveBg) continue;

                bool touched = false;
                if (cpu.SetEfficiencyMode(p.Pid, p.Name, true))
                {
                    touched = true;
                }
                if (alsoLowIo && disk.SetProcessIoPriority(p.Pid, p.Name, NtApi.IoPriorityVeryLow))
                {
                    touched = true;
                }

                if (touched)
                {
                    lock (_sync) { _profileTouchedPids.Add(p.Pid); }
                    count++;
                }
            }

            return count;
        }

        private int RevertTouchedProcesses(CpuReducer cpu, DiskNetworkReducer disk)
        {
            List<int> pids;
            lock (_sync)
            {
                pids = new List<int>(_profileTouchedPids);
                _profileTouchedPids.Clear();
            }

            int reverted = 0;
            foreach (int pid in pids)
            {
                string label = "PID " + pid;
                bool ok1 = cpu.IsEcoQoSActive(pid) && cpu.SetEfficiencyMode(pid, label, false);
                bool ok2 = disk.IsLowIoActive(pid) && disk.SetProcessIoPriority(pid, label, NtApi.IoPriorityNormal);
                if (ok1 || ok2) reverted++;
            }
            return reverted;
        }

        public void RevertOnExit(CpuReducer cpu, DiskNetworkReducer disk)
        {
            if (ActiveProfile != SystemProfile.Normal)
            {
                RestoreNormal(cpu, disk);
            }
        }
    }
}
