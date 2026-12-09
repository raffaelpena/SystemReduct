using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Xml;
using Microsoft.Win32.SafeHandles;
using SystemReduct.Native;

namespace SystemReduct.Services
{
    public enum ConfigLoadSource
    {
        Primary = 0,
        MigratedFromLegacy = 1,
        RecoveredFromBackup = 2,
        CreatedDefaults = 3,
        FallbackDefaults = 4
    }

    /// <summary>
    /// Estado explicito de proveniencia e sincronizacao de uma instancia AppConfig com o disco.
    /// Impede que fallbacks gerados sem Mutex exclusivo ou por erro transitorio sobrescrevam
    /// configuracoes validas existentes em disco (AUD3.2-CONC-01).
    /// </summary>
    public enum ConfigSyncState
    {
        NewInMemory = 0,
        SyncedWithDisk = 1,
        AbsentOnDisk = 2,
        UnsyncedFallback = 3
    }

    public class ConfigLoadResult
    {
        public AppConfig Config { get; set; }
        public ConfigLoadSource Source { get; set; }
        public string QuarantinePath { get; set; }
        public string DiagnosticMessage { get; set; }
        public bool BackupUsed { get; set; }
        public bool Migrated { get; set; }
        public int SourceSchemaVersion { get; set; }
    }

    public interface IConfigFileOperations
    {
        void WriteAllBytesWithFlush(string path, byte[] data);
        void ReplaceFile(string sourceTempPath, string destinationPath, string backupPath);
        void MoveFile(string sourcePath, string destinationPath);
        void CopyFile(string sourcePath, string destinationPath, bool overwrite);
        void DeleteFileIfExists(string path);
    }

    [DataContract]
    public class ProcessRule
    {
        [DataMember(Order = 1)]
        public string ProcessName { get; set; }

        [DataMember(Order = 2)]
        public bool Enabled { get; set; }

        [DataMember(Order = 3)]
        public bool EcoQoS { get; set; }

        [DataMember(Order = 4)]
        public int CpuCapPercent { get; set; }

        [DataMember(Order = 5)]
        public bool LowIoPriority { get; set; }

        [DataMember(Order = 6)]
        public bool HalfCoresAffinity { get; set; }

        [DataMember(Order = 7)]
        public bool AutoTrimRam { get; set; }

        public ProcessRule()
        {
            ApplyDefaults();
        }

        [OnDeserializing]
        private void OnDeserializing(StreamingContext context)
        {
            ApplyDefaults();
        }

        private void ApplyDefaults()
        {
            Enabled = true;
            CpuCapPercent = 0;
        }

        public string EnabledText
        {
            get { return Enabled ? "Ativa" : "Pausada"; }
        }

        public string CpuCapText
        {
            get { return CpuCapPercent > 0 ? CpuCapPercent + "%" : "-"; }
        }

        public string Summary
        {
            get
            {
                List<string> parts = new List<string>();
                if (EcoQoS) parts.Add("EcoQoS");
                if (CpuCapPercent > 0) parts.Add("Cap CPU " + CpuCapPercent + "%");
                if (LowIoPriority) parts.Add("I/O Baixo");
                if (HalfCoresAffinity) parts.Add("50% Nucleos");
                if (AutoTrimRam) parts.Add("Trim RAM");
                return parts.Count == 0 ? "Nenhuma acao" : string.Join(" + ", parts.ToArray());
            }
        }

        public string GetFingerprint()
        {
            return string.Format("{0}|E={1}|Eco={2}|Cap={3}|Io={4}|Half={5}|Trim={6}",
                (ProcessName ?? "").ToLowerInvariant(),
                Enabled ? 1 : 0,
                EcoQoS ? 1 : 0,
                CpuCapPercent,
                LowIoPriority ? 1 : 0,
                HalfCoresAffinity ? 1 : 0,
                AutoTrimRam ? 1 : 0);
        }

        public ProcessRule Clone()
        {
            ProcessRule copy = new ProcessRule();
            copy.ProcessName = ProcessName;
            copy.Enabled = Enabled;
            copy.EcoQoS = EcoQoS;
            copy.CpuCapPercent = CpuCapPercent;
            copy.LowIoPriority = LowIoPriority;
            copy.HalfCoresAffinity = HalfCoresAffinity;
            copy.AutoTrimRam = AutoTrimRam;
            return copy;
        }
    }

    [DataContract]
    public class AppConfig
    {
        public const int CurrentSchemaVersion = 2;

        // Versao do esquema (ausente ou 0 em JSON legado v1 -> migrado para CurrentSchemaVersion)
        [DataMember(Order = 0)] public int SchemaVersion { get; set; }

        // Configuracoes de limpeza de RAM
        [DataMember(Order = 1)] public bool CleanWorkingSets { get; set; }
        [DataMember(Order = 2)] public bool CleanFileCache { get; set; }
        [DataMember(Order = 3)] public bool CleanStandbyList { get; set; }
        [DataMember(Order = 4)] public bool CleanLowStandbyList { get; set; }
        [DataMember(Order = 5)] public bool CleanModifiedPageList { get; set; }
        [DataMember(Order = 6)] public bool CleanCombineMemory { get; set; }
        [DataMember(Order = 7)] public bool CleanRegistryCache { get; set; }
        [DataMember(Order = 8)] public bool AutoCleanRamEnabled { get; set; }
        [DataMember(Order = 9)] public double AutoCleanRamThreshold { get; set; }

        // Configuracoes de CPU / ProBalance
        [DataMember(Order = 10)] public bool ProBalanceEnabled { get; set; }
        [DataMember(Order = 11)] public double ProBalanceThreshold { get; set; }

        // Configuracoes gerais & regras
        [DataMember(Order = 12)] public bool HideSystemProcesses { get; set; }
        [DataMember(Order = 13)] public bool AutoApplyRulesEnabled { get; set; }
        [DataMember(Order = 14)] public bool GlobalHotkeysEnabled { get; set; }
        [DataMember(Order = 15)] public List<ProcessRule> ProcessRules { get; set; }

        // Controle otimista e proveniencia em memoria contra sobrescrita por snapshot desatualizado
        // ou fallback nao sincronizado (somente atribuivel internamente por ConfigService).
        [IgnoreDataMember]
        public long LoadedRevision { get; internal set; }

        [IgnoreDataMember]
        public string LoadedDiskFingerprint { get; internal set; }

        [IgnoreDataMember]
        public ConfigSyncState SyncState { get; internal set; }

        public AppConfig()
        {
            ApplyDefaults();
            SchemaVersion = CurrentSchemaVersion;
            SyncState = ConfigSyncState.NewInMemory;
        }

        [OnDeserializing]
        private void OnDeserializing(StreamingContext context)
        {
            ApplyDefaults();
            // Mantem 0 durante desserializacao para detectar JSON legado sem SchemaVersion
            SchemaVersion = 0;
        }

        private void ApplyDefaults()
        {
            CleanWorkingSets = true;
            CleanFileCache = true;
            CleanStandbyList = true;
            CleanLowStandbyList = false;
            CleanModifiedPageList = false;
            CleanCombineMemory = true;
            CleanRegistryCache = true;
            AutoCleanRamEnabled = false;
            AutoCleanRamThreshold = 80;

            ProBalanceEnabled = false;
            ProBalanceThreshold = 22;

            HideSystemProcesses = true;
            AutoApplyRulesEnabled = true;
            GlobalHotkeysEnabled = true;
            ProcessRules = new List<ProcessRule>();
        }

        public AppConfig Clone()
        {
            AppConfig copy = new AppConfig();
            copy.SchemaVersion = SchemaVersion;
            copy.CleanWorkingSets = CleanWorkingSets;
            copy.CleanFileCache = CleanFileCache;
            copy.CleanStandbyList = CleanStandbyList;
            copy.CleanLowStandbyList = CleanLowStandbyList;
            copy.CleanModifiedPageList = CleanModifiedPageList;
            copy.CleanCombineMemory = CleanCombineMemory;
            copy.CleanRegistryCache = CleanRegistryCache;
            copy.AutoCleanRamEnabled = AutoCleanRamEnabled;
            copy.AutoCleanRamThreshold = AutoCleanRamThreshold;
            copy.ProBalanceEnabled = ProBalanceEnabled;
            copy.ProBalanceThreshold = ProBalanceThreshold;
            copy.HideSystemProcesses = HideSystemProcesses;
            copy.AutoApplyRulesEnabled = AutoApplyRulesEnabled;
            copy.GlobalHotkeysEnabled = GlobalHotkeysEnabled;
            copy.LoadedRevision = LoadedRevision;
            copy.LoadedDiskFingerprint = LoadedDiskFingerprint;
            copy.SyncState = SyncState;
            copy.ProcessRules = new List<ProcessRule>();

            if (ProcessRules != null)
            {
                for (int i = 0; i < ProcessRules.Count; i++)
                {
                    if (ProcessRules[i] != null)
                    {
                        copy.ProcessRules.Add(ProcessRules[i].Clone());
                    }
                }
            }
            return copy;
        }
    }

    /// <summary>
    /// Persiste configuracoes e regras permanentes por processo em JSON formatado
    /// (%AppData%\SystemReduct\config.json) com escrita atomica (arquivo temporario + Flush(true) + File.Replace),
    /// backup validado (.bak), quarentena de arquivos corrompidos, sanitizacao de regras, versionamento de esquema
    /// e sincronizacao entre instancias e processos (lock por caminho + Mutex nomeado).
    /// Compativel com C# 5 e .NET Framework 4.8.
    /// </summary>
    public class ConfigService
    {
        public const int MaxConfigFileBytes = 2 * 1024 * 1024; // 2 MB
        public const int MaxProcessRules = 256;
        public const int MaxProcessNameLength = 128;
        private const int DefaultCrossProcessMutexTimeoutMs = 5000;

        private static readonly object GlobalLocksSync = new object();
        private static readonly Dictionary<string, PathSyncState> PathStates =
            new Dictionary<string, PathSyncState>(StringComparer.OrdinalIgnoreCase);

        private readonly string _configDir;
        private readonly string _configPath;
        private readonly string _backupPath;
        private readonly string _canonicalSyncKey;
        private readonly string _mutexName;
        private readonly int _mutexTimeoutMs;
        private readonly PathSyncState _pathState;
        private readonly IConfigFileOperations _fileOps;

        public string ConfigDirectory { get { return _configDir; } }
        public string ConfigPath { get { return _configPath; } }
        public string BackupPath { get { return _backupPath; } }
        public string MutexName { get { return _mutexName; } }
        public string CanonicalSyncKey { get { return _canonicalSyncKey; } }
        public ConfigLoadResult LastLoadResult { get; private set; }

        public ConfigService()
            : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SystemReduct"), null, DefaultCrossProcessMutexTimeoutMs)
        {
        }

        public ConfigService(string directory)
            : this(directory, null, DefaultCrossProcessMutexTimeoutMs)
        {
        }

        public ConfigService(string directory, IConfigFileOperations fileOperations)
            : this(directory, fileOperations, DefaultCrossProcessMutexTimeoutMs)
        {
        }

