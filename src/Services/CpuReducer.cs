using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using SystemReduct.Native;

namespace SystemReduct.Services
{
    /// <summary>
    /// Identidade composta imutavel de processo baseada em PID + CreationFileTimeUtc (precisao de 100 ns do FILETIME do Windows),
    /// usada para impedir operacoes em processos errados apos reutilizacao de PID pelo kernel.
    /// </summary>
    public struct ProcessIdentity : IEquatable<ProcessIdentity>
    {
        public readonly int Pid;
        public readonly long CreationFileTimeUtc;

        public ProcessIdentity(int pid, long creationFileTimeUtc)
        {
            Pid = pid;
            CreationFileTimeUtc = creationFileTimeUtc;
        }

        public bool IsValid
        {
            get { return Pid > 4 && CreationFileTimeUtc > 0; }
        }

        public bool Equals(ProcessIdentity other)
        {
            return Pid == other.Pid && CreationFileTimeUtc == other.CreationFileTimeUtc;
        }

        public override bool Equals(object obj)
        {
            if (obj is ProcessIdentity)
            {
                return Equals((ProcessIdentity)obj);
            }
            return false;
        }

        public override int GetHashCode()
        {
            unchecked
            {
                return (Pid * 397) ^ CreationFileTimeUtc.GetHashCode();
            }
        }

        public static bool operator ==(ProcessIdentity left, ProcessIdentity right)
        {
            return left.Equals(right);
        }

        public static bool operator !=(ProcessIdentity left, ProcessIdentity right)
        {
            return !left.Equals(right);
        }

        public override string ToString()
        {
            return string.Format("PID={0}@{1}", Pid, CreationFileTimeUtc);
        }
    }

    public interface ICpuReducerOperations
    {
        bool TryInspectProcess(int pid, out ProcessIdentity identity, out string actualProcessName, out bool hasExited);
        bool TrySetEcoQoS(int pid, ProcessIdentity expectedIdentity, bool enable, out int win32Error);
        bool TryGetPriorityClass(int pid, ProcessIdentity expectedIdentity, out ProcessPriorityClass priorityClass, out string error);
        bool TrySetPriorityClass(int pid, ProcessIdentity expectedIdentity, ProcessPriorityClass priorityClass, out string error);
        bool TrySetPriorityClassNative(int pid, ProcessIdentity expectedIdentity, uint priorityClass, out int win32Error);
        bool TryGetAffinityMask(int pid, ProcessIdentity expectedIdentity, out IntPtr affinityMask, out string error);
        bool TrySetAffinityMask(int pid, ProcessIdentity expectedIdentity, IntPtr affinityMask, out string error);
        IntPtr CreateJobObject(out int win32Error);
        bool TrySetJobCpuRateControl(IntPtr hJob, bool enableHardCap, int maxPercent, out int win32Error);
        bool TryAssignProcessToJobObject(IntPtr hJob, int pid, ProcessIdentity expectedIdentity, out int win32Error);
        void CloseJobHandle(IntPtr hJob);
        int GetProcessorCount();
        int GetCurrentProcessId();
        int GetForegroundPid();
    }

    /// <summary>
    /// Motor de "CPU Reduct":
    /// - EcoQoS / Modo Eficiencia do Windows 11 (SetProcessInformation -> ProcessPowerThrottling) com restauracao exata de prioridade original
    /// - Teto rigido de % de CPU por processo via Windows Job Objects (JobObjectCpuRateControlInformation) com ciclo de vida seguro
    /// - Controle de Prioridade (SetPriorityClass) e Afinidade de Nucleos (ProcessorAffinity) com restauracao exata da mascara original
    /// - ProBalance automatico com validacao de identidade PID + CreationTime (imune a reutilizacao de PID)
    /// - Troca de Planos de Energia (powrprof.dll)
    /// </summary>
    public class CpuReducer : IDisposable
    {
        private sealed class JobControlEntry
        {
            public ProcessIdentity Identity;
            public IntPtr Handle;
            public int CapPercent;
            public bool Disposed;
        }

        private sealed class EcoQosEntry
        {
            public ProcessIdentity Identity;
            public bool HasOriginalPriority;
            public ProcessPriorityClass OriginalPriority;
        }

        private sealed class AffinityEntry
        {
            public ProcessIdentity Identity;
            public IntPtr OriginalAffinity;
        }

        private sealed class ProBalanceEntry
        {
            public ProcessIdentity Identity;
            public ProcessPriorityClass OriginalPriority;
        }

        private sealed class PidGateEntry
        {
            public readonly object SyncRoot = new object();
            public int RefCount;
        }

        private readonly ICpuReducerOperations _ops;
        private readonly object _sync = new object();
        private readonly Dictionary<int, PidGateEntry> _pidGates = new Dictionary<int, PidGateEntry>();
        private readonly Dictionary<int, JobControlEntry> _jobEntries = new Dictionary<int, JobControlEntry>();
        private readonly Dictionary<int, EcoQosEntry> _ecoQosEntries = new Dictionary<int, EcoQosEntry>();
        private readonly Dictionary<int, AffinityEntry> _affinityEntries = new Dictionary<int, AffinityEntry>();
        private readonly Dictionary<int, ProBalanceEntry> _proBalanceEntries = new Dictionary<int, ProBalanceEntry>();
        private bool _disposed;

        public bool ProBalanceEnabled { get; set; }
        public double ProBalanceThresholdPercent { get; set; }

        public int ProBalanceActiveCount
        {
            get
            {
                lock (_sync) { return _proBalanceEntries.Count; }
            }
        }

        public int ActiveJobHandleCount
        {
            get
            {
                lock (_sync) { return _jobEntries.Count; }
            }
        }

        public int TrackedEcoQosCount
        {
            get
            {
                lock (_sync) { return _ecoQosEntries.Count; }
            }
        }

        public int TrackedAffinityCount
        {
            get
            {
                lock (_sync) { return _affinityEntries.Count; }
            }
        }

        public CpuReducer()
            : this(null)
        {
        }

        public CpuReducer(ICpuReducerOperations operations)
        {
            _ops = operations ?? new DefaultCpuReducerOperations();
            ProBalanceEnabled = false;
            ProBalanceThresholdPercent = 22.0;
        }

        private bool IsDisposed()
        {
            lock (_sync) { return _disposed; }
        }

        private PidGateEntry AcquirePidGate(int pid)
        {
            lock (_sync)
            {
                PidGateEntry gate;
                if (!_pidGates.TryGetValue(pid, out gate))
                {
                    gate = new PidGateEntry();
                    _pidGates[pid] = gate;
                }
                gate.RefCount++;
                return gate;
            }
        }

        private void ReleasePidGate(int pid, PidGateEntry gate)
        {
            if (gate == null) return;
            lock (_sync)
            {
                if (gate.RefCount > 0)
                {
                    gate.RefCount--;
                }
                if (gate.RefCount == 0 &&
                    !_jobEntries.ContainsKey(pid) &&
                    !_ecoQosEntries.ContainsKey(pid) &&
                    !_affinityEntries.ContainsKey(pid) &&
                    !_proBalanceEntries.ContainsKey(pid))
                {
                    PidGateEntry current;
                    if (_pidGates.TryGetValue(pid, out current) && object.ReferenceEquals(current, gate))
                    {
                        _pidGates.Remove(pid);
                    }
                }
            }
        }

        private bool IsIdentityStillLive(int pid, ProcessIdentity expected)
        {
            ProcessIdentity current;
            string actualName;
            bool hasExited;
            return _ops.TryInspectProcess(pid, out current, out actualName, out hasExited) &&
                   !hasExited &&
                   current.IsValid &&
                   current == expected;
        }

