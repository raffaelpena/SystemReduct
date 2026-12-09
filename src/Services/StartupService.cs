using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Xml;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using SystemReduct.Native;

namespace SystemReduct.Services
{
    public class StartupStatus
    {
        public bool IsEnabled { get; set; }
        public bool IsElevatedTask { get; set; }
        public string ModeDescription { get; set; }
    }

    public class ProcessExecutionResult
    {
        public bool Started { get; set; }
        public bool TimedOut { get; set; }
        public bool KilledOnTimeout { get; set; }
        public int ExitCode { get; set; }
        public string StandardOutput { get; set; }
        public string StandardError { get; set; }
        public string ErrorMessage { get; set; }

        public string CombinedOutput
        {
            get
            {
                string combined = ((StandardOutput ?? "") + " " + (StandardError ?? "")).Trim();
                if (string.IsNullOrEmpty(combined)) return ErrorMessage ?? "";
                return combined;
            }
        }
    }

    public class PathSecurityCheckItem
    {
        public string PathLabel { get; set; }
        public FileSystemSecurity Security { get; set; }
        public bool IsDirectory { get; set; }
    }

    public class RegistryRunEntry
    {
        public bool Exists { get; set; }
        public object Value { get; set; }
        public RegistryValueKind ValueKind { get; set; }
    }

    public interface IStartupBackend
    {
        bool IsAdministrator();
        bool IsExecutableTrusted(string exePath, out string canonicalExePath, out string reason);
        int CreateElevatedTask(string canonicalExePath, out string output);
        bool TaskExists();
        bool DeleteScheduledTask();
        bool RegistryRunExists();
        RegistryRunEntry GetRegistryRunEntry();
        bool SetRegistryRun(string command, out string error);
        bool RestoreRegistryRunEntry(RegistryRunEntry entry, out string error);
        void RemoveRegistryRun();
    }

    /// <summary>
    /// Sessao com handles nativos abertos (sem FILE_SHARE_DELETE) para %ProgramData%\SystemReduct
    /// e %ProgramData%\SystemReduct\TaskTemp, impedindo exclusao, renomeacao ou troca por junction
    /// durante todo o preparo e consumo do XML da tarefa agendada.
    /// </summary>
    public sealed class ProtectedTaskTempSession : IDisposable
    {
        private SafeFileHandle _appDirHandle;
        private SafeFileHandle _taskTempDirHandle;

        public string CanonicalTaskTempDir { get; private set; }
        public string TaskTempKernelPath { get; private set; }
        public uint VolumeSerial { get; private set; }

        internal ProtectedTaskTempSession(
            SafeFileHandle appDirHandle,
            SafeFileHandle taskTempDirHandle,
            string canonicalTaskTempDir,
            string taskTempKernelPath,
            uint volumeSerial)
        {
            _appDirHandle = appDirHandle;
            _taskTempDirHandle = taskTempDirHandle;
            CanonicalTaskTempDir = canonicalTaskTempDir;
            TaskTempKernelPath = taskTempKernelPath;
            VolumeSerial = volumeSerial;
        }

        public void Dispose()
        {
            if (_taskTempDirHandle != null)
            {
                _taskTempDirHandle.Dispose();
                _taskTempDirHandle = null;
            }

            if (_appDirHandle != null)
            {
                _appDirHandle.Dispose();
                _appDirHandle = null;
            }
        }
    }

    /// <summary>
    /// Gerencia a inicializacao automatica com o Windows:
    /// - Em Modo Administrador + executavel com toda a cadeia de diretorios validada via handles nativos
    ///   (sem reparse points, sob Program Files, Owner e ACL lidos diretamente do handle via GetSecurityInfo):
    ///   usa o Agendador de Tarefas via XML protegido em %ProgramData%\SystemReduct\TaskTemp (handles de diretorio
    ///   fixados sem FILE_SHARE_DELETE, arquivo CreateNew com FileSecurity exclusivo, lock FILE_SHARE_READ e SHA-256).
    /// - Em Modo Usuario (ou se a localizacao nao for comprovadamente confiavel, prevenindo LPE):
    ///   usa HKCU\Software\Microsoft\Windows\CurrentVersion\Run com rollback exato e consistencia de estado.
    /// Sempre inicia com o argumento --minimized para ir direto para a bandeja do sistema.
    /// </summary>
    public static class StartupService
    {
        private const string TaskName = "SystemReduct_AutoStart";
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "SystemReduct";
        private const int DefaultSchtasksTimeoutMs = 5000;
        private const int MaxDirectoryChainDepth = 64;

        // Mascaras de direitos NTFS consideradas perigosas (inclui bits especificos, padrao e genericos)
        private const uint MaskWriteDataOrCreateFiles = 0x00000002u;
        private const uint MaskAppendDataOrCreateDirs = 0x00000004u;
        private const uint MaskWriteExtendedAttributes = 0x00000010u;
        private const uint MaskDeleteSubdirectoriesAndFiles = 0x00000040u;
        private const uint MaskWriteAttributes = 0x00000100u;
        private const uint MaskDelete = 0x00010000u;
        private const uint MaskWriteDac = 0x00040000u;
        private const uint MaskWriteOwner = 0x00080000u;
        private const uint MaskAccessSystemSecurity = 0x01000000u;
        private const uint MaskMaximumAllowed = 0x02000000u;
        private const uint MaskGenericAll = 0x10000000u;
        private const uint MaskGenericWrite = 0x40000000u;

        private const uint DangerousFileRightsMask =
            MaskWriteDataOrCreateFiles |
            MaskAppendDataOrCreateDirs |
            MaskWriteExtendedAttributes |
            MaskWriteAttributes |
            MaskDelete |
            MaskWriteDac |
            MaskWriteOwner |
            MaskAccessSystemSecurity |
            MaskMaximumAllowed |
            MaskGenericAll |
            MaskGenericWrite;

        private const uint DangerousDirectoryRightsMask =
            DangerousFileRightsMask |
            MaskDeleteSubdirectoriesAndFiles;

        // SIDs privilegiados explicitamente confiaveis (allowlist independente de idioma do Windows)
        private static readonly SecurityIdentifier LocalSystemSid =
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        private static readonly SecurityIdentifier BuiltinAdministratorsSid =
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        private static readonly SecurityIdentifier TrustedInstallerSid =
            new SecurityIdentifier("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");
        private static readonly SecurityIdentifier CreatorOwnerSid =
            new SecurityIdentifier(WellKnownSidType.CreatorOwnerSid, null);

        private static readonly IStartupBackend DefaultBackend = new WindowsStartupBackend();

        /// <summary>
        /// Resolve o caminho absoluto seguro do schtasks.exe dentro do diretorio System32 do Windows.
        /// </summary>
        public static string ResolveSchtasksPath()
        {
            string sysDir = Environment.SystemDirectory;
            if (string.IsNullOrEmpty(sysDir))
            {
                sysDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32");
            }
            return Path.Combine(sysDir, "schtasks.exe");
        }

        /// <summary>
        /// Retorna o caminho padrao protegido para arquivos XML temporarios de tarefas elevadas:
        /// %ProgramData%\SystemReduct\TaskTemp (nunca sob %TEMP%).
        /// </summary>
        public static string GetProtectedTaskTempDirectoryPath()
        {
            string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            return Path.Combine(Path.Combine(programData, "SystemReduct"), "TaskTemp");
        }

        /// <summary>
        /// Retorna true apenas para SIDs privilegiados explicitamente confiaveis:
        /// LocalSystem, Builtin Administrators e NT SERVICE\TrustedInstaller.
        /// </summary>
        public static bool IsTrustedPrivilegedSid(SecurityIdentifier sid)
        {
            if (sid == null) return false;
            return sid.Equals(LocalSystemSid) ||
                   sid.Equals(BuiltinAdministratorsSid) ||
                   sid.Equals(TrustedInstallerSid);
        }

        /// <summary>
        /// Retorna true apenas para LocalSystem ou Builtin Administrators.
        /// </summary>
        public static bool IsAdminOrSystemSid(SecurityIdentifier sid)
        {
            if (sid == null) return false;
            return sid.Equals(LocalSystemSid) || sid.Equals(BuiltinAdministratorsSid);
        }