        public ConfigService(string directory, IConfigFileOperations fileOperations, int mutexTimeoutMs)
        {
            string validatedDir = ValidateAndNormalizeStorageDirectory(directory);
            _configDir = validatedDir;
            _configPath = Path.Combine(_configDir, "config.json");
            _backupPath = Path.Combine(_configDir, "config.json.bak");
            _canonicalSyncKey = ResolveCanonicalSyncKey(_configDir);
            _mutexName = BuildMutexName(_canonicalSyncKey);
            _mutexTimeoutMs = mutexTimeoutMs < 50 ? 50 : mutexTimeoutMs;
            _pathState = GetOrCreatePathState(_canonicalSyncKey);
            _fileOps = fileOperations ?? new DefaultConfigFileOperations();
        }

        public static string ValidateAndNormalizeStorageDirectory(string directory)
        {
            if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(directory.Trim()))
            {
                throw new ArgumentException("Diretorio de configuracao obrigatorio.", "directory");
            }

            string trimmed = directory.Trim();

            if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
                trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                throw new ArgumentException("Diretorio de configuracao nao pode ser caminho UNC/rede ou dispositivo.", "directory");
            }

            // AUD3-PATH-01: Path.IsPathRooted retorna true para 'C:relative' e '\rooted' no .NET 4.8.
            // Exige explicitamente drive local absoluto seguido de separador (ex.: C:\Diretorio).
            if (trimmed.Length < 3 ||
                !IsAsciiLetter(trimmed[0]) ||
                trimmed[1] != ':' ||
                (trimmed[2] != '\\' && trimmed[2] != '/'))
            {
                throw new ArgumentException("Diretorio de configuracao deve usar caminho absoluto com unidade de drive (ex.: C:\\Pasta).", "directory");
            }

            if (ContainsParentTraversalSegment(trimmed))
            {
                throw new ArgumentException("Diretorio de configuracao contem segmento de traversal ('..') nao permitido.", "directory");
            }