        private void CloseJobEntryBestEffort(JobControlEntry entry)
        {
            if (entry == null || entry.Disposed) return;
            entry.Disposed = true;
            IntPtr hJob = entry.Handle;
            entry.Handle = IntPtr.Zero;
            if (hJob != IntPtr.Zero && hJob != Kernel32Api.INVALID_HANDLE_VALUE)
            {
                int ignoreErr;
                try { _ops.TrySetJobCpuRateControl(hJob, false, 0, out ignoreErr); } catch { }
                try { _ops.CloseJobHandle(hJob); } catch { }
            }
        }

        public int GetCpuCapPercent(int pid)
        {
            ProcessIdentity expectedId;
            int capPercent;
            lock (_sync)
            {
                JobControlEntry entry;
                if (!_jobEntries.TryGetValue(pid, out entry)) return 0;
                expectedId = entry.Identity;
                capPercent = entry.CapPercent;
            }

            if (!IsIdentityStillLive(pid, expectedId))
            {
                PruneStalePid(pid, expectedId);
                return 0;
            }

            lock (_sync)
            {
                JobControlEntry latest;
                if (_jobEntries.TryGetValue(pid, out latest) && latest.Identity == expectedId)
                {
                    return latest.CapPercent;
                }
            }

            return capPercent;
        }

        public bool IsEcoQoSActive(int pid)
        {
            EcoQosEntry entry;
            lock (_sync)
            {
                if (!_ecoQosEntries.TryGetValue(pid, out entry)) return false;
            }

            if (!IsIdentityStillLive(pid, entry.Identity))
            {
                PruneStalePid(pid, entry.Identity);
                return false;
            }

            return true;
        }

        public bool IsProBalanceActive(int pid)
        {
            ProBalanceEntry entry;
            lock (_sync)
            {
                if (!_proBalanceEntries.TryGetValue(pid, out entry)) return false;
            }

            if (!IsIdentityStillLive(pid, entry.Identity))
            {
                PruneStalePid(pid, entry.Identity);
                return false;
            }

            return true;
        }

        public bool HasSavedAffinity(int pid)
        {
            AffinityEntry entry;
            lock (_sync)
            {
                if (!_affinityEntries.TryGetValue(pid, out entry)) return false;
            }

            if (!IsIdentityStillLive(pid, entry.Identity))
            {
                PruneStalePid(pid, entry.Identity);
                return false;
            }

            return true;
        }

        private void PruneStalePid(int pid, ProcessIdentity staleIdentity)
        {
            PidGateEntry gate = AcquirePidGate(pid);
            try
            {
                JobControlEntry jobToClose = null;
                lock (gate.SyncRoot)
                {
                    lock (_sync)
                    {
                        JobControlEntry je;
                        if (_jobEntries.TryGetValue(pid, out je) && je.Identity == staleIdentity)
                        {
                            _jobEntries.Remove(pid);
                            jobToClose = je;
                        }

                        EcoQosEntry ee;
                        if (_ecoQosEntries.TryGetValue(pid, out ee) && ee.Identity == staleIdentity)
                        {
                            _ecoQosEntries.Remove(pid);
                        }

                        AffinityEntry ae;
                        if (_affinityEntries.TryGetValue(pid, out ae) && ae.Identity == staleIdentity)
                        {
                            _affinityEntries.Remove(pid);
                        }

                        ProBalanceEntry pe;
                        if (_proBalanceEntries.TryGetValue(pid, out pe) && pe.Identity == staleIdentity)
                        {
                            _proBalanceEntries.Remove(pid);
                        }
                    }

                    if (jobToClose != null)
                    {
                        CloseJobEntryBestEffort(jobToClose);
                    }
                }
            }
            finally
            {
                ReleasePidGate(pid, gate);
            }
        }

        /// <summary>
        /// Remove registros de processos encerrados ou cujos PIDs foram reutilizados pelo Windows,
        /// fechando handles de Job Objects obsoletos sem afetar novos processos.
        /// A inspecao ocorre sob o gate per-PID para impedir poda indevida de processo recem-registrado.
        /// </summary>
        public int PruneDeadProcesses()
        {
            HashSet<int> trackedPids = new HashSet<int>();
            lock (_sync)
            {
                foreach (int p in _jobEntries.Keys) trackedPids.Add(p);
                foreach (int p in _ecoQosEntries.Keys) trackedPids.Add(p);
                foreach (int p in _affinityEntries.Keys) trackedPids.Add(p);
                foreach (int p in _proBalanceEntries.Keys) trackedPids.Add(p);
            }

            int pruned = 0;
            foreach (int pid in trackedPids)
            {
                PidGateEntry gate = AcquirePidGate(pid);
                try
                {
                    JobControlEntry jobToClose = null;
                    bool removedAny = false;

                    lock (gate.SyncRoot)
                    {
                        ProcessIdentity current;
                        string actualName;
                        bool hasExited;
                        bool alive = _ops.TryInspectProcess(pid, out current, out actualName, out hasExited) &&
                                     !hasExited &&
                                     current.IsValid;

                        lock (_sync)
                        {
                            JobControlEntry je;
                            if (_jobEntries.TryGetValue(pid, out je) && (!alive || je.Identity != current))
                            {
                                _jobEntries.Remove(pid);
                                jobToClose = je;
                                removedAny = true;
                            }

                            EcoQosEntry ee;
                            if (_ecoQosEntries.TryGetValue(pid, out ee) && (!alive || ee.Identity != current))
                            {
                                _ecoQosEntries.Remove(pid);
                                removedAny = true;
                            }

                            AffinityEntry ae;
                            if (_affinityEntries.TryGetValue(pid, out ae) && (!alive || ae.Identity != current))
                            {
                                _affinityEntries.Remove(pid);
                                removedAny = true;
                            }

                            ProBalanceEntry pe;
                            if (_proBalanceEntries.TryGetValue(pid, out pe) && (!alive || pe.Identity != current))
                            {
                                _proBalanceEntries.Remove(pid);
                                removedAny = true;
                            }
                        }

                        if (jobToClose != null)
                        {
                            CloseJobEntryBestEffort(jobToClose);
                        }
                    }

                    if (removedAny) pruned++;
                }
                finally
                {
                    ReleasePidGate(pid, gate);
                }
            }

            return pruned;
        }

