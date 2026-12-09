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
        public int DirectoriesDeleted { get; set; }
        public double FreedMb { get; set; }
        public int SkippedInUse { get; set; }
        public int SkippedUnsafe { get; set; }
        public int SkippedAccessDenied { get; set; }
    }

    /// <summary>
    /// Controle de Disco (prioridade de I/O via NtSetInformationProcess + limpeza segura de temporarios)
    /// e Rede (Flush DNS via dnsapi.dll).
    /// </summary>
    public class DiskNetworkReducer
    {
        private const int MaxRecursionDepth = 32;
        private const int ErrorFileNotFound = 2;
        private const int ErrorPathNotFound = 3;
        private const int ErrorAccessDenied = 5;
        private const int ErrorSharingViolation = 32;
        private const int ErrorLockViolation = 33;
        private const int ErrorDirNotEmpty = 145;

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
        /// Retorna os diretorios temporarios autorizados: %TEMP% do usuario e, apenas com permissao
        /// administrativa, C:\Windows\Temp.
        /// </summary>
        public static List<string> GetAuthorizedTempFolders(bool isAdministrator)
        {
            List<string> folders = new List<string>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            AddAuthorizedCandidate(Path.GetTempPath(), folders, seen);

            if (isAdministrator)
            {
                string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                if (!string.IsNullOrEmpty(winDir))
                {
                    AddAuthorizedCandidate(Path.Combine(winDir, "Temp"), folders, seen);
                }
            }

            return folders;
        }

        private static void AddAuthorizedCandidate(string path, List<string> folders, HashSet<string> seen)
        {
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.IsNullOrEmpty(full) || full.StartsWith(@"\\", StringComparison.Ordinal)) return;
                if (Directory.Exists(full) && seen.Add(full))
                {
                    folders.Add(full);
                }
            }
            catch (Exception ex)
            {
                ApiLogger.Log("DISCO", "GetAuthorizedTempFolders", "Caminho ignorado (" + ex.Message + ")", false);
            }
        }

        /// <summary>
        /// Limpa arquivos temporarios desbloqueados exclusivamente dentro de %TEMP%
        /// (e C:\Windows\Temp somente quando elevado como Administrador), bloqueando
        /// junctions, links simbolicos, outros reparse points e caminhos fora da raiz autorizada.
        /// </summary>
        public TempCleanupResult CleanTempFiles()
        {
            TempCleanupResult result = new TempCleanupResult();
            List<string> folders = GetAuthorizedTempFolders(MemoryReducer.IsAdministrator());

            long totalBytes = 0;
            foreach (string folder in folders)
            {
                CleanAuthorizedRootInternal(folder, ref totalBytes, result);
            }

            result.FreedMb = totalBytes / (1024.0 * 1024.0);
            ApiLogger.Log(
                "DISCO",
                "CleanTempFiles (%TEMP%)",
                string.Format(
                    "OK: {0} arquivo(s), {1} pasta(s), {2:F1} MB liberados ({3} em uso, {4} bloqueados/reparse, {5} sem acesso)",
                    result.FilesDeleted, result.DirectoriesDeleted, result.FreedMb,
                    result.SkippedInUse, result.SkippedUnsafe, result.SkippedAccessDenied),
                true);
            return result;
        }

        /// <summary>
        /// Limpa de forma segura apenas os arquivos e subdiretorios efetivamente contidos dentro
        /// da raiz informada, validando handles via kernel (GetFileInformationByHandle + GetFinalPathNameByHandleW).
        /// </summary>
        public TempCleanupResult CleanDirectoryWithinAuthorizedRoot(string authorizedRootPath)
        {
            TempCleanupResult result = new TempCleanupResult();
            long totalBytes = 0;
            CleanAuthorizedRootInternal(authorizedRootPath, ref totalBytes, result);
            result.FreedMb = totalBytes / (1024.0 * 1024.0);
            return result;
        }

        private void CleanAuthorizedRootInternal(string authorizedRootPath, ref long totalBytes, TempCleanupResult result)
        {
            if (string.IsNullOrEmpty(authorizedRootPath))
            {
                result.SkippedUnsafe++;
                ApiLogger.Log("DISCO", "CleanFolderSafe", "Raiz vazia ou nula bloqueada", false);
                return;
            }

            string normalizedInput;
            try
            {
                normalizedInput = Path.GetFullPath(authorizedRootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch (Exception ex)
            {
                result.SkippedUnsafe++;
                ApiLogger.Log("DISCO", "CleanFolderSafe", "Caminho invalido bloqueado: " + ex.Message, false);
                return;
            }

            if (string.IsNullOrEmpty(normalizedInput) || normalizedInput.StartsWith(@"\\", StringComparison.Ordinal))
            {
                result.SkippedUnsafe++;
                ApiLogger.Log("DISCO", "CleanFolderSafe", "Caminho de rede/UNC bloqueado: " + normalizedInput, false);
                return;
            }

            if (IsCriticalSystemRootPath(normalizedInput))
            {
                result.SkippedUnsafe++;
                ApiLogger.Log("DISCO", "CleanFolderSafe", "Diretorio critico do sistema bloqueado como raiz de limpeza: " + normalizedInput, false);
                return;
            }

            // Valida a raiz diretamente pelo handle aberto no kernel (nao segue ReparsePoint)
            string rootFinalPath;
            uint rootVolumeSerial;
            int rootErr;
            if (!TryValidateDirectoryHandle(normalizedInput, null, null, 0, true, out rootFinalPath, out rootVolumeSerial, out rootErr))
            {
                if (rootErr == ErrorAccessDenied)
                {
                    result.SkippedAccessDenied++;
                    ApiLogger.Log("DISCO", "CleanFolderSafe", "Sem permissao na raiz: " + normalizedInput, false);
                }
                else
                {
                    result.SkippedUnsafe++;
                    ApiLogger.Log("DISCO", "CleanFolderSafe", "Raiz invalida ou ReparsePoint bloqueado: " + normalizedInput + " (err=" + rootErr + ")", false);
                }
                return;
            }

            string rootPrefix = EnsureTrailingSlash(rootFinalPath);
            CleanFolderSafe(normalizedInput, rootFinalPath, rootPrefix, rootVolumeSerial, 0, ref totalBytes, result);
        }

        private void CleanFolderSafe(
            string dir,
            string rootFinalPath,
            string rootPrefix,
            uint rootVolumeSerial,
            int depth,
            ref long totalBytes,
            TempCleanupResult result)
        {
            if (depth > MaxRecursionDepth)
            {
                result.SkippedUnsafe++;
                ApiLogger.Log("DISCO", "CleanFolderSafe", "Profundidade maxima excedida (bloqueado): " + dir, false);
                return;
            }

            // Revalida o diretorio atual via handle (bloqueia ReparsePoint, volume diferente, UNC e escape da raiz)
            string currentFinalPath;
            uint currentVol;
            int dirErr;
            if (!TryValidateDirectoryHandle(dir, rootFinalPath, rootPrefix, rootVolumeSerial, depth == 0, out currentFinalPath, out currentVol, out dirErr))
            {
                if (dirErr == ErrorAccessDenied)
                {
                    result.SkippedAccessDenied++;
                    ApiLogger.Log("DISCO", "CleanFolderSafe", "Diretorio sem permissao ignorado: " + dir, false);
                }
                else if (dirErr != ErrorFileNotFound && dirErr != ErrorPathNotFound)
                {
                    result.SkippedUnsafe++;
                    ApiLogger.Log("DISCO", "CleanFolderSafe", "Diretorio nao autorizado ou ReparsePoint bloqueado: " + dir, false);
                }
                return;
            }

            string[] files;
            try
            {
                files = Directory.GetFiles(dir);
            }
            catch (PathTooLongException)
            {
                result.SkippedUnsafe++;
                ApiLogger.Log("DISCO", "CleanFolderSafe", "Caminho excede limite MAX_PATH ao listar arquivos: " + dir, false);
                return;
            }
            catch (UnauthorizedAccessException)
            {
                result.SkippedAccessDenied++;
                ApiLogger.Log("DISCO", "CleanFolderSafe", "Acesso negado ao listar arquivos: " + dir, false);
                return;
            }
            catch (Exception ex)
            {
                result.SkippedAccessDenied++;
                ApiLogger.Log("DISCO", "CleanFolderSafe", "Erro ao listar arquivos em " + dir + ": " + ex.Message, false);
                return;
            }

            foreach (string f in files)
            {
                TryDeleteFileSafelyByHandle(f, rootPrefix, rootVolumeSerial, ref totalBytes, result);
            }

            string[] subdirs;
            try
            {
                subdirs = Directory.GetDirectories(dir);
            }
            catch (PathTooLongException)
            {
                result.SkippedUnsafe++;
                ApiLogger.Log("DISCO", "CleanFolderSafe", "Caminho excede limite MAX_PATH ao listar subdiretorios: " + dir, false);
                return;
            }
            catch (UnauthorizedAccessException)
            {
                result.SkippedAccessDenied++;
                ApiLogger.Log("DISCO", "CleanFolderSafe", "Acesso negado ao listar subdiretorios: " + dir, false);
                return;
            }
            catch (Exception ex)
            {
                result.SkippedAccessDenied++;
                ApiLogger.Log("DISCO", "CleanFolderSafe", "Erro ao listar subdiretorios em " + dir + ": " + ex.Message, false);
                return;
            }

            foreach (string sub in subdirs)
            {
                // Verificacao rapida de ReparsePoint antes de qualquer recursao
                if (IsReparsePointPath(sub))
                {
                    result.SkippedUnsafe++;
                    ApiLogger.Log("DISCO", "CleanFolderSafe", "Junction/Symlink bloqueado (nao navegado): " + sub, false);
                    continue;
                }

                CleanFolderSafe(sub, rootFinalPath, rootPrefix, rootVolumeSerial, depth + 1, ref totalBytes, result);
                TryDeleteEmptyDirectorySafelyByHandle(sub, rootFinalPath, rootPrefix, rootVolumeSerial, result);
            }
        }

        private static bool IsReparsePointPath(string path)
        {
            try
            {
                FileAttributes attrs = File.GetAttributes(path);
                return (attrs & FileAttributes.ReparsePoint) != 0;
            }
            catch (UnauthorizedAccessException)
            {
                // Sera tratado e contabilizado na validacao por handle logo em seguida
                return false;
            }
            catch (IOException)
            {
                return false;
            }
        }

        /// <summary>
        /// Validacao pura de seguranca sobre os metadados resolvidos pelo kernel (GetFileInformationByHandle + GetFinalPathNameByHandleW):
        /// bloqueia ReparsePoints, caminhos de rede (UNC), volumes diferentes e qualquer escape fora da raiz autorizada.
        /// </summary>
        public static bool IsSafeResolvedEntry(
            string resolvedFinalPath,
            string rootFinalPath,
            string rootPrefix,
            uint volumeSerial,
            uint expectedVolumeSerial,
            uint fileAttributes,
            bool expectDirectory,
            bool allowEqualToRoot)
        {
            if ((fileAttributes & Kernel32Api.FILE_ATTRIBUTE_REPARSE_POINT) != 0) return false;

            bool isDir = (fileAttributes & Kernel32Api.FILE_ATTRIBUTE_DIRECTORY) != 0;
            if (expectDirectory != isDir) return false;

            if (string.IsNullOrEmpty(resolvedFinalPath) || IsNetworkFinalPath(resolvedFinalPath)) return false;
            if (ContainsParentTraversalSegment(resolvedFinalPath)) return false;

            string normalized = TrimTrailingSlash(resolvedFinalPath);

            if (!string.IsNullOrEmpty(rootPrefix))
            {
                if (volumeSerial != expectedVolumeSerial) return false;

                bool isRoot = allowEqualToRoot &&
                    !string.IsNullOrEmpty(rootFinalPath) &&
                    string.Equals(normalized, TrimTrailingSlash(rootFinalPath), StringComparison.OrdinalIgnoreCase);
                bool isStrictChild = normalized.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase);

                if (!isRoot && !isStrictChild) return false;
            }

            return true;
        }

        private static bool TryValidateDirectoryHandle(
            string path,
            string rootFinalPath,
            string rootPrefix,
            uint expectedVolumeSerial,
            bool allowEqualToRoot,
            out string finalPath,
            out uint volumeSerial,
            out int errorCode)
        {
            finalPath = null;
            volumeSerial = 0;
            errorCode = 0;

            IntPtr handle = Kernel32Api.CreateFileW(
                ToNativeFilePath(path),
                Kernel32Api.FILE_READ_ATTRIBUTES,
                Kernel32Api.FILE_SHARE_READ | Kernel32Api.FILE_SHARE_WRITE | Kernel32Api.FILE_SHARE_DELETE,
                IntPtr.Zero,
                Kernel32Api.OPEN_EXISTING,
                Kernel32Api.FILE_FLAG_BACKUP_SEMANTICS | Kernel32Api.FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero);

            if (handle == IntPtr.Zero || handle == Kernel32Api.INVALID_HANDLE_VALUE)
            {
                errorCode = Marshal.GetLastWin32Error();
                return false;
            }

            try
            {
                Kernel32Api.BY_HANDLE_FILE_INFORMATION info;
                if (!Kernel32Api.GetFileInformationByHandle(handle, out info))
                {
                    errorCode = Marshal.GetLastWin32Error();
                    return false;
                }

                string resolved = Kernel32Api.GetFinalPathFromHandle(handle);
                if (!IsSafeResolvedEntry(
                    resolved,
                    rootFinalPath,
                    rootPrefix,
                    info.VolumeSerialNumber,
                    expectedVolumeSerial,
                    info.FileAttributes,
                    true,
                    allowEqualToRoot))
                {
                    errorCode = -100; // ReparsePoint, UNC, volume divergente ou escape da raiz
                    return false;
                }

                finalPath = TrimTrailingSlash(resolved);
                volumeSerial = info.VolumeSerialNumber;
                return true;
            }
            finally
            {
                Kernel32Api.CloseHandle(handle);
            }
        }

        private static void TryDeleteFileSafelyByHandle(
            string filePath,
            string rootPrefix,
            uint rootVolumeSerial,
            ref long totalBytes,
            TempCleanupResult result)
        {
            // Bloqueio rapido se for symlink/reparse point antes mesmo de solicitar DELETE
            if (IsReparsePointPath(filePath))
            {
                result.SkippedUnsafe++;
                ApiLogger.Log("DISCO", "CleanFolderSafe", "Arquivo ReparsePoint/Symlink bloqueado: " + filePath, false);
                return;
            }

            // Abre o proprio objeto sem seguir reparse points (mitiga TOCTOU de troca de caminho)
            IntPtr hFile = Kernel32Api.CreateFileW(
                ToNativeFilePath(filePath),
                Kernel32Api.DELETE_ACCESS | Kernel32Api.FILE_READ_ATTRIBUTES,
                Kernel32Api.FILE_SHARE_READ | Kernel32Api.FILE_SHARE_WRITE | Kernel32Api.FILE_SHARE_DELETE,
                IntPtr.Zero,
                Kernel32Api.OPEN_EXISTING,
                Kernel32Api.FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero);

            if (hFile == IntPtr.Zero || hFile == Kernel32Api.INVALID_HANDLE_VALUE)
            {
                int err = Marshal.GetLastWin32Error();
                if (err == ErrorSharingViolation || err == ErrorLockViolation)
                {
                    result.SkippedInUse++;
                }
                else if (err == ErrorAccessDenied)
                {
                    result.SkippedAccessDenied++;
                }
                else if (err != ErrorFileNotFound && err != ErrorPathNotFound)
                {
                    result.SkippedInUse++;
                }
                return;
            }

            try
            {
                Kernel32Api.BY_HANDLE_FILE_INFORMATION info;
                if (!Kernel32Api.GetFileInformationByHandle(hFile, out info))
                {
                    result.SkippedAccessDenied++;
                    return;
                }

                string finalPath = Kernel32Api.GetFinalPathFromHandle(hFile);
                if (!IsSafeResolvedEntry(
                    finalPath,
                    null,
                    rootPrefix,
                    info.VolumeSerialNumber,
                    rootVolumeSerial,
                    info.FileAttributes,
                    false,
                    false))
                {
                    result.SkippedUnsafe++;
                    ApiLogger.Log("DISCO", "CleanFolderSafe", "Arquivo nao autorizado ou ReparsePoint bloqueado antes da exclusao: " + filePath, false);
                    return;
                }

                Kernel32Api.FILE_DISPOSITION_INFO disp = new Kernel32Api.FILE_DISPOSITION_INFO();
                disp.DeleteFile = 1;

                if (Kernel32Api.SetFileInformationByHandle(
                    hFile,
                    Kernel32Api.FileDispositionInfo,
                    ref disp,
                    (uint)Marshal.SizeOf(typeof(Kernel32Api.FILE_DISPOSITION_INFO))))
                {
                    long size = (((long)info.FileSizeHigh) << 32) | (long)info.FileSizeLow;
                    if (size > 0) totalBytes += size;
                    result.FilesDeleted++;
                }
                else
                {
                    int delErr = Marshal.GetLastWin32Error();
                    if (delErr == ErrorAccessDenied) result.SkippedAccessDenied++;
                    else result.SkippedInUse++;
                }
            }
            finally
            {
                Kernel32Api.CloseHandle(hFile);
            }
        }

        public static void TryDeleteEmptyDirectorySafelyByHandle(
            string dirPath,
            string rootFinalPath,
            string rootPrefix,
            uint rootVolumeSerial,
            TempCleanupResult result)
        {
            if (IsReparsePointPath(dirPath))
            {
                result.SkippedUnsafe++;
                ApiLogger.Log("DISCO", "DeleteEmptyDir", "Diretorio ReparsePoint bloqueado antes da exclusao: " + dirPath, false);
                return;
            }

            IntPtr hDir = Kernel32Api.CreateFileW(
                ToNativeFilePath(dirPath),
                Kernel32Api.DELETE_ACCESS | Kernel32Api.FILE_READ_ATTRIBUTES,
                Kernel32Api.FILE_SHARE_READ | Kernel32Api.FILE_SHARE_WRITE | Kernel32Api.FILE_SHARE_DELETE,
                IntPtr.Zero,
                Kernel32Api.OPEN_EXISTING,
                Kernel32Api.FILE_FLAG_BACKUP_SEMANTICS | Kernel32Api.FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero);

            if (hDir == IntPtr.Zero || hDir == Kernel32Api.INVALID_HANDLE_VALUE)
            {
                return;
            }

            try
            {
                Kernel32Api.BY_HANDLE_FILE_INFORMATION info;
                if (!Kernel32Api.GetFileInformationByHandle(hDir, out info)) return;

                string finalPath = Kernel32Api.GetFinalPathFromHandle(hDir);
                if (!IsSafeResolvedEntry(
                    finalPath,
                    rootFinalPath,
                    rootPrefix,
                    info.VolumeSerialNumber,
                    rootVolumeSerial,
                    info.FileAttributes,
                    true,
                    false))
                {
                    result.SkippedUnsafe++;
                    ApiLogger.Log("DISCO", "DeleteEmptyDir", "Diretorio inseguro bloqueado antes da exclusao: " + dirPath, false);
                    return;
                }

                Kernel32Api.FILE_DISPOSITION_INFO disp = new Kernel32Api.FILE_DISPOSITION_INFO();
                disp.DeleteFile = 1;

                if (Kernel32Api.SetFileInformationByHandle(
                    hDir,
                    Kernel32Api.FileDispositionInfo,
                    ref disp,
                    (uint)Marshal.SizeOf(typeof(Kernel32Api.FILE_DISPOSITION_INFO))))
                {
                    result.DirectoriesDeleted++;
                }
                else
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err != ErrorDirNotEmpty && err != ErrorSharingViolation && err != ErrorAccessDenied)
                    {
                        ApiLogger.Log("DISCO", "DeleteEmptyDir", "Falha ao remover pasta vazia " + dirPath + " (Win32=" + err + ")", false);
                    }
                }
            }
            finally
            {
                Kernel32Api.CloseHandle(hDir);
            }
        }

        private static bool IsCriticalSystemRootPath(string normalizedPath)
        {
            if (string.IsNullOrEmpty(normalizedPath)) return true;

            // Raiz de unidade (ex: "C:" ou "C:\")
            if (normalizedPath.Length <= 3 && normalizedPath.Length >= 2 && normalizedPath[1] == ':')
            {
                return true;
            }

            string winDir = TrimTrailingSlash(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            string sysDir = TrimTrailingSlash(Environment.SystemDirectory);
            string pf = TrimTrailingSlash(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
            string pf86 = TrimTrailingSlash(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
            string userProfile = TrimTrailingSlash(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            string usersDir = string.IsNullOrEmpty(userProfile) ? "" : TrimTrailingSlash(Path.GetDirectoryName(userProfile));

            string[] blocked = new string[] { winDir, sysDir, pf, pf86, userProfile, usersDir };
            for (int i = 0; i < blocked.Length; i++)
            {
                if (!string.IsNullOrEmpty(blocked[i]) &&
                    string.Equals(normalizedPath, blocked[i], StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            // Bloqueia qualquer subpasta direta de System32 ou Program Files
            if (!string.IsNullOrEmpty(sysDir) &&
                normalizedPath.StartsWith(EnsureTrailingSlash(sysDir), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (!string.IsNullOrEmpty(pf) &&
                normalizedPath.StartsWith(EnsureTrailingSlash(pf), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (!string.IsNullOrEmpty(pf86) &&
                normalizedPath.StartsWith(EnsureTrailingSlash(pf86), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        private static bool ContainsParentTraversalSegment(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string[] parts = path.Split(new char[] { '\\', '/' });
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i] == "..") return true;
            }
            return false;
        }

        private static string ToNativeFilePath(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
            if (path.Length >= 240 && !path.StartsWith(@"\\", StringComparison.Ordinal))
            {
                return @"\\?\" + path;
            }
            return path;
        }

        private static bool IsNetworkFinalPath(string finalPath)
        {
            return finalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ||
                   (finalPath.StartsWith(@"\\", StringComparison.Ordinal) &&
                    !finalPath.StartsWith(@"\\?\", StringComparison.Ordinal));
        }

        private static string TrimTrailingSlash(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static string EnsureTrailingSlash(string path)
        {
            string trimmed = TrimTrailingSlash(path);
            return trimmed + Path.DirectorySeparatorChar;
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