            if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                throw new ArgumentException("Diretorio de configuracao contem caracteres invalidos.", "directory");
            }

            // Rejeita ':' apos a letra de unidade (ex.: Alternate Data Streams) e wildcards
            for (int i = 2; i < trimmed.Length; i++)
            {
                char ch = trimmed[i];
                if (ch == ':' || ch == '*' || ch == '?' || ch == '"' || ch == '<' || ch == '>' || ch == '|' || ch < 0x20)
                {
                    throw new ArgumentException("Diretorio de configuracao contem caractere proibido.", "directory");
                }
            }

            string full = Path.GetFullPath(trimmed);
            if (full.StartsWith(@"\\", StringComparison.Ordinal) ||
                full.Length < 3 ||
                !IsAsciiLetter(full[0]) ||
                full[1] != ':' ||
                full[2] != '\\')
            {
                throw new ArgumentException("Diretorio de configuracao nao resolveu para caminho local absoluto valido.", "directory");
            }

            return TrimTrailingSlash(full);
        }

        public static string NormalizeProcessName(string rawName)
        {
            if (string.IsNullOrEmpty(rawName)) return "";
            string name = rawName.Trim();
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                name = name.Substring(0, name.Length - 4);
            }
            return name.Trim();
        }

        public static bool IsSafeProcessName(string rawName)
        {
            if (string.IsNullOrEmpty(rawName)) return false;

            string trimmed = rawName.Trim();
            if (trimmed.Length == 0) return false;

            // Rejeita caminhos, traversal, separadores, drive letters, wildcards e caracteres de controle
            if (trimmed.IndexOf('\\') >= 0 ||
                trimmed.IndexOf('/') >= 0 ||
                trimmed.IndexOf(':') >= 0 ||
                trimmed.IndexOf("..", StringComparison.Ordinal) >= 0 ||
                trimmed.IndexOf('*') >= 0 ||
                trimmed.IndexOf('?') >= 0 ||
                trimmed.IndexOf('"') >= 0 ||
                trimmed.IndexOf('<') >= 0 ||
                trimmed.IndexOf('>') >= 0 ||
                trimmed.IndexOf('|') >= 0)
            {
                return false;
            }

            for (int i = 0; i < trimmed.Length; i++)
            {
                char ch = trimmed[i];
                if (ch < 0x20 || ch == 0x7F) return false;
            }

            string normalized = NormalizeProcessName(trimmed);
            if (string.IsNullOrEmpty(normalized) || normalized.Length > MaxProcessNameLength)
            {
                return false;
            }

            return true;
        }

        public AppConfig Load()
        {
            ConfigLoadResult res = LoadWithDiagnostics();
            return res.Config;
        }

        public ConfigLoadResult LoadWithDiagnostics()
        {
            string syncErr;
            ConfigLoadResult res = ExecuteSynchronized<ConfigLoadResult>(false, delegate(bool hasCrossProcessLock, string lockError)
            {
                ConfigLoadResult result = LoadInternal(hasCrossProcessLock, lockError);
                LastLoadResult = result;
                return result;
            }, out syncErr);
            return res;
        }

        public bool Save(AppConfig config)
        {
            string error;
            return Save(config, out error);
        }

        public bool Save(AppConfig config, out string error)
        {
            string localError = null;
            string syncError;
            bool ok = ExecuteSynchronized<bool>(true, delegate(bool hasCrossProcessLock, string lockError)
            {
                if (!hasCrossProcessLock)
                {
                    localError = lockError ?? "Falha ao adquirir bloqueio exclusivo entre processos para salvar configuracao.";
                    return false;
                }
                return SaveInternal(config, true, false, null, out localError);
            }, out syncError);
            error = !string.IsNullOrEmpty(syncError) ? syncError : localError;
            return ok;
        }

        private ConfigLoadResult LoadInternal(bool allowDiskMutations, string syncFailureReason)
        {
            ConfigLoadResult result = new ConfigLoadResult();
            result.Config = CreateUnsyncedFallbackConfig(_pathState.Revision);
            result.Source = ConfigLoadSource.FallbackDefaults;

            // AUD3-CONC-01 / AUD3.2-CONC-01: Sem Mutex cross-process adquirido, NENHUMA operacao mutavel
            // (criacao de defaults, migracao, quarentena ou restauracao em disco) e permitida, e qualquer
            // configuracao retornada fica marcada como UnsyncedFallback (nao salvavel diretamente).
            if (!allowDiskMutations)
            {
                return LoadReadOnlyWithoutLock(syncFailureReason);
            }

            // Valida toda a cadeia de ancestrais existentes antes de inspecionar/tocar arquivos
            string chainErr;
            if (!ValidateExistingDirectoryChain(_configDir, out chainErr))
            {
                result.DiagnosticMessage = "Diretorio de configuracao inseguro: " + chainErr;
                ApiLogger.Log("CONFIG", "ConfigService.Load()", result.DiagnosticMessage, false);
                return result;
            }

            SafeFileHandle pinnedDir = null;
            string dirKernel = null;
            uint dirVol = 0;

            try
            {
                if (Directory.Exists(_configDir))
                {
                    string pinErr;
                    if (!TryValidateAndPinDirectory(_configDir, false, out pinnedDir, out dirKernel, out dirVol, out pinErr))
                    {
                        result.DiagnosticMessage = "Diretorio de configuracao bloqueado por seguranca: " + pinErr;
                        ApiLogger.Log("CONFIG", "ConfigService.Load()", result.DiagnosticMessage, false);
                        return result;
                    }
                }

                bool primaryExists = File.Exists(_configPath);
                bool backupExists = File.Exists(_backupPath);

                // Caso 1: primeira execucao (nem principal nem backup existem)
                if (!primaryExists && !backupExists)
                {
                    // Libera pin temporario se diretorio nao existir (SaveInternal cria e fixa)
                    if (pinnedDir != null) { pinnedDir.Dispose(); pinnedDir = null; }

                    AppConfig defaults = new AppConfig();
                    string saveErr;
                    bool saved = SaveInternal(defaults, false, false, null, out saveErr);
                    if (!saved)
                    {
                        defaults.LoadedRevision = _pathState.Revision;
                        defaults.LoadedDiskFingerprint = null;
                        defaults.SyncState = File.Exists(_configPath)
                            ? ConfigSyncState.UnsyncedFallback
                            : ConfigSyncState.AbsentOnDisk;
                    }
                    result.Config = defaults;
                    result.Source = ConfigLoadSource.CreatedDefaults;
                    result.SourceSchemaVersion = AppConfig.CurrentSchemaVersion;
                    result.DiagnosticMessage = saved
                        ? "Arquivo padrao criado em " + _configPath
                        : "Usando configuracao padrao em memoria (falha ao criar arquivo: " + (saveErr ?? "") + ")";
                    ApiLogger.Log("CONFIG", "ConfigService.Load()", result.DiagnosticMessage, saved);
                    return result;
                }

                string existingPrimaryQuarantine = null;

                // Caso 2: arquivo principal existe -> ler por handle unico validado
                if (primaryExists)
                {
                    AppConfig parsed;
                    int sourceVersion;
                    string primaryHash;
                    bool primaryTransientIo;
                    string parseErr;
                    if (TryReadAndValidateFile(_configPath, dirKernel, dirVol, out parsed, out sourceVersion, out primaryHash, out primaryTransientIo, out parseErr))
                    {
                        result.SourceSchemaVersion = sourceVersion;
                        if (sourceVersion < AppConfig.CurrentSchemaVersion)
                        {
                            // Migracao segura de versao antiga -> preserva original em backup antes de substituir
                            string migErr;
                            bool migratedOk = SaveInternalWithPinnedDir(
                                parsed,
                                false,
                                true,
                                null,
                                pinnedDir,
                                dirKernel,
                                dirVol,
                                out migErr);

                            if (!migratedOk)
                            {
                                parsed.LoadedRevision = _pathState.Revision;
                                parsed.LoadedDiskFingerprint = primaryHash;
                                parsed.SyncState = ConfigSyncState.SyncedWithDisk;
                            }

                            result.Migrated = migratedOk;
                            result.Source = ConfigLoadSource.MigratedFromLegacy;
                            result.DiagnosticMessage = migratedOk
                                ? string.Format("Configuracao migrada de v{0} para v{1} ({2} regra(s)).", sourceVersion, AppConfig.CurrentSchemaVersion, parsed.ProcessRules.Count)
                                : string.Format("Migracao v{0}->v{1} interrompida (original preservado): {2}", sourceVersion, AppConfig.CurrentSchemaVersion, migErr ?? "");
                            ApiLogger.Log("CONFIG", "ConfigService.Migrate()", result.DiagnosticMessage, migratedOk);
                        }
                        else
                        {
                            parsed.LoadedRevision = _pathState.Revision;
                            parsed.LoadedDiskFingerprint = primaryHash;
                            parsed.SyncState = ConfigSyncState.SyncedWithDisk;
                            result.Source = ConfigLoadSource.Primary;
                            result.DiagnosticMessage = string.Format("OK ({0} regra(s) carregadas)", parsed.ProcessRules.Count);
                            ApiLogger.Log("CONFIG", "ConfigService.Load()", result.DiagnosticMessage, true);
                        }

                        result.Config = parsed;
                        return result;
                    }

                    if (primaryTransientIo)
                    {
                        result.Config = CreateUnsyncedFallbackConfig(_pathState.Revision);
                        result.DiagnosticMessage = "Arquivo config.json temporariamente bloqueado ou inacessivel (nao movido para quarentena): " + (parseErr ?? "erro");
                        ApiLogger.Log("CONFIG", "ConfigService.Load()", result.DiagnosticMessage, false);
                        return result;
                    }

                    // Principal corrompido / vazio / incompativel -> quarentena preservando o arquivo original
                    existingPrimaryQuarantine = QuarantineCorruptFile(_configPath, dirKernel, dirVol, "corrupt");
                    result.QuarantinePath = existingPrimaryQuarantine;
                    ApiLogger.Log(
                        "CONFIG",
                        "ConfigService.Load()",
                        string.Format("Configuracao principal invalida ({0}). Quarentena: {1}", parseErr ?? "erro", existingPrimaryQuarantine ?? "(nao movido)"),
                        false);
                }

                // Caso 3: principal ausente ou corrompido -> tentar recuperar de backup valido (.bak)
                if (File.Exists(_backupPath))
                {
                    AppConfig recovered;
                    int backupVersion;
                    string backupHash;
                    bool backupTransientIo;
                    string backupErr;
                    if (TryReadAndValidateFile(_backupPath, dirKernel, dirVol, out recovered, out backupVersion, out backupHash, out backupTransientIo, out backupErr))
                    {
                        string restoreErr;
                        bool restored = SaveInternalWithPinnedDir(
                            recovered,
                            false,
                            false,
                            existingPrimaryQuarantine,
                            pinnedDir,
                            dirKernel,
                            dirVol,
                            out restoreErr);

                        if (!restored)
                        {
                            recovered.LoadedRevision = _pathState.Revision;
                            recovered.LoadedDiskFingerprint = null;
                            recovered.SyncState = ConfigSyncState.UnsyncedFallback;
                        }

                        result.Config = recovered;
                        result.Source = ConfigLoadSource.RecoveredFromBackup;
                        result.SourceSchemaVersion = backupVersion;
                        result.BackupUsed = true;
                        result.DiagnosticMessage = restored
                            ? string.Format("Recuperado com sucesso do backup ({0} regra(s)).", recovered.ProcessRules.Count)
                            : "Recuperado em memoria do backup (falha ao regravar principal: " + (restoreErr ?? "") + ")";
                        ApiLogger.Log("CONFIG", "ConfigService.Recover()", result.DiagnosticMessage, true);
                        return result;
                    }

                    if (!backupTransientIo)
                    {
                        string corruptBackupQ = QuarantineCorruptFile(_backupPath, dirKernel, dirVol, "bak.corrupt");
                        ApiLogger.Log(
                            "CONFIG",
                            "ConfigService.Recover()",
                            string.Format("Backup tambem corrompido ({0}). Quarentena: {1}", backupErr ?? "erro", corruptBackupQ ?? "(nao movido)"),
                            false);
                    }
                    else
                    {
                        ApiLogger.Log("CONFIG", "ConfigService.Recover()", "Backup temporariamente bloqueado ou inacessivel: " + (backupErr ?? "erro"), false);
                    }
                }

                // Caso 4: nem principal nem backup validos -> fallback seguro em memoria (sem destruir dados)
                // Se config.json ainda existir em disco (ex.: bloqueado/nao movido), marca UnsyncedFallback;
                // se disco estiver efetivamente sem arquivo principal, marca AbsentOnDisk (que ainda bloqueia
                // caso outro processo crie um config.json valido antes do Save).
                AppConfig fallback = new AppConfig();
                fallback.LoadedRevision = _pathState.Revision;
                fallback.LoadedDiskFingerprint = null;
                fallback.SyncState = File.Exists(_configPath)
                    ? ConfigSyncState.UnsyncedFallback
                    : ConfigSyncState.AbsentOnDisk;
                result.Config = fallback;
                result.Source = ConfigLoadSource.FallbackDefaults;
                result.SourceSchemaVersion = AppConfig.CurrentSchemaVersion;
                result.DiagnosticMessage = "Nenhuma copia integra encontrada; utilizando configuracoes padrao seguras.";
                ApiLogger.Log("CONFIG", "ConfigService.Load()", result.DiagnosticMessage, false);
                return result;
            }
            finally
            {
                if (pinnedDir != null)
                {
                    pinnedDir.Dispose();
                }
            }
        }

        private static AppConfig CreateUnsyncedFallbackConfig(long revision)
        {
            AppConfig cfg = new AppConfig();
            cfg.LoadedRevision = revision;
            cfg.LoadedDiskFingerprint = null;
            cfg.SyncState = ConfigSyncState.UnsyncedFallback;
            return cfg;
        }

        private ConfigLoadResult LoadReadOnlyWithoutLock(string syncFailureReason)
        {
            ConfigLoadResult result = new ConfigLoadResult();
            result.Config = CreateUnsyncedFallbackConfig(_pathState.Revision);
            result.Source = ConfigLoadSource.FallbackDefaults;
            result.SourceSchemaVersion = AppConfig.CurrentSchemaVersion;

            string reason = string.IsNullOrEmpty(syncFailureReason)
                ? "Falha ao adquirir bloqueio exclusivo entre processos."
                : syncFailureReason;

            string chainErr;
            if (!Directory.Exists(_configDir) || !ValidateExistingDirectoryChain(_configDir, out chainErr))
            {
                result.DiagnosticMessage = "Leitura sem alteracoes em disco (bloqueio indisponivel): " + reason;
                ApiLogger.Log("CONFIG", "ConfigService.Load()", result.DiagnosticMessage, false);
                return result;
            }

            string dirKernel;
            uint dirVol;
            string dirErr;
            if (!TryInspectDirectoryOnly(_configDir, out dirKernel, out dirVol, out dirErr))
            {
                result.DiagnosticMessage = "Diretorio inseguro em modo somente leitura: " + dirErr;
                ApiLogger.Log("CONFIG", "ConfigService.Load()", result.DiagnosticMessage, false);
                return result;
            }

            // Somente leitura estritamente nao mutavel: sem migracao, sem quarentena, sem gravacao.
            // AUD3.2-CONC-01: O objeto retornado sem Mutex permanece marcado como UnsyncedFallback
            // para impedir que um snapshot obtido sob timeout seja salvo como se fosse sincronizado.
            if (File.Exists(_configPath))
            {
                AppConfig parsed;
                int sourceVersion;
                string hash;
                bool roTransientIo;
                string parseErr;
                if (TryReadAndValidateFile(_configPath, dirKernel, dirVol, out parsed, out sourceVersion, out hash, out roTransientIo, out parseErr))
                {
                    parsed.LoadedRevision = _pathState.Revision;
                    parsed.LoadedDiskFingerprint = hash;
                    parsed.SyncState = ConfigSyncState.UnsyncedFallback;
                    result.Config = parsed;
                    result.Source = ConfigLoadSource.Primary;
                    result.SourceSchemaVersion = sourceVersion;
                    result.Migrated = false;
                    result.DiagnosticMessage = "Leitura somente em memoria (sem sincronizacao exclusiva; nenhuma alteracao no disco): " + reason;
                    ApiLogger.Log("CONFIG", "ConfigService.Load()", result.DiagnosticMessage, false);
                    return result;
                }
            }

            result.Config = CreateUnsyncedFallbackConfig(_pathState.Revision);
            result.DiagnosticMessage = "Sem sincronizacao exclusiva entre processos (nenhuma alteracao ou quarentena executada no disco): " + reason;
            ApiLogger.Log("CONFIG", "ConfigService.Load()", result.DiagnosticMessage, false);
            return result;
        }

        private bool SaveInternal(
            AppConfig config,
            bool enforceRevisionCheck,
            bool isMigration,
            string alreadyQuarantinedPath,
            out string error)
        {
            SafeFileHandle pinnedDir = null;
            try
            {
                string dirKernel;
                uint dirVol;
                string pinErr;
                if (!TryValidateAndPinDirectory(_configDir, true, out pinnedDir, out dirKernel, out dirVol, out pinErr))
                {
                    error = "Diretorio de configuracao bloqueado por seguranca: " + pinErr;
                    ApiLogger.Log("CONFIG", "ConfigService.Save()", error, false);
                    return false;
                }

                return SaveInternalWithPinnedDir(
                    config,
                    enforceRevisionCheck,
                    isMigration,
                    alreadyQuarantinedPath,
                    pinnedDir,
                    dirKernel,
                    dirVol,
                    out error);
            }
            finally
            {
                if (pinnedDir != null)
                {
                    pinnedDir.Dispose();
                }
            }
        }

        private bool SaveInternalWithPinnedDir(
            AppConfig config,
            bool enforceRevisionCheck,
            bool isMigration,
            string alreadyQuarantinedPath,
            SafeFileHandle pinnedDir,
            string dirKernel,
            uint dirVol,
            out string error)
        {
            error = null;
            if (config == null)
            {
                error = "Configuracao nula nao pode ser salva.";
                ApiLogger.Log("CONFIG", "ConfigService.Save()", error, false);
                return false;
            }

            if (pinnedDir == null || pinnedDir.IsInvalid || string.IsNullOrEmpty(dirKernel))
            {
                error = "Handle fixado do diretorio de configuracao indisponivel.";
                ApiLogger.Log("CONFIG", "ConfigService.Save()", error, false);
                return false;
            }

            if (enforceRevisionCheck)
            {
                // AUD3.2-CONC-01: Validacao centralizada de proveniencia/sincronizacao antes de persistir
                if (config.SyncState == ConfigSyncState.UnsyncedFallback)
                {
                    error = "Configuracao obtida sem sincronizacao exclusiva ou em modo fallback (timeout/erro transitorio) nao pode ser salva; execute Load() novamente.";
                    ApiLogger.Log("CONFIG", "ConfigService.Save()", error, false);
                    return false;
                }

                if (config.SyncState != ConfigSyncState.NewInMemory &&
                    config.SyncState != ConfigSyncState.SyncedWithDisk &&
                    config.SyncState != ConfigSyncState.AbsentOnDisk)
                {
                    error = "Estado de sincronizacao desconhecido ou invalido recusado no Save.";
                    ApiLogger.Log("CONFIG", "ConfigService.Save()", error, false);
                    return false;
                }

                if (config.SyncState == ConfigSyncState.SyncedWithDisk &&
                    string.IsNullOrEmpty(config.LoadedDiskFingerprint))
                {
                    error = "Snapshot sincronizado sem fingerprint SHA-256 de referencia nao pode ser salvo com seguranca.";
                    ApiLogger.Log("CONFIG", "ConfigService.Save()", error, false);
                    return false;
                }

                if (config.SyncState == ConfigSyncState.NewInMemory && config.LoadedRevision > 0)
                {
                    error = "Estado de revisao inconsistente para configuracao sem fingerprint de disco.";
                    ApiLogger.Log("CONFIG", "ConfigService.Save()", error, false);
                    return false;
                }

                if (config.LoadedRevision > 0 &&
                    config.LoadedRevision < _pathState.Revision)
                {
                    error = string.Format(
                        "Conflito de concorrencia: snapshot desatualizado (rev={0} < atual={1}) nao pode sobrescrever alteracoes mais recentes.",
                        config.LoadedRevision,
                        _pathState.Revision);
                    ApiLogger.Log("CONFIG", "ConfigService.Save()", error, false);
                    return false;
                }
            }

            AppConfig sanitized;
            string sanitizeErr;
            if (!TrySanitizeConfig(config, out sanitized, out sanitizeErr))
            {
                error = "Configuracao invalida recusada no Save: " + (sanitizeErr ?? "erro");
                ApiLogger.Log("CONFIG", "ConfigService.Save()", error, false);
                return false;
            }

            sanitized.SchemaVersion = AppConfig.CurrentSchemaVersion;

            byte[] payload;
            try
            {
                payload = SerializeConfigToUtf8(sanitized);
                // Verificacao de integridade da serializacao em memoria antes de tocar no disco
                AppConfig verifyParsed;
                int verifyVer;
                string verifyErr;
                if (!TryDeserializeAndValidateBytes(payload, out verifyParsed, out verifyVer, out verifyErr))
                {
                    error = "Falha na verificacao de integridade pre-gravacao: " + (verifyErr ?? "erro");
                    ApiLogger.Log("CONFIG", "ConfigService.Save()", error, false);
                    return false;
                }
            }
            catch (Exception ex)
            {
                error = "Erro ao serializar JSON: " + ex.Message;
                ApiLogger.Log("CONFIG", "ConfigService.Save()", error, false);
                return false;
            }

            string tempPath = null;
            string preMigrationBackupPath = null;

            try
            {
                // Rejeita ReparsePoints nos arquivos alvo antes de qualquer operacao
                if (File.Exists(_configPath) && !IsSafeFileInsideConfigDir(_configPath, dirKernel, dirVol))
                {
                    error = "Arquivo config.json e um ReparsePoint ou aponta para fora do diretorio autorizado.";
                    ApiLogger.Log("CONFIG", "ConfigService.Save()", error, false);
                    return false;
                }

                if (File.Exists(_backupPath) && !IsSafeFileInsideConfigDir(_backupPath, dirKernel, dirVol))
                {
                    error = "Arquivo de backup config.json.bak e um ReparsePoint ou aponta para fora do diretorio autorizado.";
                    ApiLogger.Log("CONFIG", "ConfigService.Save()", error, false);
                    return false;
                }

                // Inspeciona o arquivo principal atual uma unica vez por handle seguro:
                // serve simultaneamente para deteccao de conflito externo (AUD3-CONC-01) e validacao de backup.
                bool primaryExists = File.Exists(_configPath);
                bool existingPrimaryValid = false;
                byte[] existingPrimaryBytes = null;

                if (primaryExists)
                {
                    AppConfig existingCheck;
                    int existingVer;
                    string existingHash;
                    bool existingTransientIo;
                    string readErr;
                    if (TryReadFileBytesSafe(_configPath, dirKernel, dirVol, out existingPrimaryBytes, out existingTransientIo, out readErr))
                    {
                        string existingParseErr;
                        existingPrimaryValid = TryDeserializeAndValidateBytes(existingPrimaryBytes, out existingCheck, out existingVer, out existingParseErr);

                        if (enforceRevisionCheck && existingPrimaryValid)
                        {
                            if (config.SyncState == ConfigSyncState.AbsentOnDisk)
                            {
                                error = "Conflito de concorrencia externa: um arquivo config.json valido passou a existir em disco desde o carregamento sem arquivo (ausencia de fingerprint).";
                                ApiLogger.Log("CONFIG", "ConfigService.Save()", error, false);
                                return false;
                            }

                            if (config.SyncState == ConfigSyncState.SyncedWithDisk)
                            {
                                existingHash = ComputeSha256Hex(existingPrimaryBytes);
                                if (!string.Equals(existingHash, config.LoadedDiskFingerprint, StringComparison.OrdinalIgnoreCase))
                                {
                                    error = "Conflito de concorrencia externa: config.json foi modificado em disco por outro processo ou instancia desde o ultimo carregamento.";
                                    ApiLogger.Log("CONFIG", "ConfigService.Save()", error, false);
                                    return false;
                                }
                            }
                        }
                    }
                    else if (existingTransientIo)
                    {
                        // Nao classificar bloqueio transitorio (sharing violation / access denied) como corrupcao
                        error = "Nao foi possivel inspecionar config.json por bloqueio ou erro de acesso: " + (readErr ?? "erro");
                        ApiLogger.Log("CONFIG", "ConfigService.Save()", error, false);
                        return false;
                    }
                }

                // Grava primeiro em arquivo temporario unico com Flush(true) para disco
                tempPath = Path.Combine(_configDir, "config.json." + Guid.NewGuid().ToString("N") + ".tmp");
                _fileOps.WriteAllBytesWithFlush(tempPath, payload);

                // Em migracao de versao antiga, cria copia de seguranca exclusiva com GUID antes de substituir
                if (isMigration && primaryExists && existingPrimaryValid)
                {
                    string migStamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                    string migGuid = Guid.NewGuid().ToString("N").Substring(0, 8);
                    preMigrationBackupPath = Path.Combine(
                        _configDir,
                        string.Format("config.json.legacy-backup.{0}_{1}.bak", migStamp, migGuid));

                    if (existingPrimaryBytes != null)
                    {
                        _fileOps.WriteAllBytesWithFlush(preMigrationBackupPath, existingPrimaryBytes);
                    }
                    else
                    {
                        _fileOps.CopyFile(_configPath, preMigrationBackupPath, false);
                    }
                }

                if (primaryExists)
                {
                    if (existingPrimaryValid)
                    {
                        ReplacePrimaryPreservingBackup(tempPath, existingPrimaryBytes);
                    }
                    else
                    {
                        // NUNCA sobrescreve um .bak valido com dados corrompidos do principal,
                        // e NAO apaga o principal corrompido sem confirmar copia de quarentena!
                        string qPath = (!string.IsNullOrEmpty(alreadyQuarantinedPath) && File.Exists(alreadyQuarantinedPath))
                            ? alreadyQuarantinedPath
                            : QuarantineCorruptFile(_configPath, dirKernel, dirVol, "corrupt");

                        if (File.Exists(_configPath))
                        {
                            if (string.IsNullOrEmpty(qPath) || !File.Exists(qPath))
                            {
                                error = "Nao foi possivel preservar copia de quarentena do config.json corrompido antes da substituicao.";
                                ApiLogger.Log("CONFIG", "ConfigService.Save()", error, false);
                                return false;
                            }
                            _fileOps.DeleteFileIfExists(_configPath);
                        }
                        _fileOps.MoveFile(tempPath, _configPath);
                    }
                }
                else
                {
                    _fileOps.MoveFile(tempPath, _configPath);
                }

                _pathState.Revision++;
                config.SchemaVersion = AppConfig.CurrentSchemaVersion;
                config.LoadedRevision = _pathState.Revision;
                config.LoadedDiskFingerprint = ComputeSha256Hex(payload);
                config.SyncState = ConfigSyncState.SyncedWithDisk;
                return true;
            }
            catch (Exception ex)
            {
                error = "Erro ao salvar JSON: " + ex.Message;
                ApiLogger.Log("CONFIG", "ConfigService.Save()", error, false);
                return false;
            }
            finally
            {
                if (!string.IsNullOrEmpty(tempPath))
                {
                    try { _fileOps.DeleteFileIfExists(tempPath); }
                    catch (Exception cleanEx)
                    {
                        ApiLogger.Log("CONFIG", "ConfigService.CleanupTmp()", "Falha ao limpar temporario: " + cleanEx.Message, false);
                    }
                }
            }
        }

        private void ReplacePrimaryPreservingBackup(string tempPath, byte[] existingPrimaryBytes)
        {
            try
            {
                // Substituicao atomica nativa do Windows (ReplaceFileW): promove principal valido para .bak
                _fileOps.ReplaceFile(tempPath, _configPath, _backupPath);
                return;
            }
            catch (PlatformNotSupportedException)
            {
                // Fallback seguro abaixo somente quando o sistema de arquivos nao suportar ReplaceFile
            }

            // AUD3-FALLBACK-01: Fallback com Flush(true) no backup temporario e preservacao de .bak anterior
            // durante a promocao, restaurando o estado anterior em qualquer falha intermediaria.
            string bakTemp = Path.Combine(_configDir, "config.bak." + Guid.NewGuid().ToString("N") + ".tmp");
            string prevBakHold = Path.Combine(_configDir, "config.prevbak." + Guid.NewGuid().ToString("N") + ".tmp");
            bool movedPrevBak = false;

            try
            {
                if (existingPrimaryBytes != null)
                {
                    _fileOps.WriteAllBytesWithFlush(bakTemp, existingPrimaryBytes);
                }
                else
                {
                    _fileOps.CopyFile(_configPath, bakTemp, true);
                }

                if (File.Exists(_backupPath))
                {
                    _fileOps.MoveFile(_backupPath, prevBakHold);
                    movedPrevBak = true;
                }

                try
                {
                    _fileOps.MoveFile(bakTemp, _backupPath);
                }
                catch
                {
                    if (movedPrevBak && !File.Exists(_backupPath) && File.Exists(prevBakHold))
                    {
                        try { _fileOps.MoveFile(prevBakHold, _backupPath); } catch { }
                    }
                    throw;
                }

                // 2. Substitui principal; se falhar apos remocao, restaura imediatamente do backup valido
                _fileOps.DeleteFileIfExists(_configPath);
                try
                {
                    _fileOps.MoveFile(tempPath, _configPath);
                }
                catch
                {
                    if (!File.Exists(_configPath) && File.Exists(_backupPath))
                    {
                        try { _fileOps.CopyFile(_backupPath, _configPath, true); } catch { }
                    }
                    throw;
                }
            }
            finally
            {
                try { _fileOps.DeleteFileIfExists(bakTemp); } catch { }
                try { _fileOps.DeleteFileIfExists(prevBakHold); } catch { }
            }
        }

        private string QuarantineCorruptFile(string sourcePath, string dirKernel, uint dirVol, string tag)
        {
            if (string.IsNullOrEmpty(sourcePath) || !File.Exists(sourcePath)) return null;
            if (!IsSafeFileInsideConfigDir(sourcePath, dirKernel, dirVol)) return null;

            string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string suffix = Guid.NewGuid().ToString("N").Substring(0, 8);
            string quarantinePath = Path.Combine(_configDir, string.Format("config.json.{0}.{1}_{2}.bak", tag, stamp, suffix));

            try
            {
                _fileOps.MoveFile(sourcePath, quarantinePath);
                return quarantinePath;
            }
            catch
            {
                try
                {
                    _fileOps.CopyFile(sourcePath, quarantinePath, false);
                    return quarantinePath;
                }
                catch (Exception ex)
                {
                    ApiLogger.Log("CONFIG", "ConfigService.Quarantine()", "Nao foi possivel mover arquivo corrompido: " + ex.Message, false);
                    return null;
                }
            }
        }

        private bool TryReadAndValidateFile(
            string path,
            string dirKernel,
            uint dirVol,
            out AppConfig config,
            out int sourceSchemaVersion,
            out string diskSha256,
            out bool isTransientIoError,
            out string error)
        {
            config = null;
            sourceSchemaVersion = 0;
            diskSha256 = null;
            isTransientIoError = false;
            error = null;

            byte[] bytes;
            if (!TryReadFileBytesSafe(path, dirKernel, dirVol, out bytes, out isTransientIoError, out error))
            {
                return false;
            }

            if (!TryDeserializeAndValidateBytes(bytes, out config, out sourceSchemaVersion, out error))
            {
                return false;
            }

            diskSha256 = ComputeSha256Hex(bytes);
            return true;
        }

        /// <summary>
        /// AUD3-TOCTOU-01: Abre o arquivo UMA UNICA VEZ via CreateFileW(FILE_FLAG_OPEN_REPARSE_POINT),
        /// valida reparse point, tipo, volume, caminho canonico e tamanho diretamente no handle aberto,
        /// e le via SafeFileHandle/FileStream impondo MaxConfigFileBytes durante toda a leitura.
        /// </summary>
        private static bool TryReadFileBytesSafe(
            string path,
            string dirKernel,
            uint dirVol,
            out byte[] bytes,
            out bool isTransientIoError,
            out string error)
        {
            bytes = null;
            isTransientIoError = false;
            error = null;

            if (string.IsNullOrEmpty(dirKernel))
            {
                error = "Diretorio de configuracao nao validado.";
                return false;
            }

            IntPtr rawHandle = Kernel32Api.CreateFileW(
                path,
                Kernel32Api.GENERIC_READ,
                Kernel32Api.FILE_SHARE_READ,
                IntPtr.Zero,
                Kernel32Api.OPEN_EXISTING,
                Kernel32Api.FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero);

            if (rawHandle == IntPtr.Zero || rawHandle == Kernel32Api.INVALID_HANDLE_VALUE)
            {
                int win32 = Marshal.GetLastWin32Error();
                isTransientIoError = (win32 == 5 || win32 == 32 || win32 == 33);
                error = win32 == 2
                    ? "Arquivo nao encontrado."
                    : "Falha ao abrir arquivo de configuracao (Win32=" + win32 + ").";
                return false;
            }

            SafeFileHandle safeHandle = null;
            try
            {
                Kernel32Api.BY_HANDLE_FILE_INFORMATION info;
                if (!Kernel32Api.GetFileInformationByHandle(rawHandle, out info))
                {
                    error = "Falha ao obter metadados do arquivo.";
                    return false;
                }

                if ((info.FileAttributes & Kernel32Api.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
                {
                    error = "Arquivo e um ReparsePoint/symlink e foi rejeitado.";
                    return false;
                }

                if ((info.FileAttributes & Kernel32Api.FILE_ATTRIBUTE_DIRECTORY) != 0)
                {
                    error = "Caminho aponta para diretorio em vez de arquivo.";
                    return false;
                }

                if (info.VolumeSerialNumber != dirVol)
                {
                    error = "Arquivo reside em volume diferente do diretorio autorizado.";
                    return false;
                }

                ulong fileSize = ((ulong)info.FileSizeHigh << 32) | info.FileSizeLow;
                if (fileSize == 0)
                {
                    error = "Arquivo vazio (0 bytes).";
                    return false;
                }

                if (fileSize > (ulong)MaxConfigFileBytes)
                {
                    error = string.Format("Arquivo excede limite maximo de {0} bytes.", MaxConfigFileBytes);
                    return false;
                }

                string fileKernel = Kernel32Api.GetFinalPathFromHandle(rawHandle);
                if (string.IsNullOrEmpty(fileKernel) ||
                    fileKernel.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                {
                    error = "Arquivo resolveu para caminho de rede/invalido.";
                    return false;
                }

                string prefix = dirKernel.EndsWith("\\", StringComparison.Ordinal) ? dirKernel : (dirKernel + "\\");
                if (!fileKernel.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    error = "Arquivo aponta para fora do diretorio autorizado.";
                    return false;
                }

                // Transfere ownership do handle ja validado para SafeFileHandle/FileStream
                safeHandle = new SafeFileHandle(rawHandle, true);
                rawHandle = IntPtr.Zero;

                using (FileStream fs = new FileStream(safeHandle, FileAccess.Read, 4096, false))
                {
                    if (fs.CanSeek)
                    {
                        long streamLen = fs.Length;
                        if (streamLen == 0)
                        {
                            error = "Arquivo vazio (0 bytes).";
                            return false;
                        }
                        if (streamLen > MaxConfigFileBytes)
                        {
                            error = string.Format("Arquivo excede limite maximo de {0} bytes.", MaxConfigFileBytes);
                            return false;
                        }
                    }

                    int initialCap = (int)Math.Min(fileSize, (ulong)65536);
                    using (MemoryStream ms = new MemoryStream(initialCap))
                    {
                        byte[] chunk = new byte[8192];
                        int totalRead = 0;
                        while (true)
                        {
                            int read = fs.Read(chunk, 0, chunk.Length);
                            if (read <= 0) break;

                            totalRead += read;
                            if (totalRead > MaxConfigFileBytes)
                            {
                                error = string.Format("Arquivo excede limite maximo de {0} bytes durante a leitura.", MaxConfigFileBytes);
                                return false;
                            }

                            ms.Write(chunk, 0, read);
                        }

                        if (totalRead == 0)
                        {
                            error = "Arquivo vazio.";
                            return false;
                        }

                        bytes = ms.ToArray();
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
            finally
            {
                if (safeHandle != null)
                {
                    safeHandle.Dispose();
                }
                else if (rawHandle != IntPtr.Zero && rawHandle != Kernel32Api.INVALID_HANDLE_VALUE)
                {
                    Kernel32Api.CloseHandle(rawHandle);
                }
            }
        }

        private static bool TryDeserializeAndValidateBytes(byte[] bytes, out AppConfig config, out int sourceSchemaVersion, out string error)
        {
            config = null;
            sourceSchemaVersion = 0;
            error = null;

            if (bytes == null || bytes.Length == 0)
            {
                error = "Conteudo JSON vazio.";
                return false;
            }

            if (bytes.Length > MaxConfigFileBytes)
            {
                error = "Conteudo JSON excede tamanho maximo permitido.";
                return false;
            }

            int start = (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) ? 3 : 0;
            int contentLen = bytes.Length - start;
            if (contentLen <= 0)
            {
                error = "Conteudo JSON vazio (somente BOM).";
                return false;
            }

            string text;
            try
            {
                // Rejeita UTF-8 invalido estritamente
                UTF8Encoding strictUtf8 = new UTF8Encoding(false, true);
                text = strictUtf8.GetString(bytes, start, contentLen);
            }
            catch (DecoderFallbackException)
            {
                error = "Codificacao UTF-8 invalida no JSON.";
                return false;
            }

            string trimmed = text.Trim();
            if (trimmed.Length == 0)
            {
                error = "Conteudo JSON vazio ou somente espacos.";
                return false;
            }

            if (trimmed[0] != '{' || trimmed[trimmed.Length - 1] != '}')
            {
                error = "Raiz do JSON deve ser um objeto '{}'.";
                return false;
            }

            XmlDictionaryReaderQuotas quotas = CreateStrictJsonQuotas();

            // AUD3-DESER-01: Inspeciona propriedades DECODIFICADAS pelo JsonReader (bloqueando __type
            // literal, variacoes de caixa e escapes Unicode como "\u005f\u005ftype") antes de desserializar.
            string inspectErr;
            if (ContainsForbiddenTypeProperty(bytes, start, contentLen, quotas, out inspectErr))
            {
                error = inspectErr;
                return false;
            }

            try
            {
                DataContractJsonSerializerSettings serSettings = CreateStrictSerializerSettings();

                // AUD3-CLEAN-01: Passa exatamente a fatia sem BOM ja validada como UTF-8 estrito
                using (MemoryStream ms = new MemoryStream(bytes, start, contentLen, false))
                using (XmlDictionaryReader reader = JsonReaderWriterFactory.CreateJsonReader(ms, quotas))
                {
                    DataContractJsonSerializer ser = new DataContractJsonSerializer(typeof(AppConfig), serSettings);
                    AppConfig raw = ser.ReadObject(reader) as AppConfig;
                    if (raw == null)
                    {
                        error = "Objeto AppConfig desserializado como nulo.";
                        return false;
                    }

                    // Garante que nao ha lixo sintatico apos o objeto JSON
                    if (reader.Read())
                    {
                        error = "Conteudo inesperado apos o fim do objeto JSON.";
                        return false;
                    }

                    sourceSchemaVersion = raw.SchemaVersion;
                    return TrySanitizeConfig(raw, out config, out error);
                }
            }
            catch (Exception ex)
            {
                error = "JSON malformado ou incompativel: " + ex.Message;
                return false;
            }
        }

        private static bool ContainsForbiddenTypeProperty(
            byte[] bytes,
            int offset,
            int count,
            XmlDictionaryReaderQuotas quotas,
            out string error)
        {
            error = null;
            try
            {
                using (MemoryStream ms = new MemoryStream(bytes, offset, count, false))
                using (XmlDictionaryReader reader = JsonReaderWriterFactory.CreateJsonReader(ms, quotas))
                {
                    while (reader.Read())
                    {
                        if (reader.NodeType == XmlNodeType.Element)
                        {
                            if (string.Equals(reader.LocalName, "__type", StringComparison.OrdinalIgnoreCase))
                            {
                                error = "Propriedade perigosa '__type' detectada e bloqueada no JSON.";
                                return true;
                            }

                            if (reader.HasAttributes)
                            {
                                while (reader.MoveToNextAttribute())
                                {
                                    // Caso 1: "__type" literal vira atributo __type no elemento pai
                                    if (string.Equals(reader.LocalName, "__type", StringComparison.OrdinalIgnoreCase))
                                    {
                                        error = "Propriedade perigosa '__type' detectada e bloqueada no JSON.";
                                        return true;
                                    }

                                    // Caso 2: "\u005f\u005ftype" (escape Unicode) ou chave nao-XML vira <a:item item="__type">
                                    if (string.Equals(reader.LocalName, "item", StringComparison.Ordinal) &&
                                        string.Equals(reader.Value, "__type", StringComparison.OrdinalIgnoreCase))
                                    {
                                        error = "Propriedade perigosa '__type' (codificada/escaped) detectada e bloqueada no JSON.";
                                        return true;
                                    }
                                }
                                reader.MoveToElement();
                            }
                        }
                    }
                }
                return false;
            }
            catch (Exception ex)
            {
                error = "JSON malformado durante inspecao de seguranca: " + ex.Message;
                return true;
            }
        }

        private static XmlDictionaryReaderQuotas CreateStrictJsonQuotas()
        {
            XmlDictionaryReaderQuotas quotas = new XmlDictionaryReaderQuotas();
            quotas.MaxDepth = 32;
            quotas.MaxStringContentLength = 65536;
            quotas.MaxArrayLength = 1024;
            quotas.MaxBytesPerRead = 65536;
            quotas.MaxNameTableCharCount = 16384;
            return quotas;
        }

        private static DataContractJsonSerializerSettings CreateStrictSerializerSettings()
        {
            DataContractJsonSerializerSettings serSettings = new DataContractJsonSerializerSettings();
            serSettings.MaxItemsInObjectGraph = 4096;
            serSettings.EmitTypeInformation = EmitTypeInformation.Never;
            return serSettings;
        }

        private static bool TrySanitizeConfig(AppConfig input, out AppConfig sanitized, out string error)
        {
            sanitized = null;
            error = null;

            if (input == null)
            {
                error = "Configuracao nula.";
                return false;
            }

            if (input.SchemaVersion < 0 || input.SchemaVersion > AppConfig.CurrentSchemaVersion)
            {
                error = string.Format(
                    "Versao de esquema incompativel ({0}; suportado: 0..{1}).",
                    input.SchemaVersion,
                    AppConfig.CurrentSchemaVersion);
                return false;
            }

            AppConfig copy = new AppConfig();
            copy.SchemaVersion = AppConfig.CurrentSchemaVersion;
            copy.LoadedRevision = input.LoadedRevision;
            copy.LoadedDiskFingerprint = input.LoadedDiskFingerprint;
            copy.SyncState = input.SyncState;

            copy.CleanWorkingSets = input.CleanWorkingSets;
            copy.CleanFileCache = input.CleanFileCache;
            copy.CleanStandbyList = input.CleanStandbyList;
            copy.CleanLowStandbyList = input.CleanLowStandbyList;
            copy.CleanModifiedPageList = input.CleanModifiedPageList;
            copy.CleanCombineMemory = input.CleanCombineMemory;
            copy.CleanRegistryCache = input.CleanRegistryCache;
            copy.AutoCleanRamEnabled = input.AutoCleanRamEnabled;
            copy.ProBalanceEnabled = input.ProBalanceEnabled;
            copy.HideSystemProcesses = input.HideSystemProcesses;
            copy.AutoApplyRulesEnabled = input.AutoApplyRulesEnabled;
            copy.GlobalHotkeysEnabled = input.GlobalHotkeysEnabled;

            // Valida limites numericos incluindo NaN e Infinity
            double ramThresh = input.AutoCleanRamThreshold;
            if (double.IsNaN(ramThresh) || double.IsInfinity(ramThresh) || ramThresh < 50.0 || ramThresh > 95.0)
            {
                ramThresh = 80.0;
            }
            copy.AutoCleanRamThreshold = ramThresh;

            double cpuThresh = input.ProBalanceThreshold;
            if (double.IsNaN(cpuThresh) || double.IsInfinity(cpuThresh) || cpuThresh < 10.0 || cpuThresh > 60.0)
            {
                cpuThresh = 22.0;
            }
            copy.ProBalanceThreshold = cpuThresh;

            copy.ProcessRules = new List<ProcessRule>();
            if (input.ProcessRules != null)
            {
                HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < input.ProcessRules.Count && copy.ProcessRules.Count < MaxProcessRules; i++)
                {
                    ProcessRule r = input.ProcessRules[i];
                    if (r == null) continue;
                    if (!IsSafeProcessName(r.ProcessName)) continue;

                    string normName = NormalizeProcessName(r.ProcessName);
                    if (string.IsNullOrEmpty(normName)) continue;
                    if (ProcessCatalog.IsProtectedSystemProcess(normName, 9999)) continue;
                    if (!seen.Add(normName)) continue;

                    ProcessRule cleanRule = r.Clone();
                    cleanRule.ProcessName = normName;

                    // CpuCapPercent valido: 0 (desativado) ou 1..99
                    if (cleanRule.CpuCapPercent < 0 || cleanRule.CpuCapPercent >= 100)
                    {
                        cleanRule.CpuCapPercent = 0;
                    }

                    copy.ProcessRules.Add(cleanRule);
                }
            }

            sanitized = copy;
            return true;
        }

        private static byte[] SerializeConfigToUtf8(AppConfig config)
        {
            using (MemoryStream ms = new MemoryStream())
            {
                using (XmlDictionaryWriter writer = JsonReaderWriterFactory.CreateJsonWriter(ms, Encoding.UTF8, true, true, "  "))
                {
                    DataContractJsonSerializer ser = new DataContractJsonSerializer(typeof(AppConfig), CreateStrictSerializerSettings());
                    ser.WriteObject(writer, config);
                    writer.Flush();
                }
                return ms.ToArray();
            }
        }

        /// <summary>
        /// AUD3-SEC-01: Valida toda a cadeia de diretorios ancestrais existentes da raiz ate targetDir,
        /// rejeitando qualquer ReparsePoint/junction/symlink ou salto de volume/caminho fisico.
        /// </summary>
        private static bool ValidateExistingDirectoryChain(string targetDir, out string reason)
        {
            reason = null;
            List<string> chain = BuildDirectoryChain(targetDir);
            if (chain.Count == 0)
            {
                reason = "Cadeia de diretorios invalida.";
                return false;
            }

            uint expectedVolume = 0;
            string parentKernel = null;

            for (int i = 0; i < chain.Count; i++)
            {
                string current = chain[i];
                if (!Directory.Exists(current))
                {
                    // Para ao encontrar o primeiro segmento ainda inexistente (ancestrais acima ja foram validados).
                    // Se existir arquivo/reparse com o mesmo nome, tambem rejeita.
                    if (File.Exists(current))
                    {
                        reason = "Componente do caminho ja existe como arquivo: " + current;
                        return false;
                    }
                    break;
                }

                string curKernel;
                uint curVol;
                string curErr;
                if (!TryInspectDirectoryOnly(current, out curKernel, out curVol, out curErr))
                {
                    reason = curErr + " (" + current + ")";
                    return false;
                }

                if (i == 0)
                {
                    expectedVolume = curVol;
                }
                else
                {
                    if (curVol != expectedVolume)
                    {
                        reason = "Componente redireciona para volume diferente (mount point/reparse): " + current;
                        return false;
                    }

                    string expectedPrefix = parentKernel.EndsWith("\\", StringComparison.Ordinal)
                        ? parentKernel
                        : (parentKernel + "\\");
                    if (!curKernel.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        reason = "Caminho fisico final divergiu do diretorio pai autorizado: " + current;
                        return false;
                    }
                }

                parentKernel = curKernel;
            }

            return true;
        }

        /// <summary>
        /// AUD3-SEC-01 + AUD3-TOCTOU-01 + AUD3.2-SEC-01: Valida toda a cadeia de ancestrais mantendo
        /// os handles de TODOS os ancestrais abertos/fixados (sem FILE_SHARE_DELETE) durante toda a
        /// travessia e criacao de segmentos faltantes, fechando os handles ancestrais somente no finally
        /// apos hLeaf estar aberto, fixado e validado (zero janela de troca de ancestral e zero handle leaks).
        /// </summary>
        private static bool TryValidateAndPinDirectory(
            string targetDir,
            bool createIfMissing,
            out SafeFileHandle pinnedHandle,
            out string finalKernelPath,
            out uint volumeSerial,
            out string reason)
        {
            pinnedHandle = null;
            finalKernelPath = null;
            volumeSerial = 0;
            reason = null;

            List<string> chain = BuildDirectoryChain(targetDir);
            if (chain.Count == 0)
            {
                reason = "Cadeia de diretorios invalida.";
                return false;
            }

            List<SafeFileHandle> ancestorHandles = new List<SafeFileHandle>();
            SafeFileHandle leafCandidate = null;
            uint expectedVolume = 0;
            string parentKernel = null;

            try
            {
                for (int i = 0; i < chain.Count; i++)
                {
                    string current = chain[i];
                    bool isLeaf = (i == chain.Count - 1);
                    bool segmentMissing = !Directory.Exists(current);

                    if (segmentMissing)
                    {
                        if (!createIfMissing)
                        {
                            reason = "Diretorio nao encontrado: " + current;
                            return false;
                        }

                        if (File.Exists(current))
                        {
                            reason = "Componente do caminho ja existe como arquivo: " + current;
                            return false;
                        }

                        // Cria SOMENTE este segmento enquanto TODOS os ancestrais 0..i-1 permanecem
                        // abertos e fixados em ancestorHandles (impedindo rename/troca por junction).
                        try
                        {
                            Directory.CreateDirectory(current);
                        }
                        catch (Exception ex)
                        {
                            reason = "Falha ao criar diretorio '" + current + "': " + ex.Message;
                            return false;
                        }
                    }

                    bool isRoot = (i == 0);
                    // Diretorio final e qualquer ancestral criado/pai imediato exigem FILE_LIST_DIRECTORY
                    // sem FILE_SHARE_DELETE para impedir rename/delete/substituicao por junction no NTFS.
                    bool nextWillBeCreated = !isLeaf && createIfMissing && !Directory.Exists(chain[i + 1]);
                    bool strictPin = isLeaf || nextWillBeCreated || segmentMissing;

                    SafeFileHandle openedHandle;
                    string openErr;
                    if (!TryOpenDirectoryHandleForTraversal(current, isRoot, strictPin, out openedHandle, out openErr))
                    {
                        reason = openErr + " (" + current + ")";
                        return false;
                    }

                    if (isLeaf)
                    {
                        leafCandidate = openedHandle;
                    }
                    else
                    {
                        ancestorHandles.Add(openedHandle);
                    }

                    string curKernel;
                    uint curVol;
                    string curErr;
                    if (!TryValidateOpenedDirectoryHandle(openedHandle.DangerousGetHandle(), out curKernel, out curVol, out curErr))
                    {
                        reason = curErr + " (" + current + ")";
                        return false;
                    }

                    if (isRoot)
                    {
                        expectedVolume = curVol;
                    }
                    else
                    {
                        if (curVol != expectedVolume)
                        {
                            reason = isLeaf
                                ? "Diretorio final reside em volume diferente do pai autorizado."
                                : "Ancestral redireciona para volume diferente: " + current;
                            return false;
                        }

                        string expectedPrefix = parentKernel.EndsWith("\\", StringComparison.Ordinal)
                            ? parentKernel
                            : (parentKernel + "\\");
                        if (!curKernel.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            reason = isLeaf
                                ? "Caminho fisico final do diretorio divergiu do pai autorizado."
                                : "Caminho fisico final de ancestral divergiu do pai autorizado: " + current;
                            return false;
                        }
                    }

                    if (isLeaf)
                    {
                        // Transfere ownership de leafCandidate somente apos todas as validacoes passarem
                        pinnedHandle = leafCandidate;
                        leafCandidate = null;
                        finalKernelPath = curKernel;
                        volumeSerial = curVol;
                        return true;
                    }

                    parentKernel = curKernel;
                }

                reason = "Falha inesperada ao validar cadeia de diretorios.";
                return false;
            }
            catch (Exception ex)
            {
                reason = "Excecao durante validacao/fixacao da cadeia de diretorios: " + ex.Message;
                return false;
            }
            finally
            {
                if (leafCandidate != null)
                {
                    leafCandidate.Dispose();
                }

                // Fecha todos os handles ancestrais em ordem inversa; se houve sucesso, pinnedHandle
                // (hLeaf) ja esta aberto sem FILE_SHARE_DELETE, mantendo toda a cadeia protegida no NTFS.
                for (int i = ancestorHandles.Count - 1; i >= 0; i--)
                {
                    if (ancestorHandles[i] != null)
                    {
                        ancestorHandles[i].Dispose();
                    }
                }
            }
        }

        private static bool TryOpenDirectoryHandleForTraversal(
            string dirPath,
            bool isVolumeRoot,
            bool strictPin,
            out SafeFileHandle handle,
            out string reason)
        {
            handle = null;
            reason = null;

            uint flags = Kernel32Api.FILE_FLAG_BACKUP_SEMANTICS | Kernel32Api.FILE_FLAG_OPEN_REPARSE_POINT;

            if (isVolumeRoot)
            {
                IntPtr hRoot = Kernel32Api.CreateFileW(
                    dirPath,
                    Kernel32Api.FILE_READ_ATTRIBUTES,
                    Kernel32Api.FILE_SHARE_READ | Kernel32Api.FILE_SHARE_WRITE | Kernel32Api.FILE_SHARE_DELETE,
                    IntPtr.Zero,
                    Kernel32Api.OPEN_EXISTING,
                    flags,
                    IntPtr.Zero);

                if (hRoot == IntPtr.Zero || hRoot == Kernel32Api.INVALID_HANDLE_VALUE)
                {
                    reason = "Falha ao abrir raiz de volume (Win32=" + Marshal.GetLastWin32Error() + ").";
                    return false;
                }

                handle = new SafeFileHandle(hRoot, true);
                return true;
            }

            // Tenta fixacao completa (FILE_LIST_DIRECTORY | FILE_READ_ATTRIBUTES, sem FILE_SHARE_DELETE)
            IntPtr hPinned = Kernel32Api.CreateFileW(
                dirPath,
                Kernel32Api.FILE_LIST_DIRECTORY | Kernel32Api.FILE_READ_ATTRIBUTES,
                Kernel32Api.FILE_SHARE_READ | Kernel32Api.FILE_SHARE_WRITE,
                IntPtr.Zero,
                Kernel32Api.OPEN_EXISTING,
                flags,
                IntPtr.Zero);

            if (hPinned != IntPtr.Zero && hPinned != Kernel32Api.INVALID_HANDLE_VALUE)
            {
                handle = new SafeFileHandle(hPinned, true);
                return true;
            }

            int pinWin32 = Marshal.GetLastWin32Error();

            // Em ancestrais de sistema acima do ponto de criacao (ex.: ambientes com Bypass Traverse Checking
            // sem ListDirectory em C:\Users), permite abertura somente de atributos se nao for strictPin.
            if (!strictPin && pinWin32 == 5)
            {
                IntPtr hAttr = Kernel32Api.CreateFileW(
                    dirPath,
                    Kernel32Api.FILE_READ_ATTRIBUTES,
                    Kernel32Api.FILE_SHARE_READ | Kernel32Api.FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    Kernel32Api.OPEN_EXISTING,
                    flags,
                    IntPtr.Zero);

                if (hAttr != IntPtr.Zero && hAttr != Kernel32Api.INVALID_HANDLE_VALUE)
                {
                    handle = new SafeFileHandle(hAttr, true);
                    return true;
                }
            }

            reason = "Falha ao abrir/fixar diretorio (Win32=" + pinWin32 + ").";
            return false;
        }

        private static bool TryInspectDirectoryOnly(string dirPath, out string kernelPath, out uint volumeSerial, out string reason)
        {
            kernelPath = null;
            volumeSerial = 0;
            reason = null;

            IntPtr hDir = Kernel32Api.CreateFileW(
                dirPath,
                Kernel32Api.FILE_READ_ATTRIBUTES,
                Kernel32Api.FILE_SHARE_READ | Kernel32Api.FILE_SHARE_WRITE | Kernel32Api.FILE_SHARE_DELETE,
                IntPtr.Zero,
                Kernel32Api.OPEN_EXISTING,
                Kernel32Api.FILE_FLAG_BACKUP_SEMANTICS | Kernel32Api.FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero);

            if (hDir == IntPtr.Zero || hDir == Kernel32Api.INVALID_HANDLE_VALUE)
            {
                reason = "Falha ao abrir diretorio (Win32=" + Marshal.GetLastWin32Error() + ").";
                return false;
            }

            try
            {
                return TryValidateOpenedDirectoryHandle(hDir, out kernelPath, out volumeSerial, out reason);
            }
            finally
            {
                Kernel32Api.CloseHandle(hDir);
            }
        }

        private static bool TryValidateOpenedDirectoryHandle(IntPtr hDir, out string kernelPath, out uint volumeSerial, out string reason)
        {
            kernelPath = null;
            volumeSerial = 0;
            reason = null;

            Kernel32Api.BY_HANDLE_FILE_INFORMATION info;
            if (!Kernel32Api.GetFileInformationByHandle(hDir, out info))
            {
                reason = "Falha ao obter metadados do diretorio.";
                return false;
            }

            if ((info.FileAttributes & Kernel32Api.FILE_ATTRIBUTE_REPARSE_POINT) != 0)
            {
                reason = "Diretorio e um ReparsePoint/junction/symlink.";
                return false;
            }

            if ((info.FileAttributes & Kernel32Api.FILE_ATTRIBUTE_DIRECTORY) == 0)
            {
                reason = "Caminho nao e um diretorio.";
                return false;
            }

            string finalPath = Kernel32Api.GetFinalPathFromHandle(hDir);
            if (string.IsNullOrEmpty(finalPath) ||
                finalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            {
                reason = "Diretorio resolveu para caminho de rede/invalido.";
                return false;
            }

            kernelPath = finalPath;
            volumeSerial = info.VolumeSerialNumber;
            return true;
        }

        private static bool IsSafeFileInsideConfigDir(string filePath, string dirKernel, uint dirVol)
        {
            if (string.IsNullOrEmpty(dirKernel)) return false;

            IntPtr hFile = Kernel32Api.CreateFileW(
                filePath,
                Kernel32Api.FILE_READ_ATTRIBUTES,
                Kernel32Api.FILE_SHARE_READ | Kernel32Api.FILE_SHARE_WRITE | Kernel32Api.FILE_SHARE_DELETE,
                IntPtr.Zero,
                Kernel32Api.OPEN_EXISTING,
                Kernel32Api.FILE_FLAG_OPEN_REPARSE_POINT,
                IntPtr.Zero);

            if (hFile == IntPtr.Zero || hFile == Kernel32Api.INVALID_HANDLE_VALUE)
            {
                return false;
            }

            try
            {
                Kernel32Api.BY_HANDLE_FILE_INFORMATION info;
                if (!Kernel32Api.GetFileInformationByHandle(hFile, out info)) return false;

                if ((info.FileAttributes & Kernel32Api.FILE_ATTRIBUTE_REPARSE_POINT) != 0) return false;
                if ((info.FileAttributes & Kernel32Api.FILE_ATTRIBUTE_DIRECTORY) != 0) return false;
                if (info.VolumeSerialNumber != dirVol) return false;

                string fileKernel = Kernel32Api.GetFinalPathFromHandle(hFile);
                if (string.IsNullOrEmpty(fileKernel) ||
                    fileKernel.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                string prefix = dirKernel.EndsWith("\\", StringComparison.Ordinal) ? dirKernel : (dirKernel + "\\");
                return fileKernel.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                Kernel32Api.CloseHandle(hFile);
            }
        }

        /// <summary>
        /// AUD3-CONC-02: Canonicaliza o caminho fisico (incluindo nomes curtos 8.3 como RUNNER~1)
        /// usando o caminho final do kernel no ancestral existente mais profundo, garantindo que
        /// caminhos equivalentes curtos e longos compartilhem o mesmo PathSyncState e Mutex.
        /// </summary>
        private static string ResolveCanonicalSyncKey(string validatedDir)
        {
            List<string> chain = BuildDirectoryChain(validatedDir);
            if (chain.Count == 0) return validatedDir.ToUpperInvariant();

            for (int i = chain.Count - 1; i >= 0; i--)
            {
                string candidate = chain[i];
                if (!Directory.Exists(candidate)) continue;

                string kernelPath;
                uint vol;
                string err;
                if (TryInspectDirectoryOnly(candidate, out kernelPath, out vol, out err))
                {
                    string cleanBase = StripExtendedPrefix(kernelPath);
                    cleanBase = TrimTrailingSlash(cleanBase);

                    if (i == chain.Count - 1)
                    {
                        return cleanBase.ToUpperInvariant();
                    }

                    // Anexa segmentos ainda inexistentes apos o ancestral existente resolvido pelo kernel
                    string fullTail = validatedDir.Substring(candidate.Length).TrimStart('\\', '/');
                    string combined = string.IsNullOrEmpty(fullTail)
                        ? cleanBase
                        : Path.Combine(cleanBase, fullTail);
                    return TrimTrailingSlash(combined).ToUpperInvariant();
                }

                // Se encontrou ReparsePoint, nao segue o alvo para a chave de sincronizacao
                break;
            }

            return TrimTrailingSlash(validatedDir).ToUpperInvariant();
        }

        private static List<string> BuildDirectoryChain(string normalizedDir)
        {
            List<string> chain = new List<string>();
            if (string.IsNullOrEmpty(normalizedDir) || normalizedDir.Length < 3) return chain;

            string root = normalizedDir.Substring(0, 3); // ex.: C:\
            chain.Add(root);

            string rest = normalizedDir.Substring(3).Trim('\\', '/');
            if (rest.Length == 0) return chain;

            string[] parts = rest.Split(new char[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            string current = root;
            for (int i = 0; i < parts.Length; i++)
            {
                current = Path.Combine(current, parts[i]);
                chain.Add(current);
            }
            return chain;
        }

        private static string StripExtendedPrefix(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                return path.Substring(4);
            }
            return path;
        }

        private static string ComputeSha256Hex(byte[] data)
        {
            if (data == null) return "";
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(data);
                StringBuilder sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++)
                {
                    sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                }
                return sb.ToString();
            }
        }

        private delegate T SynchronizedCallback<T>(bool hasCrossProcessLock, string lockError);

        private T ExecuteSynchronized<T>(bool abortOnMutexFailure, SynchronizedCallback<T> action, out string syncError)
        {
            syncError = null;
            lock (_pathState.SyncRoot)
            {
                Mutex mutex = null;
                bool acquired = false;
                try
                {
                    string openErr;
                    mutex = TryOpenOrCreateCrossProcessMutex(_mutexName, out openErr);
                    if (mutex == null)
                    {
                        syncError = openErr ?? "Falha ao abrir ou criar Mutex entre processos para configuracao.";
                        ApiLogger.Log("CONFIG", "ConfigService.Sync()", syncError, false);
                        if (abortOnMutexFailure)
                        {
                            return default(T);
                        }
                        return action(false, syncError);
                    }

                    try
                    {
                        acquired = mutex.WaitOne(_mutexTimeoutMs);
                        if (!acquired)
                        {
                            syncError = "Timeout ao aguardar bloqueio exclusivo entre processos para configuracao.";
                            ApiLogger.Log("CONFIG", "ConfigService.Sync()", syncError, false);
                            if (abortOnMutexFailure)
                            {
                                return default(T);
                            }
                            return action(false, syncError);
                        }
                    }
                    catch (AbandonedMutexException)
                    {
                        // Mutex abandonado por processo encerrado abruptamente -> posse adquirida;
                        // a integridade do arquivo em disco sera validada na operacao seguinte.
                        acquired = true;
                        ApiLogger.Log("CONFIG", "ConfigService.Sync()", "Mutex abandonado adquirido; executando validacao de integridade.", false);
                    }

                    return action(true, null);
                }
                finally
                {
                    if (mutex != null)
                    {
                        if (acquired)
                        {
                            try { mutex.ReleaseMutex(); } catch { }
                        }
                        mutex.Dispose();
                    }
                }
            }
        }

        /// <summary>
        /// Inspeciona as permissoes efetivas (DACL binaria e Mandatory Integrity Label) aplicadas pelo kernel
        /// ao Mutex nomeado de sincronizacao (utilizado para diagnostico e testes de AUD3.2-CONC-02 / Etapa 3.7).
        /// </summary>
        public static bool TryInspectCrossProcessMutexSecurity(string mutexName, out string kernelSddl, out string error)
        {
            bool grantsUser;
            bool hasUnauthorized;
            bool labelBlocks;
            return TryInspectCrossProcessMutexSecurity(
                mutexName,
                out kernelSddl,
                out grantsUser,
                out hasUnauthorized,
                out labelBlocks,
                out error);
        }

        public static bool TryInspectCrossProcessMutexSecurity(
            string mutexName,
            out string kernelSddl,
            out bool grantsExpectedUser,
            out bool hasUnauthorizedAccess,
            out bool labelBlocksMedium,
            out string error)
        {
            kernelSddl = null;
            grantsExpectedUser = false;
            hasUnauthorizedAccess = false;
            labelBlocksMedium = true;
            error = null;

            SecurityIdentifier currentUserSid = null;
            using (WindowsIdentity current = WindowsIdentity.GetCurrent())
            {
                if (current != null) currentUserSid = current.User;
            }
            if (currentUserSid == null)
            {
                error = "Nao foi possivel identificar o SID do usuario atual.";
                return false;
            }

            using (Mutex m = TryOpenOrCreateCrossProcessMutex(mutexName, out error))
            {
                if (m == null) return false;
                byte[] sdBinary;
                int win32Err;
                if (!Kernel32Api.TryGetKernelObjectSecurityInfo(m.SafeWaitHandle.DangerousGetHandle(), out sdBinary, out kernelSddl, out win32Err))
                {
                    error = "Falha ao ler descritor de seguranca do Mutex no kernel (Win32=" + win32Err + ").";
                    return false;
                }

                string evalDiag;
                bool ok = Kernel32Api.EvaluateMutexSecurityDescriptor(
                    sdBinary,
                    kernelSddl,
                    currentUserSid,
                    out grantsExpectedUser,
                    out hasUnauthorizedAccess,
                    out labelBlocksMedium,
                    out evalDiag);
                if (!ok)
                {
                    error = evalDiag ?? "Descritor de seguranca do Mutex nao atende aos requisitos.";
                }
                return ok;
            }
        }

        private static Mutex TryOpenOrCreateCrossProcessMutex(string mutexName, out string error)
        {
            error = null;

            // 1. Tenta primeiro abrir Mutex ja existente com privilegio minimo (Synchronize | Modify),
            // evitando solicitar MUTEX_ALL_ACCESS em segundas aberturas e prevenindo UnauthorizedAccessException
            // desnecessarias entre instancias ou niveis de integridade (AUD3.2-CONC-02).
            try
            {
                return Mutex.OpenExisting(mutexName, MutexRights.Synchronize | MutexRights.Modify);
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                // Mutex ainda nao existe -> segue para criacao controlada abaixo
            }
            catch (UnauthorizedAccessException uaEx)
            {
                // Fail-closed: nunca continuar sem bloqueio quando o Mutex existente nao puder ser aberto
                error = "Sem permissao para abrir bloqueio exclusivo entre processos (Mutex): " + uaEx.Message;
                return null;
            }
            catch (Exception openEx)
            {
                error = "Falha ao abrir bloqueio exclusivo entre processos (Mutex): " + openEx.Message;
                return null;
            }

            // 2. AUD3.4-LOW-01: Cria atomicamente o Mutex via CreateMutexW + SECURITY_ATTRIBUTES com
            // DACL exclusiva ao SID do usuario atual (FullControl) e Mandatory Integrity Label Medium
            // (S:(ML;;NW;;;ME)) em Medium/High (ou LW em sandbox Low Integrity), eliminando a janela
            // entre criacao do objeto e aplicacao do label.
            SecurityIdentifier currentUserSid = null;
            try
            {
                using (WindowsIdentity current = WindowsIdentity.GetCurrent())
                {
                    if (current != null) currentUserSid = current.User;
                }
            }
            catch
            {
                currentUserSid = null;
            }

            if (currentUserSid == null)
            {
                error = "Nao foi possivel identificar o SID do usuario atual para criar Mutex seguro.";
                return null;
            }

            SafeWaitHandle atomicHandle = null;
            Mutex wrappedMutex = null;
            try
            {
                bool createdNew;
                int createErr;
                if (!Kernel32Api.TryCreateCrossProcessMutexAtomic(
                    mutexName,
                    currentUserSid.Value,
                    out atomicHandle,
                    out createdNew,
                    out createErr))
                {
                    // Corrida entre OpenExisting e CreateMutexW: outro processo criou o Mutex no intervalo ->
                    // tenta abrir com Synchronize | Modify; se falhar, retorna null (fail-closed).
                    if (createErr == 5)
                    {
                        try
                        {
                            return Mutex.OpenExisting(mutexName, MutexRights.Synchronize | MutexRights.Modify);
                        }
                        catch (Exception retryEx)
                        {
                            error = "Sem permissao para adquirir bloqueio exclusivo entre processos (Mutex): " + retryEx.Message;
                            return null;
                        }
                    }

                    // AUD3.4-LOW-02: Nunca faz fallback silencioso para Mutex sem Mandatory Integrity Label Medium.
                    error = "Falha ao criar Mutex atomico com DACL do usuario e Mandatory Integrity Label (Win32=" + createErr + ").";
                    ApiLogger.Log("CONFIG", "ConfigService.Mutex()", error, false);
                    return null;
                }

                if (createdNew)
                {
                    // AUD3.4-LOW-02 / Etapa 3.7: Verifica diretamente no kernel a DACL BINARIA (via
                    // SecurityIdentifier.Equals(), imune a aliases SDDL como LA/LG/SY/LS/NS) e a
                    // Mandatory Integrity Label efetivas. Se falhar, descarta e retorna null (fail-closed).
                    byte[] sdBinary;
                    string actualSddl;
                    int sddlErr;
                    if (!Kernel32Api.TryGetKernelObjectSecurityInfo(
                        atomicHandle.DangerousGetHandle(),
                        out sdBinary,
                        out actualSddl,
                        out sddlErr))
                    {
                        error = "Nao foi possivel confirmar DACL/Integrity Label do Mutex recem-criado no kernel (Win32=" + sddlErr + ").";
                        ApiLogger.Log("CONFIG", "ConfigService.Mutex()", error, false);
                        return null;
                    }

                    bool grantsUser;
                    bool hasUnauthorizedAccess;
                    bool labelBlocksMedium;
                    string evalDiag;
                    if (!Kernel32Api.EvaluateMutexSecurityDescriptor(
                        sdBinary,
                        actualSddl,
                        currentUserSid,
                        out grantsUser,
                        out hasUnauthorizedAccess,
                        out labelBlocksMedium,
                        out evalDiag))
                    {
                        error = "Seguranca efetiva do Mutex no kernel incompativel com sincronizacao segura (" + (evalDiag ?? "") + "; SDDL=" + actualSddl + ").";
                        ApiLogger.Log("CONFIG", "ConfigService.Mutex()", error, false);
                        return null;
                    }
                }

                wrappedMutex = new Mutex(false);
                SafeWaitHandle placeholder = wrappedMutex.SafeWaitHandle;
                wrappedMutex.SafeWaitHandle = atomicHandle;
                atomicHandle = null; // ownership transferido para wrappedMutex
                if (placeholder != null)
                {
                    placeholder.Dispose();
                }

                Mutex result = wrappedMutex;
                wrappedMutex = null;
                return result;
            }
            catch (Exception ex)
            {
                error = "Falha ao criar bloqueio exclusivo entre processos (Mutex): " + ex.Message;
                ApiLogger.Log("CONFIG", "ConfigService.Mutex()", error, false);
                return null;
            }
            finally
            {
                if (atomicHandle != null)
                {
                    atomicHandle.Dispose();
                }
                if (wrappedMutex != null)
                {
                    wrappedMutex.Dispose();
                }
            }
        }

        private static PathSyncState GetOrCreatePathState(string canonicalSyncKey)
        {
            lock (GlobalLocksSync)
            {
                PathSyncState state;
                if (!PathStates.TryGetValue(canonicalSyncKey, out state))
                {
                    state = new PathSyncState();
                    PathStates[canonicalSyncKey] = state;
                }
                return state;
            }
        }

        private static string BuildMutexName(string canonicalSyncKey)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(canonicalSyncKey.ToUpperInvariant()));
                StringBuilder sb = new StringBuilder("Local\\SystemReduct_Config_");
                for (int i = 0; i < 16; i++)
                {
                    sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                }
                return sb.ToString();
            }
        }

        private static bool IsAsciiLetter(char ch)
        {
            return (ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z');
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

        private static string TrimTrailingSlash(string path)
        {
            if (string.IsNullOrEmpty(path)) return path;
            if (path.Length == 3 && path[1] == ':' && (path[2] == '\\' || path[2] == '/'))
            {
                return path;
            }
            return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        private class PathSyncState
        {
            public readonly object SyncRoot = new object();
            public long Revision = 1;
        }

        private class DefaultConfigFileOperations : IConfigFileOperations
        {
            public void WriteAllBytesWithFlush(string path, byte[] data)
            {
                using (FileStream fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.None))
                {
                    fs.Write(data, 0, data.Length);
                    fs.Flush(true);
                }
            }

            public void ReplaceFile(string sourceTempPath, string destinationPath, string backupPath)
            {
                File.Replace(sourceTempPath, destinationPath, backupPath, true);
            }

            public void MoveFile(string sourcePath, string destinationPath)
            {
                File.Move(sourcePath, destinationPath);
            }

            public void CopyFile(string sourcePath, string destinationPath, bool overwrite)
            {
                File.Copy(sourcePath, destinationPath, overwrite);
            }

            public void DeleteFileIfExists(string path)
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
        }
    }
}
