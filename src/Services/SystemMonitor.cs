using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;
using SystemReduct.Native;

namespace SystemReduct.Services
{
    public class SystemSnapshot
    {
        // CPU
        public double CpuPercent { get; set; }
        public int LogicalCores { get; set; }
        public string CpuName { get; set; }
        public string ActivePowerPlan { get; set; }
        public Guid ActivePowerPlanGuid { get; set; }
        public double[] CoreCpuPercents { get; set; }
        public uint CpuCurrentMhz { get; set; }
        public uint CpuMaxMhz { get; set; }

        // RAM + Telemetria de Kernel (RAMMap / Monitor de Recursos)
        public double RamPercent { get; set; }
        public double RamUsedGb { get; set; }
        public double RamTotalGb { get; set; }
        public double RamFreeGb { get; set; }
        public double CommitUsedGb { get; set; }
        public double CommitTotalGb { get; set; }
        public bool HasKernelMemoryLists { get; set; }
        public double RamActiveMb { get; set; }
        public double RamModifiedMb { get; set; }
        public double RamStandbyMb { get; set; }
        public double RamFreeRealMb { get; set; }
        public double SystemCacheMb { get; set; }
        public double KernelPoolMb { get; set; }
        public uint HandleCount { get; set; }
        public uint ThreadCount { get; set; }
        public uint ProcessCount { get; set; }

        // Disco
        public double DiskActivePercent { get; set; }
        public double DiskReadMbPerSec { get; set; }
        public double DiskWriteMbPerSec { get; set; }
        public double SystemDriveFreeGb { get; set; }
        public double SystemDriveTotalGb { get; set; }
        public string SystemDriveName { get; set; }

        // GPU
        public double GpuPercent { get; set; }
        public string GpuName { get; set; }
        public double GpuVramTotalGb { get; set; }
        public bool GpuCounterAvailable { get; set; }

        // Rede
        public double NetDownloadKbPerSec { get; set; }
        public double NetUploadKbPerSec { get; set; }
        public string ActiveNicName { get; set; }
        public double NetTotalPercentScaled { get; set; }

        // Historicos para graficos (ultimos 60 pontos)
        public double[] CpuHistory { get; set; }
        public double[] RamHistory { get; set; }
        public double[] DiskHistory { get; set; }
        public double[] GpuHistory { get; set; }
        public double[] NetHistory { get; set; }
    }

    /// <summary>
    /// Monitora CPU, RAM, Disco, GPU e Rede continuamente em segundo plano
    /// sem travar a interface grafica.
    /// </summary>
    public class SystemMonitor : IDisposable
    {
        private const int HistoryCapacity = 60;

        private readonly Queue<double> _cpuHistory = new Queue<double>();
        private readonly Queue<double> _ramHistory = new Queue<double>();
        private readonly Queue<double> _diskHistory = new Queue<double>();
        private readonly Queue<double> _gpuHistory = new Queue<double>();
        private readonly Queue<double> _netHistory = new Queue<double>();

        private ulong _prevIdle;
        private ulong _prevKernel;
        private ulong _prevUser;
        private bool _hasCpuSample;

        private NtApi.SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION[] _prevCoreSamples;

        private long _prevNetRecv;
        private long _prevNetSent;
        private DateTime _prevNetTime;
        private bool _hasNetSample;

        private PerformanceCounter _diskTimeCounter;
        private PerformanceCounter _diskReadCounter;
        private PerformanceCounter _diskWriteCounter;
        private readonly List<PerformanceCounter> _gpuCounters = new List<PerformanceCounter>();
        private DateTime _lastGpuRefresh = DateTime.MinValue;

        private string _cpuName = "Detectando processador...";
        private string _gpuName = "Detectando GPU...";
        private double _gpuVramGb;
        private string _activeNic = "Adaptador de Rede";

        private bool _countersReady;
        private bool _disposed;

        public SystemMonitor()
        {
            for (int i = 0; i < HistoryCapacity; i++)
            {
                _cpuHistory.Enqueue(0);
                _ramHistory.Enqueue(0);
                _diskHistory.Enqueue(0);
                _gpuHistory.Enqueue(0);
                _netHistory.Enqueue(0);
            }

            // Inicializa metadados pesados (WMI e PDH) em segundo plano para arranque instantaneo
            ThreadPool.QueueUserWorkItem(InitHardwareInfoAndCounters);
        }