        /// <summary>
        /// Ativa ou desativa o Modo Eficiencia (EcoQoS) no processo usando ProcessPowerThrottling,
        /// preservando e restaurando exatamente a prioridade original associada a PID + CreationTime.
        /// </summary>
        public bool SetEfficiencyMode(int pid, string processName, bool enable)
        {
            if (pid == _ops.GetCurrentProcessId() || ProcessCatalog.IsProtectedSystemProcess(processName, pid))
            {
                ApiLogger.Log("CPU", "EcoQoS(" + processName + " #" + pid + ")", "Bloqueado (processo critico do Windows ou proprio processo)", false);
                return false;
            }

            PidGateEntry gate = AcquirePidGate(pid);
            try
            {
                lock (gate.SyncRoot)
                {
                    ProcessIdentity currentId;
                    string actualName;
                    bool hasExited;
                    bool inspected = _ops.TryInspectProcess(pid, out currentId, out actualName, out hasExited);
                    bool alive = inspected && !hasExited && currentId.IsValid;

                    if (!enable)
                    {
                        return DisableEfficiencyModeLocked(pid, processName, alive, currentId, actualName);
                    }

                    if (IsDisposed())
                    {
                        return false;
                    }

                    if (!alive)
                    {
                        PruneStaleEntriesUnderGate(pid, new ProcessIdentity(0, 0), false);
                        ApiLogger.Log("CPU", "SetProcessInformation(EcoQoS ON, " + processName + " #" + pid + ")", "Processo encerrado ou metadados inacessiveis", false);
                        return false;
                    }

                    if (ProcessCatalog.IsProtectedSystemProcess(actualName, pid))
                    {
                        ApiLogger.Log("CPU", "EcoQoS(" + actualName + " #" + pid + ")", "Bloqueado (processo critico detectado por metadados reais)", false);
                        return false;
                    }

                    // Descarta eventual registro obsoleto de PID reutilizado antes de registrar o novo processo
                    PruneStaleEntriesUnderGate(pid, currentId, true);

                    EcoQosEntry existingEco;
                    ProBalanceEntry existingPb;
                    lock (_sync)
                    {
                        _ecoQosEntries.TryGetValue(pid, out existingEco);
                        _proBalanceEntries.TryGetValue(pid, out existingPb);
                    }

                    bool alreadyHasEcoEntry = (existingEco != null && existingEco.Identity == currentId);
                    bool alreadyHadOriginalPriority = (alreadyHasEcoEntry && existingEco.HasOriginalPriority);
                    bool fromProBalance = (!alreadyHadOriginalPriority && existingPb != null && existingPb.Identity == currentId);

                    bool hasOriginalPriority = false;
                    ProcessPriorityClass originalPriority = ProcessPriorityClass.Normal;

                    if (alreadyHadOriginalPriority)
                    {
                        hasOriginalPriority = true;
                        originalPriority = existingEco.OriginalPriority;
                    }
                    else if (fromProBalance)
                    {
                        // Se o ProBalance ja rebaixou este mesmo processo, assume a posse da prioridade anterior ao ProBalance
                        hasOriginalPriority = true;
                        originalPriority = existingPb.OriginalPriority;
                    }
                    else
                    {
                        string prioReadErr;
                        if (_ops.TryGetPriorityClass(pid, currentId, out originalPriority, out prioReadErr))
                        {
                            hasOriginalPriority = true;
                        }
                    }

                    int ecoErr;
                    bool ecoOk = _ops.TrySetEcoQoS(pid, currentId, true, out ecoErr);
                    if (!ecoOk)
                    {
                        ApiLogger.Log(
                            "CPU",
                            string.Format("SetProcessInformation(ProcessPowerThrottling=EcoQoS ON, {0} #{1})", actualName, pid),
                            "Falhou (Win32=" + ecoErr + ")",
                            false);
                        return false;
                    }

                    // No Windows 11, combinar EcoQoS com IDLE_PRIORITY_CLASS ativa o icone verde "Modo Eficiencia",
                    // mas so altera a prioridade quando a prioridade original foi capturada com seguranca.
                    // Uma falha transitoria de reaplicacao jamais pode apagar HasOriginalPriority ja salvo para esta identidade.
                    bool priorityApplied = false;
                    if (hasOriginalPriority)
                    {
                        string prioSetErr;
                        priorityApplied = _ops.TrySetPriorityClass(pid, currentId, ProcessPriorityClass.Idle, out prioSetErr);
                    }

                    EcoQosEntry newEntry = new EcoQosEntry();
                    newEntry.Identity = currentId;
                    newEntry.HasOriginalPriority = alreadyHadOriginalPriority || (hasOriginalPriority && priorityApplied);
                    newEntry.OriginalPriority = originalPriority;

                    bool disposedDuringCommit = false;
                    lock (_sync)
                    {
                        if (_disposed)
                        {
                            disposedDuringCommit = true;
                        }
                        else
                        {
                            _ecoQosEntries[pid] = newEntry;
                            // EcoQoS assumiu controle da prioridade original: remove ProBalance deste PID para impedir
                            // que TickProBalance/RestoreAllProBalance sobrescrevam Idle enquanto EcoQoS estiver ativo.
                            if (newEntry.HasOriginalPriority)
                            {
                                ProBalanceEntry pbCheck;
                                if (_proBalanceEntries.TryGetValue(pid, out pbCheck) && pbCheck.Identity == currentId)
                                {
                                    _proBalanceEntries.Remove(pid);
                                }
                            }
                        }
                    }

                    if (disposedDuringCommit)
                    {
                        RollbackEcoQoSOnDispose(
                            pid,
                            actualName,
                            currentId,
                            alreadyHasEcoEntry,
                            alreadyHadOriginalPriority,
                            hasOriginalPriority && priorityApplied,
                            originalPriority);
                        return false;
                    }

                    ApiLogger.Log(
                        "CPU",
                        string.Format("SetProcessInformation(ProcessPowerThrottling=EcoQoS ON, {0} #{1})", actualName, pid),
                        newEntry.HasOriginalPriority ? ("OK (Prioridade original salva: " + originalPriority + ")") : "OK (EcoQoS ativo)",
                        true);
                    return true;
                }
            }
            finally
            {
                ReleasePidGate(pid, gate);
            }
        }

        private void RollbackEcoQoSOnDispose(
            int pid,
            string actualName,
            ProcessIdentity expectedIdentity,
            bool alreadyHasEcoEntry,
            bool alreadyHadOriginalPriority,
            bool appliedIdleThisCall,
            ProcessPriorityClass originalPriority)
        {
            if (!alreadyHasEcoEntry)
            {
                int rbEcoErr;
                bool rbEcoOk = _ops.TrySetEcoQoS(pid, expectedIdentity, false, out rbEcoErr);
                ApiLogger.Log(
                    "CPU",
                    string.Format("SetProcessInformation(EcoQoS Rollback Dispose, {0} #{1})", actualName, pid),
                    rbEcoOk ? "OK (EcoQoS revertido apos Dispose concorrente)" : ("Falha no rollback de EcoQoS (Win32=" + rbEcoErr + ")"),
                    rbEcoOk);
            }

            if (appliedIdleThisCall && !alreadyHadOriginalPriority)
            {
                string rbPrioErr;
                bool rbPrioOk = _ops.TrySetPriorityClass(pid, expectedIdentity, originalPriority, out rbPrioErr);
                ApiLogger.Log(
                    "CPU",
                    string.Format("SetPriorityClass(EcoQoS Rollback Dispose, {0} #{1}, {2})", actualName, pid, originalPriority),
                    rbPrioOk ? "OK (Prioridade original restaurada apos Dispose concorrente)" : ("Falha no rollback de prioridade: " + (rbPrioErr ?? "erro")),
                    rbPrioOk);
            }
        }

