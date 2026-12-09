using System;
using System.IO;
using SystemReduct.Services;

namespace SystemReduct.Tests
{
    public static class ConfigServiceTests
    {
        private const string Suite = "ConfigServiceTests";

        public static void Register(TestRegistry reg)
        {
            // Testes de comportamento atual valido
            reg.AddBehavior(Suite, "Load_CreatesDefaultFile_WhenMissing", Load_CreatesDefaultFile_WhenMissing);
            reg.AddBehavior(Suite, "SaveAndLoad_RoundTrip_PreservesSettingsAndRules", SaveAndLoad_RoundTrip_PreservesSettingsAndRules);
            reg.AddBehavior(Suite, "Load_LegacyJsonWithoutGlobalHotkeys_DefaultsToTrue", Load_LegacyJsonWithoutGlobalHotkeys_DefaultsToTrue);
            reg.AddBehavior(Suite, "Load_OutOfRangeThresholds_ResetsToDefaults", Load_OutOfRangeThresholds_ResetsToDefaults);
            reg.AddBehavior(Suite, "NormalizeProcessName_TrimsSpacesAndExeSuffix", NormalizeProcessName_TrimsSpacesAndExeSuffix);

            // Testes de caracterizacao de defeitos conhecidos (NAO mascaram defeitos — serao invertidos na Etapa 3)
            reg.AddCharacterization(Suite, "AUD_CFG_01_ProcessRuleMissingEnabled_CurrentlyDeserializesFalse", AUD_CFG_01_ProcessRuleMissingEnabled_CurrentlyDeserializesFalse);
            reg.AddCharacterization(Suite, "AUD_CFG_01_CorruptJson_CurrentlyDoesNotCreateBackup", AUD_CFG_01_CorruptJson_CurrentlyDoesNotCreateBackup);

            // Regressoes futuras planejadas para a Etapa 3
            reg.AddPendingRegression(Suite, "AUD_CFG_01_AtomicFileReplaceCreatesBackupAndSanitizesRules", "Pendente Etapa 3 (fix/config-persistence)");
        }

        private static string CreateIsolatedTempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "SystemReduct_Test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void CleanupDir(string dir)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch
            {
            }
        }

        private static void Load_CreatesDefaultFile_WhenMissing()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svc = new ConfigService(dir);
                AppConfig cfg = svc.Load();