        private void InitHardwareInfoAndCounters(object state)
        {
            // 1. Nome da CPU via Registro (instantaneo) com fallback para WMI
            string regCpu = ReadCpuNameFromRegistry();
            if (!string.IsNullOrEmpty(regCpu))
            {
                _cpuName = regCpu;
            }
            else
            {
                try
                {
                    using (ManagementObjectSearcher searcher = new ManagementObjectSearcher("SELECT Name FROM Win32_Processor"))
                    {
                        foreach (ManagementObject obj in searcher.Get())
                        {
                            object val = obj["Name"];
                            if (val != null)
                            {
                                _cpuName = val.ToString().Trim();
                                break;
                            }
                        }
                    }
                }
                catch
                {
                    _cpuName = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "CPU x64";
                }
            }

            // 2. Nome e VRAM (64-bit real) da GPU via Registro + fallback WMI
            string regGpuName;
            double regGpuVram;
            if (ReadGpuFromRegistry(out regGpuName, out regGpuVram))
            {
                _gpuName = regGpuName;
                _gpuVramGb = regGpuVram;
            }
            else
            {
                try
                {
                    using (ManagementObjectSearcher searcher = new ManagementObjectSearcher("SELECT Name, AdapterRAM FROM Win32_VideoController"))
                    {
                        double bestVram = 0;
                        string bestName = null;
                        foreach (ManagementObject obj in searcher.Get())
                        {
                            string name = obj["Name"] != null ? obj["Name"].ToString().Trim() : "";
                            if (string.IsNullOrEmpty(name)) continue;

                            double vramGb = 0;
                            if (obj["AdapterRAM"] != null)
                            {
                                ulong bytes = Convert.ToUInt64(obj["AdapterRAM"]);
                                vramGb = bytes / (1024.0 * 1024.0 * 1024.0);
                            }

                            if (bestName == null || vramGb >= bestVram)
                            {
                                bestName = name;
                                bestVram = vramGb;
                            }
                        }
                        if (!string.IsNullOrEmpty(bestName))
                        {
                            _gpuName = bestName;
                            _gpuVramGb = bestVram;
                        }
                    }
                }
                catch
                {
                    _gpuName = "GPU Integrada / Padrao";
                }
            }

            // 3. Contadores PDH de Disco
            try
            {
                _diskTimeCounter = new PerformanceCounter("PhysicalDisk", "% Disk Time", "_Total", true);
                _diskReadCounter = new PerformanceCounter("PhysicalDisk", "Disk Read Bytes/sec", "_Total", true);
                _diskWriteCounter = new PerformanceCounter("PhysicalDisk", "Disk Write Bytes/sec", "_Total", true);
                _diskTimeCounter.NextValue();
                _diskReadCounter.NextValue();
                _diskWriteCounter.NextValue();
            }
            catch
            {
            }

            // 4. Contadores PDH de GPU (Windows 10/11)
            RefreshGpuCounters();

            _countersReady = true;
        }