        private bool DisableEfficiencyModeLocked(int pid, string processName, bool alive, ProcessIdentity currentId, string actualName)
        {
            EcoQosEntry saved;
            lock (_sync)
            {
                _ecoQosEntries.TryGetValue(pid, out saved);
            }

            if (saved != null)
            {
                if (!alive)
                {
                    lock (_sync)
                    {
                        _ecoQosEntries.Remove(pid);
                    }
                    ApiLogger.Log("CPU", "EcoQoS OFF(" + processName + " #" + pid + ")", "Registro obsoleto removido (processo ja encerrado)", true);
                    return true;
                }

                if (currentId != saved.Identity)
                {
                    lock (_sync)
                    {
                        _ecoQosEntries.Remove(pid);
                    }
                    ApiLogger.Log(
                        "CPU",
                        "EcoQoS OFF(" + actualName + " #" + pid + ")",
                        "Abortado: reutilizacao de PID detectada (esperado=" + saved.Identity + ", atual=" + currentId + ")",
                        false);
                    return false;
                }

                int ecoErr;
                bool ecoOk = _ops.TrySetEcoQoS(pid, saved.Identity, false, out ecoErr);
                bool prioOk = true;
                string prioErr = null;
                if (ecoOk && saved.HasOriginalPriority)
                {
                    prioOk = _ops.TrySetPriorityClass(pid, saved.Identity, saved.OriginalPriority, out prioErr);
                }

                if (ecoOk && prioOk)
                {
                    lock (_sync)
                    {
                        _ecoQosEntries.Remove(pid);
                    }
                    ApiLogger.Log(
                        "CPU",
                        string.Format("SetProcessInformation(ProcessPowerThrottling=OFF, {0} #{1})", actualName, pid),
                        saved.HasOriginalPriority ? ("OK (Prioridade restaurada: " + saved.OriginalPriority + ")") : "OK",
                        true);
                    return true;
                }

                string failDetail = !ecoOk
                    ? ("EcoQoS OFF falhou (Win32=" + ecoErr + ")")
                    : ("Restauracao de prioridade (" + saved.OriginalPriority + ") falhou: " + (prioErr ?? "erro"));
                ApiLogger.Log("CPU", string.Format("SetProcessInformation(ProcessPowerThrottling=OFF, {0} #{1})", actualName, pid), failDetail, false);
                return false;
            }

            // Sem registro previo: nao sobrescreve prioridade com valor arbitrario (Normal)
            if (!alive || ProcessCatalog.IsProtectedSystemProcess(actualName, pid))
            {
                return false;
            }

            int offErr;
            bool offOk = _ops.TrySetEcoQoS(pid, currentId, false, out offErr);
            ApiLogger.Log(
                "CPU",
                string.Format("SetProcessInformation(ProcessPowerThrottling=OFF, {0} #{1})", actualName, pid),
                offOk ? "OK (sem registro de prioridade original; prioridade preservada)" : ("Falhou (Win32=" + offErr + ")"),
                offOk);
            return offOk;
        }

        private void PruneStaleEntriesUnderGate(int pid, ProcessIdentity currentId, bool hasLiveCurrent)
        {
            JobControlEntry jobToClose = null;
            lock (_sync)
            {
                JobControlEntry je;
                if (_jobEntries.TryGetValue(pid, out je) && (!hasLiveCurrent || je.Identity != currentId))
                {
                    _jobEntries.Remove(pid);
                    jobToClose = je;
                }

                EcoQosEntry ee;
                if (_ecoQosEntries.TryGetValue(pid, out ee) && (!hasLiveCurrent || ee.Identity != currentId))
                {
                    _ecoQosEntries.Remove(pid);
                }

                AffinityEntry ae;
                if (_affinityEntries.TryGetValue(pid, out ae) && (!hasLiveCurrent || ae.Identity != currentId))
                {
                    _affinityEntries.Remove(pid);
                }

                ProBalanceEntry pe;
                if (_proBalanceEntries.TryGetValue(pid, out pe) && (!hasLiveCurrent || pe.Identity != currentId))
                {
                    _proBalanceEntries.Remove(pid);
                }
            }

            if (jobToClose != null)
            {
                CloseJobEntryBestEffort(jobToClose);
            }
        }

        /// <summary>
        /// Aplica um teto rigido de % de CPU (1% a 99%) usando Windows Job Objects (controlado pelo kernel),
        /// serializado por PID, validado por PID + CreationTime e com rollback seguro em falhas parciais.
        /// </summary>
        public bool SetCpuCap(int pid, string processName, int maxPercent)
        {
            if (pid == _ops.GetCurrentProcessId() || ProcessCatalog.IsProtectedSystemProcess(processName, pid))
            {
                ApiLogger.Log("CPU", "JobObjectCpuCap(" + processName + " #" + pid + ")", "Bloqueado (processo critico do Windows ou proprio processo)", false);
                return false;
            }

            if (maxPercent <= 0 || maxPercent >= 100)
            {
                return RemoveCpuCap(pid, processName);
            }

            PidGateEntry gate = AcquirePidGate(pid);
            try
            {
                lock (gate.SyncRoot)
                {
                    if (IsDisposed())
                    {
                        return false;
                    }

                    ProcessIdentity currentId;
                    string actualName;
                    bool hasExited;
                    if (!_ops.TryInspectProcess(pid, out currentId, out actualName, out hasExited) || hasExited || !currentId.IsValid)
                    {
                        PruneStaleEntriesUnderGate(pid, new ProcessIdentity(0, 0), false);
                        ApiLogger.Log("CPU", "JobObjectCpuCap(" + processName + " #" + pid + ")", "Processo encerrado ou metadados inacessiveis", false);
                        return false;
                    }

                    if (ProcessCatalog.IsProtectedSystemProcess(actualName, pid))
                    {
                        ApiLogger.Log("CPU", "JobObjectCpuCap(" + actualName + " #" + pid + ")", "Bloqueado (processo critico detectado por metadados reais)", false);
                        return false;
                    }

                    // Remove qualquer entrada/Job obsoleto se o PID tiver sido reutilizado
                    PruneStaleEntriesUnderGate(pid, currentId, true);

                    JobControlEntry existing;
                    lock (_sync)
                    {
                        if (_disposed) return false;
                        _jobEntries.TryGetValue(pid, out existing);
                    }

                    if (existing != null && !existing.Disposed && existing.Handle != IntPtr.Zero && existing.Identity == currentId)
                    {
                        int updErr;
                        bool updOk = _ops.TrySetJobCpuRateControl(existing.Handle, true, maxPercent, out updErr);
                        if (updOk)
                        {
                            lock (_sync)
                            {
                                existing.CapPercent = maxPercent;
                            }
                        }

                        ApiLogger.Log(
                            "CPU",
                            string.Format("SetInformationJobObject(HardCap={0}%, {1} #{2})", maxPercent, actualName, pid),
                            updOk ? "OK (Limite atualizado pelo Kernel)" : ("Falhou (Win32=" + updErr + ")"),
                            updOk);
                        return updOk;
                    }

                    // Criacao atomica de novo Job Object: configura o limite ANTES de associar o processo;
                    // se qualquer etapa falhar ou Dispose ocorrer concorrentemente, reverte e fecha o handle em finally.
                    int createErr;
                    IntPtr hJob = _ops.CreateJobObject(out createErr);
                    if (hJob == IntPtr.Zero || hJob == Kernel32Api.INVALID_HANDLE_VALUE)
                    {
                        ApiLogger.Log("CPU", "CreateJobObject(" + actualName + ")", "Falhou (Win32=" + createErr + ")", false);
                        return false;
                    }

                    bool committed = false;
                    try
                    {
                        int cfgErr;
                        if (!_ops.TrySetJobCpuRateControl(hJob, true, maxPercent, out cfgErr))
                        {
                            ApiLogger.Log(
                                "CPU",
                                string.Format("SetInformationJobObject(HardCap={0}%, {1} #{2})", maxPercent, actualName, pid),
                                "Falhou na configuracao do Job Object (Win32=" + cfgErr + ")",
                                false);
                            return false;
                        }

                        int assignErr;
                        if (!_ops.TryAssignProcessToJobObject(hJob, pid, currentId, out assignErr))
                        {
                            ApiLogger.Log(
                                "CPU",
                                "AssignProcessToJobObject(" + actualName + " #" + pid + ")",
                                "Falhou (Win32=" + assignErr + ")",
                                false);
                            return false;
                        }

                        JobControlEntry entry = new JobControlEntry();
                        entry.Identity = currentId;
                        entry.Handle = hJob;
                        entry.CapPercent = maxPercent;
                        entry.Disposed = false;

                        lock (_sync)
                        {
                            if (_disposed)
                            {
                                return false;
                            }
                            _jobEntries[pid] = entry;
                            committed = true;
                        }

                        ApiLogger.Log(
                            "CPU",
                            string.Format("SetInformationJobObject(HardCap={0}%, {1} #{2})", maxPercent, actualName, pid),
                            "OK (Limite ativo pelo Kernel)",
                            true);
                        return true;
                    }
                    finally
                    {
                        if (!committed)
                        {
                            int ignoreErr;
                            try { _ops.TrySetJobCpuRateControl(hJob, false, 0, out ignoreErr); } catch { }
                            try { _ops.CloseJobHandle(hJob); } catch { }
                        }
                    }
                }
            }
            finally
            {
                ReleasePidGate(pid, gate);
            }
        }