        /// <summary>
        /// Valida de forma conservadora (allowlist) o proprietario NTFS e todos os ACEs da DACL
        /// de um executavel ou diretorio em cadeia confiavel (ex: Program Files).
        /// Rejeita Owner nao privilegiado, DACL vazia/nula e qualquer ACE Allow com direitos
        /// de escrita/modificacao/exclusao/alteracao de ACL/take-ownership/genericos para qualquer SID nao confiavel.
        /// </summary>
        public static bool ValidateSecurityDescriptorForElevatedPath(
            FileSystemSecurity security,
            bool isDirectory,
            string pathLabel,
            out string reason)
        {
            reason = null;
            string label = string.IsNullOrEmpty(pathLabel) ? "(caminho)" : pathLabel;

            if (security == null)
            {
                reason = "Descritor de seguranca NTFS nulo para " + label;
                return false;
            }

            SecurityIdentifier owner = null;
            try
            {
                owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            }
            catch (Exception ex)
            {
                reason = "Falha ao obter proprietario NTFS de " + label + ": " + ex.Message;
                return false;
            }

            if (owner == null || !IsTrustedPrivilegedSid(owner))
            {
                reason = string.Format(
                    "Proprietario NTFS nao confiavel ({0}) em {1}.",
                    owner == null ? "nulo" : owner.Value,
                    label);
                return false;
            }

            AuthorizationRuleCollection rules;
            try
            {
                rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
            }
            catch (Exception ex)
            {
                reason = "Falha ao ler DACL NTFS de " + label + ": " + ex.Message;
                return false;
            }

            if (rules == null || rules.Count == 0)
            {
                reason = "DACL vazia ou nula em " + label + " (nao comprovadamente restrita).";
                return false;
            }

            uint dangerousMask = isDirectory ? DangerousDirectoryRightsMask : DangerousFileRightsMask;
            bool hasTrustedAllowRule = false;

            foreach (AuthorizationRule rawRule in rules)
            {
                FileSystemAccessRule rule = rawRule as FileSystemAccessRule;
                if (rule == null)
                {
                    reason = "Regra de acesso NTFS desconhecida em " + label + ".";
                    return false;
                }

                if (rule.AccessControlType != AccessControlType.Allow)
                {
                    continue;
                }

                SecurityIdentifier sid = rule.IdentityReference as SecurityIdentifier;
                if (sid == null)
                {
                    reason = "Identidade de ACE nao resolvida em " + label + ".";
                    return false;
                }

                if (IsTrustedPrivilegedSid(sid))
                {
                    hasTrustedAllowRule = true;
                    continue;
                }

                // Padrao do Windows em C:\Program Files: CREATOR OWNER (S-1-3-0) com InheritOnly.
                // Como nenhum SID nao privilegiado possui permissao de criacao/escrita no diretorio,
                // essa ACE nao concede nenhum direito efetivo sobre o diretorio.
                if (sid.Equals(CreatorOwnerSid))
                {
                    if (isDirectory && (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0)
                    {
                        continue;
                    }

                    reason = "ACE CREATOR OWNER sem flag InheritOnly em " + label + ".";
                    return false;
                }

                uint mask = unchecked((uint)rule.FileSystemRights);
                if ((mask & dangerousMask) != 0)
                {
                    reason = string.Format(
                        "ACL insegura em {0}: SID nao privilegiado {1} possui mascara perigosa 0x{2:X8} (Inherited={3}, Propagation={4}).",
                        label,
                        sid.Value,
                        mask,
                        rule.IsInherited,
                        rule.PropagationFlags);
                    return false;
                }
            }

            if (!hasTrustedAllowRule)
            {
                reason = "Nenhuma ACE de permissao para SID privilegiado confiavel em " + label + ".";
                return false;
            }

            return true;
        }

        /// <summary>
        /// Valida uma area temporaria estritamente administrativa (%ProgramData%\SystemReduct\TaskTemp e XML):
        /// exige Owner confiavel, heranca desabilitada (AreAccessRulesProtected=true) e ACEs Allow exclusivamente
        /// para LocalSystem ou Builtin Administrators (nenhum acesso, nem leitura, para usuarios comuns).
        /// </summary>
        public static bool ValidateSecurityDescriptorForAdminOnlyTemp(
            FileSystemSecurity security,
            bool isDirectory,
            string pathLabel,
            out string reason)
        {
            reason = null;
            string label = string.IsNullOrEmpty(pathLabel) ? "(caminho)" : pathLabel;

            if (security == null)
            {
                reason = "Descritor de seguranca nulo para area protegida " + label;
                return false;
            }

            SecurityIdentifier owner = null;
            try
            {
                owner = security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            }
            catch (Exception ex)
            {
                reason = "Falha ao obter proprietario NTFS de " + label + ": " + ex.Message;
                return false;
            }

            if (owner == null || !IsTrustedPrivilegedSid(owner))
            {
                reason = string.Format(
                    "Proprietario NTFS nao confiavel ({0}) na area protegida {1}.",
                    owner == null ? "nulo" : owner.Value,
                    label);
                return false;
            }

            if (!security.AreAccessRulesProtected)
            {
                reason = "Heranca de ACL nao esta desabilitada na area protegida " + label + ".";
                return false;
            }

            AuthorizationRuleCollection rules;
            try
            {
                rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
            }
            catch (Exception ex)
            {
                reason = "Falha ao ler DACL da area protegida " + label + ": " + ex.Message;
                return false;
            }

            if (rules == null || rules.Count == 0)
            {
                reason = "DACL vazia na area protegida " + label + ".";
                return false;
            }

            bool hasAdminOrSystemAllow = false;

            foreach (AuthorizationRule rawRule in rules)
            {
                FileSystemAccessRule rule = rawRule as FileSystemAccessRule;
                if (rule == null)
                {
                    reason = "Regra de acesso desconhecida na area protegida " + label + ".";
                    return false;
                }

                if (rule.AccessControlType != AccessControlType.Allow)
                {
                    continue;
                }

                if (rule.IsInherited)
                {
                    reason = "ACE herdada nao permitida na area protegida " + label + ".";
                    return false;
                }

                SecurityIdentifier sid = rule.IdentityReference as SecurityIdentifier;
                if (sid == null || !IsAdminOrSystemSid(sid))
                {
                    reason = string.Format(
                        "Area protegida {0} concede acesso a SID nao administrativo ({1}).",
                        label,
                        sid == null ? "nulo" : sid.Value);
                    return false;
                }

                hasAdminOrSystemAllow = true;
            }

            if (!hasAdminOrSystemAllow)
            {
                reason = "Nenhuma ACE de SYSTEM/Administrators encontrada na area protegida " + label + ".";
                return false;
            }

            return true;
        }

        /// <summary>
        /// Valida uma cadeia completa de descritores de seguranca (executavel + todos os diretorios ancestrais).
        /// </summary>
        public static bool ValidateDirectoryChainSecurities(IList<PathSecurityCheckItem> chain, out string reason)
        {
            reason = null;
            if (chain == null || chain.Count == 0)
            {
                reason = "Cadeia de seguranca vazia.";
                return false;
            }

            for (int i = 0; i < chain.Count; i++)
            {
                PathSecurityCheckItem item = chain[i];
                if (item == null)
                {
                    reason = "Item nulo na cadeia de seguranca.";
                    return false;
                }

                if (!ValidateSecurityDescriptorForElevatedPath(item.Security, item.IsDirectory, item.PathLabel, out reason))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Cria DirectorySecurity restritivo (heranca desabilitada, acesso exclusivo a SYSTEM e Administrators).
        /// </summary>
        public static DirectorySecurity CreateAdminOnlyDirectorySecurity()
        {
            DirectorySecurity sec = new DirectorySecurity();
            sec.SetAccessRuleProtection(true, false);
            sec.AddAccessRule(new FileSystemAccessRule(
                LocalSystemSid,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(
                BuiltinAdministratorsSid,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            return sec;
        }

        /// <summary>
        /// Cria FileSecurity restritivo (heranca desabilitada, acesso exclusivo a SYSTEM e Administrators).
        /// </summary>
        public static FileSecurity CreateAdminOnlyFileSecurity()
        {
            FileSecurity sec = new FileSecurity();
            sec.SetAccessRuleProtection(true, false);
            sec.AddAccessRule(new FileSystemAccessRule(
                LocalSystemSid,
                FileSystemRights.FullControl,
                AccessControlType.Allow));
            sec.AddAccessRule(new FileSystemAccessRule(
                BuiltinAdministratorsSid,
                FileSystemRights.FullControl,
                AccessControlType.Allow));
            return sec;
        }

        /// <summary>
        /// Verifica se o caminho do executavel e seguro para registro em tarefa agendada elevada (/RL HIGHEST):
        /// exige caminho local absoluto existente sem traversal, handles nativos mantidos abertos durante a inspecao
        /// (sem ReparsePoints, sob Program Files / Program Files (x86)), e Owner + ACL lidos diretamente
        /// de cada handle aberto via GetSecurityInfo (sem re-resolucao por caminho textual).
        /// </summary>
        public static bool IsExecutableLocationTrustedForElevatedTask(string exePath, out string reason)
        {
            string canonicalExePath;
            return TryValidateExecutableLocationForElevatedTask(exePath, out canonicalExePath, out reason);
        }

        /// <summary>
        /// Valida o executavel para tarefa elevada e devolve o caminho canonico resolvido pelo kernel.
        /// </summary>
        public static bool TryValidateExecutableLocationForElevatedTask(
            string exePath,
            out string canonicalExePath,
            out string reason)
        {
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string[] roots = new string[] { pf, pf86 };
            return TryValidateExecutableLocationWithinTrustedRoots(exePath, roots, true, out canonicalExePath, out reason);
        }

        /// <summary>
        /// Implementacao testavel da validacao completa da cadeia de diretorios via handles nativos:
        /// abre o executavel e todos os ancestrais ate a raiz confiavel mantendo os handles abertos
        /// durante toda a inspecao e lendo Owner/DACL diretamente de cada handle via GetSecurityInfo.
        /// </summary>
        public static bool TryValidateExecutableLocationWithinTrustedRoots(
            string exePath,
            string[] trustedRoots,
            bool validateAcls,
            out string canonicalExePath,
            out string reason)
        {
            canonicalExePath = null;
            reason = null;

            if (string.IsNullOrEmpty(exePath) || !Path.IsPathRooted(exePath))
            {
                reason = "Caminho do executavel invalido ou relativo.";
                return false;
            }

            if (ContainsParentTraversalSegment(exePath))
            {
                reason = "Caminho contem segmento de traversal ('..') nao permitido.";
                return false;
            }

            if (exePath.StartsWith(@"\\", StringComparison.Ordinal))
            {
                reason = "Executavel em compartilhamento de rede/UNC nao e permitido para tarefa elevada.";
                return false;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(exePath);
            }
            catch (Exception ex)
            {
                reason = "Caminho do executavel invalido: " + ex.Message;
                return false;
            }

            if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
            {
                reason = "Executavel em compartilhamento de rede/UNC nao e permitido para tarefa elevada.";
                return false;
            }

            if (trustedRoots == null || trustedRoots.Length == 0)
            {
                reason = "Nenhuma raiz confiavel configurada para validacao.";
                return false;
            }

            List<SafeFileHandle> pinnedHandles = new List<SafeFileHandle>();
            try
            {
                // 1. Abre o executavel por handle nativo (sem seguir reparse point) e valida ACL no mesmo handle
                SafeFileHandle exeHandle;
                string exeKernelPath;
                uint exeVolSerial;
                int exeErr;
                FileSystemSecurity exeSec;
                if (!TryOpenAndInspectHandle(
                    fullPath,
                    false,
                    true,
                    validateAcls,
                    out exeHandle,
                    out exeKernelPath,
                    out exeVolSerial,
                    out exeSec,
                    out exeErr))
                {
                    reason = exeErr == -101
                        ? "Executavel e um link simbolico/ReparsePoint."
                        : "Executavel inacessivel, inexistente ou invalido (err=" + exeErr + ").";
                    return false;
                }
                pinnedHandles.Add(exeHandle);

                string resolvedExeWin32 = StripExtendedPrefix(exeKernelPath);
                if (!string.Equals(TrimTrailingSlash(fullPath), TrimTrailingSlash(resolvedExeWin32), StringComparison.OrdinalIgnoreCase))
                {
                    reason = "Caminho do executavel foi redirecionado (possivel ReparsePoint/junction/subst em ancestral): " + fullPath + " -> " + resolvedExeWin32;
                    return false;
                }

                // 2. Identifica a raiz confiavel correspondente via handle nativo
                string matchedRootKernelPath = null;
                string matchedRootWin32 = null;
                uint matchedRootVol = 0;

                for (int i = 0; i < trustedRoots.Length; i++)
                {
                    string candidateRoot = trustedRoots[i];
                    if (string.IsNullOrEmpty(candidateRoot)) continue;

                    SafeFileHandle rootHandle;
                    string rootKernelPath;
                    uint rootVol;
                    int rootErr;
                    FileSystemSecurity rootSec;
                    if (!TryOpenAndInspectHandle(
                        candidateRoot,
                        true,
                        true,
                        false,
                        out rootHandle,
                        out rootKernelPath,
                        out rootVol,
                        out rootSec,
                        out rootErr))
                    {
                        continue;
                    }

                    using (rootHandle)
                    {
                        string rootPrefix = EnsureTrailingSlash(rootKernelPath);
                        if (exeVolSerial == rootVol &&
                            exeKernelPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            matchedRootKernelPath = TrimTrailingSlash(rootKernelPath);
                            matchedRootWin32 = TrimTrailingSlash(StripExtendedPrefix(rootKernelPath));
                            matchedRootVol = rootVol;
                            break;
                        }
                    }
                }

                if (matchedRootKernelPath == null)
                {
                    reason = "Executavel fora de Program Files (pasta potencialmente gravavel por usuario comum — risco de escalacao de privilegio em tarefa elevada).";
                    return false;
                }

                // 3. Monta a cadeia completa de diretorios do pai imediato ate a raiz confiavel (inclusive)
                List<string> dirChain = new List<string>();
                string cursor = TrimTrailingSlash(Path.GetDirectoryName(resolvedExeWin32));
                bool reachedTrustedRoot = false;

                for (int depth = 0; depth < MaxDirectoryChainDepth && !string.IsNullOrEmpty(cursor); depth++)
                {
                    dirChain.Add(cursor);
                    if (string.Equals(cursor, matchedRootWin32, StringComparison.OrdinalIgnoreCase))
                    {
                        reachedTrustedRoot = true;
                        break;
                    }

                    string parent = Path.GetDirectoryName(cursor);
                    if (string.IsNullOrEmpty(parent))
                    {
                        break;
                    }
                    cursor = TrimTrailingSlash(parent);
                }

                if (!reachedTrustedRoot)
                {
                    reason = "Nao foi possivel percorrer integralmente a cadeia de diretorios ate a raiz confiavel.";
                    return false;
                }

                string matchedRootKernelPrefix = EnsureTrailingSlash(matchedRootKernelPath);

                // 4. Abre e mantem aberto cada diretorio ancestral, validando reparse/volume/caminho/ACL no MESMO handle
                for (int i = 0; i < dirChain.Count; i++)
                {
                    string dir = dirChain[i];
                    SafeFileHandle dirHandle;
                    string dirKernelPath;
                    uint dirVol;
                    int dirErr;
                    FileSystemSecurity dirSec;
                    if (!TryOpenAndInspectHandle(
                        dir,
                        true,
                        true,
                        validateAcls,
                        out dirHandle,
                        out dirKernelPath,
                        out dirVol,
                        out dirSec,
                        out dirErr))
                    {
                        reason = dirErr == -101
                            ? "Diretorio ancestral e um ReparsePoint/junction: " + dir
                            : "Falha ao validar handle do diretorio ancestral " + dir + " (err=" + dirErr + ").";
                        return false;
                    }
                    pinnedHandles.Add(dirHandle);

                    bool isMatchedRoot = string.Equals(TrimTrailingSlash(dirKernelPath), matchedRootKernelPath, StringComparison.OrdinalIgnoreCase);
                    bool isChildOfRoot = dirKernelPath.StartsWith(matchedRootKernelPrefix, StringComparison.OrdinalIgnoreCase);
                    string dirResolvedWin32 = TrimTrailingSlash(StripExtendedPrefix(dirKernelPath));

                    if (dirVol != matchedRootVol ||
                        (!isMatchedRoot && !isChildOfRoot) ||
                        !string.Equals(dir, dirResolvedWin32, StringComparison.OrdinalIgnoreCase))
                    {
                        reason = "Diretorio ancestral divergente ou redirecionado fora da raiz confiavel: " + dir;
                        return false;
                    }

                    if (validateAcls && !ValidateSecurityDescriptorForElevatedPath(dirSec, true, dir, out reason))
                    {
                        return false;
                    }
                }

                if (validateAcls && !ValidateSecurityDescriptorForElevatedPath(exeSec, false, resolvedExeWin32, out reason))
                {
                    return false;
                }

                canonicalExePath = resolvedExeWin32;
                return true;
            }
            finally
            {
                for (int i = pinnedHandles.Count - 1; i >= 0; i--)
                {
                    if (pinnedHandles[i] != null)
                    {
                        pinnedHandles[i].Dispose();
                    }
                }
            }
        }

        /// <summary>
        /// Prepara e valida a pasta protegida (%ProgramData%\SystemReduct\TaskTemp) mantendo handles nativos
        /// abertos sem FILE_SHARE_DELETE durante toda a validacao e operacao (eliminando NEW-TOCTOU-02).
        /// </summary>
        public static bool TryOpenProtectedTaskTempSession(
            string programDataRoot,
            string appDir,
            string taskTempDir,
            bool enforceStrictAdminAcl,
            out ProtectedTaskTempSession session,
            out string reason)
        {
            session = null;
            reason = null;

            if (string.IsNullOrEmpty(programDataRoot) || string.IsNullOrEmpty(appDir) || string.IsNullOrEmpty(taskTempDir))
            {
                reason = "Caminho de diretorio protegido invalido ou vazio.";
                return false;
            }

            if (!Path.IsPathRooted(programDataRoot) || !Path.IsPathRooted(appDir) || !Path.IsPathRooted(taskTempDir))
            {
                reason = "Diretorio protegido deve usar caminho absoluto.";
                return false;
            }

            if (ContainsParentTraversalSegment(programDataRoot) ||
                ContainsParentTraversalSegment(appDir) ||
                ContainsParentTraversalSegment(taskTempDir))
            {
                reason = "Diretorio protegido contem segmento '..' nao permitido.";
                return false;
            }

            string normRoot = TrimTrailingSlash(Path.GetFullPath(programDataRoot));
            string normApp = TrimTrailingSlash(Path.GetFullPath(appDir));
            string normTemp = TrimTrailingSlash(Path.GetFullPath(taskTempDir));

            if (normRoot.StartsWith(@"\\", StringComparison.Ordinal) ||
                normApp.StartsWith(@"\\", StringComparison.Ordinal) ||
                normTemp.StartsWith(@"\\", StringComparison.Ordinal))
            {
                reason = "Diretorio protegido nao pode residir em compartilhamento UNC.";
                return false;
            }

            if (enforceStrictAdminAcl)
            {
                string userTemp = TrimTrailingSlash(Path.GetFullPath(Path.GetTempPath()));
                if (string.Equals(normTemp, userTemp, StringComparison.OrdinalIgnoreCase) ||
                    normTemp.StartsWith(EnsureTrailingSlash(userTemp), StringComparison.OrdinalIgnoreCase))
                {
                    reason = "Area temporaria de XML elevado nunca pode residir sob %TEMP% gravavel pelo usuario.";
                    return false;
                }
            }

            SafeFileHandle rootHandle = null;
            SafeFileHandle appHandle = null;
            SafeFileHandle tempHandle = null;
            bool ownershipTransferred = false;

            try
            {
                // 1. Abre e valida %ProgramData% pelo handle (sem reparse point; Owner lido diretamente do handle)
                string rootKernelPath;
                uint rootVol;
                int rootErr;
                FileSystemSecurity rootSec;
                if (!TryOpenAndInspectHandle(
                    normRoot,
                    true,
                    true,
                    enforceStrictAdminAcl,
                    out rootHandle,
                    out rootKernelPath,
                    out rootVol,
                    out rootSec,
                    out rootErr))
                {
                    reason = "Raiz pai nao confiavel ou ReparsePoint (" + normRoot + ", err=" + rootErr + ").";
                    return false;
                }

                if (enforceStrictAdminAcl)
                {
                    SecurityIdentifier rootOwner = rootSec != null
                        ? rootSec.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier
                        : null;
                    if (rootOwner == null || !IsTrustedPrivilegedSid(rootOwner))
                    {
                        reason = "Proprietario da pasta pai " + normRoot + " nao e privilegiado.";
                        return false;
                    }
                }

                // 2. Abre ou cria %ProgramData%\SystemReduct e FIXA o handle SEM FILE_SHARE_DELETE.
                //    Se o diretorio ja existia (inclusive pre-criado por atacante), abre primeiro sem alterar nada,
                //    bloqueia delete/rename pelo handle fixado e le Owner/ACL diretamente desse handle (GetSecurityInfo).
                string appKernelPath;
                uint appVol;
                int appErr;
                FileSystemSecurity appSec;
                if (!TryOpenOrCreatePinnedDirectory(
                    normApp,
                    enforceStrictAdminAcl,
                    out appHandle,
                    out appKernelPath,
                    out appVol,
                    out appSec,
                    out appErr,
                    out reason))
                {
                    return false;
                }

                if (appVol != rootVol ||
                    !appKernelPath.StartsWith(EnsureTrailingSlash(rootKernelPath), StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(normApp, TrimTrailingSlash(StripExtendedPrefix(appKernelPath)), StringComparison.OrdinalIgnoreCase))
                {
                    reason = "Diretorio pai protegido fora da raiz esperada ou redirecionado: " + normApp;
                    return false;
                }

                if (enforceStrictAdminAcl && !ValidateSecurityDescriptorForElevatedPath(appSec, true, normApp, out reason))
                {
                    return false;
                }

                // 3. Enquanto appHandle permanece ABERTO e FIXADO (impedindo delete/rename/troca por junction em SystemReduct),
                //    abre ou cria TaskTemp com ACL exclusiva e FIXA tempHandle SEM FILE_SHARE_DELETE.
                string tempKernelPath;
                uint tempVol;
                int tempErr;
                FileSystemSecurity tempSec;
                if (!TryOpenOrCreatePinnedDirectory(
                    normTemp,
                    enforceStrictAdminAcl,
                    out tempHandle,
                    out tempKernelPath,
                    out tempVol,
                    out tempSec,
                    out tempErr,
                    out reason))
                {
                    return false;
                }

                if (tempVol != appVol ||
                    !tempKernelPath.StartsWith(EnsureTrailingSlash(appKernelPath), StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(normTemp, TrimTrailingSlash(StripExtendedPrefix(tempKernelPath)), StringComparison.OrdinalIgnoreCase))
                {
                    reason = "Diretorio TaskTemp fora do diretorio pai protegido ou redirecionado: " + normTemp;
                    return false;
                }

                if (enforceStrictAdminAcl && !ValidateSecurityDescriptorForAdminOnlyTemp(tempSec, true, normTemp, out reason))
                {
                    return false;
                }

                string canonicalDir = TrimTrailingSlash(StripExtendedPrefix(tempKernelPath));
                session = new ProtectedTaskTempSession(appHandle, tempHandle, canonicalDir, tempKernelPath, tempVol);
                ownershipTransferred = true;
                return true;
            }
            finally
            {
                if (rootHandle != null) rootHandle.Dispose();

                if (!ownershipTransferred)
                {
                    if (tempHandle != null) tempHandle.Dispose();
                    if (appHandle != null) appHandle.Dispose();
                }
            }
        }

        /// <summary>
        /// Prepara e valida a pasta protegida para XMLs temporarios (%ProgramData%\SystemReduct\TaskTemp).
        /// Rejeita %TEMP%, reparse points, caminhos UNC e pastas ja existentes com Owner ou ACL inadequados.
        /// </summary>
        public static bool TryPrepareProtectedTaskTempDirectory(
            string programDataRoot,
            string appDir,
            string taskTempDir,
            bool enforceStrictAdminAcl,
            out string canonicalTaskTempDir,
            out uint volumeSerial,
            out string reason)
        {
            canonicalTaskTempDir = null;
            volumeSerial = 0;

            ProtectedTaskTempSession session;
            if (!TryOpenProtectedTaskTempSession(
                programDataRoot,
                appDir,
                taskTempDir,
                enforceStrictAdminAcl,
                out session,
                out reason))
            {
                return false;
            }

            using (session)
            {
                canonicalTaskTempDir = session.CanonicalTaskTempDir;
                volumeSerial = session.VolumeSerial;
                return true;
            }
        }

        /// <summary>
        /// Envolve um SafeFileHandle em um FileStream de leitura garantindo descarte deterministico
        /// do handle nativo em qualquer falha ou excecao na construcao do fluxo (sem depender do finalizer).
        /// </summary>
        public static FileStream WrapHandleAsReadStream(
            SafeFileHandle handle,
            Func<SafeFileHandle, FileStream> streamFactory)
        {
            if (handle == null || handle.IsInvalid)
            {
                throw new ArgumentException("Handle nativo invalido.", "handle");
            }

            try
            {
                FileStream stream = streamFactory != null
                    ? streamFactory(handle)
                    : new FileStream(handle, FileAccess.Read);

                if (stream == null)
                {
                    if (!handle.IsClosed) handle.Dispose();
                    throw new InvalidOperationException("Fabrica de FileStream retornou nulo.");
                }

                return stream;
            }
            catch
            {
                if (!handle.IsClosed)
                {
                    handle.Dispose();
                }
                throw;
            }
        }

        /// <summary>
        /// Cria um arquivo XML temporario de forma exclusiva (CreateNew, sem sobrescrever),
        /// aplica ACL restritiva no ato da criacao, mantem o diretorio fixado sem FILE_SHARE_DELETE,
        /// valida integridade por handle + GetSecurityInfo + SHA-256 mantendo trava FILE_SHARE_READ
        /// durante a execucao do callback, e garante remocao segura por handle em finally.
        /// </summary>
        public static int ExecuteWithProtectedTaskXml(
            string canonicalTaskTempDir,
            uint expectedVolumeSerial,
            string fileName,
            string xmlContent,
            FileSecurity fileSecurity,
            bool enforceStrictAdminAcl,
            Func<string, int> executor,
            out string createdXmlPath,
            out string errorMessage)
        {
            createdXmlPath = null;
            errorMessage = null;

            if (string.IsNullOrEmpty(canonicalTaskTempDir) || !Path.IsPathRooted(canonicalTaskTempDir))
            {
                errorMessage = "Diretorio protegido de XML invalido.";
                return -1;
            }

            if (string.IsNullOrEmpty(fileName) ||
                fileName.IndexOf('\\') >= 0 ||
                fileName.IndexOf('/') >= 0 ||
                fileName.IndexOf("..", StringComparison.Ordinal) >= 0)
            {
                errorMessage = "Nome de arquivo XML invalido.";
                return -1;
            }

            if (executor == null)
            {
                errorMessage = "Executor de XML obrigatorio.";
                return -1;
            }

            // Mantem o diretorio TaskTemp fixado por handle (sem FILE_SHARE_DELETE) durante toda a operacao
            SafeFileHandle pinnedDirHandle;
            string dirKernelPath;
            uint dirVol;
            int dirErr;
            FileSystemSecurity dirSec;
            if (!TryOpenAndInspectHandle(
                canonicalTaskTempDir,
                true,
                false,
                enforceStrictAdminAcl,
                out pinnedDirHandle,
                out dirKernelPath,
                out dirVol,
                out dirSec,
                out dirErr))
            {
                errorMessage = "Diretorio protegido de XML nao validado/fixado por handle (err=" + dirErr + ").";
                return -1;
            }

            using (pinnedDirHandle)
            {
                if (expectedVolumeSerial != 0 && dirVol != expectedVolumeSerial)
                {
                    errorMessage = "Volume do diretorio protegido divergiu antes da criacao do XML.";
                    return -1;
                }

                if (enforceStrictAdminAcl)
                {
                    string aclReason;
                    if (!ValidateSecurityDescriptorForAdminOnlyTemp(dirSec, true, canonicalTaskTempDir, out aclReason))
                    {
                        errorMessage = aclReason;
                        return -1;
                    }
                }

                string resolvedDirWin32 = TrimTrailingSlash(StripExtendedPrefix(dirKernelPath));
                string xmlPath = Path.Combine(resolvedDirWin32, fileName);
                createdXmlPath = xmlPath;

                byte[] preamble = Encoding.Unicode.GetPreamble();
                byte[] body = Encoding.Unicode.GetBytes(xmlContent ?? "");
                byte[] fullBytes = new byte[preamble.Length + body.Length];
                Buffer.BlockCopy(preamble, 0, fullBytes, 0, preamble.Length);
                Buffer.BlockCopy(body, 0, fullBytes, preamble.Length, body.Length);

                byte[] expectedHash;
                using (SHA256 sha = SHA256.Create())
                {
                    expectedHash = sha.ComputeHash(fullBytes);
                }

                bool fileCreatedByUs = false;
                FileStream readLockStream = null;

                try
                {
                    // Criacao exclusiva (CreateNew) — nunca sobrescreve arquivo existente — com ACL atomica
                    if (fileSecurity != null)
                    {
                        using (FileStream fs = new FileStream(
                            xmlPath,
                            FileMode.CreateNew,
                            FileSystemRights.Write | FileSystemRights.Read,
                            FileShare.None,
                            4096,
                            FileOptions.None,
                            fileSecurity))
                        {
                            fileCreatedByUs = true;
                            fs.Write(fullBytes, 0, fullBytes.Length);
                            fs.Flush(true);
                        }
                    }
                    else
                    {
                        using (FileStream fs = new FileStream(
                            xmlPath,
                            FileMode.CreateNew,
                            FileAccess.ReadWrite,
                            FileShare.None,
                            4096,
                            FileOptions.None))
                        {
                            fileCreatedByUs = true;
                            fs.Write(fullBytes, 0, fullBytes.Length);
                            fs.Flush(true);
                        }
                    }

                    // Reabre com handle nativo sem seguir reparse point e trava contra escrita/exclusao (FILE_SHARE_READ apenas)
                    IntPtr hLock = Kernel32Api.CreateFileW(
                        xmlPath,
                        Kernel32Api.GENERIC_READ | Kernel32Api.FILE_READ_ATTRIBUTES | Kernel32Api.READ_CONTROL,
                        Kernel32Api.FILE_SHARE_READ,
                        IntPtr.Zero,
                        Kernel32Api.OPEN_EXISTING,
                        Kernel32Api.FILE_FLAG_OPEN_REPARSE_POINT,
                        IntPtr.Zero);

                    if (hLock == IntPtr.Zero || hLock == Kernel32Api.INVALID_HANDLE_VALUE)
                    {
                        errorMessage = "Falha ao reabrir XML protegido com trava de leitura (Win32=" + Marshal.GetLastWin32Error() + ").";
                        return -1;
                    }

                    // Ownership deterministico: em qualquer excecao na construcao do FileStream, safeLock e descartado imediatamente
                    SafeFileHandle safeLock = new SafeFileHandle(hLock, true);
                    readLockStream = WrapHandleAsReadStream(safeLock, null);

                    Kernel32Api.BY_HANDLE_FILE_INFORMATION fileInfo;
                    if (!Kernel32Api.GetFileInformationByHandle(hLock, out fileInfo))
                    {
                        errorMessage = "Falha ao inspecionar metadados do XML protegido.";
                        return -1;
                    }

                    if ((fileInfo.FileAttributes & Kernel32Api.FILE_ATTRIBUTE_REPARSE_POINT) != 0 ||
                        (fileInfo.FileAttributes & Kernel32Api.FILE_ATTRIBUTE_DIRECTORY) != 0 ||
                        fileInfo.VolumeSerialNumber != dirVol)
                    {
                        errorMessage = "XML protegido falhou na verificacao de tipo/reparse/volume.";
                        return -1;
                    }

                    string xmlKernelPath = Kernel32Api.GetFinalPathFromHandle(hLock);
                    string dirKernelPrefix = EnsureTrailingSlash(dirKernelPath);
                    if (string.IsNullOrEmpty(xmlKernelPath) ||
                        !xmlKernelPath.StartsWith(dirKernelPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        errorMessage = "XML protegido resolveu para caminho fora do diretorio autorizado.";
                        return -1;
                    }

                    if (enforceStrictAdminAcl)
                    {
                        FileSystemSecurity actualFileSec;
                        int sdErr;
                        if (!Kernel32Api.TryGetSecurityDescriptorFromHandle(hLock, false, out actualFileSec, out sdErr))
                        {
                            errorMessage = "Falha ao ler ACL do handle do XML protegido (Win32=" + sdErr + ").";
                            return -1;
                        }

                        string fileAclReason;
                        if (!ValidateSecurityDescriptorForAdminOnlyTemp(actualFileSec, false, xmlPath, out fileAclReason))
                        {
                            errorMessage = fileAclReason;
                            return -1;
                        }
                    }

                    // Confirma integridade criptografica (SHA-256) do conteudo pelo proprio handle aberto antes de invocar schtasks.exe
                    byte[] actualHash;
                    using (SHA256 sha = SHA256.Create())
                    {
                        actualHash = sha.ComputeHash(readLockStream);
                    }

                    if (!ByteArraysEqual(expectedHash, actualHash))
                    {
                        errorMessage = "Integridade do XML protegido comprometida antes da execucao.";
                        return -1;
                    }

                    return executor(xmlPath);
                }
                catch (Exception ex)
                {
                    errorMessage = "Erro ao preparar ou executar XML protegido: " + ex.Message;
                    ApiLogger.Log("STARTUP", "ExecuteWithProtectedTaskXml", errorMessage, false);
                    return -1;
                }
                finally
                {
                    if (readLockStream != null)
                    {
                        try { readLockStream.Dispose(); } catch { }
                    }

                    if (fileCreatedByUs)
                    {
                        SafeDeleteProtectedFileByHandle(xmlPath, dirKernelPath, dirVol);
                    }
                }
            }
        }

        private static bool TryOpenOrCreatePinnedDirectory(
            string dirPath,
            bool enforceStrictAdminAcl,
            out SafeFileHandle handle,
            out string kernelFinalPath,
            out uint volumeSerial,
            out FileSystemSecurity security,
            out int errorCode,
            out string reason)
        {
            handle = null;
            kernelFinalPath = null;
            volumeSerial = 0;
            security = null;
            errorCode = 0;
            reason = null;

            // Tenta abrir o diretorio ja existente primeiro (sem FILE_SHARE_DELETE, sem modificar nada)
            if (TryOpenAndInspectHandle(
                dirPath,
                true,
                false,
                enforceStrictAdminAcl,
                out handle,
                out kernelFinalPath,
                out volumeSerial,
                out security,
                out errorCode))
            {
                return true;
            }

            // Se falhou por ser ReparsePoint, tipo divergente, erro de compartilhamento (ex: atacante com DELETE aberto)
            // ou acesso negado, recusa imediatamente sem tentar criar/sobrescrever.
            if (errorCode != 2 && errorCode != 3)
            {
                reason = errorCode == -101
                    ? "Diretorio protegido e um ReparsePoint: " + dirPath
                    : "Falha ao abrir e fixar diretorio protegido " + dirPath + " (err=" + errorCode + ").";
                return false;
            }

            // Diretorio nao existe: cria com ACL restritiva atomica e abre imediatamente fixado sem FILE_SHARE_DELETE
            try
            {
                if (enforceStrictAdminAcl)
                {
                    Directory.CreateDirectory(dirPath, CreateAdminOnlyDirectorySecurity());
                }
                else
                {
                    Directory.CreateDirectory(dirPath);
                }
            }
            catch (Exception ex)
            {
                reason = "Falha ao criar diretorio protegido " + dirPath + ": " + ex.Message;
                return false;
            }

            if (!TryOpenAndInspectHandle(
                dirPath,
                true,
                false,
                enforceStrictAdminAcl,
                out handle,
                out kernelFinalPath,
                out volumeSerial,
                out security,
                out errorCode))
            {
                reason = errorCode == -101
                    ? "Diretorio protegido criado/aberto como ReparsePoint: " + dirPath
                    : "Falha ao fixar diretorio protegido apos criacao " + dirPath + " (err=" + errorCode + ").";
                return false;
            }

            return true;
        }

        private static bool TryOpenAndInspectHandle(
            string path,
            bool expectDirectory,
            bool allowShareDelete,
            bool readSecurityDescriptor,
            out SafeFileHandle safeHandle,
            out string kernelFinalPath,
            out uint volumeSerial,
            out FileSystemSecurity security,
            out int errorCode)
        {
            safeHandle = null;
            kernelFinalPath = null;
            volumeSerial = 0;
            security = null;
            errorCode = 0;

            uint access = Kernel32Api.FILE_READ_ATTRIBUTES;
            if (readSecurityDescriptor) access |= Kernel32Api.READ_CONTROL;
            // Em NTFS (IoCheckShareAccess), handles somente-metadados (FILE_READ_ATTRIBUTES/READ_CONTROL)
            // nao participam do bloqueio de dwShareMode. Ao fixar diretorio sem FILE_SHARE_DELETE,
            // FILE_LIST_DIRECTORY (0x1) ativa o bloqueio real do kernel contra DELETE/RENAME.
            if (!allowShareDelete && expectDirectory) access |= Kernel32Api.FILE_LIST_DIRECTORY;

            uint share = Kernel32Api.FILE_SHARE_READ | Kernel32Api.FILE_SHARE_WRITE;
            if (allowShareDelete) share |= Kernel32Api.FILE_SHARE_DELETE;

            uint flags = Kernel32Api.FILE_FLAG_OPEN_REPARSE_POINT;
            if (expectDirectory) flags |= Kernel32Api.FILE_FLAG_BACKUP_SEMANTICS;

            IntPtr raw = Kernel32Api.CreateFileW(
                path,
                access,
                share,
                IntPtr.Zero,
                Kernel32Api.OPEN_EXISTING,
                flags,
                IntPtr.Zero);

            if (raw == IntPtr.Zero || raw == Kernel32Api.INVALID_HANDLE_VALUE)
            {
                errorCode = Marshal.GetLastWin32Error();
                return false;
            }

            SafeFileHandle handle = new SafeFileHandle(raw, true);
            bool success = false;
            try
            {
                Kernel32Api.BY_HANDLE_FILE_INFORMATION info;
                if (!Kernel32Api.GetFileInformationByHandle(raw, out info))
                {
                    errorCode = Marshal.GetLastWin32Error();
                    return false;
                }

                if ((info.FileAttributes & Kernel32Api.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                {
                    errorCode = -101; // ReparsePoint
                    return false;
                }

                bool isDir = (info.FileAttributes & Kernel32Api.FILE_ATTRIBUTE_DIRECTORY) != 0;
                if (isDir != expectDirectory)
                {
                    errorCode = -102; // Tipo divergente
                    return false;
                }

                string resolved = Kernel32Api.GetFinalPathFromHandle(raw);
                if (string.IsNullOrEmpty(resolved) || IsNetworkFinalPath(resolved))
                {
                    errorCode = -103; // Caminho UNC ou nao resolvivel
                    return false;
                }

                if (readSecurityDescriptor)
                {
                    int sdErr;
                    if (!Kernel32Api.TryGetSecurityDescriptorFromHandle(raw, expectDirectory, out security, out sdErr))
                    {
                        errorCode = sdErr != 0 ? sdErr : -104;
                        return false;
                    }
                }

                kernelFinalPath = TrimTrailingSlash(resolved);
                volumeSerial = info.VolumeSerialNumber;
                safeHandle = handle;
                success = true;
                return true;
            }
            finally
            {
                if (!success)
                {
                    handle.Dispose();
                }
            }
        }

        private static void SafeDeleteProtectedFileByHandle(string filePath, string dirKernelPath, uint expectedVol)
        {
            IntPtr hDel = Kernel32Api.CreateFileW(
                filePath,
                Kernel32Api.DELETE_ACCESS | Kernel32Api.FILE_READ_ATTRIBUTES,
                Kernel32Api.FILE_SHARE_READ | Kernel32Api.FILE_SHARE_WRITE | Kernel32Api.FILE_SHARE_DELETE,
                IntPtr.Zero,
                Kernel32Api.OPEN_EXISTING,
                Kernel32Api.FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero);

            if (hDel == IntPtr.Zero || hDel == Kernel32Api.INVALID_HANDLE_VALUE)
            {
                int err = Marshal.GetLastWin32Error();
                if (err != 2 && err != 3)
                {
                    ApiLogger.Log("STARTUP", "CleanupTaskXml", "Nao foi possivel abrir XML para remocao segura (Win32=" + err + ").", false);
                }
                return;
            }

            try
            {
                Kernel32Api.BY_HANDLE_FILE_INFORMATION info;
                if (!Kernel32Api.GetFileInformationByHandle(hDel, out info)) return;

                string finalPath = Kernel32Api.GetFinalPathFromHandle(hDel);
                string dirPrefix = EnsureTrailingSlash(dirKernelPath);

                if ((info.FileAttributes & Kernel32Api.FILE_ATTRIBUTE_REPARSE_POINT) != 0 ||
                    (info.FileAttributes & Kernel32Api.FILE_ATTRIBUTE_DIRECTORY) != 0 ||
                    info.VolumeSerialNumber != expectedVol ||
                    string.IsNullOrEmpty(finalPath) ||
                    !finalPath.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    ApiLogger.Log("STARTUP", "CleanupTaskXml", "Remocao abortada: XML fora da pasta protegida ou ReparsePoint.", false);
                    return;
                }

                Kernel32Api.FILE_DISPOSITION_INFO disp = new Kernel32Api.FILE_DISPOSITION_INFO();
                disp.DeleteFile = 1;
                if (!Kernel32Api.SetFileInformationByHandle(
                    hDel,
                    Kernel32Api.FileDispositionInfo,
                    ref disp,
                    (uint)Marshal.SizeOf(typeof(Kernel32Api.FILE_DISPOSITION_INFO))))
                {
                    ApiLogger.Log("STARTUP", "CleanupTaskXml", "Falha ao remover XML temporario (Win32=" + Marshal.GetLastWin32Error() + ").", false);
                }
            }
            finally
            {
                Kernel32Api.CloseHandle(hDel);
            }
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

        private static bool IsNetworkFinalPath(string finalPath)
        {
            return finalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ||
                   (finalPath.StartsWith(@"\\", StringComparison.Ordinal) &&
                    !finalPath.StartsWith(@"\\?\", StringComparison.Ordinal));
        }

        private static string StripExtendedPrefix(string kernelPath)
        {
            if (string.IsNullOrEmpty(kernelPath)) return kernelPath;
            if (kernelPath.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                return kernelPath.Substring(4);
            }
            return kernelPath;
        }

        private static string TrimTrailingSlash(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            if (path.Length == 3 && path[1] == ':' && (path[2] == '\\' || path[2] == '/'))
            {
                return path;
            }
            return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private static string EnsureTrailingSlash(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            return path.EndsWith("\\", StringComparison.Ordinal) ? path : (path + "\\");
        }

        private static bool ByteArraysEqual(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++)
            {
                diff |= a[i] ^ b[i];
            }
            return diff == 0;
        }

        /// <summary>
        /// Gera XML estruturado (Task Scheduler 1.2) evitando interpolacao insegura de aspas/caracteres especiais em /TR.
        /// </summary>
        public static string BuildScheduledTaskXml(string exePath, string arguments, string userId)
        {
            if (string.IsNullOrEmpty(exePath)) throw new ArgumentException("exePath obrigatorio.", "exePath");

            XmlWriterSettings settings = new XmlWriterSettings();
            settings.Encoding = Encoding.Unicode;
            settings.Indent = true;

            StringBuilder sb = new StringBuilder();
            using (XmlWriter xw = XmlWriter.Create(sb, settings))
            {
                const string ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
                xw.WriteStartDocument();
                xw.WriteStartElement("Task", ns);
                xw.WriteAttributeString("version", "1.2");

                xw.WriteStartElement("RegistrationInfo", ns);
                xw.WriteElementString("Description", ns, "Inicia o SystemReduct minimizado na bandeja do sistema.");
                xw.WriteEndElement();

                xw.WriteStartElement("Triggers", ns);
                xw.WriteStartElement("LogonTrigger", ns);
                xw.WriteElementString("Enabled", ns, "true");
                if (!string.IsNullOrEmpty(userId))
                {
                    xw.WriteElementString("UserId", ns, userId);
                }
                xw.WriteEndElement();
                xw.WriteEndElement();

                xw.WriteStartElement("Principals", ns);
                xw.WriteStartElement("Principal", ns);
                xw.WriteAttributeString("id", "Author");
                if (!string.IsNullOrEmpty(userId))
                {
                    xw.WriteElementString("UserId", ns, userId);
                }
                xw.WriteElementString("LogonType", ns, "InteractiveToken");
                xw.WriteElementString("RunLevel", ns, "HighestAvailable");
                xw.WriteEndElement();
                xw.WriteEndElement();

                xw.WriteStartElement("Settings", ns);
                xw.WriteElementString("MultipleInstancesPolicy", ns, "IgnoreNew");
                xw.WriteElementString("DisallowStartIfOnBatteries", ns, "false");
                xw.WriteElementString("StopIfGoingOnBatteries", ns, "false");
                xw.WriteElementString("AllowHardTerminate", ns, "true");
                xw.WriteElementString("StartWhenAvailable", ns, "false");
                xw.WriteElementString("RunOnlyIfNetworkAvailable", ns, "false");
                xw.WriteElementString("Enabled", ns, "true");
                xw.WriteElementString("ExecutionTimeLimit", ns, "PT0S");
                xw.WriteEndElement();

                xw.WriteStartElement("Actions", ns);
                xw.WriteAttributeString("Context", "Author");
                xw.WriteStartElement("Exec", ns);
                xw.WriteElementString("Command", ns, exePath);
                if (!string.IsNullOrEmpty(arguments))
                {
                    xw.WriteElementString("Arguments", ns, arguments);
                }
                xw.WriteEndElement();
                xw.WriteEndElement();

                xw.WriteEndElement();
                xw.WriteEndDocument();
            }

            return sb.ToString();
        }

        public static StartupStatus GetStatus()
        {
            return GetStatus(DefaultBackend);
        }

        public static StartupStatus GetStatus(IStartupBackend backend)
        {
            IStartupBackend active = backend ?? DefaultBackend;
            StartupStatus st = new StartupStatus();

            if (active.TaskExists())
            {
                st.IsEnabled = true;
                st.IsElevatedTask = true;
                st.ModeDescription = "Agendador de Tarefas (Admin sem UAC)";
                return st;
            }

            if (active.RegistryRunExists())
            {
                st.IsEnabled = true;
                st.IsElevatedTask = false;
                st.ModeDescription = "Registro do Usuario (HKCU\\Run)";
                return st;
            }

            st.IsEnabled = false;
            st.IsElevatedTask = false;
            st.ModeDescription = "Desativado";
            return st;
        }

        public static bool SetEnabled(bool enable, out string message)
        {
            string exePath;
            try
            {
                exePath = Process.GetCurrentProcess().MainModule.FileName;
            }
            catch (Exception ex)
            {
                message = "Falha ao obter caminho do executavel: " + ex.Message;
                ApiLogger.Log("STARTUP", "StartupService.SetEnabled()", message, false);
                return false;
            }

            return SetEnabled(enable, exePath, DefaultBackend, out message);
        }

        public static bool SetEnabled(bool enable, string exePath, IStartupBackend backend, out string message)
        {
            IStartupBackend active = backend ?? DefaultBackend;

            if (!enable)
            {
                bool hadTask = active.TaskExists();
                if (hadTask)
                {
                    bool taskRemoved = active.DeleteScheduledTask();
                    if (!taskRemoved && active.TaskExists())
                    {
                        message = "Nao foi possivel desativar a tarefa agendada elevada (SystemReduct_AutoStart). Execute como Administrador para remover a inicializacao.";
                        ApiLogger.Log("STARTUP", "StartupService.Disable()", message, false);
                        return false;
                    }
                }

                active.RemoveRegistryRun();
                if (active.RegistryRunExists())
                {
                    message = "Nao foi possivel remover a entrada de inicializacao em HKCU\\Run.";
                    ApiLogger.Log("STARTUP", "StartupService.Disable()", message, false);
                    return false;
                }

                message = "Inicializacao com o Windows desativada.";
                ApiLogger.Log("STARTUP", "StartupService.Disable()", hadTask ? "Tarefa e Registro removidos" : "Registro removido", true);
                return true;
            }

            if (string.IsNullOrEmpty(exePath))
            {
                message = "Caminho do executavel invalido.";
                ApiLogger.Log("STARTUP", "StartupService.SetEnabled()", message, false);
                return false;
            }

            string command = string.Format("\"{0}\" --minimized", exePath);
            string elevatedSkipReason = null;
            bool isAdmin = active.IsAdministrator();

            if (isAdmin)
            {
                string canonicalExePath;
                string trustReason;
                if (active.IsExecutableTrusted(exePath, out canonicalExePath, out trustReason))
                {
                    string schOut;
                    int exitCode = active.CreateElevatedTask(canonicalExePath, out schOut);

                    if (exitCode == 0)
                    {
                        active.RemoveRegistryRun();
                        message = "Inicializacao ativada via Agendador de Tarefas (iniciara como Admin sem UAC na bandeja).";
                        ApiLogger.Log("STARTUP", "schtasks /Create /XML (" + TaskName + ")", "OK (Admin sem UAC)", true);
                        return true;
                    }

                    ApiLogger.Log(
                        "STARTUP",
                        "schtasks /Create /XML (" + TaskName + ")",
                        string.Format("Falhou (code={0}, detalhe={1}), usando fallback HKCU\\Run", exitCode, schOut),
                        false);
                }
                else
                {
                    elevatedSkipReason = trustReason;
                    ApiLogger.Log(
                        "STARTUP",
                        "StartupService.TrustCheck",
                        "Tarefa elevada recusada por seguranca (LPE): " + trustReason,
                        false);
                }
            }

            // Cenario 1 (NEW-STARTUP-01): sem privilegios de Admin, se ja existir tarefa elevada ativa,
            // NAO cria segunda inicializacao silenciosa em HKCU\Run nem reporta sucesso enganoso.
            bool existingTask = active.TaskExists();
            if (!isAdmin && existingTask)
            {
                message = "Ja existe uma tarefa agendada elevada ativa (SystemReduct_AutoStart) que nao pode ser substituida sem privilegios de Administrador. Execute como Administrador para alterar a inicializacao.";
                ApiLogger.Log("STARTUP", "StartupService.SetEnabled()", message, false);
                return false;
            }

            // Fallback / Modo Usuario: HKCU\...\Run (nao elevado).
            // Captura estado exato anterior (existencia, valor e RegistryValueKind) para rollback fiel.
            RegistryRunEntry previousRegistryEntry = active.GetRegistryRunEntry();
            if (previousRegistryEntry == null)
            {
                previousRegistryEntry = new RegistryRunEntry();
                previousRegistryEntry.Exists = active.RegistryRunExists();
            }

            string regError;
            if (!active.SetRegistryRun(command, out regError))
            {
                message = "Falha ao configurar inicializacao (HKCU\\Run): " + (regError ?? "erro desconhecido");
                ApiLogger.Log("STARTUP", "Registry.SetValue(HKCU\\...\\Run\\SystemReduct)", message, false);
                return false;
            }

            if (isAdmin && existingTask)
            {
                bool removed = active.DeleteScheduledTask();
                if (!removed && active.TaskExists())
                {
                    // Rollback exato: restaura valor e tipo anteriores (ou remove se nao existia)
                    string restoreErr;
                    active.RestoreRegistryRunEntry(previousRegistryEntry, out restoreErr);

                    message = "Nao foi possivel remover a tarefa agendada elevada anterior; configuracao restaurada ao estado anterior sem inconsistencia.";
                    ApiLogger.Log("STARTUP", "StartupService.FallbackCleanup", message, false);
                    return false;
                }

                ApiLogger.Log("STARTUP", "StartupService.FallbackCleanup", "Tarefa agendada obsoleta removida apos confirmar fallback HKCU\\Run", true);
            }

            if (!string.IsNullOrEmpty(elevatedSkipReason))
            {
                message = "Inicializacao ativada em Modo Usuario (HKCU\\Run). Tarefa elevada recusada por seguranca: mova o SystemReduct.exe para Program Files para iniciar como Admin sem UAC.";
            }
            else
            {
                message = "Inicializacao ativada via Registro do Usuario (HKCU\\Run). Instale em Program Files e execute como Admin para subir elevado sem UAC.";
            }
            ApiLogger.Log("STARTUP", "Registry.SetValue(HKCU\\...\\Run\\SystemReduct)", "OK (--minimized)", true);
            return true;
        }

        private static int CreateElevatedScheduledTaskViaXml(string canonicalExePath, out string output)
        {
            output = "";

            // Revalidacao imediata do executavel via handles + GetSecurityInfo antes de preparar o XML
            string revalidatedExePath;
            string recheckReason;
            if (!TryValidateExecutableLocationForElevatedTask(canonicalExePath, out revalidatedExePath, out recheckReason))
            {
                output = "Revalidacao de seguranca do executavel falhou: " + recheckReason;
                ApiLogger.Log("STARTUP", "CreateElevatedScheduledTaskViaXml", output, false);
                return -1;
            }

            string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            string appDir = Path.Combine(programData, "SystemReduct");
            string taskTempDir = Path.Combine(appDir, "TaskTemp");

            ProtectedTaskTempSession tempSession;
            string prepReason;
            if (!TryOpenProtectedTaskTempSession(
                programData,
                appDir,
                taskTempDir,
                true,
                out tempSession,
                out prepReason))
            {
                output = "Falha na protecao do diretorio de XML: " + prepReason;
                ApiLogger.Log("STARTUP", "CreateElevatedScheduledTaskViaXml", output, false);
                return -1;
            }

            // Mantem appDir e taskTempDir fixados por handles (sem FILE_SHARE_DELETE) ate concluir schtasks e limpeza
            using (tempSession)
            {
                string userId = "";
                try
                {
                    WindowsIdentity id = WindowsIdentity.GetCurrent();
                    if (id != null && id.User != null) userId = id.User.Value;
                }
                catch (Exception ex)
                {
                    ApiLogger.Log("STARTUP", "WindowsIdentity.GetCurrent()", "Aviso: " + ex.Message, false);
                }

                string xmlContent = BuildScheduledTaskXml(revalidatedExePath, "--minimized", userId);
                string fileName = "SystemReduct_Task_" + Guid.NewGuid().ToString("N") + ".xml";

                string schOutput = "";
                string createdXmlPath;
                string xmlError;
                int code = ExecuteWithProtectedTaskXml(
                    tempSession.CanonicalTaskTempDir,
                    tempSession.VolumeSerial,
                    fileName,
                    xmlContent,
                    CreateAdminOnlyFileSecurity(),
                    true,
                    delegate(string protectedXmlPath)
                    {
                        return RunSchtasks(string.Format("/Create /TN \"{0}\" /XML \"{1}\" /F", TaskName, protectedXmlPath), out schOutput);
                    },
                    out createdXmlPath,
                    out xmlError);

                output = !string.IsNullOrEmpty(xmlError) ? xmlError : schOutput;
                return code;
            }
        }

        private static bool TaskExists()
        {
            string output;
            int code = RunSchtasks("/Query /TN \"" + TaskName + "\"", out output);
            return code == 0;
        }

        private static bool DeleteScheduledTask()
        {
            if (!TaskExists()) return false;
            string output;
            int code = RunSchtasks("/Delete /TN \"" + TaskName + "\" /F", out output);
            return code == 0;
        }

        private static bool RegistryRunExists()
        {
            return GetRegistryRunEntry().Exists;
        }

        private static RegistryRunEntry GetRegistryRunEntry()
        {
            RegistryRunEntry entry = new RegistryRunEntry();
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    if (key == null) return entry;
                    object val = key.GetValue(RunValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (val == null) return entry;

                    entry.Exists = true;
                    entry.Value = val;
                    entry.ValueKind = key.GetValueKind(RunValueName);
                    return entry;
                }
            }
            catch (Exception ex)
            {
                ApiLogger.Log("STARTUP", "GetRegistryRunEntry()", "Erro ao ler HKCU\\Run: " + ex.Message, false);
                return entry;
            }
        }

        private static bool SetRegistryRun(string command, out string error)
        {
            error = null;
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    if (key == null)
                    {
                        error = "Nao foi possivel abrir HKCU\\...\\Run.";
                        return false;
                    }
                    key.SetValue(RunValueName, command, RegistryValueKind.String);
                    return true;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static bool RestoreRegistryRunEntry(RegistryRunEntry entry, out string error)
        {
            error = null;
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    if (key == null)
                    {
                        error = "Nao foi possivel abrir HKCU\\...\\Run para rollback.";
                        return false;
                    }

                    if (entry == null || !entry.Exists)
                    {
                        if (key.GetValue(RunValueName) != null)
                        {
                            key.DeleteValue(RunValueName, false);
                        }
                        return true;
                    }

                    key.SetValue(RunValueName, entry.Value ?? "", entry.ValueKind);
                    return true;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                ApiLogger.Log("STARTUP", "RestoreRegistryRunEntry()", "Erro no rollback de HKCU\\Run: " + ex.Message, false);
                return false;
            }
        }

        private static void RemoveRegistryRun()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    if (key != null && key.GetValue(RunValueName) != null)
                    {
                        key.DeleteValue(RunValueName, false);
                    }
                }
            }
            catch (Exception ex)
            {
                ApiLogger.Log("STARTUP", "RemoveRegistryRun()", "Erro ao remover HKCU\\Run: " + ex.Message, false);
            }
        }

        private static int RunSchtasks(string arguments, out string output)
        {
            string schtasksPath = ResolveSchtasksPath();
            if (!File.Exists(schtasksPath))
            {
                output = "Executavel schtasks.exe nao encontrado em: " + schtasksPath;
                ApiLogger.Log("STARTUP", "RunSchtasks", output, false);
                return -2;
            }

            ProcessExecutionResult res = RunProcessWithTimeout(schtasksPath, arguments, DefaultSchtasksTimeoutMs);
            output = res.CombinedOutput;

            if (res.TimedOut)
            {
                ApiLogger.Log("STARTUP", "RunSchtasks(" + arguments + ")", "Timeout excedido (" + DefaultSchtasksTimeoutMs + " ms)", false);
            }
            else if (!res.Started)
            {
                ApiLogger.Log("STARTUP", "RunSchtasks", "Falha ao iniciar processo: " + res.ErrorMessage, false);
            }

            return res.ExitCode;
        }

        /// <summary>
        /// Executa um processo externo por caminho absoluto com leitura simultanea assincrona de stdout e stderr
        /// (sem deadlock), timeout efetivo com encerramento controlado (Kill) e liberacao garantida de handles.
        /// Compativel com C# 5 e .NET Framework 4.8.
        /// </summary>
        public static ProcessExecutionResult RunProcessWithTimeout(string executablePath, string arguments, int timeoutMs)
        {
            ProcessExecutionResult result = new ProcessExecutionResult();
            result.ExitCode = -1;

            if (string.IsNullOrEmpty(executablePath) || !Path.IsPathRooted(executablePath))
            {
                result.ErrorMessage = "Caminho do executavel deve ser absoluto: " + (executablePath ?? "(nulo)");
                result.ExitCode = -2;
                return result;
            }

            if (!File.Exists(executablePath))
            {
                result.ErrorMessage = "Executavel nao encontrado: " + executablePath;
                result.ExitCode = -2;
                return result;
            }

            if (timeoutMs <= 0) timeoutMs = DefaultSchtasksTimeoutMs;

            object outputSync = new object();
            StringBuilder stdoutSb = new StringBuilder();
            StringBuilder stderrSb = new StringBuilder();

            using (ManualResetEvent stdoutDone = new ManualResetEvent(false))
            using (ManualResetEvent stderrDone = new ManualResetEvent(false))
            using (Process p = new Process())
            {
                p.StartInfo.FileName = executablePath;
                p.StartInfo.Arguments = arguments ?? "";
                p.StartInfo.CreateNoWindow = true;
                p.StartInfo.UseShellExecute = false;
                p.StartInfo.RedirectStandardOutput = true;
                p.StartInfo.RedirectStandardError = true;

                p.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data == null)
                    {
                        try { stdoutDone.Set(); } catch (ObjectDisposedException) { }
                    }
                    else
                    {
                        lock (outputSync)
                        {
                            if (stdoutSb.Length > 0) stdoutSb.AppendLine();
                            stdoutSb.Append(e.Data);
                        }
                    }
                };

                p.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data == null)
                    {
                        try { stderrDone.Set(); } catch (ObjectDisposedException) { }
                    }
                    else
                    {
                        lock (outputSync)
                        {
                            if (stderrSb.Length > 0) stderrSb.AppendLine();
                            stderrSb.Append(e.Data);
                        }
                    }
                };

                try
                {
                    if (!p.Start())
                    {
                        result.ErrorMessage = "Process.Start retornou false para: " + executablePath;
                        return result;
                    }

                    result.Started = true;
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();

                    bool exited = p.WaitForExit(timeoutMs);
                    if (!exited)
                    {
                        result.TimedOut = true;
                        result.ExitCode = -3;

                        bool terminated = false;
                        string killError = null;
                        try
                        {
                            if (!p.HasExited)
                            {
                                p.Kill();
                                terminated = p.WaitForExit(1500);
                            }
                            else
                            {
                                terminated = true;
                            }
                        }
                        catch (Exception killEx)
                        {
                            killError = killEx.Message;
                            try { terminated = p.HasExited; } catch (InvalidOperationException) { terminated = false; }
                        }

                        result.KilledOnTimeout = terminated;
                        if (terminated)
                        {
                            result.ErrorMessage = string.Format("Processo excedeu o timeout de {0} ms e foi encerrado.", timeoutMs);
                        }
                        else
                        {
                            result.ErrorMessage = string.Format(
                                "Processo excedeu o timeout de {0} ms e nao confirmou encerramento apos Kill().{1}",
                                timeoutMs,
                                string.IsNullOrEmpty(killError) ? "" : " Erro: " + killError);
                        }
                    }
                    else
                    {
                        // Aguarda drenagem final dos pipes assincronos antes de coletar saida e ExitCode
                        stdoutDone.WaitOne(1000);
                        stderrDone.WaitOne(1000);

                        if (p.HasExited)
                        {
                            result.ExitCode = p.ExitCode;
                        }
                        else
                        {
                            result.ErrorMessage = "Processo nao confirmou termino antes da leitura de ExitCode.";
                            result.ExitCode = -1;
                        }
                    }

                    try { p.CancelOutputRead(); } catch (InvalidOperationException) { }
                    try { p.CancelErrorRead(); } catch (InvalidOperationException) { }

                    lock (outputSync)
                    {
                        result.StandardOutput = stdoutSb.ToString().Trim();
                        result.StandardError = stderrSb.ToString().Trim();
                    }

                    return result;
                }
                catch (Exception ex)
                {
                    result.ErrorMessage = "Excecao ao executar processo '" + executablePath + "': " + ex.Message;
                    result.ExitCode = -1;
                    return result;
                }
            }
        }

        private class WindowsStartupBackend : IStartupBackend
        {
            public bool IsAdministrator()
            {
                return MemoryReducer.IsAdministrator();
            }

            public bool IsExecutableTrusted(string exePath, out string canonicalExePath, out string reason)
            {
                return StartupService.TryValidateExecutableLocationForElevatedTask(exePath, out canonicalExePath, out reason);
            }

            public int CreateElevatedTask(string canonicalExePath, out string output)
            {
                return StartupService.CreateElevatedScheduledTaskViaXml(canonicalExePath, out output);
            }

            public bool TaskExists()
            {
                return StartupService.TaskExists();
            }

            public bool DeleteScheduledTask()
            {
                return StartupService.DeleteScheduledTask();
            }

            public bool RegistryRunExists()
            {
                return StartupService.RegistryRunExists();
            }

            public RegistryRunEntry GetRegistryRunEntry()
            {
                return StartupService.GetRegistryRunEntry();
            }

            public bool SetRegistryRun(string command, out string error)
            {
                return StartupService.SetRegistryRun(command, out error);
            }

            public bool RestoreRegistryRunEntry(RegistryRunEntry entry, out string error)
            {
                return StartupService.RestoreRegistryRunEntry(entry, out error);
            }

            public void RemoveRegistryRun()
            {
                StartupService.RemoveRegistryRun();
            }
        }
    }
}