                Assert.True(File.Exists(svc.ConfigPath), "config.json deveria ser criado no diretorio isolado.");
                Assert.True(cfg.CleanWorkingSets, "CleanWorkingSets padrao deveria ser true.");
                Assert.Equal(80.0, cfg.AutoCleanRamThreshold, "AutoCleanRamThreshold padrao deveria ser 80.");
                Assert.Equal(22.0, cfg.ProBalanceThreshold, "ProBalanceThreshold padrao deveria ser 22.");
                Assert.True(cfg.GlobalHotkeysEnabled, "GlobalHotkeysEnabled padrao deveria ser true.");
                Assert.NotNull(cfg.ProcessRules, "ProcessRules nao deve ser null.");
                Assert.Equal(0, cfg.ProcessRules.Count, "Lista inicial de regras deve estar vazia.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void SaveAndLoad_RoundTrip_PreservesSettingsAndRules()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svc = new ConfigService(dir);
                AppConfig cfg = new AppConfig();
                cfg.ProBalanceEnabled = true;
                cfg.ProBalanceThreshold = 34;
                cfg.AutoCleanRamEnabled = true;
                cfg.AutoCleanRamThreshold = 85;
                cfg.GlobalHotkeysEnabled = false;

                ProcessRule r = new ProcessRule();
                r.ProcessName = "notepad";
                r.Enabled = true;
                r.EcoQoS = true;
                r.CpuCapPercent = 30;
                r.LowIoPriority = true;
                r.HalfCoresAffinity = true;
                r.AutoTrimRam = true;
                cfg.ProcessRules.Add(r);

                Assert.True(svc.Save(cfg), "Save deveria retornar true.");

                AppConfig loaded = svc.Load();
                Assert.True(loaded.ProBalanceEnabled, "ProBalanceEnabled nao preservado.");
                Assert.Equal(34.0, loaded.ProBalanceThreshold, "ProBalanceThreshold nao preservado.");
                Assert.True(loaded.AutoCleanRamEnabled, "AutoCleanRamEnabled nao preservado.");
                Assert.Equal(85.0, loaded.AutoCleanRamThreshold, "AutoCleanRamThreshold nao preservado.");
                Assert.False(loaded.GlobalHotkeysEnabled, "GlobalHotkeysEnabled=false nao preservado.");
                Assert.Equal(1, loaded.ProcessRules.Count, "Quantidade de regras nao preservada.");

                ProcessRule lr = loaded.ProcessRules[0];
                Assert.Equal("notepad", lr.ProcessName, "ProcessName divergente.");
                Assert.True(lr.Enabled, "Enabled divergente.");
                Assert.True(lr.EcoQoS, "EcoQoS divergente.");
                Assert.Equal(30, lr.CpuCapPercent, "CpuCapPercent divergente.");
                Assert.True(lr.LowIoPriority, "LowIoPriority divergente.");
                Assert.True(lr.HalfCoresAffinity, "HalfCoresAffinity divergente.");
                Assert.True(lr.AutoTrimRam, "AutoTrimRam divergente.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void Load_LegacyJsonWithoutGlobalHotkeys_DefaultsToTrue()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svc = new ConfigService(dir);
                string legacyJson = "{\"ProBalanceEnabled\":true,\"ProBalanceThreshold\":28,\"AutoCleanRamThreshold\":80,\"ProcessRules\":[]}";
                File.WriteAllText(svc.ConfigPath, legacyJson);

                AppConfig loaded = svc.Load();
                Assert.True(loaded.GlobalHotkeysEnabled, "OnDeserializing em AppConfig deve preservar GlobalHotkeysEnabled=true em JSON antigo.");
                Assert.True(loaded.ProBalanceEnabled, "Campo presente no JSON antigo deve ser respeitado.");
                Assert.Equal(28.0, loaded.ProBalanceThreshold, "Threshold presente no JSON antigo deve ser respeitado.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void Load_OutOfRangeThresholds_ResetsToDefaults()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svc = new ConfigService(dir);
                string badJson = "{\"AutoCleanRamThreshold\":15,\"ProBalanceThreshold\":99,\"ProcessRules\":[]}";
                File.WriteAllText(svc.ConfigPath, badJson);

                AppConfig loaded = svc.Load();
                Assert.Equal(80.0, loaded.AutoCleanRamThreshold, "AutoCleanRamThreshold fora da faixa deve voltar para 80.");
                Assert.Equal(22.0, loaded.ProBalanceThreshold, "ProBalanceThreshold fora da faixa deve voltar para 22.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void NormalizeProcessName_TrimsSpacesAndExeSuffix()
        {
            Assert.Equal("chrome", ConfigService.NormalizeProcessName("  chrome.EXE  "), "Deve remover espacos e .EXE.");
            Assert.Equal("discord", ConfigService.NormalizeProcessName("discord"), "Nome simples deve permanecer intacto.");
            Assert.Equal("", ConfigService.NormalizeProcessName("   "), "Espacos vazios devem virar string vazia.");
            Assert.Equal("", ConfigService.NormalizeProcessName(null), "Null deve virar string vazia.");
        }

        private static void AUD_CFG_01_ProcessRuleMissingEnabled_CurrentlyDeserializesFalse()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svc = new ConfigService(dir);
                string json = "{\"ProcessRules\":[{\"ProcessName\":\"notepad\",\"EcoQoS\":true}]}";
                File.WriteAllText(svc.ConfigPath, json);

                AppConfig loaded = svc.Load();
                Assert.Equal(1, loaded.ProcessRules.Count, "Regra deve ser carregada.");
                // Caracterizacao do defeito AUD-CFG-01: sem [OnDeserializing] em ProcessRule, Enabled cai para false
                Assert.False(loaded.ProcessRules[0].Enabled, "Caracterizacao AUD-CFG-01: atualmente Enabled ausente vira false.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void AUD_CFG_01_CorruptJson_CurrentlyDoesNotCreateBackup()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svc = new ConfigService(dir);
                File.WriteAllText(svc.ConfigPath, "{ json corrompido !!!");

                AppConfig loaded = svc.Load();
                Assert.NotNull(loaded, "Load ainda retorna AppConfig padrao ao falhar.");
                string[] backups = Directory.GetFiles(dir, "*corrupt*");
                // Caracterizacao do defeito AUD-CFG-01: atualmente nenhum arquivo de backup e gerado
                Assert.Equal(0, backups.Length, "Caracterizacao AUD-CFG-01: atualmente nenhum backup de JSON corrompido e criado.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }
    }
}