        public bool RemoveCpuCap(int pid, string processName)
        {
            PidGateEntry gate = AcquirePidGate(pid);
            try
            {
                lock (gate.SyncRoot)
                {
                    JobControlEntry entry;
                    lock (_sync)
                    {
                        if (!_jobEntries.TryGetValue(pid, out entry))
                        {
                            return true;
                        }
                        _jobEntries.Remove(pid);
                    }

                    if (entry == null || entry.Disposed || entry.Handle == IntPtr.Zero)
                    {
                        return true;
                    }

                    bool stillSameLiveProcess = IsIdentityStillLive(pid, entry.Identity);
                    int disableErr = 0;
                    bool disableOk = true;
                    IntPtr hJob = entry.Handle;
                    entry.Disposed = true;
                    entry.Handle = IntPtr.Zero;

                    try
                    {
                        disableOk = _ops.TrySetJobCpuRateControl(hJob, false, 0, out disableErr);
                    }
                    finally
                    {
                        try { _ops.CloseJobHandle(hJob); } catch { }
                    }

                    if (!stillSameLiveProcess)
                    {
                        ApiLogger.Log(
                            "CPU",
                            "RemoveJobObjectCpuCap(" + processName + " #" + pid + ")",
                            "OK (Handle de Job obsoleto liberado; processo encerrado ou PID reutilizado)",
                            true);
                        return true;
                    }

                    ApiLogger.Log(
                        "CPU",
                        "RemoveJobObjectCpuCap(" + processName + " #" + pid + ")",
                        disableOk ? "OK (Limite removido)" : ("Falhou ao desativar limite antes de fechar Job (Win32=" + disableErr + ")"),
                        disableOk);
                    return disableOk;
                }
            }
            finally
            {
                ReleasePidGate(pid, gate);
            }
        }

        public bool SetPriority(int pid, string processName, uint priorityClass, string label)
        {
            if (pid == _ops.GetCurrentProcessId() || ProcessCatalog.IsProtectedSystemProcess(processName, pid))
            {
                ApiLogger.Log("CPU", "SetPriorityClass(" + processName + ")", "Bloqueado (processo critico ou proprio processo)", false);
                return false;
            }

            PidGateEntry gate = AcquirePidGate(pid);
            try
            {
                lock (gate.SyncRoot)
                {
                    if (IsDisposed()) return false;

                    ProcessIdentity currentId;
                    string actualName;
                    bool hasExited;
                    if (!_ops.TryInspectProcess(pid, out currentId, out actualName, out hasExited) || hasExited || !currentId.IsValid)
                    {
                        ApiLogger.Log("CPU", "SetPriorityClass(" + processName + ", " + label + ")", "Processo encerrado ou inacessivel", false);
                        return false;
                    }

                    if (ProcessCatalog.IsProtectedSystemProcess(actualName, pid))
                    {
                        ApiLogger.Log("CPU", "SetPriorityClass(" + actualName + ")", "Bloqueado (processo critico)", false);
                        return false;
                    }

                    int win32Err;
                    bool ok = _ops.TrySetPriorityClassNative(pid, currentId, priorityClass, out win32Err);
                    ApiLogger.Log(
                        "CPU",
                        "SetPriorityClass(" + actualName + " #" + pid + ", " + label + ")",
                        ok ? "OK" : ("Falhou (Win32=" + win32Err + ")"),
                        ok);
                    return ok;
                }
            }
            finally
            {
                ReleasePidGate(pid, gate);
            }
        }

