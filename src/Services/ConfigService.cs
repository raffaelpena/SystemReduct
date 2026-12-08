using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml;

namespace SystemReduct.Services
{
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
            Enabled = true;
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

        public AppConfig()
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
    }

    /// <summary>
    /// Persiste todas as configuracoes e regras permanentes por processo em JSON formatado
    /// (%AppData%\SystemReduct\config.json) usando DataContractJsonSerializer nativo do .NET 4.8.
    /// </summary>
    public class ConfigService
    {
        private readonly object _sync = new object();
        private readonly string _configDir;
        private readonly string _configPath;

        public string ConfigDirectory { get { return _configDir; } }
        public string ConfigPath { get { return _configPath; } }

        public ConfigService()
            : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SystemReduct"))
        {
        }

        public ConfigService(string directory)
        {
            _configDir = directory;
            _configPath = Path.Combine(_configDir, "config.json");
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

        public AppConfig Load()
        {
            lock (_sync)
            {
                try
                {
                    if (!File.Exists(_configPath))
                    {
                        AppConfig defaults = new AppConfig();
                        SaveInternal(defaults);
                        ApiLogger.Log("CONFIG", "ConfigService.Load()", "Arquivo padrao criado em " + _configPath, true);
                        return defaults;
                    }

                    byte[] bytes = File.ReadAllBytes(_configPath);
                    using (MemoryStream ms = new MemoryStream(bytes))
                    {
                        DataContractJsonSerializer ser = new DataContractJsonSerializer(typeof(AppConfig));
                        AppConfig cfg = ser.ReadObject(ms) as AppConfig;
                        if (cfg == null) cfg = new AppConfig();
                        if (cfg.ProcessRules == null) cfg.ProcessRules = new List<ProcessRule>();

                        // Garante limites validos
                        if (cfg.AutoCleanRamThreshold < 50 || cfg.AutoCleanRamThreshold > 95) cfg.AutoCleanRamThreshold = 80;
                        if (cfg.ProBalanceThreshold < 10 || cfg.ProBalanceThreshold > 60) cfg.ProBalanceThreshold = 22;

                        ApiLogger.Log("CONFIG", "ConfigService.Load()", string.Format("OK ({0} regra(s) carregadas)", cfg.ProcessRules.Count), true);
                        return cfg;
                    }
                }
                catch (Exception ex)
                {
                    ApiLogger.Log("CONFIG", "ConfigService.Load()", "Erro ao ler JSON (usando padrao): " + ex.Message, false);
                    return new AppConfig();
                }
            }
        }

        public bool Save(AppConfig config)
        {
            lock (_sync)
            {
                return SaveInternal(config);
            }
        }

        private bool SaveInternal(AppConfig config)
        {
            try
            {
                if (!Directory.Exists(_configDir))
                {
                    Directory.CreateDirectory(_configDir);
                }

                string tempPath = _configPath + ".tmp";
                using (MemoryStream ms = new MemoryStream())
                {
                    using (XmlDictionaryWriter writer = JsonReaderWriterFactory.CreateJsonWriter(ms, Encoding.UTF8, true, true, "  "))
                    {
                        DataContractJsonSerializer ser = new DataContractJsonSerializer(typeof(AppConfig));
                        ser.WriteObject(writer, config);
                        writer.Flush();
                    }

                    File.WriteAllBytes(tempPath, ms.ToArray());
                }

                if (File.Exists(_configPath))
                {
                    File.Delete(_configPath);
                }
                File.Move(tempPath, _configPath);
                return true;
            }
            catch (Exception ex)
            {
                ApiLogger.Log("CONFIG", "ConfigService.Save()", "Erro ao salvar JSON: " + ex.Message, false);
                return false;
            }
        }
    }
}