        private static string ReadCpuNameFromRegistry()
        {
            try
            {
                using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
                {
                    if (key != null)
                    {
                        object val = key.GetValue("ProcessorNameString");
                        if (val != null) return val.ToString().Trim();
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        private static bool ReadGpuFromRegistry(out string bestName, out double bestVramGb)
        {
            bestName = null;
            bestVramGb = 0;
            try
            {
                using (RegistryKey cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
                {
                    if (cls == null) return false;
                    foreach (string subName in cls.GetSubKeyNames())
                    {
                        if (subName.Length != 4) continue;
                        try
                        {
                            using (RegistryKey sub = cls.OpenSubKey(subName))
                            {
                                if (sub == null) continue;
                                object descObj = sub.GetValue("DriverDesc");
                                string desc = descObj != null ? descObj.ToString().Trim() : "";
                                if (string.IsNullOrEmpty(desc)) continue;

                                double vram = 0;
                                object qwObj = sub.GetValue("HardwareInformation.qwMemorySize");
                                if (qwObj != null)
                                {
                                    vram = Convert.ToDouble(Convert.ToUInt64(qwObj)) / (1024.0 * 1024.0 * 1024.0);
                                }
                                else
                                {
                                    object memObj = sub.GetValue("HardwareInformation.MemorySize");
                                    if (memObj is byte[])
                                    {
                                        byte[] b = (byte[])memObj;
                                        if (b.Length >= 4)
                                            vram = BitConverter.ToUInt32(b, 0) / (1024.0 * 1024.0 * 1024.0);
                                    }
                                    else if (memObj != null)
                                    {
                                        vram = Convert.ToDouble(Convert.ToUInt64(memObj)) / (1024.0 * 1024.0 * 1024.0);
                                    }
                                }

                                if (bestName == null || vram >= bestVramGb)
                                {
                                    bestName = desc;
                                    bestVramGb = vram;
                                }
                            }
                        }
                        catch
                        {
                        }
                    }
                }
            }
            catch
            {
            }
            return !string.IsNullOrEmpty(bestName);
        }

        private void RefreshGpuCounters()
        {
            lock (_gpuCounters)
            {
                foreach (PerformanceCounter c in _gpuCounters)
                {
                    try { c.Dispose(); } catch { }
                }
                _gpuCounters.Clear();

                try
                {
                    if (PerformanceCounterCategory.Exists("GPU Engine"))
                    {
                        PerformanceCounterCategory cat = new PerformanceCounterCategory("GPU Engine");
                        string[] names = cat.GetInstanceNames();
                        foreach (string name in names)
                        {
                            if (name.IndexOf("engtype_3D", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                name.IndexOf("engtype_Copy", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                name.IndexOf("engtype_VideoDecode", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                try
                                {
                                    PerformanceCounter pc = new PerformanceCounter("GPU Engine", "Utilization Percentage", name, true);
                                    pc.NextValue();
                                    _gpuCounters.Add(pc);
                                }
                                catch
                                {
                                }
                            }
                        }
                    }
                }
                catch
                {
                }
                _lastGpuRefresh = DateTime.UtcNow;
            }
        }

        public SystemSnapshot Capture()
        {
            SystemSnapshot snap = new SystemSnapshot();
            snap.LogicalCores = Environment.ProcessorCount;
            snap.CpuName = _cpuName;
            snap.GpuName = _gpuName;
            snap.GpuVramTotalGb = _gpuVramGb;

            // --- CPU (GetSystemTimes + NtQuerySystemInformation por nucleo + CallNtPowerInformation MHz) ---
            snap.CpuPercent = SampleCpuPercent();
            snap.CoreCpuPercents = SamplePerCoreCpu();
            uint curMhz, maxMhz;
            if (PowerApi.GetCpuFrequencies(out curMhz, out maxMhz))
            {
                snap.CpuCurrentMhz = curMhz;
                snap.CpuMaxMhz = maxMhz;
            }
            Guid powerGuid = PowerApi.GetActivePowerScheme();
            snap.ActivePowerPlanGuid = powerGuid;
            snap.ActivePowerPlan = PowerApi.GetPowerSchemeName(powerGuid);

            // --- RAM (GlobalMemoryStatusEx + GetPerformanceInfo + SystemMemoryListInformation) ---
            Kernel32Api.MEMORYSTATUSEX mem = new Kernel32Api.MEMORYSTATUSEX();
            mem.dwLength = (uint)Marshal.SizeOf(typeof(Kernel32Api.MEMORYSTATUSEX));
            if (Kernel32Api.GlobalMemoryStatusEx(ref mem))
            {
                double totalGb = mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
                double availGb = mem.ullAvailPhys / (1024.0 * 1024.0 * 1024.0);
                snap.RamTotalGb = totalGb;
                snap.RamFreeGb = availGb;
                snap.RamUsedGb = Math.Max(0, totalGb - availGb);
                snap.RamPercent = totalGb > 0 ? (snap.RamUsedGb / totalGb) * 100.0 : mem.dwMemoryLoad;

                double pageTotal = mem.ullTotalPageFile / (1024.0 * 1024.0 * 1024.0);
                double pageAvail = mem.ullAvailPageFile / (1024.0 * 1024.0 * 1024.0);
                snap.CommitTotalGb = pageTotal;
                snap.CommitUsedGb = Math.Max(0, pageTotal - pageAvail);
            }
            SampleMemoryBreakdown(snap);

            // --- DISCO ---
            if (_countersReady && _diskTimeCounter != null)
            {
                try
                {
                    snap.DiskActivePercent = Clamp(_diskTimeCounter.NextValue(), 0, 100);
                    snap.DiskReadMbPerSec = Math.Max(0, _diskReadCounter.NextValue() / (1024.0 * 1024.0));
                    snap.DiskWriteMbPerSec = Math.Max(0, _diskWriteCounter.NextValue() / (1024.0 * 1024.0));
                }
                catch
                {
                }
            }

            try
            {
                string sysRoot = Path.GetPathRoot(Environment.SystemDirectory);
                DriveInfo drive = new DriveInfo(sysRoot);
                if (drive.IsReady)
                {
                    snap.SystemDriveName = drive.Name;
                    snap.SystemDriveTotalGb = drive.TotalSize / (1024.0 * 1024.0 * 1024.0);
                    snap.SystemDriveFreeGb = drive.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                }
            }
            catch
            {
            }

            // --- GPU ---
            if (_countersReady)
            {
                // Atualiza instancias de GPU Engine a cada 15s (novos apps podem abrir)
                if ((DateTime.UtcNow - _lastGpuRefresh).TotalSeconds > 15)
                {
                    ThreadPool.QueueUserWorkItem(delegate { RefreshGpuCounters(); });
                }

                double gpuSum = 0;
                bool hasAny = false;
                lock (_gpuCounters)
                {
                    for (int i = 0; i < _gpuCounters.Count; i++)
                    {
                        try
                        {
                            gpuSum += _gpuCounters[i].NextValue();
                            hasAny = true;
                        }
                        catch
                        {
                        }
                    }
                }
                snap.GpuCounterAvailable = hasAny;
                snap.GpuPercent = Clamp(gpuSum, 0, 100);
            }

            // --- REDE ---
            SampleNetwork(snap);

            // Atualiza historicos
            PushHistory(_cpuHistory, snap.CpuPercent);
            PushHistory(_ramHistory, snap.RamPercent);
            PushHistory(_diskHistory, snap.DiskActivePercent);
            PushHistory(_gpuHistory, snap.GpuPercent);
            PushHistory(_netHistory, snap.NetTotalPercentScaled);

            snap.CpuHistory = _cpuHistory.ToArray();
            snap.RamHistory = _ramHistory.ToArray();
            snap.DiskHistory = _diskHistory.ToArray();
            snap.GpuHistory = _gpuHistory.ToArray();
            snap.NetHistory = _netHistory.ToArray();

            return snap;
        }

        private double SampleCpuPercent()
        {
            Kernel32Api.FILETIME idleFt, kernelFt, userFt;
            if (!Kernel32Api.GetSystemTimes(out idleFt, out kernelFt, out userFt))
            {
                return 0;
            }

            ulong idle = idleFt.ToUInt64();
            ulong kernel = kernelFt.ToUInt64();
            ulong user = userFt.ToUInt64();

            if (!_hasCpuSample)
            {
                _prevIdle = idle;
                _prevKernel = kernel;
                _prevUser = user;
                _hasCpuSample = true;
                return 0;
            }

            ulong idleDelta = idle - _prevIdle;
            ulong kernelDelta = kernel - _prevKernel;
            ulong userDelta = user - _prevUser;

            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;

            ulong total = kernelDelta + userDelta;
            if (total == 0) return 0;

            double busy = (double)(total - idleDelta) / (double)total * 100.0;
            return Clamp(busy, 0, 100);
        }

        /// <summary>
        /// Le o uso individual de cada nucleo logico via NtQuerySystemInformation(SystemProcessorPerformanceInformation).
        /// </summary>
        private double[] SamplePerCoreCpu()
        {
            int cores = Math.Max(1, Environment.ProcessorCount);
            double[] result = new double[cores];

            int structSize = Marshal.SizeOf(typeof(NtApi.SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION));
            int bufSize = structSize * cores;
            IntPtr ptr = Marshal.AllocHGlobal(bufSize);
            try
            {
                int retLen;
                int status = NtApi.NtQuerySystemInformation(NtApi.SystemProcessorPerformanceInformation, ptr, bufSize, out retLen);
                if (!NtApi.IsSuccess(status)) return result;

                NtApi.SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION[] current = new NtApi.SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION[cores];
                for (int i = 0; i < cores; i++)
                {
                    IntPtr elemPtr = new IntPtr(ptr.ToInt64() + (i * structSize));
                    current[i] = (NtApi.SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION)
                        Marshal.PtrToStructure(elemPtr, typeof(NtApi.SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION));
                }

                if (_prevCoreSamples != null && _prevCoreSamples.Length == cores)
                {
                    for (int i = 0; i < cores; i++)
                    {
                        long idleDelta = current[i].IdleTime - _prevCoreSamples[i].IdleTime;
                        long kernelDelta = current[i].KernelTime - _prevCoreSamples[i].KernelTime;
                        long userDelta = current[i].UserTime - _prevCoreSamples[i].UserTime;
                        long totalDelta = kernelDelta + userDelta;
                        if (totalDelta > 0)
                        {
                            double pct = (double)(totalDelta - idleDelta) / (double)totalDelta * 100.0;
                            result[i] = Clamp(pct, 0, 100);
                        }
                    }
                }

                _prevCoreSamples = current;
            }
            catch
            {
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }

            return result;
        }

        /// <summary>
        /// Coleta composicao real da RAM (Em Uso, Modificada, Standby/Em Espera, Livre) via NtQuerySystemInformation
        /// + contadores globais de Cache, Kernel, Handles e Threads via GetPerformanceInfo.
        /// </summary>
        private void SampleMemoryBreakdown(SystemSnapshot snap)
        {
            double pageMb = Environment.SystemPageSize / (1024.0 * 1024.0);

            // 1. GetPerformanceInfo (funciona mesmo sem Admin!)
            Kernel32Api.PERFORMANCE_INFORMATION perf = new Kernel32Api.PERFORMANCE_INFORMATION();
            uint perfSize = (uint)Marshal.SizeOf(typeof(Kernel32Api.PERFORMANCE_INFORMATION));
            if (Kernel32Api.GetPerformanceInfo(out perf, perfSize))
            {
                double psMb = perf.PageSize.ToUInt64() / (1024.0 * 1024.0);
                if (psMb > 0) pageMb = psMb;

                snap.SystemCacheMb = perf.SystemCache.ToUInt64() * pageMb;
                snap.KernelPoolMb = perf.KernelTotal.ToUInt64() * pageMb;
                snap.HandleCount = perf.HandleCount;
                snap.ThreadCount = perf.ThreadCount;
                snap.ProcessCount = perf.ProcessCount;
            }

            // 2. NtQuerySystemInformation(SystemMemoryListInformation) -> Standby / Modified / Free reais (requer Admin)
            int memListSize = Marshal.SizeOf(typeof(NtApi.SYSTEM_MEMORY_LIST_INFORMATION));
            IntPtr ptr = Marshal.AllocHGlobal(memListSize);
            try
            {
                int retLen;
                int status = NtApi.NtQuerySystemInformation(NtApi.SystemMemoryListInformation, ptr, memListSize, out retLen);
                if (NtApi.IsSuccess(status))
                {
                    NtApi.SYSTEM_MEMORY_LIST_INFORMATION info = (NtApi.SYSTEM_MEMORY_LIST_INFORMATION)
                        Marshal.PtrToStructure(ptr, typeof(NtApi.SYSTEM_MEMORY_LIST_INFORMATION));

                    ulong standbyPages = 0;
                    if (info.PageCountByPriority != null)
                    {
                        for (int i = 0; i < info.PageCountByPriority.Length; i++)
                        {
                            standbyPages += info.PageCountByPriority[i].ToUInt64();
                        }
                    }

                    ulong modifiedPages = info.ModifiedPageCount.ToUInt64() + info.ModifiedNoWritePageCount.ToUInt64();
                    ulong freePages = info.FreePageCount.ToUInt64() + info.ZeroPageCount.ToUInt64();

                    double totalMb = snap.RamTotalGb * 1024.0;
                    snap.RamStandbyMb = standbyPages * pageMb;
                    snap.RamModifiedMb = modifiedPages * pageMb;
                    snap.RamFreeRealMb = freePages * pageMb;
                    snap.RamActiveMb = Math.Max(0, totalMb - snap.RamStandbyMb - snap.RamModifiedMb - snap.RamFreeRealMb);
                    snap.HasKernelMemoryLists = true;
                    return;
                }
            }
            catch
            {
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }

            // Fallback sem Admin: estima Standby a partir do SystemCache / Disponivel
            double totalFallbackMb = snap.RamTotalGb * 1024.0;
            double availFallbackMb = snap.RamFreeGb * 1024.0;
            snap.RamActiveMb = Math.Max(0, totalFallbackMb - availFallbackMb);
            snap.RamStandbyMb = Math.Min(availFallbackMb, snap.SystemCacheMb);
            snap.RamModifiedMb = 0;
            snap.RamFreeRealMb = Math.Max(0, availFallbackMb - snap.RamStandbyMb);
            snap.HasKernelMemoryLists = false;
        }

        private void SampleNetwork(SystemSnapshot snap)
        {
            long totalRecv = 0;
            long totalSent = 0;
            string bestNic = _activeNic;

            try
            {
                NetworkInterface[] nics = NetworkInterface.GetAllNetworkInterfaces();
                long maxBytes = -1;
                foreach (NetworkInterface nic in nics)
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;

                    IPv4InterfaceStatistics stats = nic.GetIPv4Statistics();
                    totalRecv += stats.BytesReceived;
                    totalSent += stats.BytesSent;

                    long sum = stats.BytesReceived + stats.BytesSent;
                    if (sum > maxBytes)
                    {
                        maxBytes = sum;
                        bestNic = nic.Name;
                    }
                }
            }
            catch
            {
            }

            _activeNic = bestNic;
            snap.ActiveNicName = bestNic;

            DateTime now = DateTime.UtcNow;
            if (!_hasNetSample)
            {
                _prevNetRecv = totalRecv;
                _prevNetSent = totalSent;
                _prevNetTime = now;
                _hasNetSample = true;
                return;
            }

            double elapsed = (now - _prevNetTime).TotalSeconds;
            if (elapsed > 0.1)
            {
                long recvDelta = Math.Max(0, totalRecv - _prevNetRecv);
                long sentDelta = Math.Max(0, totalSent - _prevNetSent);

                snap.NetDownloadKbPerSec = (recvDelta / 1024.0) / elapsed;
                snap.NetUploadKbPerSec = (sentDelta / 1024.0) / elapsed;
                // Escala logaritmica/suave para o grafico (10 MB/s = 100%)
                double totalKb = snap.NetDownloadKbPerSec + snap.NetUploadKbPerSec;
                snap.NetTotalPercentScaled = Clamp((totalKb / 10240.0) * 100.0, 0, 100);
            }

            _prevNetRecv = totalRecv;
            _prevNetSent = totalSent;
            _prevNetTime = now;
        }

        private static void PushHistory(Queue<double> q, double value)
        {
            q.Enqueue(value);
            while (q.Count > HistoryCapacity) q.Dequeue();
        }

        private static double Clamp(double val, double min, double max)
        {
            if (double.IsNaN(val) || double.IsInfinity(val)) return min;
            if (val < min) return min;
            if (val > max) return max;
            return val;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_diskTimeCounter != null) _diskTimeCounter.Dispose();
            if (_diskReadCounter != null) _diskReadCounter.Dispose();
            if (_diskWriteCounter != null) _diskWriteCounter.Dispose();
            lock (_gpuCounters)
            {
                foreach (PerformanceCounter c in _gpuCounters)
                {
                    try { c.Dispose(); } catch { }
                }
                _gpuCounters.Clear();
            }
        }
    }
}