        /// <summary>
        /// Restringe um processo a metade dos nucleos logicos preservando a afinidade original,
        /// ou restaura exatamente a afinidade original associada a PID + CreationTime.
        /// </summary>
        public bool SetAffinityMask(int pid, string processName, bool halfCoresOnly)
        {
            if (pid == _ops.GetCurrentProcessId() || ProcessCatalog.IsProtectedSystemProcess(processName, pid)) return false;

            PidGateEntry gate = AcquirePidGate(pid);
            try
            {
                lock (gate.SyncRoot)
                {
                    ProcessIdentity currentId;
                    string actualName;
                    bool hasExited;
                    bool inspected = _ops.TryInspectProcess(pid, out currentId, out actualName, out hasExited);
                    bool alive = inspected && !hasExited && currentId.IsValid;

                    if (!halfCoresOnly)
                    {
                        AffinityEntry saved;
                        lock (_sync)
                        {
                            _affinityEntries.TryGetValue(pid, out saved);
                        }

                        if (saved == null)
                        {
                            // Idempotente: sem afinidade original salva, nunca sobrescrever afinidade personalizada com mascara arbitraria
                            return true;
                        }

                        if (!alive)
                        {
                            lock (_sync)
                            {
                                _affinityEntries.Remove(pid);
                            }
                            ApiLogger.Log("CPU", "SetProcessAffinityMask(" + processName + " #" + pid + ")", "Registro obsoleto removido (processo encerrado)", true);
                            return true;
                        }

                        if (currentId != saved.Identity)
                        {
                            lock (_sync)
                            {
                                _affinityEntries.Remove(pid);
                            }
                            ApiLogger.Log(
                                "CPU",
                                "SetProcessAffinityMask(" + actualName + " #" + pid + ")",
                                "Abortado: reutilizacao de PID detectada (esperado=" + saved.Identity + ", atual=" + currentId + ")",
                                false);
                            return false;
                        }

                        string restoreErr;
                        if (!_ops.TrySetAffinityMask(pid, saved.Identity, saved.OriginalAffinity, out restoreErr))
                        {
                            ApiLogger.Log(
                                "CPU",
                                string.Format("SetProcessAffinityMask({0} #{1}, 0x{2:X})", actualName, pid, saved.OriginalAffinity.ToInt64()),
                                "Falhou ao restaurar afinidade original: " + (restoreErr ?? "erro"),
                                false);
                            return false;
                        }

                        lock (_sync)
                        {
                            _affinityEntries.Remove(pid);
                        }

                        ApiLogger.Log(
                            "CPU",
                            string.Format("SetProcessAffinityMask({0} #{1}, 0x{2:X})", actualName, pid, saved.OriginalAffinity.ToInt64()),
                            "OK (Afinidade original restaurada)",
                            true);
                        return true;
                    }

                    if (IsDisposed()) return false;

                    // Aplicar restricao para 50% dos nucleos
                    if (!alive || ProcessCatalog.IsProtectedSystemProcess(actualName, pid))
                    {
                        if (!alive) PruneStaleEntriesUnderGate(pid, new ProcessIdentity(0, 0), false);
                        ApiLogger.Log("CPU", "SetProcessAffinityMask(" + processName + " #" + pid + ")", "Processo encerrado, protegido ou inacessivel", false);
                        return false;
                    }

                    PruneStaleEntriesUnderGate(pid, currentId, true);

                    AffinityEntry existing;
                    lock (_sync)
                    {
                        _affinityEntries.TryGetValue(pid, out existing);
                    }

                    bool alreadyHadAffinityEntry = (existing != null && existing.Identity == currentId);
                    IntPtr originalMask;
                    if (alreadyHadAffinityEntry)
                    {
                        originalMask = existing.OriginalAffinity;
                    }
                    else
                    {
                        string readErr;
                        if (!_ops.TryGetAffinityMask(pid, currentId, out originalMask, out readErr))
                        {
                            ApiLogger.Log("CPU", "SetProcessAffinityMask(" + actualName + " #" + pid + ")", "Falhou ao capturar afinidade original: " + (readErr ?? "erro"), false);
                            return false;
                        }
                    }

                    int cores = Math.Min(_ops.GetProcessorCount(), 63);
                    if (cores < 2)
                    {
                        ApiLogger.Log("CPU", "SetProcessAffinityMask(" + actualName + " #" + pid + ")", "Ignorado (sistema com menos de 2 nucleos logicos)", true);
                        return true;
                    }

                    int half = Math.Max(1, cores / 2);
                    long mask = 0;
                    for (int i = half; i < cores; i++) mask |= (1L << i);

                    string setErr;
                    if (!_ops.TrySetAffinityMask(pid, currentId, new IntPtr(mask), out setErr))
                    {
                        ApiLogger.Log("CPU", "SetProcessAffinityMask(" + actualName + " #" + pid + ")", "Falhou: " + (setErr ?? "erro"), false);
                        return false;
                    }

                    AffinityEntry entry = new AffinityEntry();
                    entry.Identity = currentId;
                    entry.OriginalAffinity = originalMask;
                    bool disposedDuringCommit = false;
                    lock (_sync)
                    {
                        if (_disposed)
                        {
                            disposedDuringCommit = true;
                        }
                        else
                        {
                            _affinityEntries[pid] = entry;
                        }
                    }

                    if (disposedDuringCommit)
                    {
                        if (!alreadyHadAffinityEntry)
                        {
                            string rbErr;
                            bool rbOk = _ops.TrySetAffinityMask(pid, currentId, originalMask, out rbErr);
                            ApiLogger.Log(
                                "CPU",
                                string.Format("SetProcessAffinityMask(Rollback Dispose, {0} #{1}, 0x{2:X})", actualName, pid, originalMask.ToInt64()),
                                rbOk ? "OK (Afinidade original restaurada apos Dispose concorrente)" : ("Falha no rollback de afinidade: " + (rbErr ?? "erro")),
                                rbOk);
                        }
                        return false;
                    }

                    ApiLogger.Log(
                        "CPU",
                        string.Format("SetProcessAffinityMask({0} #{1}, 0x{2:X})", actualName, pid, mask),
                        string.Format("OK (Restrito a 50% dos nucleos; original=0x{0:X})", originalMask.ToInt64()),
                        true);
                    return true;
                }
            }
            finally
            {
                ReleasePidGate(pid, gate);
            }
        }

        /// <summary>
        /// Aplica EcoQoS e prioridade reduzida em processos de segundo plano que estejam usando CPU.
        /// </summary>
        public int OptimizeBackgroundCpu(List<ProcessItem> processes)
        {
            if (processes == null) return 0;

            int fgPid = _ops.GetForegroundPid();
            int myPid = _ops.GetCurrentProcessId();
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
        /// e restaura exatamente a prioridade original associada a PID + CreationTime quando o uso normaliza.
        /// </summary>
        public void TickProBalance(List<ProcessItem> processes)
        {
            if (!ProBalanceEnabled || processes == null || IsDisposed()) return;

            int fgPid = _ops.GetForegroundPid();
            int myPid = _ops.GetCurrentProcessId();

            foreach (ProcessItem item in processes)
            {
                bool alreadyRestrained;
                lock (_sync) { alreadyRestrained = _proBalanceEntries.ContainsKey(item.Pid); }

                if (alreadyRestrained)
                {
                    if (item.Pid == fgPid || item.CpuPercent < ProBalanceThresholdPercent * 0.4)
                    {
                        RestoreFromProBalance(item.Pid, item.Name);
                    }
                    continue;
                }

                if (item.Pid == fgPid || item.Pid == myPid || item.IsProtected) continue;

                if (item.CpuPercent >= ProBalanceThresholdPercent)
                {
                    PidGateEntry gate = AcquirePidGate(item.Pid);
                    try
                    {
                        lock (gate.SyncRoot)
                        {
                            if (IsDisposed()) return;

                            ProcessIdentity currentId;
                            string actualName;
                            bool hasExited;
                            if (!_ops.TryInspectProcess(item.Pid, out currentId, out actualName, out hasExited) ||
                                hasExited ||
                                !currentId.IsValid ||
                                ProcessCatalog.IsProtectedSystemProcess(actualName, item.Pid))
                            {
                                continue;
                            }

                            // Nao interferir em processo ja gerenciado por EcoQoS
                            bool ecoActiveForCurrent;
                            lock (_sync)
                            {
                                EcoQosEntry eco;
                                ecoActiveForCurrent = _ecoQosEntries.TryGetValue(item.Pid, out eco) && eco.Identity == currentId;
                            }
                            if (ecoActiveForCurrent)
                            {
                                continue;
                            }

                            ProcessPriorityClass prev;
                            string readErr;
                            if (!_ops.TryGetPriorityClass(item.Pid, currentId, out prev, out readErr))
                            {
                                continue;
                            }

                            if (prev == ProcessPriorityClass.Normal || prev == ProcessPriorityClass.AboveNormal)
                            {
                                string setErr;
                                if (_ops.TrySetPriorityClass(item.Pid, currentId, ProcessPriorityClass.BelowNormal, out setErr))
                                {
                                    ProBalanceEntry pb = new ProBalanceEntry();
                                    pb.Identity = currentId;
                                    pb.OriginalPriority = prev;
                                    lock (_sync)
                                    {
                                        if (!_disposed)
                                        {
                                            _proBalanceEntries[item.Pid] = pb;
                                        }
                                    }
                                    ApiLogger.Log(
                                        "CPU",
                                        string.Format("ProBalance -> BelowNormal({0} #{1}, CPU={2:F1}%)", actualName, item.Pid, item.CpuPercent),
                                        "Rebaixado temporariamente (original=" + prev + ")",
                                        true);
                                }
                            }
                        }
                    }
                    finally
                    {
                        ReleasePidGate(item.Pid, gate);
                    }
                }
            }

            // Limpa PIDs encerrados ou reutilizados em todas as tabelas (inclui Job Objects obsoletos)
            PruneDeadProcesses();
        }

        private bool RestoreFromProBalance(int pid, string name)
        {
            PidGateEntry gate = AcquirePidGate(pid);
            try
            {
                lock (gate.SyncRoot)
                {
                    ProBalanceEntry entry;
                    lock (_sync)
                    {
                        if (!_proBalanceEntries.TryGetValue(pid, out entry)) return true;
                    }

                    ProcessIdentity currentId;
                    string actualName;
                    bool hasExited;
                    bool alive = _ops.TryInspectProcess(pid, out currentId, out actualName, out hasExited) &&
                                 !hasExited &&
                                 currentId.IsValid;

                    if (!alive)
                    {
                        lock (_sync)
                        {
                            _proBalanceEntries.Remove(pid);
                        }
                        return true;
                    }

                    if (currentId != entry.Identity)
                    {
                        lock (_sync)
                        {
                            _proBalanceEntries.Remove(pid);
                        }
                        ApiLogger.Log(
                            "CPU",
                            "ProBalance -> Restaurar(" + actualName + " #" + pid + ")",
                            "Abortado: reutilizacao de PID detectada",
                            false);
                        return false;
                    }

                    // Se EcoQoS assumiu controle deste mesmo processo, nao sobrescrever prioridade Idle
                    bool ecoOwnsPriority;
                    lock (_sync)
                    {
                        EcoQosEntry eco;
                        ecoOwnsPriority = _ecoQosEntries.TryGetValue(pid, out eco) && eco.Identity == currentId;
                        if (ecoOwnsPriority)
                        {
                            _proBalanceEntries.Remove(pid);
                        }
                    }
                    if (ecoOwnsPriority)
                    {
                        return true;
                    }

                    string restoreErr;
                    if (_ops.TrySetPriorityClass(pid, entry.Identity, entry.OriginalPriority, out restoreErr))
                    {
                        lock (_sync)
                        {
                            _proBalanceEntries.Remove(pid);
                        }
                        ApiLogger.Log("CPU", "ProBalance -> Restaurar(" + actualName + " #" + pid + ")", "Prioridade " + entry.OriginalPriority, true);
                        return true;
                    }

                    ApiLogger.Log("CPU", "ProBalance -> Restaurar(" + actualName + " #" + pid + ")", "Falhou: " + (restoreErr ?? "erro"), false);
                    return false;
                }
            }
            finally
            {
                ReleasePidGate(pid, gate);
            }
        }

        public void RestoreAllProBalance()
        {
            List<int> pids;
            lock (_sync) { pids = new List<int>(_proBalanceEntries.Keys); }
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
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
            }

            RestoreAllProBalance();

            List<int> pids;
            lock (_sync) { pids = new List<int>(_jobEntries.Keys); }
            foreach (int pid in pids)
            {
                RemoveCpuCap(pid, "PID " + pid);
            }

            lock (_sync)
            {
                _ecoQosEntries.Clear();
                _affinityEntries.Clear();
                _proBalanceEntries.Clear();

                List<int> idleGates = new List<int>();
                foreach (KeyValuePair<int, PidGateEntry> kv in _pidGates)
                {
                    if (kv.Value.RefCount == 0)
                    {
                        idleGates.Add(kv.Key);
                    }
                }
                for (int i = 0; i < idleGates.Count; i++)
                {
                    _pidGates.Remove(idleGates[i]);
                }
            }
        }

