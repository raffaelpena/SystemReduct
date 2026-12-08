using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using SystemReduct.Native;

namespace SystemReduct.Services
{
    public class TempCleanupResult
    {
        public int FilesDeleted { get; set; }
        public double FreedMb { get; set; }
        public int SkippedInUse { get; set; }
    }

    /// <summary>
    /// Controle de Disco (prioridade de I/O via NtSetInformationProcess + limpeza de temporarios)
    /// e Rede (Flush DNS via dnsapi.dll).
    /// </summary>
    public class DiskNetworkReducer
    {
        private readonly HashSet<int> _lowIoPids = new HashSet<int>();

        public bool IsLowIoActive(int pid)
        {
            lock (_lowIoPids) { return _lowIoPids.Contains(pid); }
        }

        /// <summary>
        /// Altera a prioridade de I/O de disco de um processo (ex: VeryLow evita que downloads/updates travem o SSD).
        /// </summary>
        public bool SetProcessIoPriority(int pid, string processName, int ioPriority)
        {
            if (ProcessCatalog.IsProtectedSystemProcess(processName, pid))
            {
                ApiLogger.Log("DISCO", "ProcessIoPriority(" + processName + ")", "Bloqueado (processo critico)", false);
                return false;
            }

            IntPtr hProc = Kernel32Api.OpenProcess(Kernel32Api.PROCESS_SET_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero)
            {
                ApiLogger.Log("DISCO", "NtSetInformationProcess(ProcessIoPriority, " + processName + ")", "Acesso negado", false);
                return false;
            }

            try
            {
                int prio = ioPriority;
                int status = NtApi.NtSetInformationProcess(hProc, NtApi.ProcessIoPriority, ref prio, sizeof(int));
                bool ok = NtApi.IsSuccess(status);

                if (ok)
                {
                    lock (_lowIoPids)
                    {
                        if (ioPriority <= NtApi.IoPriorityLow) _lowIoPids.Add(pid);
                        else _lowIoPids.Remove(pid);
                    }
                }

                string label = ioPriority == NtApi.IoPriorityVeryLow ? "VeryLow" :
                               ioPriority == NtApi.IoPriorityLow ? "Low" : "Normal";
                ApiLogger.Log(
                    "DISCO",
                    string.Format("NtSetInformationProcess(ProcessIoPriority={0}, {1} #{2})", label, processName, pid),
                    NtApi.FormatNtStatus(status),
                    ok);
                return ok;
            }
            finally
            {
                Kernel32Api.CloseHandle(hProc);
            }
        }

        /// <summary>
        /// Limpa arquivos temporarios desbloqueados em %TEMP% (e C:\Windows\Temp se Admin).
        /// </summary>
        public TempCleanupResult CleanTempFiles()
        {
            TempCleanupResult result = new TempCleanupResult();
            List<string> folders = new List<string>();
            folders.Add(Path.GetTempPath());

            if (MemoryReducer.IsAdministrator())
            {
                string winTemp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
                if (Directory.Exists(winTemp)) folders.Add(winTemp);
            }

            long totalBytes = 0;
            foreach (string folder in folders)
            {
                CleanFolderSafe(folder, ref totalBytes, result);
            }

            result.FreedMb = totalBytes / (1024.0 * 1024.0);
            ApiLogger.Log(
                "DISCO",
                "CleanTempFiles (%TEMP%)",
                string.Format("OK: {0} arquivo(s), {1:F1} MB liberados ({2} em uso ignorados)", result.FilesDeleted, result.FreedMb, result.SkippedInUse),
                true);
            return result;
        }

        private void CleanFolderSafe(string dir, ref long totalBytes, TempCleanupResult result)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;

            string[] files;
            try { files = Directory.GetFiles(dir); }
            catch { return; }

            foreach (string f in files)
            {
                try
                {
                    FileInfo fi = new FileInfo(f);
                    long len = fi.Length;
                    fi.Delete();
                    totalBytes += len;
                    result.FilesDeleted++;
                }
                catch
                {
                    result.SkippedInUse++;
                }
            }

            string[] subdirs;
            try { subdirs = Directory.GetDirectories(dir); }
            catch { return; }

            foreach (string sub in subdirs)
            {
                CleanFolderSafe(sub, ref totalBytes, result);
                try
                {
                    if (Directory.GetFiles(sub).Length == 0 && Directory.GetDirectories(sub).Length == 0)
                    {
                        Directory.Delete(sub);
                    }
                }
                catch
                {
                }
            }
        }

        /// <summary>
        /// Limpa o cache DNS do Windows via dnsapi.dll.
        /// </summary>
        public bool FlushDnsCache()
        {
            try
            {
                bool ok = NetworkApi.DnsFlushResolverCache();
                ApiLogger.Log("REDE", "DnsFlushResolverCache()", ok ? "OK (Cache DNS limpo)" : "Falhou", ok);
                return ok;
            }
            catch (Exception ex)
            {
                ApiLogger.Log("REDE", "DnsFlushResolverCache()", "Erro: " + ex.Message, false);
                return false;
            }
        }
    }
}