        internal static bool TryInspectOsProcess(int pid, out ProcessIdentity identity, out string actualProcessName, out bool hasExited)
        {
            identity = new ProcessIdentity(0, 0);
            actualProcessName = null;
            hasExited = true;

            if (pid <= 4) return false;

            try
            {
                using (Process p = Process.GetProcessById(pid))
                {
                    if (p.HasExited)
                    {
                        hasExited = true;
                        return false;
                    }

                    string name = p.ProcessName;
                    long creationFt = p.StartTime.ToFileTimeUtc();
                    if (string.IsNullOrEmpty(name) || creationFt <= 0)
                    {
                        return false;
                    }

                    // Reconfirma que o processo nao encerrou entre a leitura do nome e do horario de criacao
                    if (p.HasExited)
                    {
                        hasExited = true;
                        return false;
                    }

                    identity = new ProcessIdentity(pid, creationFt);
                    actualProcessName = name;
                    hasExited = false;
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        private sealed class DefaultCpuReducerOperations : ICpuReducerOperations
        {
            private static readonly int CachedCurrentPid;

            static DefaultCpuReducerOperations()
            {
                using (Process self = Process.GetCurrentProcess())
                {
                    CachedCurrentPid = self.Id;
                }
            }

            public bool TryInspectProcess(int pid, out ProcessIdentity identity, out string actualProcessName, out bool hasExited)
            {
                return TryInspectOsProcess(pid, out identity, out actualProcessName, out hasExited);
            }

            public bool TrySetEcoQoS(int pid, ProcessIdentity expectedIdentity, bool enable, out int win32Error)
            {
                win32Error = 0;
                IntPtr hProc = Kernel32Api.OpenProcess(Kernel32Api.PROCESS_SET_INFORMATION, false, pid);
                if (hProc == IntPtr.Zero)
                {
                    win32Error = Marshal.GetLastWin32Error();
                    return false;
                }

                try
                {
                    // Com hProc aberto, o kernel impede reutilizacao de PID ate CloseHandle(hProc)
                    ProcessIdentity actualId;
                    string actualName;
                    bool exited;
                    if (!TryInspectOsProcess(pid, out actualId, out actualName, out exited) ||
                        exited ||
                        actualId != expectedIdentity ||
                        ProcessCatalog.IsProtectedSystemProcess(actualName, pid))
                    {
                        win32Error = 87; // ERROR_INVALID_PARAMETER (identidade divergente ou encerrado)
                        return false;
                    }

                    Kernel32Api.PROCESS_POWER_THROTTLING_STATE state = new Kernel32Api.PROCESS_POWER_THROTTLING_STATE();
                    state.Version = Kernel32Api.PROCESS_POWER_THROTTLING_CURRENT_VERSION;
                    state.ControlMask = Kernel32Api.PROCESS_POWER_THROTTLING_EXECUTION_SPEED;
                    state.StateMask = enable ? Kernel32Api.PROCESS_POWER_THROTTLING_EXECUTION_SPEED : 0;

                    bool ok = Kernel32Api.SetProcessInformation(
                        hProc,
                        Kernel32Api.ProcessPowerThrottling,
                        ref state,
                        Marshal.SizeOf(typeof(Kernel32Api.PROCESS_POWER_THROTTLING_STATE)));
                    if (!ok)
                    {
                        win32Error = Marshal.GetLastWin32Error();
                    }
                    return ok;
                }
                finally
                {
                    Kernel32Api.CloseHandle(hProc);
                }
            }

            public bool TryGetPriorityClass(int pid, ProcessIdentity expectedIdentity, out ProcessPriorityClass priorityClass, out string error)
            {
                priorityClass = ProcessPriorityClass.Normal;
                error = null;

                IntPtr hPin = Kernel32Api.OpenProcess(Kernel32Api.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (hPin == IntPtr.Zero)
                {
                    error = "OpenProcess falhou (Win32=" + Marshal.GetLastWin32Error() + ")";
                    return false;
                }

                try
                {
                    using (Process p = Process.GetProcessById(pid))
                    {
                        if (p.HasExited || p.StartTime.ToFileTimeUtc() != expectedIdentity.CreationFileTimeUtc)
                        {
                            error = "Identidade divergente ou processo encerrado.";
                            return false;
                        }
                        priorityClass = p.PriorityClass;
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
                finally
                {
                    Kernel32Api.CloseHandle(hPin);
                }
            }

            public bool TrySetPriorityClass(int pid, ProcessIdentity expectedIdentity, ProcessPriorityClass priorityClass, out string error)
            {
                error = null;
                uint nativeClass;
                if (!TryMapPriorityClass(priorityClass, out nativeClass))
                {
                    error = "Classe de prioridade nao suportada: " + priorityClass;
                    return false;
                }

                int win32Err;
                if (!TrySetPriorityClassNative(pid, expectedIdentity, nativeClass, out win32Err))
                {
                    error = "Win32=" + win32Err;
                    return false;
                }
                return true;
            }

            private static bool TryMapPriorityClass(ProcessPriorityClass cls, out uint nativeClass)
            {
                switch (cls)
                {
                    case ProcessPriorityClass.Idle:
                        nativeClass = Kernel32Api.IDLE_PRIORITY_CLASS;
                        return true;
                    case ProcessPriorityClass.BelowNormal:
                        nativeClass = Kernel32Api.BELOW_NORMAL_PRIORITY_CLASS;
                        return true;
                    case ProcessPriorityClass.Normal:
                        nativeClass = Kernel32Api.NORMAL_PRIORITY_CLASS;
                        return true;
                    case ProcessPriorityClass.AboveNormal:
                        nativeClass = Kernel32Api.ABOVE_NORMAL_PRIORITY_CLASS;
                        return true;
                    case ProcessPriorityClass.High:
                        nativeClass = Kernel32Api.HIGH_PRIORITY_CLASS;
                        return true;
                    default:
                        nativeClass = 0;
                        return false;
                }
            }

            public bool TrySetPriorityClassNative(int pid, ProcessIdentity expectedIdentity, uint priorityClass, out int win32Error)
            {
                win32Error = 0;
                IntPtr hProc = Kernel32Api.OpenProcess(Kernel32Api.PROCESS_SET_INFORMATION, false, pid);
                if (hProc == IntPtr.Zero)
                {
                    win32Error = Marshal.GetLastWin32Error();
                    return false;
                }

                try
                {
                    ProcessIdentity actualId;
                    string actualName;
                    bool exited;
                    if (!TryInspectOsProcess(pid, out actualId, out actualName, out exited) ||
                        exited ||
                        actualId != expectedIdentity ||
                        ProcessCatalog.IsProtectedSystemProcess(actualName, pid))
                    {
                        win32Error = 87;
                        return false;
                    }

                    bool ok = Kernel32Api.SetPriorityClass(hProc, priorityClass);
                    if (!ok)
                    {
                        win32Error = Marshal.GetLastWin32Error();
                    }
                    return ok;
                }
                finally
                {
                    Kernel32Api.CloseHandle(hProc);
                }
            }

            public bool TryGetAffinityMask(int pid, ProcessIdentity expectedIdentity, out IntPtr affinityMask, out string error)
            {
                affinityMask = IntPtr.Zero;
                error = null;

                IntPtr hPin = Kernel32Api.OpenProcess(Kernel32Api.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (hPin == IntPtr.Zero)
                {
                    error = "OpenProcess falhou (Win32=" + Marshal.GetLastWin32Error() + ")";
                    return false;
                }

                try
                {
                    using (Process p = Process.GetProcessById(pid))
                    {
                        if (p.HasExited || p.StartTime.ToFileTimeUtc() != expectedIdentity.CreationFileTimeUtc)
                        {
                            error = "Identidade divergente ou processo encerrado.";
                            return false;
                        }
                        affinityMask = p.ProcessorAffinity;
                        return affinityMask != IntPtr.Zero;
                    }
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
                finally
                {
                    Kernel32Api.CloseHandle(hPin);
                }
            }

            public bool TrySetAffinityMask(int pid, ProcessIdentity expectedIdentity, IntPtr affinityMask, out string error)
            {
                error = null;
                IntPtr hPin = Kernel32Api.OpenProcess(Kernel32Api.PROCESS_SET_INFORMATION | Kernel32Api.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (hPin == IntPtr.Zero)
                {
                    error = "OpenProcess falhou (Win32=" + Marshal.GetLastWin32Error() + ")";
                    return false;
                }

                try
                {
                    using (Process p = Process.GetProcessById(pid))
                    {
                        if (p.HasExited ||
                            p.StartTime.ToFileTimeUtc() != expectedIdentity.CreationFileTimeUtc ||
                            ProcessCatalog.IsProtectedSystemProcess(p.ProcessName, pid))
                        {
                            error = "Identidade divergente, processo encerrado ou protegido.";
                            return false;
                        }
                        p.ProcessorAffinity = affinityMask;
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    return false;
                }
                finally
                {
                    Kernel32Api.CloseHandle(hPin);
                }
            }

            public IntPtr CreateJobObject(out int win32Error)
            {
                win32Error = 0;
                IntPtr hJob = Kernel32Api.CreateJobObject(IntPtr.Zero, null);
                if (hJob == IntPtr.Zero)
                {
                    win32Error = Marshal.GetLastWin32Error();
                }
                return hJob;
            }

            public bool TrySetJobCpuRateControl(IntPtr hJob, bool enableHardCap, int maxPercent, out int win32Error)
            {
                win32Error = 0;
                if (hJob == IntPtr.Zero || hJob == Kernel32Api.INVALID_HANDLE_VALUE)
                {
                    win32Error = 6; // ERROR_INVALID_HANDLE
                    return false;
                }

                Kernel32Api.JOBOBJECT_CPU_RATE_CONTROL_INFORMATION info = new Kernel32Api.JOBOBJECT_CPU_RATE_CONTROL_INFORMATION();
                if (enableHardCap)
                {
                    info.ControlFlags = Kernel32Api.JOB_OBJECT_CPU_RATE_CONTROL_ENABLE | Kernel32Api.JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP;
                    info.CpuRate = (uint)(maxPercent * 100);
                }
                else
                {
                    info.ControlFlags = 0;
                    info.CpuRate = 0;
                }

                bool ok = Kernel32Api.SetInformationJobObject(
                    hJob,
                    Kernel32Api.JobObjectCpuRateControlInformation,
                    ref info,
                    (uint)Marshal.SizeOf(typeof(Kernel32Api.JOBOBJECT_CPU_RATE_CONTROL_INFORMATION)));
                if (!ok)
                {
                    win32Error = Marshal.GetLastWin32Error();
                }
                return ok;
            }

            public bool TryAssignProcessToJobObject(IntPtr hJob, int pid, ProcessIdentity expectedIdentity, out int win32Error)
            {
                win32Error = 0;
                IntPtr hProc = Kernel32Api.OpenProcess(
                    Kernel32Api.PROCESS_SET_QUOTA | Kernel32Api.PROCESS_TERMINATE,
                    false,
                    pid);

                if (hProc == IntPtr.Zero)
                {
                    win32Error = Marshal.GetLastWin32Error();
                    return false;
                }

                try
                {
                    ProcessIdentity actualId;
                    string actualName;
                    bool exited;
                    if (!TryInspectOsProcess(pid, out actualId, out actualName, out exited) ||
                        exited ||
                        actualId != expectedIdentity ||
                        ProcessCatalog.IsProtectedSystemProcess(actualName, pid))
                    {
                        win32Error = 87;
                        return false;
                    }

                    bool ok = Kernel32Api.AssignProcessToJobObject(hJob, hProc);
                    if (!ok)
                    {
                        win32Error = Marshal.GetLastWin32Error();
                    }
                    return ok;
                }
                finally
                {
                    Kernel32Api.CloseHandle(hProc);
                }
            }

            public void CloseJobHandle(IntPtr hJob)
            {
                if (hJob != IntPtr.Zero && hJob != Kernel32Api.INVALID_HANDLE_VALUE)
                {
                    Kernel32Api.CloseHandle(hJob);
                }
            }

            public int GetProcessorCount()
            {
                return Environment.ProcessorCount;
            }

            public int GetCurrentProcessId()
            {
                return CachedCurrentPid;
            }

            public int GetForegroundPid()
            {
                return CpuReducer.GetForegroundPid();
            }
        }
    }
}
