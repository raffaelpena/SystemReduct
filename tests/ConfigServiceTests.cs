using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using SystemReduct.Native;
using SystemReduct.Services;

namespace SystemReduct.Tests
{
    public static class ConfigServiceTests
    {
        private const string Suite = "ConfigServiceTests";

        public static void Register(TestRegistry reg)
        {
            // Testes de comportamento base preservados (Etapa 1)
            reg.AddBehavior(Suite, "Load_CreatesDefaultFile_WhenMissing", Load_CreatesDefaultFile_WhenMissing);
            reg.AddBehavior(Suite, "SaveAndLoad_RoundTrip_PreservesSettingsAndRules", SaveAndLoad_RoundTrip_PreservesSettingsAndRules);
            reg.AddBehavior(Suite, "Load_LegacyJsonWithoutGlobalHotkeys_DefaultsToTrue", Load_LegacyJsonWithoutGlobalHotkeys_DefaultsToTrue);
            reg.AddBehavior(Suite, "Load_OutOfRangeThresholds_ResetsToDefaults", Load_OutOfRangeThresholds_ResetsToDefaults);
            reg.AddBehavior(Suite, "NormalizeProcessName_TrimsSpacesAndExeSuffix", NormalizeProcessName_TrimsSpacesAndExeSuffix);

            // Regressoes da Etapa 3 (persistencia atomica, backup, recuperacao, sanitizacao, migracao e concorrencia)
            reg.AddRegression(Suite, "AUD_CFG_01_AtomicFileReplaceCreatesBackupAndSanitizesRules", AUD_CFG_01_AtomicFileReplaceCreatesBackupAndSanitizesRules);
            reg.AddRegression(Suite, "AUD_CFG_01_ProcessRuleMissingEnabled_DefaultsToTrue", AUD_CFG_01_ProcessRuleMissingEnabled_DefaultsToTrue);
            reg.AddRegression(Suite, "AUD_CFG_01_CorruptJson_CreatesQuarantineBackup", AUD_CFG_01_CorruptJson_CreatesQuarantineBackup);
            reg.AddRegression(Suite, "Save_WriteFailure_PreservesPreviousValidConfigAndCleansTempFile", Save_WriteFailure_PreservesPreviousValidConfigAndCleansTempFile);
            reg.AddRegression(Suite, "Save_ReplaceFailure_PreservesPreviousValidConfigAndCleansTempFile", Save_ReplaceFailure_PreservesPreviousValidConfigAndCleansTempFile);
            reg.AddRegression(Suite, "Save_ReplacePlatformNotSupported_UsesSafeFallbackAndRestoresOnMoveFailure", Save_ReplacePlatformNotSupported_UsesSafeFallbackAndRestoresOnMoveFailure);
            reg.AddRegression(Suite, "Load_CorruptPrimaryWithValidBackup_RecoversFromBackupAndQuarantinesCorrupt", Load_CorruptPrimaryWithValidBackup_RecoversFromBackupAndQuarantinesCorrupt);
            reg.AddRegression(Suite, "Load_MissingPrimaryWithValidBackup_RecoversFromBackup", Load_MissingPrimaryWithValidBackup_RecoversFromBackup);
            reg.AddRegression(Suite, "Load_CorruptPrimaryAndCorruptBackup_QuarantinesBothAndReturnsDefaults", Load_CorruptPrimaryAndCorruptBackup_QuarantinesBothAndReturnsDefaults);
            reg.AddRegression(Suite, "Save_OverCorruptPrimary_DoesNotOverwriteValidBackup", Save_OverCorruptPrimary_DoesNotOverwriteValidBackup);
            reg.AddRegression(Suite, "Load_EmptyAndWhitespaceFiles_AreQuarantinedAndHandledSafely", Load_EmptyAndWhitespaceFiles_AreQuarantinedAndHandledSafely);
            reg.AddRegression(Suite, "Load_MalformedJsonDangerousTypeAndInvalidUtf8_AreRejected", Load_MalformedJsonDangerousTypeAndInvalidUtf8_AreRejected);
            reg.AddRegression(Suite, "SaveAndLoad_NaNInfinityBadCpuCapAndExcessRules_AreSanitized", SaveAndLoad_NaNInfinityBadCpuCapAndExcessRules_AreSanitized);
            reg.AddRegression(Suite, "ConstructorAndRules_MaliciousPathsTraversalAndUnc_AreRejected", ConstructorAndRules_MaliciousPathsTraversalAndUnc_AreRejected);
            reg.AddRegression(Suite, "LoadAndSave_JunctionConfigDirectory_IsRejectedSafely", LoadAndSave_JunctionConfigDirectory_IsRejectedSafely);
            reg.AddRegression(Suite, "Load_LegacySchemaVersion_MigratesToV2AndRejectsFutureIncompatibleVersion", Load_LegacySchemaVersion_MigratesToV2AndRejectsFutureIncompatibleVersion);
            reg.AddRegression(Suite, "Load_InterruptedMigration_PreservesOriginalLegacyFileIntact", Load_InterruptedMigration_PreservesOriginalLegacyFileIntact);
            reg.AddRegression(Suite, "Concurrency_ParallelLoadsAndSavesAcrossInstances_PreservesIntegrity", Concurrency_ParallelLoadsAndSavesAcrossInstances_PreservesIntegrity);
            reg.AddRegression(Suite, "Concurrency_StaleSnapshotCannotOverwriteNewerSave", Concurrency_StaleSnapshotCannotOverwriteNewerSave);
            reg.AddRegression(Suite, "Save_NullConfig_ReturnsFalseAndPreservesExistingFile", Save_NullConfig_ReturnsFalseAndPreservesExistingFile);

            // Regressoes obrigatorias da Etapa 3.1 (correcao das falhas da auditoria independente)
            reg.AddRegression(Suite, "SaveAndLoad_ReparsePointInAncestorDirectory_IsRejectedAndDoesNotCreateTargetDir", SaveAndLoad_ReparsePointInAncestorDirectory_IsRejectedAndDoesNotCreateTargetDir);
            reg.AddRegression(Suite, "Constructor_DriveRelativePaths_AreRejected", Constructor_DriveRelativePaths_AreRejected);
            reg.AddRegression(Suite, "Concurrency_ExternalDiskModificationOrSecondProcess_BlocksStaleOverwrite", Concurrency_ExternalDiskModificationOrSecondProcess_BlocksStaleOverwrite);
            reg.AddRegression(Suite, "Concurrency_MutexTimeout_LoadDoesNotMutateOrQuarantineAndSaveAborts", Concurrency_MutexTimeout_LoadDoesNotMutateOrQuarantineAndSaveAborts);
            reg.AddRegression(Suite, "Concurrency_Short83AndLongPath_ShareSameSyncStateAndMutex", Concurrency_Short83AndLongPath_ShareSameSyncStateAndMutex);
            reg.AddRegression(Suite, "Load_FileExceeding2MB_IsRejectedWithoutOOMAndQuarantined", Load_FileExceeding2MB_IsRejectedWithoutOOMAndQuarantined);
            reg.AddRegression(Suite, "Load_UnicodeEscapedTypeProperty_IsRejected", Load_UnicodeEscapedTypeProperty_IsRejected);
            reg.AddRegression(Suite, "Load_ValidJsonWithUtf8Bom_LoadsSuccessfully", Load_ValidJsonWithUtf8Bom_LoadsSuccessfully);
            reg.AddRegression(Suite, "Concurrency_AbandonedMutex_IsAcquiredAndPreservesIntegrity", Concurrency_AbandonedMutex_IsAcquiredAndPreservesIntegrity);

            // Regressoes obrigatorias da Etapa 3.3 (AUD3.2-CONC-01, AUD3.2-CONC-02, AUD3.2-SEC-01)
            reg.AddRegression(Suite, "Conc01_TwoRealProcesses_TimeoutFallbackCannotOverwriteValidConfig", Conc01_TwoRealProcesses_TimeoutFallbackCannotOverwriteValidConfig);
            reg.AddRegression(Suite, "Conc01_TransientReadErrorFallback_CannotOverwriteValidConfig", Conc01_TransientReadErrorFallback_CannotOverwriteValidConfig);
            reg.AddRegression(Suite, "Conc01_AbsentOnDiskWithoutFingerprint_BlockedWhenValidFileAppears_AndAllowedWhenStillAbsent", Conc01_AbsentOnDiskWithoutFingerprint_BlockedWhenValidFileAppears_AndAllowedWhenStillAbsent);
            reg.AddRegression(Suite, "Conc02_CrossProcessMutex_AppliesUserOnlyDaclAndMediumIntegrityLabelAndAllowsRepeatedOpen", Conc02_CrossProcessMutex_AppliesUserOnlyDaclAndMediumIntegrityLabelAndAllowsRepeatedOpen);
            reg.AddRegression(Suite, "Conc02_AtomicMutexCreation_ValidatesIntegrityLevelAndRepeatedOpen", Conc02_AtomicMutexCreation_ValidatesIntegrityLevelAndRepeatedOpen);
            reg.AddRegression(Suite, "Conc02_BinaryDaclInspection_HandlesSddlAliasesLaDenyAndBroadPermissions", Conc02_BinaryDaclInspection_HandlesSddlAliasesLaDenyAndBroadPermissions);
            reg.AddRegression(Suite, "Conc02_MutexAccessDenied_FailsClosedWithoutMutatingDisk", Conc02_MutexAccessDenied_FailsClosedWithoutMutatingDisk);
            reg.AddRegression(Suite, "Conc02_HighMediumIntegrityMutexSharing_Conditional", Conc02_HighMediumIntegrityMutexSharing_Conditional);
            reg.AddRegression(Suite, "Sec01_ConcurrentAncestorSwapAttemptDuringTraversal_NeverWritesOutsideTarget", Sec01_ConcurrentAncestorSwapAttemptDuringTraversal_NeverWritesOutsideTarget);
            reg.AddRegression(Suite, "Sec01_IntermediateComponentFailureAndHandleCleanup_DoesNotLeakHandles", Sec01_IntermediateComponentFailureAndHandleCleanup_DoesNotLeakHandles);
        }

        private static string CreateIsolatedTempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "SystemReduct_CfgTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void CleanupDir(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            try
            {
                RemoveReparseSubdirs(dir);
                Directory.Delete(dir, true);
            }
            catch
            {
            }
        }

        private static void RemoveReparseSubdirs(string dir)
        {
            string[] subs;
            try { subs = Directory.GetDirectories(dir); }
            catch { return; }

            foreach (string sub in subs)
            {
                try
                {
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                    {
                        Directory.Delete(sub, false);
                    }
                    else
                    {
                        RemoveReparseSubdirs(sub);
                    }
                }
                catch
                {
                }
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
                Assert.Equal(AppConfig.CurrentSchemaVersion, cfg.SchemaVersion, "SchemaVersion padrao deve ser CurrentSchemaVersion.");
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
                string badJson = "{\"SchemaVersion\":2,\"AutoCleanRamThreshold\":15,\"ProBalanceThreshold\":99,\"ProcessRules\":[]}";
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

        // =====================================================================
        // Regressoes da Etapa 3
        // =====================================================================

        private static void AUD_CFG_01_AtomicFileReplaceCreatesBackupAndSanitizesRules()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svc = new ConfigService(dir);

                // 1. Grava versao 1 valida
                AppConfig v1 = new AppConfig();
                v1.AutoCleanRamThreshold = 75;
                v1.ProcessRules.Add(new ProcessRule { ProcessName = "calc", EcoQoS = true, CpuCapPercent = 25 });
                Assert.True(svc.Save(v1), "Primeira gravacao valida deve suceder.");
                Assert.True(File.Exists(svc.ConfigPath), "config.json deve existir.");

                // 2. Grava versao 2 contendo regras invalidas/protegidas/duplicadas que devem ser sanitizadas
                AppConfig v2 = new AppConfig();
                v2.AutoCleanRamThreshold = 88;
                v2.ProcessRules.Add(new ProcessRule { ProcessName = "  notepad.EXE  ", EcoQoS = true, CpuCapPercent = 40 });
                v2.ProcessRules.Add(new ProcessRule { ProcessName = "NOTEPAD", EcoQoS = false, CpuCapPercent = 10 }); // duplicada
                v2.ProcessRules.Add(new ProcessRule { ProcessName = "csrss", EcoQoS = true }); // protegida
                v2.ProcessRules.Add(new ProcessRule { ProcessName = @"..\evil.exe", EcoQoS = true }); // traversal
                v2.ProcessRules.Add(new ProcessRule { ProcessName = "vlc", CpuCapPercent = 150 }); // CpuCapPercent fora do limite
                v2.ProcessRules.Add(null);

                Assert.True(svc.Save(v2), "Segunda gravacao atomica deve suceder.");
                Assert.True(File.Exists(svc.BackupPath), "Substituicao atomica DEVE criar backup config.json.bak da versao anterior.");

                // Nenhum arquivo .tmp pode permanecer abandonado
                string[] leftovers = Directory.GetFiles(dir, "*.tmp");
                Assert.Equal(0, leftovers.Length, "Nenhum arquivo temporario .tmp pode permanecer apos Save.");

                // Confirma que .bak contem a configuracao v1 intacta
                string bakContent = File.ReadAllText(svc.BackupPath);
                Assert.Contains("\"calc\"", bakContent, "Backup .bak deve preservar a configuracao anterior (v1).");

                // Confirma sanitizacao das regras no arquivo principal
                AppConfig loaded = svc.Load();
                Assert.Equal(88.0, loaded.AutoCleanRamThreshold, "Novo threshold deve estar salvo.");
                Assert.Equal(2, loaded.ProcessRules.Count, "Apenas notepad (deduplicado) e vlc (sanitizado) devem permanecer.");
                Assert.Equal("notepad", loaded.ProcessRules[0].ProcessName, "ProcessName deve ser normalizado.");
                Assert.Equal(40, loaded.ProcessRules[0].CpuCapPercent, "CpuCapPercent valido deve ser mantido.");
                Assert.Equal("vlc", loaded.ProcessRules[1].ProcessName, "Segunda regra valida deve permanecer.");
                Assert.Equal(0, loaded.ProcessRules[1].CpuCapPercent, "CpuCapPercent >= 100 deve ser sanitizado para 0.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void AUD_CFG_01_ProcessRuleMissingEnabled_DefaultsToTrue()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svc = new ConfigService(dir);
                string json = "{\"SchemaVersion\":2,\"ProcessRules\":[{\"ProcessName\":\"notepad\",\"EcoQoS\":true}]}";
                File.WriteAllText(svc.ConfigPath, json);

                AppConfig loaded = svc.Load();
                Assert.Equal(1, loaded.ProcessRules.Count, "Regra deve ser carregada.");
                Assert.True(loaded.ProcessRules[0].Enabled, "ProcessRule com Enabled ausente DEVE desserializar como true via [OnDeserializing].");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void AUD_CFG_01_CorruptJson_CreatesQuarantineBackup()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svc = new ConfigService(dir);
                const string rawCorrupt = "{ json corrompido !!!";
                File.WriteAllText(svc.ConfigPath, rawCorrupt);

                ConfigLoadResult res = svc.LoadWithDiagnostics();
                Assert.NotNull(res.Config, "Load deve retornar AppConfig padrao seguro ao falhar.");
                Assert.Equal(ConfigLoadSource.FallbackDefaults, res.Source, "Sem backup valido, origem deve ser FallbackDefaults.");
                Assert.NotNull(res.QuarantinePath, "Caminho de quarentena deve ser registrado.");
                Assert.True(File.Exists(res.QuarantinePath), "Arquivo de quarentena deve existir no disco.");
                Assert.Equal(rawCorrupt, File.ReadAllText(res.QuarantinePath), "Conteudo original corrompido deve ser preservado na quarentena.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void Save_WriteFailure_PreservesPreviousValidConfigAndCleansTempFile()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService baselineSvc = new ConfigService(dir);
                AppConfig initial = new AppConfig();
                initial.AutoCleanRamThreshold = 77;
                initial.ProcessRules.Add(new ProcessRule { ProcessName = "keepme", EcoQoS = true });
                Assert.True(baselineSvc.Save(initial), "Save inicial deve suceder.");
                string originalRaw = File.ReadAllText(baselineSvc.ConfigPath);

                FaultInjectingFileOps ops = new FaultInjectingFileOps();
                ops.FailWrite = true;
                ConfigService failingSvc = new ConfigService(dir, ops);

                AppConfig updated = new AppConfig();
                updated.AutoCleanRamThreshold = 90;
                string err;
                bool ok = failingSvc.Save(updated, out err);

                Assert.False(ok, "Falha na escrita deve retornar false.");
                Assert.NotNull(err, "Erro deve ser reportado.");
                Assert.Equal(originalRaw, File.ReadAllText(baselineSvc.ConfigPath), "Configuracao valida anterior DEVE permanecer intacta.");
                Assert.Equal(0, Directory.GetFiles(dir, "*.tmp").Length, "Nenhum arquivo .tmp pode ficar abandonado apos falha de escrita.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void Save_ReplaceFailure_PreservesPreviousValidConfigAndCleansTempFile()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService baselineSvc = new ConfigService(dir);
                AppConfig initial = new AppConfig();
                initial.ProBalanceThreshold = 31;
                initial.ProcessRules.Add(new ProcessRule { ProcessName = "survivor", LowIoPriority = true });
                Assert.True(baselineSvc.Save(initial), "Save inicial deve suceder.");
                string originalRaw = File.ReadAllText(baselineSvc.ConfigPath);

                FaultInjectingFileOps ops = new FaultInjectingFileOps();
                ops.FailReplaceWithIO = true;
                ConfigService failingSvc = new ConfigService(dir, ops);

                AppConfig updated = new AppConfig();
                updated.ProBalanceThreshold = 45;
                string err;
                bool ok = failingSvc.Save(updated, out err);

                Assert.False(ok, "Falha na substituicao atomica deve retornar false.");
                Assert.NotNull(err, "Erro deve ser reportado.");
                Assert.Equal(originalRaw, File.ReadAllText(baselineSvc.ConfigPath), "Configuracao anterior DEVE permanecer 100% intacta.");
                Assert.Equal(0, Directory.GetFiles(dir, "*.tmp").Length, "Arquivo temporario DEVE ser limpo apos falha na substituicao.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void Save_ReplacePlatformNotSupported_UsesSafeFallbackAndRestoresOnMoveFailure()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService baseSvc = new ConfigService(dir);
                AppConfig v1 = new AppConfig();
                v1.AutoCleanRamThreshold = 72;
                Assert.True(baseSvc.Save(v1), "Save v1 deve suceder.");

                // 1. ReplaceFile nao suportado -> fallback seguro deve atualizar principal e criar backup valido
                FaultInjectingFileOps fallbackOkOps = new FaultInjectingFileOps();
                fallbackOkOps.ThrowPlatformNotSupportedOnReplace = true;
                ConfigService fallbackSvc = new ConfigService(dir, fallbackOkOps);

                AppConfig v2 = new AppConfig();
                v2.AutoCleanRamThreshold = 84;
                Assert.True(fallbackSvc.Save(v2), "Fallback seguro deve concluir quando ReplaceFile nao e suportado.");
                Assert.True(File.Exists(fallbackSvc.BackupPath), "Fallback deve criar backup .bak.");
                Assert.Equal(84.0, baseSvc.Load().AutoCleanRamThreshold, "Principal deve conter v2.");

                // 2. Fallback falha ao mover temp -> principal: deve restaurar v2 a partir de .bak sem perda
                FaultInjectingFileOps fallbackFailMoveOps = new FaultInjectingFileOps();
                fallbackFailMoveOps.ThrowPlatformNotSupportedOnReplace = true;
                fallbackFailMoveOps.FailMoveToConfigPath = true;
                ConfigService failingFallbackSvc = new ConfigService(dir, fallbackFailMoveOps);

                AppConfig v3 = new AppConfig();
                v3.AutoCleanRamThreshold = 91;
                Assert.False(failingFallbackSvc.Save(v3), "Falha no Move final do fallback deve retornar false.");
                Assert.True(File.Exists(baseSvc.ConfigPath), "Principal NAO pode ficar ausente apos falha no fallback.");
                Assert.Equal(84.0, baseSvc.Load().AutoCleanRamThreshold, "Principal deve ter sido restaurado para v2 a partir do backup.");
                Assert.Equal(0, Directory.GetFiles(dir, "*.tmp").Length, "Nenhum .tmp abandonado.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void Load_CorruptPrimaryWithValidBackup_RecoversFromBackupAndQuarantinesCorrupt()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svc = new ConfigService(dir);

                AppConfig v1 = new AppConfig();
                v1.AutoCleanRamThreshold = 73;
                v1.ProcessRules.Add(new ProcessRule { ProcessName = "chrome", EcoQoS = true, CpuCapPercent = 35 });
                Assert.True(svc.Save(v1), "Save v1.");

                AppConfig v2 = new AppConfig();
                v2.AutoCleanRamThreshold = 89;
                Assert.True(svc.Save(v2), "Save v2 promove v1 para config.json.bak.");
                Assert.True(File.Exists(svc.BackupPath), "Backup valido deve existir.");

                // Corrompe arquivo principal
                File.WriteAllText(svc.ConfigPath, "{ corrompido_parcial");

                ConfigLoadResult res = svc.LoadWithDiagnostics();
                Assert.Equal(ConfigLoadSource.RecoveredFromBackup, res.Source, "Deve registrar recuperacao a partir do backup.");
                Assert.True(res.BackupUsed, "BackupUsed deve ser true.");
                Assert.NotNull(res.QuarantinePath, "Principal corrompido deve ir para quarentena.");
                Assert.True(File.Exists(res.QuarantinePath), "Arquivo de quarentena deve existir.");
                Assert.Equal(73.0, res.Config.AutoCleanRamThreshold, "Deve recuperar threshold do backup valido (v1).");
                Assert.Equal(1, res.Config.ProcessRules.Count, "Deve recuperar regras do backup valido.");
                Assert.Equal("chrome", res.Config.ProcessRules[0].ProcessName, "Regra chrome deve ser recuperada.");

                // Proxima leitura deve vir direto do principal ja restaurado
                ConfigLoadResult next = svc.LoadWithDiagnostics();
                Assert.Equal(ConfigLoadSource.Primary, next.Source, "Principal deve ter sido restaurado de forma integra.");
                Assert.Equal(73.0, next.Config.AutoCleanRamThreshold, "Principal restaurado deve manter dados recuperados.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void Load_MissingPrimaryWithValidBackup_RecoversFromBackup()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svc = new ConfigService(dir);
                AppConfig v1 = new AppConfig();
                v1.ProBalanceEnabled = true;
                v1.ProBalanceThreshold = 33;
                Assert.True(svc.Save(v1), "Save v1.");
                AppConfig v2 = new AppConfig();
                v2.ProBalanceThreshold = 40;
                Assert.True(svc.Save(v2), "Save v2 gera .bak com v1.");

                // Remove principal simulando perda abrupta antes da substituicao
                File.Delete(svc.ConfigPath);

                ConfigLoadResult res = svc.LoadWithDiagnostics();
                Assert.Equal(ConfigLoadSource.RecoveredFromBackup, res.Source, "Deve recuperar de .bak quando principal esta ausente.");
                Assert.True(res.BackupUsed, "BackupUsed deve ser true.");
                Assert.Equal(33.0, res.Config.ProBalanceThreshold, "Deve restaurar configuracao do backup.");
                Assert.True(File.Exists(svc.ConfigPath), "Principal deve ser recriado a partir do backup.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void Load_CorruptPrimaryAndCorruptBackup_QuarantinesBothAndReturnsDefaults()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svc = new ConfigService(dir);
                File.WriteAllText(svc.ConfigPath, "{ quebrado 1");
                File.WriteAllText(svc.BackupPath, "{ quebrado 2");

                ConfigLoadResult res = svc.LoadWithDiagnostics();
                Assert.Equal(ConfigLoadSource.FallbackDefaults, res.Source, "Com principal e backup corrompidos, deve usar FallbackDefaults.");
                Assert.False(res.BackupUsed, "Backup corrompido nao pode ser usado.");
                Assert.Equal(80.0, res.Config.AutoCleanRamThreshold, "Deve retornar padrao seguro.");
                Assert.True(Directory.GetFiles(dir, "*corrupt*").Length >= 2, "Ambos os arquivos corrompidos devem ser preservados em quarentena.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void Save_OverCorruptPrimary_DoesNotOverwriteValidBackup()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svc = new ConfigService(dir);
                AppConfig v1 = new AppConfig();
                v1.AutoCleanRamThreshold = 71;
                v1.ProcessRules.Add(new ProcessRule { ProcessName = "precious_backup", EcoQoS = true });
                Assert.True(svc.Save(v1), "Save v1.");
                Assert.True(svc.Save(new AppConfig { AutoCleanRamThreshold = 79 }), "Save v2 gera .bak com precious_backup.");

                string validBackupBefore = File.ReadAllText(svc.BackupPath);
                Assert.Contains("precious_backup", validBackupBefore, "Backup inicial deve conter precious_backup.");

                // Corrompe principal e chama Save com nova configuracao
                File.WriteAllText(svc.ConfigPath, "CORRUPT_BYTES_DO_NOT_PROMOTE_TO_BAK");
                AppConfig v3 = new AppConfig();
                v3.AutoCleanRamThreshold = 86;
                Assert.True(svc.Save(v3), "Save sobre principal corrompido deve suceder.");

                // Backup valido NAO pode ter sido sobrescrito pelos bytes corrompidos
                Assert.Equal(validBackupBefore, File.ReadAllText(svc.BackupPath), "Backup valido NUNCA pode ser sobrescrito com dados corrompidos.");
                Assert.True(Directory.GetFiles(dir, "*corrupt*").Length >= 1, "Principal corrompido deve ter sido movido para quarentena.");
                Assert.Equal(86.0, svc.Load().AutoCleanRamThreshold, "Principal deve conter v3.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void Load_EmptyAndWhitespaceFiles_AreQuarantinedAndHandledSafely()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svc = new ConfigService(dir);

                // Arquivo 0 bytes
                File.WriteAllBytes(svc.ConfigPath, new byte[0]);
                ConfigLoadResult rEmpty = svc.LoadWithDiagnostics();
                Assert.Equal(ConfigLoadSource.FallbackDefaults, rEmpty.Source, "Arquivo vazio deve ser tratado como invalido.");
                Assert.NotNull(rEmpty.QuarantinePath, "Arquivo vazio deve ir para quarentena.");

                // Arquivo somente espacos/quebras de linha
                File.WriteAllText(svc.ConfigPath, "   \r\n\t  ");
                ConfigLoadResult rWs = svc.LoadWithDiagnostics();
                Assert.Equal(ConfigLoadSource.FallbackDefaults, rWs.Source, "Arquivo somente espacos deve ser rejeitado.");
                Assert.NotNull(rWs.QuarantinePath, "Arquivo somente espacos deve ir para quarentena.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void Load_MalformedJsonDangerousTypeAndInvalidUtf8_AreRejected()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svc = new ConfigService(dir);

                // 1. Raiz array JSON em vez de objeto
                File.WriteAllText(svc.ConfigPath, "[1, 2, 3]");
                Assert.Equal(ConfigLoadSource.FallbackDefaults, svc.LoadWithDiagnostics().Source, "Array na raiz JSON deve ser rejeitado.");

                // 2. Propriedade polimorfica perigosa __type
                File.WriteAllText(svc.ConfigPath, "{\"__type\":\"System.Object\",\"SchemaVersion\":2}");
                Assert.Equal(ConfigLoadSource.FallbackDefaults, svc.LoadWithDiagnostics().Source, "Propriedade '__type' deve ser bloqueada.");

                // 3. Bytes UTF-8 invalidos
                File.WriteAllBytes(svc.ConfigPath, new byte[] { 0x7B, 0xFF, 0xFE, 0x7D });
                Assert.Equal(ConfigLoadSource.FallbackDefaults, svc.LoadWithDiagnostics().Source, "UTF-8 invalido deve ser rejeitado.");

                // 4. Lixo apos objeto JSON
                File.WriteAllText(svc.ConfigPath, "{\"SchemaVersion\":2} TRAILING_GARBAGE");
                Assert.Equal(ConfigLoadSource.FallbackDefaults, svc.LoadWithDiagnostics().Source, "Conteudo extra apos JSON deve ser rejeitado.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void SaveAndLoad_NaNInfinityBadCpuCapAndExcessRules_AreSanitized()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svc = new ConfigService(dir);
                AppConfig cfg = new AppConfig();
                cfg.AutoCleanRamThreshold = double.NaN;
                cfg.ProBalanceThreshold = double.PositiveInfinity;

                for (int i = 0; i < ConfigService.MaxProcessRules + 25; i++)
                {
                    ProcessRule r = new ProcessRule();
                    r.ProcessName = "app_" + i;
                    r.CpuCapPercent = (i == 0) ? -15 : ((i == 1) ? 100 : 25);
                    cfg.ProcessRules.Add(r);
                }

                Assert.True(svc.Save(cfg), "Save deve sanitizar NaN, Infinity, CpuCapPercent e excesso de regras.");
                AppConfig loaded = svc.Load();

                Assert.Equal(80.0, loaded.AutoCleanRamThreshold, "NaN em AutoCleanRamThreshold deve virar 80.");
                Assert.Equal(22.0, loaded.ProBalanceThreshold, "Infinity em ProBalanceThreshold deve virar 22.");
                Assert.Equal(ConfigService.MaxProcessRules, loaded.ProcessRules.Count, "Lista de regras deve respeitar limite maximo.");
                Assert.Equal(0, loaded.ProcessRules[0].CpuCapPercent, "CpuCapPercent negativo deve ser sanitizado para 0.");
                Assert.Equal(0, loaded.ProcessRules[1].CpuCapPercent, "CpuCapPercent == 100 deve ser sanitizado para 0.");
                Assert.Equal(25, loaded.ProcessRules[2].CpuCapPercent, "CpuCapPercent valido (25) deve ser preservado.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void ConstructorAndRules_MaliciousPathsTraversalAndUnc_AreRejected()
        {
            Assert.Throws<ArgumentException>(delegate { new ConfigService(null); }, "Diretorio null deve ser rejeitado.");
            Assert.Throws<ArgumentException>(delegate { new ConfigService("relative\\config"); }, "Caminho relativo deve ser rejeitado.");
            Assert.Throws<ArgumentException>(delegate { new ConfigService(@"C:\Temp\..\Windows\System32"); }, "Traversal '..' no diretorio deve ser rejeitado.");
            Assert.Throws<ArgumentException>(delegate { new ConfigService(@"\\127.0.0.1\C$\Temp"); }, "Caminho UNC deve ser rejeitado.");

            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svc = new ConfigService(dir);
                AppConfig cfg = new AppConfig();
                cfg.ProcessRules.Add(new ProcessRule { ProcessName = @"..\..\Windows\System32\cmd.exe", EcoQoS = true });
                cfg.ProcessRules.Add(new ProcessRule { ProcessName = "C:/evil/app.exe", EcoQoS = true });
                cfg.ProcessRules.Add(new ProcessRule { ProcessName = "bad\0name", EcoQoS = true });
                cfg.ProcessRules.Add(new ProcessRule { ProcessName = "wild*card", EcoQoS = true });
                cfg.ProcessRules.Add(new ProcessRule { ProcessName = new string('a', 200), EcoQoS = true });
                cfg.ProcessRules.Add(new ProcessRule { ProcessName = "valid_app.exe", EcoQoS = true });

                Assert.True(svc.Save(cfg), "Save deve descartar nomes maliciosos e preservar apenas regra valida.");
                AppConfig loaded = svc.Load();
                Assert.Equal(1, loaded.ProcessRules.Count, "Apenas valid_app deve sobreviver a sanitizacao.");
                Assert.Equal("valid_app", loaded.ProcessRules[0].ProcessName, "Nome valido deve ser preservado.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void LoadAndSave_JunctionConfigDirectory_IsRejectedSafely()
        {
            string work = CreateIsolatedTempDir();
            try
            {
                string realTarget = Path.Combine(work, "target");
                string junctionDir = Path.Combine(work, "cfg_junction");
                Directory.CreateDirectory(realTarget);

                string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                ProcessExecutionResult mk = StartupService.RunProcessWithTimeout(
                    cmdExe,
                    string.Format("/c mklink /J \"{0}\" \"{1}\"", junctionDir, realTarget),
                    5000);

                if (mk.ExitCode != 0 || !Directory.Exists(junctionDir))
                {
                    throw new TestSkippedException("Ambiente atual nao permitiu criar junction via mklink /J: " + mk.CombinedOutput);
                }

                ConfigService svc = new ConfigService(junctionDir);
                string err;
                bool saved = svc.Save(new AppConfig(), out err);

                Assert.False(saved, "Save em diretorio junction/ReparsePoint DEVE ser recusado.");
                Assert.False(File.Exists(Path.Combine(realTarget, "config.json")), "Nenhum arquivo pode ser escrito no alvo da junction.");
            }
            finally
            {
                CleanupDir(work);
            }
        }

        private static void Load_LegacySchemaVersion_MigratesToV2AndRejectsFutureIncompatibleVersion()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svc = new ConfigService(dir);

                // 1. JSON legado v0 (sem SchemaVersion, sem GlobalHotkeysEnabled, sem ProcessRule.Enabled)
                string legacyJson = "{\"ProBalanceEnabled\":true,\"ProBalanceThreshold\":26,\"AutoCleanRamThreshold\":82,\"ProcessRules\":[{\"ProcessName\":\"firefox.exe\",\"EcoQoS\":true}]}";
                File.WriteAllText(svc.ConfigPath, legacyJson);

                ConfigLoadResult migRes = svc.LoadWithDiagnostics();
                Assert.Equal(ConfigLoadSource.MigratedFromLegacy, migRes.Source, "JSON sem SchemaVersion deve ser detectado como migracao.");
                Assert.True(migRes.Migrated, "Migracao deve ser concluida com sucesso.");
                Assert.Equal(0, migRes.SourceSchemaVersion, "Versao original deve ser registrada como 0.");
                Assert.Equal(AppConfig.CurrentSchemaVersion, migRes.Config.SchemaVersion, "Configuracao migrada deve ter SchemaVersion=2.");
                Assert.True(migRes.Config.GlobalHotkeysEnabled, "Propriedade opcional ausente deve receber padrao true.");
                Assert.Equal(1, migRes.Config.ProcessRules.Count, "Regra legada deve ser preservada.");
                Assert.Equal("firefox", migRes.Config.ProcessRules[0].ProcessName, "Nome da regra deve ser normalizado.");
                Assert.True(migRes.Config.ProcessRules[0].Enabled, "Enabled ausente deve virar true.");
                Assert.True(File.Exists(svc.BackupPath), "Backup pre-migracao deve existir.");
                Assert.Contains("\"SchemaVersion\":2", File.ReadAllText(svc.ConfigPath).Replace(" ", ""), "Arquivo migrado deve conter SchemaVersion 2.");

                // 2. Versao futura incompativel (SchemaVersion=99) deve ser rejeitada e preservada em quarentena (recuperando .bak)
                File.WriteAllText(svc.ConfigPath, "{\"SchemaVersion\":99,\"AutoCleanRamThreshold\":85,\"ProcessRules\":[]}");
                ConfigLoadResult futureRes = svc.LoadWithDiagnostics();
                Assert.Equal(ConfigLoadSource.RecoveredFromBackup, futureRes.Source, "Versao futura incompativel deve acionar quarentena + recuperacao do backup valido.");
                Assert.NotNull(futureRes.QuarantinePath, "Arquivo de versao futura deve ser preservado em quarentena.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void Load_InterruptedMigration_PreservesOriginalLegacyFileIntact()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                string legacyJson = "{\"ProBalanceEnabled\":true,\"ProBalanceThreshold\":29,\"AutoCleanRamThreshold\":81,\"ProcessRules\":[{\"ProcessName\":\"obs64\",\"EcoQoS\":true}]}";
                ConfigService prep = new ConfigService(dir);
                File.WriteAllText(prep.ConfigPath, legacyJson);

                FaultInjectingFileOps failingMigOps = new FaultInjectingFileOps();
                failingMigOps.FailReplaceWithIO = true;
                ConfigService svc = new ConfigService(dir, failingMigOps);

                ConfigLoadResult res = svc.LoadWithDiagnostics();
                Assert.Equal(ConfigLoadSource.MigratedFromLegacy, res.Source, "Deve reportar tentativa de migracao.");
                Assert.False(res.Migrated, "Migracao interrompida deve marcar Migrated=false.");
                Assert.Equal(legacyJson, File.ReadAllText(svc.ConfigPath), "Arquivo legado original NAO pode ser destruido quando migracao e interrompida.");
                Assert.Equal(29.0, res.Config.ProBalanceThreshold, "Dados legados ainda devem ser carregados em memoria.");
                Assert.Equal(0, Directory.GetFiles(dir, "*.tmp").Length, "Nenhum .tmp abandonado apos migracao interrompida.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void Concurrency_ParallelLoadsAndSavesAcrossInstances_PreservesIntegrity()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService init = new ConfigService(dir);
                Assert.True(init.Save(new AppConfig { AutoCleanRamThreshold = 80 }), "Save inicial.");

                const int workerCount = 6;
                const int iterations = 10;
                List<Exception> errors = new List<Exception>();
                object errSync = new object();
                Thread[] threads = new Thread[workerCount];

                for (int t = 0; t < workerCount; t++)
                {
                    int workerId = t;
                    threads[t] = new Thread(new ThreadStart(delegate
                    {
                        try
                        {
                            ConfigService localSvc = new ConfigService(dir);
                            for (int i = 0; i < iterations; i++)
                            {
                                AppConfig loaded = localSvc.Load();
                                if (loaded == null) throw new Exception("Load retornou nulo sob concorrencia.");

                                AppConfig fresh = new AppConfig();
                                fresh.AutoCleanRamThreshold = 60 + ((workerId * iterations + i) % 30);
                                fresh.ProBalanceThreshold = 15 + (workerId % 20);
                                fresh.ProcessRules.Add(new ProcessRule { ProcessName = "worker_" + workerId, EcoQoS = true });
                                if (!localSvc.Save(fresh))
                                {
                                    throw new Exception("Save retornou false sob concorrencia normal.");
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            lock (errSync) { errors.Add(ex); }
                        }
                    }));
                    threads[t].Start();
                }

                for (int t = 0; t < workerCount; t++)
                {
                    threads[t].Join(15000);
                }

                Assert.Equal(0, errors.Count, errors.Count > 0 ? ("Erro em concorrencia: " + errors[0].Message) : "");
                Assert.Equal(0, Directory.GetFiles(dir, "*.tmp").Length, "Nenhum .tmp pode sobrar apos acesso concorrente.");

                ConfigLoadResult finalRes = init.LoadWithDiagnostics();
                Assert.Equal(ConfigLoadSource.Primary, finalRes.Source, "Arquivo final apos concorrencia deve estar 100% integro.");
                Assert.Equal(1, finalRes.Config.ProcessRules.Count, "Regra final deve estar integra.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void Concurrency_StaleSnapshotCannotOverwriteNewerSave()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svcA = new ConfigService(dir);
                ConfigService svcB = new ConfigService(dir);

                Assert.True(svcA.Save(new AppConfig { AutoCleanRamThreshold = 70 }), "Save inicial.");

                // Ambas as instancias carregam o mesmo snapshot (mesma revisao)
                AppConfig snapA = svcA.Load();
                AppConfig snapB = svcB.Load();

                // Instancia B salva alteracao mais recente primeiro
                snapB.AutoCleanRamThreshold = 90;
                Assert.True(svcB.Save(snapB), "Gravacao mais recente (B) deve suceder.");

                // Instancia A tenta sobrescrever com snapshot antigo -> deve ser recusada!
                snapA.AutoCleanRamThreshold = 55;
                string staleErr;
                bool staleSaved = svcA.Save(snapA, out staleErr);

                Assert.False(staleSaved, "Snapshot desatualizado (A) NAO pode sobrescrever gravacao mais recente (B).");
                Assert.Contains("concorrencia", staleErr, "Mensagem deve apontar conflito de concorrencia.");
                Assert.Equal(90.0, svcA.Load().AutoCleanRamThreshold, "Valor mais recente (90) deve permanecer preservado no disco.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void Save_NullConfig_ReturnsFalseAndPreservesExistingFile()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svc = new ConfigService(dir);
                AppConfig valid = new AppConfig();
                valid.AutoCleanRamThreshold = 83;
                Assert.True(svc.Save(valid), "Save inicial.");
                string rawBefore = File.ReadAllText(svc.ConfigPath);

                string err;
                Assert.False(svc.Save(null, out err), "Save(null) deve retornar false.");
                Assert.Equal(rawBefore, File.ReadAllText(svc.ConfigPath), "Save(null) nao pode alterar o arquivo existente.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        // =====================================================================
        // Regressoes da Etapa 3.1 (Correcao das falhas da auditoria independente)
        // =====================================================================

        private static void SaveAndLoad_ReparsePointInAncestorDirectory_IsRejectedAndDoesNotCreateTargetDir()
        {
            string work = CreateIsolatedTempDir();
            try
            {
                string externalTarget = Path.Combine(work, "external_target");
                string ancestorJunction = Path.Combine(work, "ancestor_junction");
                Directory.CreateDirectory(externalTarget);

                string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                ProcessExecutionResult mk = StartupService.RunProcessWithTimeout(
                    cmdExe,
                    string.Format("/c mklink /J \"{0}\" \"{1}\"", ancestorJunction, externalTarget),
                    5000);

                if (mk.ExitCode != 0 || !Directory.Exists(ancestorJunction))
                {
                    throw new TestSkippedException("Ambiente atual nao permitiu criar junction ancestral via mklink /J: " + mk.CombinedOutput);
                }

                string redirectedChild = Path.Combine(ancestorJunction, "nested_should_never_exist");
                string expectedUntouchedExternal = Path.Combine(externalTarget, "nested_should_never_exist");

                ConfigService svc = new ConfigService(redirectedChild);
                string saveErr;
                bool saved = svc.Save(new AppConfig { AutoCleanRamThreshold = 76 }, out saveErr);

                Assert.False(saved, "Save com junction em diretorio ancestral DEVE ser rejeitado (AUD3-SEC-01).");
                Assert.NotNull(saveErr, "Erro de seguranca deve ser reportado.");
                Assert.False(Directory.Exists(expectedUntouchedExternal), "Diretorio alvo externo NAO pode ter sido criado atraves da junction ancestral.");
                Assert.False(File.Exists(Path.Combine(expectedUntouchedExternal, "config.json")), "Nenhum config.json pode ser escrito fora do caminho autorizado.");

                ConfigLoadResult loadRes = svc.LoadWithDiagnostics();
                Assert.Equal(ConfigLoadSource.FallbackDefaults, loadRes.Source, "Load em caminho com junction ancestral deve retornar FallbackDefaults seguro.");
                Assert.False(Directory.Exists(expectedUntouchedExternal), "Load tambem NAO pode criar o subdiretorio no alvo da junction.");
            }
            finally
            {
                CleanupDir(work);
            }
        }

        private static void Constructor_DriveRelativePaths_AreRejected()
        {
            Assert.Throws<ArgumentException>(delegate { new ConfigService("C:relative"); }, "Caminho relativo ao drive (C:relative) DEVE ser rejeitado (AUD3-PATH-01).");
            Assert.Throws<ArgumentException>(delegate { new ConfigService(@"\rooted"); }, "Caminho enraizado sem drive (\\rooted) DEVE ser rejeitado (AUD3-PATH-01).");
            Assert.Throws<ArgumentException>(delegate { new ConfigService(@"relative\sub"); }, "Caminho relativo simples deve ser rejeitado.");
            Assert.Throws<ArgumentException>(delegate { new ConfigService(@"C:\Temp\..\Windows"); }, "Traversal '..' deve ser rejeitado.");
            Assert.Throws<ArgumentException>(delegate { new ConfigService(@"\\127.0.0.1\C$\Temp"); }, "UNC deve ser rejeitado.");
            Assert.Throws<ArgumentException>(delegate { new ConfigService(@"C:\Temp\cfg:ads"); }, "Alternate Data Stream ':' apos drive deve ser rejeitado.");

            // Caminho absoluto local valido deve ser aceito (sem criar nada no disco no construtor)
            string validPath = Path.Combine(Path.GetTempPath(), "SystemReduct_ValidCtorPath_" + Guid.NewGuid().ToString("N"));
            ConfigService svc = new ConfigService(validPath);
            Assert.False(Directory.Exists(validPath), "Construtor nao deve criar diretorios no disco.");
            Assert.True(svc.ConfigDirectory.Length >= 3 && svc.ConfigDirectory[1] == ':' && svc.ConfigDirectory[2] == '\\', "Caminho valido deve preservar formato absoluto local.");
        }

        private static void Concurrency_ExternalDiskModificationOrSecondProcess_BlocksStaleOverwrite()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svcA = new ConfigService(dir);
                AppConfig initial = new AppConfig();
                initial.AutoCleanRamThreshold = 70;
                initial.ProcessRules.Add(new ProcessRule { ProcessName = "initial_app", EcoQoS = true });
                Assert.True(svcA.Save(initial), "Save inicial.");

                // Instancia A carrega snapshot (capturando LoadedRevision + LoadedDiskFingerprint SHA-256)
                AppConfig snapA = svcA.Load();
                Assert.True(!string.IsNullOrEmpty(snapA.LoadedDiskFingerprint), "Load deve capturar LoadedDiskFingerprint do arquivo em disco.");

                // Simula outro processo gravando uma nova configuracao valida diretamente no disco
                // (sem passar pelo PathSyncState em memoria deste processo)
                string externalProcessJson = "{\"SchemaVersion\":2,\"AutoCleanRamThreshold\":91,\"ProBalanceThreshold\":35,\"ProcessRules\":[{\"ProcessName\":\"other_process_rule\",\"Enabled\":true,\"EcoQoS\":true}]}";
                File.WriteAllText(svcA.ConfigPath, externalProcessJson, new UTF8Encoding(false));

                // Instancia A tenta sobrescrever com seu snapshot obsoleto -> DEVE ser recusada!
                snapA.AutoCleanRamThreshold = 62;
                string err;
                bool staleSaved = svcA.Save(snapA, out err);

                Assert.False(staleSaved, "Save com snapshot obsoleto DEVE ser bloqueado quando arquivo foi modificado externamente (AUD3-CONC-01).");
                Assert.Contains("externa", err, "Erro deve diagnosticar conflito de concorrencia externa.");

                // Dados gravados pelo outro processo devem permanecer intactos em disco
                AppConfig latest = svcA.Load();
                Assert.Equal(91.0, latest.AutoCleanRamThreshold, "Alteracao mais recente do outro processo deve permanecer preservada.");
                Assert.Equal(1, latest.ProcessRules.Count, "Regra do outro processo deve permanecer preservada.");
                Assert.Equal("other_process_rule", latest.ProcessRules[0].ProcessName, "Nome da regra externa deve estar intacto.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void Concurrency_MutexTimeout_LoadDoesNotMutateOrQuarantineAndSaveAborts()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                // Prepara .bak valido e principal corrompido (cenario em que Load mutavel tentaria quarentenar e restaurar)
                ConfigService prep = new ConfigService(dir);
                Assert.True(prep.Save(new AppConfig { AutoCleanRamThreshold = 74 }), "Save v1.");
                Assert.True(prep.Save(new AppConfig { AutoCleanRamThreshold = 82 }), "Save v2 gera .bak.");
                const string corruptPayload = "{ corrompido_nao_tocar_sem_mutex";
                File.WriteAllText(prep.ConfigPath, corruptPayload);

                ConfigService svc = new ConfigService(dir, null, 200);
                ManualResetEventSlim mutexHeld = new ManualResetEventSlim(false);
                ManualResetEventSlim releaseMutex = new ManualResetEventSlim(false);
                Exception holderEx = null;

                Thread holder = new Thread(new ThreadStart(delegate
                {
                    try
                    {
                        using (Mutex m = new Mutex(false, svc.MutexName))
                        {
                            bool got = false;
                            try
                            {
                                got = m.WaitOne(5000);
                            }
                            catch (AbandonedMutexException)
                            {
                                got = true;
                            }

                            if (!got) throw new Exception("Thread auxiliar nao conseguiu adquirir Mutex de teste.");
                            try
                            {
                                mutexHeld.Set();
                                releaseMutex.Wait(10000);
                            }
                            finally
                            {
                                m.ReleaseMutex();
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        holderEx = ex;
                        mutexHeld.Set();
                    }
                }));

                holder.Start();
                Assert.True(mutexHeld.Wait(5000), "Thread auxiliar deveria adquirir o Mutex rapidamente.");
                Assert.True(holderEx == null, holderEx != null ? ("Falha na thread auxiliar: " + holderEx.Message) : "");

                try
                {
                    // 1. Save sob timeout do Mutex DEVE abortar sem alterar o disco nem deixar .tmp
                    string saveErr;
                    bool saved = svc.Save(new AppConfig { AutoCleanRamThreshold = 88 }, out saveErr);
                    Assert.False(saved, "Save DEVE abortar quando Mutex cross-process sofre timeout.");
                    Assert.Contains("Timeout", saveErr, "Diagnostico do Save deve reportar timeout.");
                    Assert.Equal(corruptPayload, File.ReadAllText(svc.ConfigPath), "Save abortado nao pode alterar config.json.");
                    Assert.Equal(0, Directory.GetFiles(dir, "*.tmp").Length, "Nenhum .tmp pode ser criado sob timeout.");

                    // 2. Load sob timeout do Mutex NAO pode quarentenar, migrar ou restaurar no disco!
                    ConfigLoadResult loadRes = svc.LoadWithDiagnostics();
                    Assert.Equal(ConfigLoadSource.FallbackDefaults, loadRes.Source, "Load sem Mutex em arquivo invalido deve retornar FallbackDefaults em memoria.");
                    Assert.True(string.IsNullOrEmpty(loadRes.QuarantinePath), "Load sem Mutex NAO pode mover/quarentenar arquivo.");
                    Assert.False(loadRes.BackupUsed, "Load sem Mutex NAO pode executar restauracao mutavel do backup.");
                    Assert.Contains("Timeout", loadRes.DiagnosticMessage, "Diagnostico do Load deve registrar timeout de sincronizacao.");
                    Assert.Equal(corruptPayload, File.ReadAllText(svc.ConfigPath), "Arquivo principal deve permanecer intocado sem Mutex.");
                    Assert.Equal(0, Directory.GetFiles(dir, "*corrupt*").Length, "Nenhum arquivo de quarentena pode ser criado sem Mutex.");
                }
                finally
                {
                    releaseMutex.Set();
                    holder.Join(5000);
                    mutexHeld.Dispose();
                    releaseMutex.Dispose();
                }

                // 3. Tambem valida que JSON legado v0 sob timeout faz apenas leitura em memoria e NAO migra no disco
                string legacyJson = "{\"ProBalanceEnabled\":true,\"ProBalanceThreshold\":27,\"AutoCleanRamThreshold\":81,\"ProcessRules\":[]}";
                File.WriteAllText(svc.ConfigPath, legacyJson);

                ManualResetEventSlim mutexHeld2 = new ManualResetEventSlim(false);
                ManualResetEventSlim releaseMutex2 = new ManualResetEventSlim(false);
                Thread holder2 = new Thread(new ThreadStart(delegate
                {
                    using (Mutex m = new Mutex(false, svc.MutexName))
                    {
                        bool got = false;
                        try { got = m.WaitOne(5000); } catch (AbandonedMutexException) { got = true; }
                        if (got)
                        {
                            try
                            {
                                mutexHeld2.Set();
                                releaseMutex2.Wait(10000);
                            }
                            finally { m.ReleaseMutex(); }
                        }
                    }
                }));

                holder2.Start();
                Assert.True(mutexHeld2.Wait(5000), "Thread auxiliar 2 deveria adquirir Mutex.");
                try
                {
                    ConfigLoadResult roRes = svc.LoadWithDiagnostics();
                    Assert.Equal(ConfigLoadSource.Primary, roRes.Source, "Leitura somente-memoria de arquivo valido deve funcionar sem mutar o disco.");
                    Assert.False(roRes.Migrated, "Sem Mutex, configuracao legada NAO pode ser migrada em disco.");
                    Assert.Equal(legacyJson, File.ReadAllText(svc.ConfigPath), "Arquivo legado em disco deve permanecer 100% intocado sem Mutex.");
                }
                finally
                {
                    releaseMutex2.Set();
                    holder2.Join(5000);
                    mutexHeld2.Dispose();
                    releaseMutex2.Dispose();
                }
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void Concurrency_Short83AndLongPath_ShareSameSyncStateAndMutex()
        {
            string parent = CreateIsolatedTempDir();
            try
            {
                string longDir = Path.Combine(parent, "LongDirectoryNameFor83Verification_" + Guid.NewGuid().ToString("N").Substring(0, 6));
                Directory.CreateDirectory(longDir);

                string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                ProcessExecutionResult res = StartupService.RunProcessWithTimeout(
                    cmdExe,
                    string.Format("/c for %I in (\"{0}\") do @echo %~sI", longDir),
                    5000);

                string shortDir = (res.StandardOutput ?? "").Trim();
                if (res.ExitCode != 0 ||
                    string.IsNullOrEmpty(shortDir) ||
                    !Directory.Exists(shortDir) ||
                    string.Equals(shortDir, longDir, StringComparison.OrdinalIgnoreCase))
                {
                    throw new TestSkippedException("Volume NTFS atual nao disponibiliza nome curto 8.3 distinto para o diretorio de teste.");
                }

                ConfigService svcLong = new ConfigService(longDir);
                ConfigService svcShort = new ConfigService(shortDir);

                Assert.Equal(svcLong.CanonicalSyncKey, svcShort.CanonicalSyncKey, "Caminho 8.3 e caminho longo DEVEM gerar a mesma CanonicalSyncKey (AUD3-CONC-02).");
                Assert.Equal(svcLong.MutexName, svcShort.MutexName, "Caminho 8.3 e caminho longo DEVEM compartilhar exatamente o mesmo MutexName.");

                Assert.True(svcLong.Save(new AppConfig { AutoCleanRamThreshold = 72 }), "Save inicial via caminho longo.");
                AppConfig snapLong = svcLong.Load();
                AppConfig snapShort = svcShort.Load();

                snapShort.AutoCleanRamThreshold = 87;
                Assert.True(svcShort.Save(snapShort), "Save via caminho 8.3 deve suceder.");

                snapLong.AutoCleanRamThreshold = 61;
                string err;
                bool staleOk = svcLong.Save(snapLong, out err);
                Assert.False(staleOk, "Snapshot obsoleto do caminho longo deve ser bloqueado apos save no caminho 8.3.");
                Assert.Equal(87.0, svcLong.Load().AutoCleanRamThreshold, "Valor gravado via caminho 8.3 deve ser preservado.");
            }
            finally
            {
                CleanupDir(parent);
            }
        }

        private static void Load_FileExceeding2MB_IsRejectedWithoutOOMAndQuarantined()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svc = new ConfigService(dir);

                // Cria backup valido (.bak) antes de injetar arquivo > 2 MB no principal
                AppConfig v1 = new AppConfig();
                v1.AutoCleanRamThreshold = 79;
                v1.ProcessRules.Add(new ProcessRule { ProcessName = "kept_from_bak", EcoQoS = true });
                Assert.True(svc.Save(v1), "Save v1.");
                Assert.True(svc.Save(new AppConfig { AutoCleanRamThreshold = 84 }), "Save v2 cria .bak com v1.");

                // Gera arquivo principal > MaxConfigFileBytes (2 MB + 4 KB)
                int oversizeLen = ConfigService.MaxConfigFileBytes + 4096;
                using (FileStream fs = new FileStream(svc.ConfigPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    byte[] header = Encoding.UTF8.GetBytes("{\"SchemaVersion\":2,\"Pad\":\"");
                    fs.Write(header, 0, header.Length);
                    byte[] block = new byte[8192];
                    for (int i = 0; i < block.Length; i++) block[i] = (byte)'A';
                    int written = header.Length;
                    while (written < oversizeLen - 2)
                    {
                        int toWrite = Math.Min(block.Length, oversizeLen - 2 - written);
                        fs.Write(block, 0, toWrite);
                        written += toWrite;
                    }
                    byte[] footer = Encoding.UTF8.GetBytes("\"}");
                    fs.Write(footer, 0, footer.Length);
                }

                Assert.True(new FileInfo(svc.ConfigPath).Length > ConfigService.MaxConfigFileBytes, "Arquivo de teste deve exceder 2 MB.");

                ConfigLoadResult res = svc.LoadWithDiagnostics();
                Assert.Equal(ConfigLoadSource.RecoveredFromBackup, res.Source, "Arquivo > 2 MB deve ser rejeitado, quarentenado e recuperado do backup valido.");
                Assert.True(res.BackupUsed, "Backup valido deve ser usado na recuperacao.");
                Assert.NotNull(res.QuarantinePath, "Arquivo > 2 MB deve ser preservado em quarentena.");
                Assert.True(File.Exists(res.QuarantinePath), "Arquivo de quarentena deve existir.");
                Assert.Equal(79.0, res.Config.AutoCleanRamThreshold, "Configuracao valida do backup deve ser restaurada.");
                Assert.Equal(1, res.Config.ProcessRules.Count, "Regra do backup deve ser preservada.");
                Assert.Equal("kept_from_bak", res.Config.ProcessRules[0].ProcessName, "Regra kept_from_bak deve sobreviver.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void Load_UnicodeEscapedTypeProperty_IsRejected()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svc = new ConfigService(dir);

                // 1. Escape Unicode na raiz: "\u005f\u005ftype" == "__type"
                File.WriteAllText(svc.ConfigPath, "{\"\\u005f\\u005ftype\":\"AppConfig:#SystemReduct.Services\",\"SchemaVersion\":2,\"AutoCleanRamThreshold\":85}");
                ConfigLoadResult r1 = svc.LoadWithDiagnostics();
                Assert.Equal(ConfigLoadSource.FallbackDefaults, r1.Source, "Chave '\\u005f\\u005ftype' na raiz DEVE ser bloqueada (AUD3-DESER-01).");
                Assert.NotNull(r1.QuarantinePath, "Payload com __type escapado deve ser quarentenado.");

                // 2. Escape parcial em objeto aninhado dentro de ProcessRules
                File.WriteAllText(svc.ConfigPath, "{\"SchemaVersion\":2,\"ProcessRules\":[{\"_\\u005ftype\":\"System.Object\",\"ProcessName\":\"notepad\"}]}");
                ConfigLoadResult r2 = svc.LoadWithDiagnostics();
                Assert.Equal(ConfigLoadSource.FallbackDefaults, r2.Source, "Chave '_\\u005ftype' aninhada DEVE ser bloqueada (AUD3-DESER-01).");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void Load_ValidJsonWithUtf8Bom_LoadsSuccessfully()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svc = new ConfigService(dir);
                string json = "{\"SchemaVersion\":2,\"AutoCleanRamThreshold\":86,\"ProBalanceEnabled\":true,\"ProBalanceThreshold\":31,\"ProcessRules\":[{\"ProcessName\":\"bom_app\",\"Enabled\":true,\"EcoQoS\":true}]}";
                byte[] utf8 = Encoding.UTF8.GetBytes(json);
                byte[] withBom = new byte[utf8.Length + 3];
                withBom[0] = 0xEF;
                withBom[1] = 0xBB;
                withBom[2] = 0xBF;
                Buffer.BlockCopy(utf8, 0, withBom, 3, utf8.Length);
                File.WriteAllBytes(svc.ConfigPath, withBom);

                ConfigLoadResult res = svc.LoadWithDiagnostics();
                Assert.Equal(ConfigLoadSource.Primary, res.Source, "JSON valido com UTF-8 BOM deve carregar normalmente como Primary.");
                Assert.Equal(86.0, res.Config.AutoCleanRamThreshold, "AutoCleanRamThreshold deve ser preservado com BOM.");
                Assert.True(res.Config.ProBalanceEnabled, "ProBalanceEnabled deve ser preservado com BOM.");
                Assert.Equal(31.0, res.Config.ProBalanceThreshold, "ProBalanceThreshold deve ser preservado com BOM.");
                Assert.Equal(1, res.Config.ProcessRules.Count, "Regra deve ser carregada com BOM.");
                Assert.Equal("bom_app", res.Config.ProcessRules[0].ProcessName, "ProcessName deve ser preservado com BOM.");

                // Deve permitir Save subsequente sem falso conflito
                res.Config.AutoCleanRamThreshold = 89;
                Assert.True(svc.Save(res.Config), "Save subsequente apos carregar arquivo com BOM deve suceder.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void Concurrency_AbandonedMutex_IsAcquiredAndPreservesIntegrity()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svc = new ConfigService(dir);
                AppConfig initial = new AppConfig();
                initial.AutoCleanRamThreshold = 77;
                Assert.True(svc.Save(initial), "Save inicial.");

                // Cria uma thread que adquire o Mutex e termina SEM chamar ReleaseMutex (gera AbandonedMutexException)
                ManualResetEventSlim acquiredEvent = new ManualResetEventSlim(false);
                Thread abandoner = new Thread(new ThreadStart(delegate
                {
                    Mutex m = new Mutex(false, svc.MutexName);
                    if (m.WaitOne(5000))
                    {
                        acquiredEvent.Set();
                        // Sai da thread intencionalmente sem ReleaseMutex para simular crash de processo
                    }
                }));
                abandoner.Start();
                Assert.True(acquiredEvent.Wait(5000), "Thread deveria adquirir o Mutex antes de abandonar.");
                abandoner.Join(5000);
                acquiredEvent.Dispose();

                // Load e Save devem recuperar posse do Mutex abandonado, validar integridade e operar normalmente
                ConfigLoadResult res = svc.LoadWithDiagnostics();
                Assert.Equal(ConfigLoadSource.Primary, res.Source, "Load apos Mutex abandonado deve recuperar posse e validar integridade.");
                Assert.Equal(77.0, res.Config.AutoCleanRamThreshold, "Configuracao deve permanecer integra.");

                res.Config.AutoCleanRamThreshold = 85;
                Assert.True(svc.Save(res.Config), "Save apos Mutex abandonado deve suceder normalmente.");
                Assert.Equal(85.0, svc.Load().AutoCleanRamThreshold, "Novo valor salvo deve ser persistido.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        // =====================================================================
        // Regressoes da Etapa 3.3 (AUD3.2-CONC-01, AUD3.2-CONC-02, AUD3.2-SEC-01)
        // =====================================================================

        private static string GetSystemReductAssemblyPath()
        {
            return typeof(ConfigService).Assembly.Location;
        }

        private static void Conc01_TwoRealProcesses_TimeoutFallbackCannotOverwriteValidConfig()
        {
            string dir = CreateIsolatedTempDir();
            string marker = Path.Combine(Path.GetTempPath(), "SystemReduct_C01Marker_" + Guid.NewGuid().ToString("N") + ".txt");
            try
            {
                ConfigService svcA = new ConfigService(dir, null, 200);
                string exePath = GetSystemReductAssemblyPath();
                string psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                if (!File.Exists(psExe))
                {
                    throw new TestSkippedException("powershell.exe nao encontrado em System32.");
                }

                // Processo B (processo filho real do Windows) segura o Mutex de ConfigService,
                // sinaliza via marker, aguarda 700ms, grava AutoCleanRamThreshold=92 e libera o Mutex.
                string childScript =
                    "[System.Reflection.Assembly]::LoadFrom('" + exePath.Replace("'", "''") + "') | Out-Null; " +
                    "$s = New-Object SystemReduct.Services.ConfigService('" + dir.Replace("'", "''") + "'); " +
                    "$m = New-Object System.Threading.Mutex($false, $s.MutexName); " +
                    "if ($m.WaitOne(5000)) { try { " +
                    "[IO.File]::WriteAllText('" + marker.Replace("'", "''") + "', 'HELD'); " +
                    "Start-Sleep -Milliseconds 700; " +
                    "$c = New-Object SystemReduct.Services.AppConfig; $c.AutoCleanRamThreshold = 92; " +
                    "$null = $s.Save($c); " +
                    "} finally { $m.ReleaseMutex(); $m.Dispose(); } }";

                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = psExe;
                psi.Arguments = "-NoProfile -NonInteractive -Command \"" + childScript.Replace("\"", "\\\"") + "\"";
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;

                using (Process child = Process.Start(psi))
                {
                    bool markerReady = false;
                    for (int i = 0; i < 60; i++)
                    {
                        if (File.Exists(marker)) { markerReady = true; break; }
                        Thread.Sleep(100);
                    }
                    Assert.True(markerReady, "Processo filho deveria adquirir o Mutex e criar marcador.");

                    // Processo A tenta Load sob timeout do Mutex -> recebe FallbackDefaults NAO sincronizado
                    ConfigLoadResult resA = svcA.LoadWithDiagnostics();
                    Assert.Equal(ConfigLoadSource.FallbackDefaults, resA.Source, "Load sob timeout deve retornar FallbackDefaults.");
                    Assert.Equal(ConfigSyncState.UnsyncedFallback, resA.Config.SyncState, "Fallback de timeout DEVE ter SyncState=UnsyncedFallback.");

                    // Aguarda Processo B concluir gravacao (92) e liberar o Mutex
                    Assert.True(child.WaitForExit(10000), "Processo filho deveria concluir dentro do timeout.");
                    Assert.Equal(0, child.ExitCode, "Processo filho deveria encerrar com codigo 0: " + child.StandardError.ReadToEnd());

                    // Confirma que Processo B realmente gravou 92
                    Assert.Equal(92.0, svcA.Load().AutoCleanRamThreshold, "Processo B deveria ter gravado AutoCleanRamThreshold=92.");

                    // Altera manualmente propriedades do objeto fallback e tenta salvar -> DEVE ser rejeitado!
                    resA.Config.AutoCleanRamThreshold = 61;
                    resA.Config.ProcessRules.Add(new ProcessRule { ProcessName = "stale_fallback_rule", EcoQoS = true });
                    string err1;
                    Assert.False(svcA.Save(resA.Config, out err1), "Save de FallbackDefaults de timeout DEVE ser rejeitado (AUD3.2-CONC-01).");
                    Assert.NotNull(err1, "Erro diagnostico deve ser informado.");

                    // Chamada repetida com o mesmo objeto fallback -> continua rejeitada!
                    string err2;
                    Assert.False(svcA.Save(resA.Config, out err2), "Segunda tentativa de Save com o mesmo objeto fallback tambem DEVE ser rejeitada.");

                    // Tentativa de contorno via Clone() -> SyncState preservado, continua rejeitada!
                    AppConfig clonedFallback = resA.Config.Clone();
                    Assert.Equal(ConfigSyncState.UnsyncedFallback, clonedFallback.SyncState, "Clone() deve preservar SyncState=UnsyncedFallback.");
                    string err3;
                    Assert.False(svcA.Save(clonedFallback, out err3), "Clone de objeto fallback tambem NAO pode sobrescrever configuracao valida.");

                    // Valor gravado pelo Processo B (92) permanece 100% preservado no disco
                    AppConfig finalDisk = svcA.Load();
                    Assert.Equal(92.0, finalDisk.AutoCleanRamThreshold, "Valor de Processo B (92) deve permanecer intacto em disco.");
                    Assert.Equal(0, finalDisk.ProcessRules.Count, "Nenhuma regra do fallback obsoleto pode ter sido persistida.");
                }
            }
            finally
            {
                try { if (File.Exists(marker)) File.Delete(marker); } catch { }
                CleanupDir(dir);
            }
        }

        private static void Conc01_TransientReadErrorFallback_CannotOverwriteValidConfig()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svc = new ConfigService(dir);
                AppConfig valid = new AppConfig();
                valid.AutoCleanRamThreshold = 89;
                valid.ProcessRules.Add(new ProcessRule { ProcessName = "locked_valid_app", EcoQoS = true });
                Assert.True(svc.Save(valid), "Save inicial valido.");

                ConfigLoadResult lockedRes;
                // Bloqueia config.json exclusivamente (simula erro transitorio ERROR_SHARING_VIOLATION de antivirus/leitor)
                using (FileStream exclusiveLock = new FileStream(svc.ConfigPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    lockedRes = svc.LoadWithDiagnostics();
                }

                Assert.Equal(ConfigLoadSource.FallbackDefaults, lockedRes.Source, "Erro transitorio de leitura deve retornar FallbackDefaults.");
                Assert.Equal(ConfigSyncState.UnsyncedFallback, lockedRes.Config.SyncState, "Fallback por erro transitorio DEVE ter SyncState=UnsyncedFallback.");
                Assert.Equal(0, Directory.GetFiles(dir, "*corrupt*").Length, "Erro transitorio de leitura NAO pode mover config.json valido para quarentena.");

                // Mesmo apos liberacao do lock e modificacao de propriedades, o objeto fallback NAO pode sobrescrever o disco
                lockedRes.Config.AutoCleanRamThreshold = 64;
                string err;
                Assert.False(svc.Save(lockedRes.Config, out err), "Fallback por erro transitorio NAO pode sobrescrever configuracao valida.");

                AppConfig afterDisk = svc.Load();
                Assert.Equal(89.0, afterDisk.AutoCleanRamThreshold, "Configuracao original (89) deve permanecer intacta.");
                Assert.Equal(1, afterDisk.ProcessRules.Count, "Regra original deve permanecer intacta.");
                Assert.Equal("locked_valid_app", afterDisk.ProcessRules[0].ProcessName, "Regra locked_valid_app deve permanecer intacta.");
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void Conc01_AbsentOnDiskWithoutFingerprint_BlockedWhenValidFileAppears_AndAllowedWhenStillAbsent()
        {
            // Subcaso A: Load apos corrupcao total -> AbsentOnDisk sem fingerprint; outro processo grava valido -> Save bloqueado
            string dirA = CreateIsolatedTempDir();
            try
            {
                ConfigService svcA = new ConfigService(dirA);
                File.WriteAllText(svcA.ConfigPath, "{ corrompido_sem_bak");

                ConfigLoadResult resA = svcA.LoadWithDiagnostics();
                Assert.Equal(ConfigLoadSource.FallbackDefaults, resA.Source, "Sem backup valido, origem deve ser FallbackDefaults.");
                Assert.Equal(ConfigSyncState.AbsentOnDisk, resA.Config.SyncState, "Apos quarentena sem arquivo restante, SyncState deve ser AbsentOnDisk.");
                Assert.True(string.IsNullOrEmpty(resA.Config.LoadedDiskFingerprint), "Sem arquivo em disco, LoadedDiskFingerprint deve ser nulo.");

                // Simula outro processo gravando configuracao valida enquanto A possui objeto AbsentOnDisk sem fingerprint
                File.WriteAllText(
                    svcA.ConfigPath,
                    "{\"SchemaVersion\":2,\"AutoCleanRamThreshold\":94,\"ProBalanceThreshold\":30,\"ProcessRules\":[]}",
                    new UTF8Encoding(false));

                resA.Config.AutoCleanRamThreshold = 68;
                string err;
                Assert.False(svcA.Save(resA.Config, out err), "Objeto AbsentOnDisk (sem fingerprint) DEVE ser bloqueado quando arquivo valido aparece em disco.");
                Assert.Equal(94.0, svcA.Load().AutoCleanRamThreshold, "Configuracao valida (94) gravada externamente deve permanecer intacta.");
            }
            finally
            {
                CleanupDir(dirA);
            }

            // Subcaso B: Recuperacao legitima apos corrupcao quando disco continua sem arquivo -> Save permitido!
            string dirB = CreateIsolatedTempDir();
            try
            {
                ConfigService svcB = new ConfigService(dirB);
                File.WriteAllText(svcB.ConfigPath, "{ corrompido_recuperavel");

                ConfigLoadResult resB = svcB.LoadWithDiagnostics();
                Assert.Equal(ConfigSyncState.AbsentOnDisk, resB.Config.SyncState, "SyncState deve ser AbsentOnDisk.");
                resB.Config.AutoCleanRamThreshold = 76;
                Assert.True(svcB.Save(resB.Config), "Save de objeto AbsentOnDisk deve suceder quando nenhum arquivo valido concorrente foi criado.");
                Assert.Equal(ConfigSyncState.SyncedWithDisk, resB.Config.SyncState, "Apos Save bem-sucedido, SyncState deve evoluir para SyncedWithDisk.");
                Assert.True(!string.IsNullOrEmpty(resB.Config.LoadedDiskFingerprint), "Apos Save, fingerprint SHA-256 deve estar preenchido.");
                Assert.Equal(76.0, svcB.Load().AutoCleanRamThreshold, "Valor salvo apos recuperacao deve estar persistido.");
            }
            finally
            {
                CleanupDir(dirB);
            }
        }

        private static void Conc02_CrossProcessMutex_AppliesUserOnlyDaclAndMediumIntegrityLabelAndAllowsRepeatedOpen()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService svc1 = new ConfigService(dir);
                ConfigService svc2 = new ConfigService(dir);

                // 1. Verifica DACL BINARIA (via SecurityIdentifier.Equals, imune a aliases SDDL como LA) e Mandatory Integrity Label no kernel
                string kernelSddl;
                bool grantsUser;
                bool hasUnauthorized;
                bool labelBlocks;
                string inspectErr;
                Assert.True(
                    ConfigService.TryInspectCrossProcessMutexSecurity(
                        svc1.MutexName,
                        out kernelSddl,
                        out grantsUser,
                        out hasUnauthorized,
                        out labelBlocks,
                        out inspectErr),
                    "TryInspectCrossProcessMutexSecurity falhou: " + (inspectErr ?? ""));

                Assert.True(grantsUser, "DACL binaria efetiva do Mutex deve conceder SYNCHRONIZE|MODIFY ao SID do usuario atual. SDDL=" + kernelSddl);
                Assert.False(hasUnauthorized, "DACL binaria do Mutex NAO pode conceder permissoes amplas/nao autorizadas. SDDL=" + kernelSddl);
                Assert.False(labelBlocks, "Mandatory Integrity Label efetiva no kernel deve permitir acesso Medium (ME ou LW), nunca HI/SI. SDDL=" + kernelSddl);

                // 2. Abertura repetida e concorrente no mesmo nivel de integridade (sem UnauthorizedAccessException)
                Assert.True(svc1.Save(new AppConfig { AutoCleanRamThreshold = 73 }), "Save 1 deve suceder.");
                AppConfig snap = svc2.Load();
                snap.AutoCleanRamThreshold = 84;
                Assert.True(svc2.Save(snap), "Save 2 via segunda instancia deve suceder.");

                // 3. Dois processos reais no mesmo nivel de integridade compartilhando o mesmo Mutex
                string exePath = GetSystemReductAssemblyPath();
                string psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
                if (File.Exists(psExe))
                {
                    string childCmd =
                        "[System.Reflection.Assembly]::LoadFrom('" + exePath.Replace("'", "''") + "') | Out-Null; " +
                        "$s = New-Object SystemReduct.Services.ConfigService('" + dir.Replace("'", "''") + "'); " +
                        "$c = $s.Load(); $c.AutoCleanRamThreshold = 90; " +
                        "if (-not $s.Save($c)) { exit 2 }";

                    ProcessStartInfo psi = new ProcessStartInfo();
                    psi.FileName = psExe;
                    psi.Arguments = "-NoProfile -NonInteractive -Command \"" + childCmd.Replace("\"", "\\\"") + "\"";
                    psi.UseShellExecute = false;
                    psi.CreateNoWindow = true;
                    psi.RedirectStandardError = true;
                    using (Process child = Process.Start(psi))
                    {
                        Assert.True(child.WaitForExit(10000), "Processo filho deve concluir.");
                        Assert.Equal(0, child.ExitCode, "Processo filho deve abrir Mutex e salvar com sucesso: " + child.StandardError.ReadToEnd());
                    }
                    Assert.Equal(90.0, svc1.Load().AutoCleanRamThreshold, "Valor salvo pelo segundo processo real deve ser visivel.");
                }
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void Conc02_AtomicMutexCreation_ValidatesIntegrityLevelAndRepeatedOpen()
        {
            uint rid;
            string levelName;
            Assert.True(
                Kernel32Api.TryGetCurrentProcessIntegrityLevel(out rid, out levelName),
                "TryGetCurrentProcessIntegrityLevel deve identificar o nivel real de integridade do processo atual.");
            Assert.True(rid >= Kernel32Api.SECURITY_MANDATORY_LOW_RID, "RID de integridade deve ser valido (>= Low).");

            string currentSid = WindowsIdentity.GetCurrent().User.Value;
            string mutexName = "Local\\SystemReduct_AtomicTest_" + Guid.NewGuid().ToString("N");

            SafeWaitHandle h1 = null;
            SafeWaitHandle h2 = null;
            try
            {
                bool created1;
                int err1;
                Assert.True(
                    Kernel32Api.TryCreateCrossProcessMutexAtomic(mutexName, currentSid, out h1, out created1, out err1),
                    "Criacao atomica inicial do Mutex falhou (Win32=" + err1 + ").");
                Assert.True(created1, "Primeira criacao deve reportar createdNew=true.");

                byte[] sdBinary;
                string sddl;
                int sddlErr;
                Assert.True(
                    Kernel32Api.TryGetKernelObjectSecurityInfo(h1.DangerousGetHandle(), out sdBinary, out sddl, out sddlErr),
                    "Leitura do descritor binario/SDDL efetivo no kernel falhou (Win32=" + sddlErr + ").");

                bool grantsUser;
                bool hasUnauthorized;
                bool labelBlocks;
                string evalDiag;
                SecurityIdentifier currentUserSid = WindowsIdentity.GetCurrent().User;
                Assert.True(
                    Kernel32Api.EvaluateMutexSecurityDescriptor(
                        sdBinary,
                        sddl,
                        currentUserSid,
                        out grantsUser,
                        out hasUnauthorized,
                        out labelBlocks,
                        out evalDiag),
                    "Avaliacao binaria do descritor atomico falhou: " + (evalDiag ?? "") + " SDDL=" + sddl);

                Assert.True(grantsUser, "DACL binaria atomica deve conceder acesso ao SID do usuario atual (inclusive quando SDDL usar alias LA). SDDL=" + sddl);
                Assert.False(hasUnauthorized, "DACL binaria atomica nao pode conceder acesso amplo. SDDL=" + sddl);
                Assert.False(labelBlocks, "Integrity Label atomica nao pode bloquear Medium. SDDL=" + sddl);

                if (rid >= Kernel32Api.SECURITY_MANDATORY_MEDIUM_RID)
                {
                    Assert.Contains(";ME)", sddl, "Em processo Medium/High, criacao atomica DEVE aplicar Mandatory Integrity Label Medium (ME). SDDL=" + sddl);
                }
                else
                {
                    Assert.Contains(";LW)", sddl, "Em sandbox Low Integrity, criacao atomica deve aplicar label LW. SDDL=" + sddl);
                }

                // Segunda chamada atomica para o mesmo nome deve abrir existente com createdNew=false
                bool created2;
                int err2;
                Assert.True(
                    Kernel32Api.TryCreateCrossProcessMutexAtomic(mutexName, currentSid, out h2, out created2, out err2),
                    "Segunda abertura atomica falhou (Win32=" + err2 + ").");
                Assert.False(created2, "Segunda chamada deve reportar createdNew=false (ERROR_ALREADY_EXISTS).");

                // Abertura via privilegio minimo (OpenExisting Synchronize | Modify) deve suceder
                using (Mutex opened = Mutex.OpenExisting(mutexName, MutexRights.Synchronize | MutexRights.Modify))
                {
                    bool acquired = opened.WaitOne(1000);
                    Assert.True(acquired, "OpenExisting deve adquirir o Mutex atomico.");
                    opened.ReleaseMutex();
                }
            }
            finally
            {
                if (h2 != null) h2.Dispose();
                if (h1 != null) h1.Dispose();
            }
        }

        private static void Conc02_BinaryDaclInspection_HandlesSddlAliasesLaDenyAndBroadPermissions()
        {
            // 1. Reproducao exata do SDDL retornado pelo Windows Server 2025 (Builtin Administrator -500 -> alias 'LA'):
            //    'D:(A;;0x1f0001;;;LA)S:AI(ML;;NW;;;ME)'
            const string laSddl = "D:(A;;0x1f0001;;;LA)S:AI(ML;;NW;;;ME)";
            byte[] laBinary = ConvertSddlToBinary(laSddl);
            RawSecurityDescriptor laRsd = new RawSecurityDescriptor(laBinary, 0);
            CommonAce laAce = laRsd.DiscretionaryAcl[0] as CommonAce;
            Assert.NotNull(laAce, "Descritor binario de LA deve conter CommonAce.");
            SecurityIdentifier localAdminSid = laAce.SecurityIdentifier;
            Assert.True(localAdminSid.Value.EndsWith("-500", StringComparison.Ordinal), "Alias SDDL 'LA' deve decodificar para SID terminado em -500.");

            bool grants;
            bool unauth;
            bool blocksMed;
            string diag;
            Assert.True(
                Kernel32Api.EvaluateMutexSecurityDescriptor(laBinary, laSddl, localAdminSid, out grants, out unauth, out blocksMed, out diag),
                "Inspecao binaria DEVE aprovar SDDL com alias LA quando comparado com o SID -500 real: " + (diag ?? ""));
            Assert.True(grants, "LA deve conceder direitos requeridos ao SID -500.");
            Assert.False(unauth, "LA exclusivo nao possui acesso amplo.");
            Assert.False(blocksMed, "Label ME nao bloqueia Medium.");

            // 2. ACE Deny antes de Allow para o mesmo usuario deve ser rejeitada
            string userSidStr = WindowsIdentity.GetCurrent().User.Value;
            SecurityIdentifier userSid = WindowsIdentity.GetCurrent().User;
            string denySddl = "D:(D;;0x00100001;;;" + userSidStr + ")(A;;0x1f0001;;;" + userSidStr + ")S:(ML;;NW;;;ME)";
            Assert.False(
                Kernel32Api.EvaluateMutexSecurityDescriptor(ConvertSddlToBinary(denySddl), denySddl, userSid, out grants, out unauth, out blocksMed, out diag),
                "ACE Deny precedendo Allow deve impedir aprovacao do descritor.");
            Assert.False(grants, "grantsExpectedUser deve ser false quando negado por Deny ACE.");

            // 3. Permissoes amplas nao autorizadas (Everyone WD, Authenticated Users AU, Builtin Users BU, e herdada ID para WD) devem ser rejeitadas
            string[] broadSddls = new string[]
            {
                "D:(A;;0x1f0001;;;" + userSidStr + ")(A;;0x1f0001;;;WD)S:(ML;;NW;;;ME)",
                "D:(A;;0x1f0001;;;" + userSidStr + ")(A;;0x00100001;;;AU)S:(ML;;NW;;;ME)",
                "D:(A;;0x1f0001;;;" + userSidStr + ")(A;;0x00100001;;;BU)S:(ML;;NW;;;ME)",
                "D:AI(A;;0x1f0001;;;" + userSidStr + ")(A;ID;0x00100001;;;WD)S:(ML;;NW;;;ME)"
            };
            for (int i = 0; i < broadSddls.Length; i++)
            {
                Assert.False(
                    Kernel32Api.EvaluateMutexSecurityDescriptor(ConvertSddlToBinary(broadSddls[i]), broadSddls[i], userSid, out grants, out unauth, out blocksMed, out diag),
                    "Permissao ampla nao autorizada deve ser rejeitada (caso " + i + ").");
                Assert.True(unauth, "hasUnauthorizedAccess deve ser true para permissao ampla (caso " + i + ").");
            }

            // 4. ACE herdada para LocalSystem (SY) + usuario esperado deve ser aceita (comportamento de sandbox/sessao)
            string inheritedSySddl = "D:AI(A;;0x1f0001;;;" + userSidStr + ")(A;ID;0x1f0001;;;SY)S:(ML;;NW;;;ME)";
            Assert.True(
                Kernel32Api.EvaluateMutexSecurityDescriptor(ConvertSddlToBinary(inheritedSySddl), inheritedSySddl, userSid, out grants, out unauth, out blocksMed, out diag),
                "ACE herdada apenas para LocalSystem (SY) + usuario atual deve ser aceita: " + (diag ?? ""));

            // 5. Mandatory Integrity Label High (HI) ou ausente deve ser rejeitada (fail-closed)
            string hiSddl = "D:(A;;0x1f0001;;;" + userSidStr + ")S:(ML;;NW;;;HI)";
            Assert.False(
                Kernel32Api.EvaluateMutexSecurityDescriptor(ConvertSddlToBinary(hiSddl), hiSddl, userSid, out grants, out unauth, out blocksMed, out diag),
                "Label High (HI) deve ser rejeitada.");
            Assert.True(blocksMed, "labelBlocksMedium deve ser true para HI.");

            string noLabelSddl = "D:(A;;0x1f0001;;;" + userSidStr + ")";
            Assert.False(
                Kernel32Api.EvaluateMutexSecurityDescriptor(ConvertSddlToBinary(noLabelSddl), noLabelSddl, userSid, out grants, out unauth, out blocksMed, out diag),
                "Ausencia de Mandatory Integrity Label deve falhar fechado.");
            Assert.True(blocksMed, "labelBlocksMedium deve ser true quando label ausente.");

            // 6. DACL nula (sem protecao) deve ser rejeitada (fail-closed)
            RawSecurityDescriptor nullDaclRsd = new RawSecurityDescriptor(ControlFlags.None, userSid, userSid, null, null);
            byte[] nullDaclBytes = new byte[nullDaclRsd.BinaryLength];
            nullDaclRsd.GetBinaryForm(nullDaclBytes, 0);
            Assert.False(
                Kernel32Api.EvaluateMutexSecurityDescriptor(nullDaclBytes, "S:(ML;;NW;;;ME)", userSid, out grants, out unauth, out blocksMed, out diag),
                "DACL nula deve ser rejeitada em modo fail-closed.");
            Assert.True(unauth, "DACL nula deve sinalizar hasUnauthorizedAccess=true.");
        }

        private static byte[] ConvertSddlToBinary(string sddl)
        {
            IntPtr pSd;
            uint sdSize;
            Assert.True(
                Kernel32Api.ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, 1, out pSd, out sdSize) && pSd != IntPtr.Zero,
                "ConvertStringSecurityDescriptorToSecurityDescriptorW falhou para SDDL: " + sddl);
            try
            {
                byte[] bytes = new byte[sdSize];
                Marshal.Copy(pSd, bytes, 0, (int)sdSize);
                return bytes;
            }
            finally
            {
                Kernel32Api.LocalFree(pSd);
            }
        }

        private static void Conc02_MutexAccessDenied_FailsClosedWithoutMutatingDisk()
        {
            string dir = CreateIsolatedTempDir();
            try
            {
                ConfigService prep = new ConfigService(dir);
                Assert.True(prep.Save(new AppConfig { AutoCleanRamThreshold = 81 }), "Save inicial.");
                const string corruptBytes = "{ corrompido_com_mutex_negado";
                File.WriteAllText(prep.ConfigPath, corruptBytes);

                // Cria o Mutex explicitamente negando Synchronize|Modify ao usuario atual para simular falha de ACL
                SecurityIdentifier currentUser = WindowsIdentity.GetCurrent().User;
                MutexSecurity denySec = new MutexSecurity();
                denySec.AddAccessRule(new MutexAccessRule(
                    currentUser,
                    MutexRights.Synchronize | MutexRights.Modify,
                    AccessControlType.Deny));

                bool created;
                using (Mutex lockedMutex = new Mutex(false, prep.MutexName, out created, denySec))
                {
                    Assert.True(created, "Mutex de teste restrito deveria ser criado.");

                    ConfigService svc = new ConfigService(dir, null, 200);
                    string saveErr;
                    bool saved = svc.Save(new AppConfig { AutoCleanRamThreshold = 88 }, out saveErr);
                    Assert.False(saved, "Save DEVE falhar fechado (fail-closed) quando Mutex retorna UnauthorizedAccessException.");
                    Assert.NotNull(saveErr, "Erro de permissao do Mutex deve ser reportado.");
                    Assert.Equal(corruptBytes, File.ReadAllText(svc.ConfigPath), "Save fail-closed nao pode modificar config.json.");
                    Assert.Equal(0, Directory.GetFiles(dir, "*.tmp").Length, "Nenhum .tmp pode ser criado em falha de Mutex.");

                    ConfigLoadResult loadRes = svc.LoadWithDiagnostics();
                    Assert.Equal(ConfigSyncState.UnsyncedFallback, loadRes.Config.SyncState, "Load em falha de Mutex deve marcar UnsyncedFallback.");
                    Assert.Equal(0, Directory.GetFiles(dir, "*corrupt*").Length, "Load em falha de Mutex NAO pode executar quarentena.");
                    Assert.Equal(corruptBytes, File.ReadAllText(svc.ConfigPath), "Arquivo original deve permanecer intocado.");
                }
            }
            finally
            {
                CleanupDir(dir);
            }
        }

        private static void Conc02_HighMediumIntegrityMutexSharing_Conditional()
        {
            uint currentRid;
            string currentLevel;
            bool gotIntegrity = Kernel32Api.TryGetCurrentProcessIntegrityLevel(out currentRid, out currentLevel);
            if (!gotIntegrity || currentRid < Kernel32Api.SECURITY_MANDATORY_HIGH_RID)
            {
                throw new TestSkippedException(
                    string.Format(
                        "Sessao atual executa em integridade {0} (RID=0x{1:X}); validacao bidirecional real High <-> Medium requer processo elevado High Integrity (RID>=0x3000).",
                        currentLevel,
                        currentRid));
            }

            string exePath = GetSystemReductAssemblyPath();
            string psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            if (!File.Exists(psExe))
            {
                throw new TestSkippedException("powershell.exe nao encontrado em System32.");
            }

            Console.WriteLine(string.Format(
                "       [HIGH<->MEDIUM] Processo principal: Integrity={0} (RID=0x{1:X}), User={2}",
                currentLevel,
                currentRid,
                WindowsIdentity.GetCurrent().User.Value));

            // =========================================================================
            // CENARIO A (Sentido 1): Processo HIGH cria e mantem o Mutex -> Processo MEDIUM tenta adquirir
            // =========================================================================
            string dir1 = CreateIsolatedTempDir();
            try
            {
                ConfigService highSvc1 = new ConfigService(dir1, null, 250);
                string highSddl;
                string sddlErr;
                Assert.True(
                    ConfigService.TryInspectCrossProcessMutexSecurity(highSvc1.MutexName, out highSddl, out sddlErr),
                    "Inspecao SDDL/binaria do Mutex em processo High falhou: " + (sddlErr ?? ""));
                Assert.Contains(";ME)", highSddl, "Mutex criado por High Integrity DEVE ter label Medium (ME). SDDL=" + highSddl);

                string blockedFlag = Path.Combine(dir1, "s1_medium_blocked.txt");
                string releaseFlag = Path.Combine(dir1, "s1_high_released.txt");
                string ridFile1 = Path.Combine(dir1, "s1_medium_rid.txt");
                string errFile1 = Path.Combine(dir1, "s1_medium_err.txt");

                SafeWaitHandle hHighMutex;
                bool createdNew;
                int createErr;
                Assert.True(
                    Kernel32Api.TryCreateCrossProcessMutexAtomic(
                        highSvc1.MutexName,
                        WindowsIdentity.GetCurrent().User.Value,
                        out hHighMutex,
                        out createdNew,
                        out createErr),
                    "High deveria criar/abrir Mutex atomico (Win32=" + createErr + ").");

                using (Mutex highMutex = WrapSafeWaitHandleAsMutex(hHighMutex))
                {
                    Assert.True(highMutex.WaitOne(5000), "High deveria adquirir o Mutex no Cenario A.");
                    bool released = false;
                    try
                    {
                        string medScript1 =
                            "try {\r\n" +
                            BuildChildIntegrityPreamble(exePath, ridFile1) +
                            "$s = New-Object SystemReduct.Services.ConfigService('" + dir1.Replace("'", "''") + "', $null, 250)\r\n" +
                            "$err = $null; $c1 = New-Object SystemReduct.Services.AppConfig; $c1.AutoCleanRamThreshold = 66\r\n" +
                            "$okBlocked = $s.Save($c1, [ref]$err)\r\n" +
                            "if ($okBlocked) { throw 'Medium entrou na regiao critica enquanto High mantinha o Mutex!' }\r\n" +
                            "if ([string]::IsNullOrEmpty($err) -or ($err.IndexOf('Timeout', [StringComparison]::OrdinalIgnoreCase) -lt 0)) { throw ('Erro inesperado no bloqueio: ' + $err) }\r\n" +
                            "[IO.File]::WriteAllText('" + blockedFlag.Replace("'", "''") + "', $err)\r\n" +
                            "for ($i = 0; $i -lt 150 -and -not (Test-Path '" + releaseFlag.Replace("'", "''") + "'); $i++) { Start-Sleep -Milliseconds 100 }\r\n" +
                            "if (-not (Test-Path '" + releaseFlag.Replace("'", "''") + "')) { throw 'Timeout aguardando liberacao do Mutex pelo processo High.' }\r\n" +
                            "$c2 = New-Object SystemReduct.Services.AppConfig; $c2.AutoCleanRamThreshold = 88\r\n" +
                            "$err2 = $null; if (-not $s.Save($c2, [ref]$err2)) { throw ('Medium falhou ao salvar apos High liberar Mutex: ' + $err2) }\r\n" +
                            "} catch { [IO.File]::WriteAllText('" + errFile1.Replace("'", "''") + "', $_.Exception.ToString()); exit 3 }\r\n";

                        int medPid1;
                        string launchErr1;
                        int medExit1;
                        using (NativeChildProcess medProc1 = StartMediumIntegrityPowerShell(psExe, dir1, medScript1, out medPid1, out launchErr1))
                        {
                            if (medProc1 == null)
                            {
                                throw new TestSkippedException("Ambiente elevado nao permitiu spawnar processo Medium Integrity via CreateProcessWithTokenW: " + launchErr1);
                            }

                            bool sawBlocked = WaitForFileOrExit(blockedFlag, medProc1, 20000);
                            if (!sawBlocked && File.Exists(errFile1))
                            {
                                Assert.True(false, "Falha no processo Medium (Cenario A): " + File.ReadAllText(errFile1));
                            }
                            Assert.True(sawBlocked, "Processo Medium deveria confirmar bloqueio (Timeout) enquanto High mantinha o Mutex.");

                            // Confirma que Medium nao gravou nada durante a exclusao mutua
                            Assert.False(File.Exists(highSvc1.ConfigPath), "Medium nao pode ter escrito config.json enquanto High mantinha o Mutex.");

                            highMutex.ReleaseMutex();
                            released = true;
                            File.WriteAllText(releaseFlag, "RELEASED");

                            Assert.True(medProc1.WaitForExit(20000), "Processo Medium (Cenario A) deveria encerrar.");
                            medExit1 = medProc1.GetExitCode();
                        }

                        if (medExit1 != 0)
                        {
                            string detail = File.Exists(errFile1) ? File.ReadAllText(errFile1) : ("exitCode=" + medExit1);
                            Assert.True(false, "Processo Medium (Cenario A) falhou: " + detail);
                        }

                        string rid1Text = File.ReadAllText(ridFile1);
                        Assert.Contains("0x2000:Medium:TokenType=1", rid1Text, "Processo filho (Cenario A) deve ter executado com token primario em Medium Integrity (0x2000).");
                        Assert.Equal(88.0, highSvc1.Load().AutoCleanRamThreshold, "High deve ler o valor gravado por Medium apos liberacao.");
                        Console.WriteLine(string.Format(
                            "       [CENARIO A PASS] High (0x{0:X}) bloqueou Medium (PID={1}, {2}) via Mutex ({3}); apos liberacao Medium salvou 88.",
                            currentRid,
                            medPid1,
                            rid1Text,
                            highSddl));
                    }
                    finally
                    {
                        if (!released) { try { highMutex.ReleaseMutex(); } catch { } }
                    }
                }
            }
            finally
            {
                CleanupDir(dir1);
            }

            // =========================================================================
            // CENARIO B (Sentido 2): Processo MEDIUM cria e mantem o Mutex -> Processo HIGH tenta adquirir
            // =========================================================================
            string dir2 = CreateIsolatedTempDir();
            try
            {
                ConfigService highSvc2 = new ConfigService(dir2, null, 250);
                string heldFlag2 = Path.Combine(dir2, "s2_medium_held.txt");
                string highProbedFlag2 = Path.Combine(dir2, "s2_high_probed.txt");
                string ridFile2 = Path.Combine(dir2, "s2_medium_rid.txt");
                string sddlFile2 = Path.Combine(dir2, "s2_medium_sddl.txt");
                string errFile2 = Path.Combine(dir2, "s2_medium_err.txt");

                string medScript2 =
                    "try {\r\n" +
                    BuildChildIntegrityPreamble(exePath, ridFile2) +
                    "$s = New-Object SystemReduct.Services.ConfigService('" + dir2.Replace("'", "''") + "', $null, 250)\r\n" +
                    "$sid = [System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value\r\n" +
                    "$hMed = $null; $cNew = $false; $cErr = 0\r\n" +
                    "if (-not [SystemReduct.Native.Kernel32Api]::TryCreateCrossProcessMutexAtomic($s.MutexName, $sid, [ref]$hMed, [ref]$cNew, [ref]$cErr)) { throw ('Atomic create fail Win32=' + $cErr) }\r\n" +
                    "$sddl = $null; $sErr = 0\r\n" +
                    "$null = [SystemReduct.Native.Kernel32Api]::TryGetKernelObjectSddl($hMed.DangerousGetHandle(), [ref]$sddl, [ref]$sErr)\r\n" +
                    "[IO.File]::WriteAllText('" + sddlFile2.Replace("'", "''") + "', ($sddl + ''))\r\n" +
                    "$m = New-Object System.Threading.Mutex($false); $oldH = $m.SafeWaitHandle; $m.SafeWaitHandle = $hMed; if ($oldH -ne $null) { $oldH.Dispose() }\r\n" +
                    "if (-not $m.WaitOne(5000)) { throw 'Medium nao adquiriu proprio Mutex atomico' }\r\n" +
                    "try {\r\n" +
                    "[IO.File]::WriteAllText('" + heldFlag2.Replace("'", "''") + "', 'HELD')\r\n" +
                    "for ($i = 0; $i -lt 150 -and -not (Test-Path '" + highProbedFlag2.Replace("'", "''") + "'); $i++) { Start-Sleep -Milliseconds 100 }\r\n" +
                    "if (-not (Test-Path '" + highProbedFlag2.Replace("'", "''") + "')) { throw 'Timeout aguardando probe do processo High.' }\r\n" +
                    "$c = New-Object SystemReduct.Services.AppConfig; $c.AutoCleanRamThreshold = 91\r\n" +
                    "$wErr = $null; if (-not $s.Save($c, [ref]$wErr)) { throw ('Medium falhou ao salvar: ' + $wErr) }\r\n" +
                    "} finally { $m.ReleaseMutex(); $m.Dispose() }\r\n" +
                    "} catch { [IO.File]::WriteAllText('" + errFile2.Replace("'", "''") + "', $_.Exception.ToString()); exit 4 }\r\n";

                int medPid2;
                string launchErr2;
                int medExit2;
                using (NativeChildProcess medProc2 = StartMediumIntegrityPowerShell(psExe, dir2, medScript2, out medPid2, out launchErr2))
                {
                    Assert.NotNull(medProc2, "Spawn de processo Medium (Cenario B) falhou: " + launchErr2);

                    bool medHeld = WaitForFileOrExit(heldFlag2, medProc2, 20000);
                    if (!medHeld && File.Exists(errFile2))
                    {
                        Assert.True(false, "Falha no processo Medium (Cenario B): " + File.ReadAllText(errFile2));
                    }
                    Assert.True(medHeld, "Processo Medium deveria criar e segurar o Mutex no Cenario B.");

                    // High tenta salvar enquanto Medium mantem o Mutex -> DEVE ser bloqueado (Timeout)!
                    string highErr;
                    bool highSavedWhileHeld = highSvc2.Save(new AppConfig { AutoCleanRamThreshold = 63 }, out highErr);
                    Assert.False(highSavedWhileHeld, "High NAO pode entrar na regiao critica enquanto Medium mantem o Mutex.");
                    Assert.Contains("Timeout", highErr, "Bloqueio de High deve diagnosticar Timeout.");

                    File.WriteAllText(highProbedFlag2, "PROBED");
                    Assert.True(medProc2.WaitForExit(20000), "Processo Medium (Cenario B) deveria encerrar.");
                    medExit2 = medProc2.GetExitCode();
                }

                if (medExit2 != 0)
                {
                    string detail = File.Exists(errFile2) ? File.ReadAllText(errFile2) : ("exitCode=" + medExit2);
                    Assert.True(false, "Processo Medium (Cenario B) falhou: " + detail);
                }

                string rid2Text = File.ReadAllText(ridFile2);
                string sddl2Text = File.Exists(sddlFile2) ? File.ReadAllText(sddlFile2) : "";
                Assert.Contains("0x2000:Medium:TokenType=1", rid2Text, "Processo filho (Cenario B) deve ter executado com token primario em Medium Integrity (0x2000).");
                AppConfig afterMed = highSvc2.Load();
                Assert.Equal(91.0, afterMed.AutoCleanRamThreshold, "High deve ler valor 91 gravado por Medium.");
                afterMed.AutoCleanRamThreshold = 93;
                Assert.True(highSvc2.Save(afterMed), "High deve conseguir adquirir Mutex e salvar apos Medium liberar.");
                Assert.Equal(93.0, highSvc2.Load().AutoCleanRamThreshold, "Valor 93 gravado por High deve persistir.");
                Console.WriteLine(string.Format(
                    "       [CENARIO B PASS] Medium (PID={0}, {1}) bloqueou High (0x{2:X}) via Mutex ({3}); apos liberacao High leu 91 e salvou 93.",
                    medPid2,
                    rid2Text,
                    currentRid,
                    sddl2Text));
            }
            finally
            {
                CleanupDir(dir2);
            }

            // =========================================================================
            // CENARIO C (Sentido 3): Encerramento inesperado (AbandonedMutexException) Medium -> High
            // =========================================================================
            string dir3 = CreateIsolatedTempDir();
            try
            {
                ConfigService highSvc3 = new ConfigService(dir3, null, 2000);
                Assert.True(highSvc3.Save(new AppConfig { AutoCleanRamThreshold = 78 }), "Save inicial Cenario C.");
                string abFlag3 = Path.Combine(dir3, "s3_abandoned.txt");
                string ridFile3 = Path.Combine(dir3, "s3_medium_rid.txt");
                string errFile3 = Path.Combine(dir3, "s3_medium_err.txt");

                // High mantem um handle watcher aberto (SEM WaitOne) para que o objeto kernel do Mutex
                // sobreviva no estado ABANDONED quando o processo filho Medium encerrar abruptamente.
                SafeWaitHandle hWatch;
                bool wCreated;
                int wErr;
                Assert.True(
                    Kernel32Api.TryCreateCrossProcessMutexAtomic(
                        highSvc3.MutexName,
                        WindowsIdentity.GetCurrent().User.Value,
                        out hWatch,
                        out wCreated,
                        out wErr),
                    "High deveria manter handle watcher aberto para Cenario C (Win32=" + wErr + ").");

                using (Mutex watcherHandle = WrapSafeWaitHandleAsMutex(hWatch))
                {
                    string medScript3 =
                        "try {\r\n" +
                        BuildChildIntegrityPreamble(exePath, ridFile3) +
                        "$s = New-Object SystemReduct.Services.ConfigService('" + dir3.Replace("'", "''") + "')\r\n" +
                        "$m = [System.Threading.Mutex]::OpenExisting($s.MutexName, [System.Security.AccessControl.MutexRights]::Synchronize -bor [System.Security.AccessControl.MutexRights]::Modify)\r\n" +
                        "if ($m.WaitOne(5000)) { [IO.File]::WriteAllText('" + abFlag3.Replace("'", "''") + "', 'ABANDON'); [Environment]::Exit(0) }\r\n" +
                        "throw 'Medium nao adquiriu Mutex para abandonar'\r\n" +
                        "} catch { [IO.File]::WriteAllText('" + errFile3.Replace("'", "''") + "', $_.Exception.ToString()); [Environment]::Exit(5) }\r\n";

                    int medPid3;
                    string launchErr3;
                    int medExit3;
                    using (NativeChildProcess medProc3 = StartMediumIntegrityPowerShell(psExe, dir3, medScript3, out medPid3, out launchErr3))
                    {
                        Assert.NotNull(medProc3, "Spawn de processo Medium (Cenario C) falhou: " + launchErr3);
                        Assert.True(medProc3.WaitForExit(20000), "Processo Medium (Cenario C) deveria encerrar abruptamente.");
                        medExit3 = medProc3.GetExitCode();
                    }

                    if (medExit3 != 0)
                    {
                        string detail = File.Exists(errFile3) ? File.ReadAllText(errFile3) : ("exitCode=" + medExit3);
                        Assert.True(false, "Processo Medium (Cenario C) falhou: " + detail);
                    }

                    string rid3Text = File.ReadAllText(ridFile3);
                    Assert.Contains("0x2000:Medium:TokenType=1", rid3Text, "Processo filho (Cenario C) deve ter executado com token primario em Medium Integrity (0x2000).");
                    Assert.True(File.Exists(abFlag3), "Processo Medium deveria ter adquirido o Mutex antes de abandonar.");

                    ApiLogger.Clear();
                    AppConfig rec3 = highSvc3.Load();
                    Assert.Equal(78.0, rec3.AutoCleanRamThreshold, "High deve recuperar Mutex abandonado por Medium mantendo integridade.");

                    bool sawAbandonedLog = false;
                    List<ApiLogEntry> logEntries = ApiLogger.GetSnapshot();
                    for (int i = 0; i < logEntries.Count; i++)
                    {
                        if (logEntries[i].Result != null &&
                            logEntries[i].Result.IndexOf("Mutex abandonado", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            sawAbandonedLog = true;
                            break;
                        }
                    }
                    Assert.True(sawAbandonedLog, "ConfigService DEVE ter recebido e registrado AbandonedMutexException do processo Medium encerrado abruptamente.");

                    rec3.AutoCleanRamThreshold = 87;
                    Assert.True(highSvc3.Save(rec3), "High deve salvar normalmente apos adquirir Mutex abandonado por Medium.");
                    Assert.Equal(87.0, highSvc3.Load().AutoCleanRamThreshold, "Dados salvos apos recuperacao de abandono devem persistir.");
                    Console.WriteLine(string.Format(
                        "       [CENARIO C PASS] Medium (PID={0}, {1}) abandonou Mutex; High (0x{2:X}) capturou AbandonedMutexException, preservou 78 e salvou 87.",
                        medPid3,
                        rid3Text,
                        currentRid));
                }
            }
            finally
            {
                CleanupDir(dir3);
            }
        }

        private static string BuildChildIntegrityPreamble(string exePath, string ridFile)
        {
            return
                "[System.Reflection.Assembly]::LoadFrom('" + exePath.Replace("'", "''") + "') | Out-Null\r\n" +
                "$rid = [uint32]0; $lvl = ''\r\n" +
                "$okI = [SystemReduct.Native.Kernel32Api]::TryGetCurrentProcessIntegrityLevel([ref]$rid, [ref]$lvl)\r\n" +
                "$hTok = [IntPtr]::Zero; $tokType = 0\r\n" +
                "if ([SystemReduct.Native.Kernel32Api]::OpenProcessToken([SystemReduct.Native.Kernel32Api]::GetCurrentProcess(), [SystemReduct.Native.Kernel32Api]::TOKEN_QUERY, [ref]$hTok) -and $hTok -ne [IntPtr]::Zero) {\r\n" +
                "  $buf = [System.Runtime.InteropServices.Marshal]::AllocHGlobal(4)\r\n" +
                "  try { $retLen = [uint32]0; if ([SystemReduct.Native.Kernel32Api]::GetTokenInformation($hTok, 8, $buf, 4, [ref]$retLen)) { $tokType = [System.Runtime.InteropServices.Marshal]::ReadInt32($buf) } }\r\n" +
                "  finally { [System.Runtime.InteropServices.Marshal]::FreeHGlobal($buf); $null = [SystemReduct.Native.Kernel32Api]::CloseHandle($hTok) }\r\n" +
                "}\r\n" +
                "[IO.File]::WriteAllText('" + ridFile.Replace("'", "''") + "', ('0x' + $rid.ToString('X') + ':' + $lvl + ':TokenType=' + $tokType))\r\n" +
                "if (-not $okI) { throw 'Falha ao consultar Integrity Level do processo filho.' }\r\n" +
                "if ($tokType -ne 1) { throw ('Processo filho nao executa com TokenPrimary (TokenType=' + $tokType + ')') }\r\n" +
                "if ($rid -ne 0x2000 -or $rid -ge 0x3000) { throw ('Filho nao executou exatamente em Medium Integrity (0x2000): 0x' + $rid.ToString('X')) }\r\n";
        }

        private static bool WaitForFileOrExit(string path, NativeChildProcess proc, int timeoutMs)
        {
            int waited = 0;
            while (waited < timeoutMs)
            {
                if (File.Exists(path)) return true;
                if (proc != null && proc.HasExited)
                {
                    Thread.Sleep(200);
                    return File.Exists(path);
                }
                Thread.Sleep(50);
                waited += 50;
            }
            return File.Exists(path);
        }

        private static bool TryInspectTokenTypeAndIntegrity(IntPtr hToken, out int tokenType, out uint integrityRid, out string error)
        {
            tokenType = 0;
            integrityRid = 0;
            error = null;

            const int TokenTypeClass = 8;
            IntPtr typeBuf = Marshal.AllocHGlobal(4);
            try
            {
                uint typeRetLen;
                if (!Kernel32Api.GetTokenInformation(hToken, TokenTypeClass, typeBuf, 4, out typeRetLen))
                {
                    int err = Marshal.GetLastWin32Error();
                    error = string.Format("GetTokenInformation(TokenType) falhou (Win32={0} / 0x{1:X8}).", err, unchecked((uint)err));
                    return false;
                }
                tokenType = Marshal.ReadInt32(typeBuf);
            }
            finally
            {
                Marshal.FreeHGlobal(typeBuf);
            }

            uint needed = 0;
            Kernel32Api.GetTokenInformation(hToken, Kernel32Api.TokenIntegrityLevel, IntPtr.Zero, 0, out needed);
            if (needed == 0 || needed > 4096)
            {
                int err = Marshal.GetLastWin32Error();
                error = string.Format("GetTokenInformation(TokenIntegrityLevel size) falhou (Win32={0} / 0x{1:X8}).", err, unchecked((uint)err));
                return false;
            }

            IntPtr ilBuf = Marshal.AllocHGlobal((int)needed);
            try
            {
                uint retLen;
                if (!Kernel32Api.GetTokenInformation(hToken, Kernel32Api.TokenIntegrityLevel, ilBuf, needed, out retLen))
                {
                    int err = Marshal.GetLastWin32Error();
                    error = string.Format("GetTokenInformation(TokenIntegrityLevel) falhou (Win32={0} / 0x{1:X8}).", err, unchecked((uint)err));
                    return false;
                }

                IntPtr pSid = Marshal.ReadIntPtr(ilBuf);
                if (pSid == IntPtr.Zero)
                {
                    error = "TokenIntegrityLevel retornou SID nulo.";
                    return false;
                }

                IntPtr pCount = Kernel32Api.GetSidSubAuthorityCount(pSid);
                if (pCount == IntPtr.Zero)
                {
                    error = "GetSidSubAuthorityCount retornou nulo.";
                    return false;
                }

                byte count = Marshal.ReadByte(pCount);
                if (count == 0)
                {
                    error = "SID de integridade sem sub-autoridades.";
                    return false;
                }

                IntPtr pRid = Kernel32Api.GetSidSubAuthority(pSid, (uint)(count - 1));
                if (pRid == IntPtr.Zero)
                {
                    error = "GetSidSubAuthority retornou nulo.";
                    return false;
                }

                integrityRid = unchecked((uint)Marshal.ReadInt32(pRid));
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(ilBuf);
            }
        }

        private static Mutex WrapSafeWaitHandleAsMutex(SafeWaitHandle handle)
        {
            Mutex m = new Mutex(false);
            SafeWaitHandle old = m.SafeWaitHandle;
            m.SafeWaitHandle = handle;
            if (old != null) old.Dispose();
            return m;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct SID_AND_ATTRIBUTES_TEST
        {
            public IntPtr Sid;
            public uint Attributes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TOKEN_MANDATORY_LABEL_TEST
        {
            public SID_AND_ATTRIBUTES_TEST Label;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO_TEST
        {
            public int cb;
            public string lpReserved;
            public string lpDesktop;
            public string lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION_TEST
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        [DllImport("advapi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool DuplicateTokenEx(
            IntPtr hExistingToken,
            uint dwDesiredAccess,
            IntPtr lpTokenAttributes,
            int ImpersonationLevel,
            int TokenType,
            out IntPtr phNewToken);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool ConvertStringSidToSidW(string StringSid, out IntPtr ptrSid);

        [DllImport("advapi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool SetTokenInformation(
            IntPtr TokenHandle,
            int TokenInformationClass,
            IntPtr TokenInformation,
            uint TokenInformationLength);

        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool CreateProcessWithTokenW(
            IntPtr hToken,
            uint dwLogonFlags,
            string lpApplicationName,
            StringBuilder lpCommandLine,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string lpCurrentDirectory,
            ref STARTUPINFO_TEST lpStartupInfo,
            out PROCESS_INFORMATION_TEST lpProcessInformation);

        [DllImport("advapi32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint GetLengthSid(IntPtr pSid);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

        private sealed class NativeChildProcess : IDisposable
        {
            private const uint WAIT_OBJECT_0 = 0x00000000;
            private const uint WAIT_TIMEOUT = 0x00000102;
            private const uint WAIT_FAILED = 0xFFFFFFFF;
            private const uint INFINITE = 0xFFFFFFFF;
            private const uint STILL_ACTIVE = 259;

            private IntPtr _hProcess;
            private readonly int _pid;
            private bool _disposed;

            public NativeChildProcess(IntPtr ownedProcessHandle, int pid)
            {
                if (ownedProcessHandle == IntPtr.Zero || ownedProcessHandle == Kernel32Api.INVALID_HANDLE_VALUE)
                {
                    throw new ArgumentException("Handle de processo nativo invalido.", "ownedProcessHandle");
                }
                _hProcess = ownedProcessHandle;
                _pid = pid;
            }

            public int Pid
            {
                get { return _pid; }
            }

            public bool HasExited
            {
                get
                {
                    if (_disposed || _hProcess == IntPtr.Zero) return true;
                    uint rc = WaitForSingleObject(_hProcess, 0);
                    if (rc == WAIT_OBJECT_0) return true;
                    if (rc == WAIT_TIMEOUT) return false;
                    int win32Err = Marshal.GetLastWin32Error();
                    throw new InvalidOperationException(string.Format(
                        "WaitForSingleObject(0) falhou para PID={0} (rc=0x{1:X8}, Win32={2} / 0x{3:X8}).",
                        _pid,
                        rc,
                        win32Err,
                        unchecked((uint)win32Err)));
                }
            }

            public bool WaitForExit(int timeoutMs)
            {
                ThrowIfDisposed();
                uint waitMs = timeoutMs < 0 ? INFINITE : (uint)timeoutMs;
                uint rc = WaitForSingleObject(_hProcess, waitMs);
                int win32Err = (rc == WAIT_FAILED) ? Marshal.GetLastWin32Error() : 0;

                if (rc == WAIT_OBJECT_0) return true;
                if (rc == WAIT_TIMEOUT) return false;

                throw new InvalidOperationException(string.Format(
                    "WaitForSingleObject({0}) falhou para PID={1} (rc=0x{2:X8}, Win32={3} / 0x{4:X8}).",
                    timeoutMs,
                    _pid,
                    rc,
                    win32Err,
                    unchecked((uint)win32Err)));
            }

            public int GetExitCode()
            {
                ThrowIfDisposed();
                uint rawCode;
                bool ok = GetExitCodeProcess(_hProcess, out rawCode);
                int win32Err = ok ? 0 : Marshal.GetLastWin32Error();
                if (!ok)
                {
                    throw new InvalidOperationException(string.Format(
                        "GetExitCodeProcess falhou para PID={0} (Win32={1} / 0x{2:X8}).",
                        _pid,
                        win32Err,
                        unchecked((uint)win32Err)));
                }

                if (rawCode == STILL_ACTIVE && !HasExited)
                {
                    throw new InvalidOperationException(string.Format(
                        "Processo filho PID={0} ainda esta em execucao (STILL_ACTIVE).",
                        _pid));
                }

                return unchecked((int)rawCode);
            }

            private void ThrowIfDisposed()
            {
                if (_disposed || _hProcess == IntPtr.Zero)
                {
                    throw new ObjectDisposedException("NativeChildProcess");
                }
            }

            public void Dispose()
            {
                DisposeCore();
                GC.SuppressFinalize(this);
            }

            ~NativeChildProcess()
            {
                DisposeCore();
            }

            private void DisposeCore()
            {
                if (_disposed) return;
                _disposed = true;
                IntPtr h = _hProcess;
                _hProcess = IntPtr.Zero;
                if (h != IntPtr.Zero && h != Kernel32Api.INVALID_HANDLE_VALUE)
                {
                    Kernel32Api.CloseHandle(h);
                }
            }
        }

        private static NativeChildProcess StartMediumIntegrityPowerShell(string psExe, string workDir, string script, out int pid, out string error)
        {
            pid = 0;
            error = null;
            IntPtr hToken = IntPtr.Zero;
            IntPtr hDup = IntPtr.Zero;
            IntPtr pMedSid = IntPtr.Zero;
            IntPtr pTmlBuf = IntPtr.Zero;
            string scriptPath = null;

            try
            {
                const uint TOKEN_DUPLICATE = 0x0002;
                const uint TOKEN_ASSIGN_PRIMARY = 0x0001;
                const uint TOKEN_ADJUST_DEFAULT = 0x0080;
                const uint TOKEN_ADJUST_SESSIONID = 0x0100;
                const uint MAXIMUM_ALLOWED = 0x02000000;
                const uint SE_GROUP_INTEGRITY = 0x00000020;
                const uint CREATE_NO_WINDOW = 0x08000000;
                const int CreateProcessWithTokenMaxCmdChars = 1024;

                if (!Kernel32Api.OpenProcessToken(
                    Kernel32Api.GetCurrentProcess(),
                    TOKEN_DUPLICATE | Kernel32Api.TOKEN_QUERY | TOKEN_ASSIGN_PRIMARY | TOKEN_ADJUST_DEFAULT | TOKEN_ADJUST_SESSIONID,
                    out hToken))
                {
                    int win32Err = Marshal.GetLastWin32Error();
                    error = string.Format("OpenProcessToken falhou (Win32={0} / 0x{1:X8}).", win32Err, unchecked((uint)win32Err));
                    return null;
                }

                if (!DuplicateTokenEx(hToken, MAXIMUM_ALLOWED, IntPtr.Zero, 2, 1, out hDup))
                {
                    int win32Err = Marshal.GetLastWin32Error();
                    error = string.Format("DuplicateTokenEx falhou (Win32={0} / 0x{1:X8}).", win32Err, unchecked((uint)win32Err));
                    return null;
                }

                if (!ConvertStringSidToSidW("S-1-16-8192", out pMedSid) || pMedSid == IntPtr.Zero)
                {
                    int win32Err = Marshal.GetLastWin32Error();
                    error = string.Format("ConvertStringSidToSidW(S-1-16-8192) falhou (Win32={0} / 0x{1:X8}).", win32Err, unchecked((uint)win32Err));
                    return null;
                }

                TOKEN_MANDATORY_LABEL_TEST tml = new TOKEN_MANDATORY_LABEL_TEST();
                tml.Label.Sid = pMedSid;
                tml.Label.Attributes = SE_GROUP_INTEGRITY;

                int tmlSize = Marshal.SizeOf(typeof(TOKEN_MANDATORY_LABEL_TEST));
                uint sidLen = GetLengthSid(pMedSid);
                pTmlBuf = Marshal.AllocHGlobal(tmlSize + (int)sidLen);
                Marshal.StructureToPtr(tml, pTmlBuf, false);

                if (!SetTokenInformation(hDup, Kernel32Api.TokenIntegrityLevel, pTmlBuf, (uint)tmlSize + sidLen))
                {
                    int win32Err = Marshal.GetLastWin32Error();
                    error = string.Format("SetTokenInformation(TokenIntegrityLevel=Medium) falhou (Win32={0} / 0x{1:X8}).", win32Err, unchecked((uint)win32Err));
                    return null;
                }

                int dupTokenType;
                uint dupIntegrityRid;
                string inspectErr;
                if (!TryInspectTokenTypeAndIntegrity(hDup, out dupTokenType, out dupIntegrityRid, out inspectErr))
                {
                    error = "Falha ao validar token duplicado antes de CreateProcessWithTokenW: " + inspectErr;
                    return null;
                }
                if (dupTokenType != 1 || dupIntegrityRid != Kernel32Api.SECURITY_MANDATORY_MEDIUM_RID)
                {
                    error = string.Format(
                        "Token duplicado invalido (esperado TokenPrimary=1 e RID=0x2000; obtido TokenType={0}, RID=0x{1:X}).",
                        dupTokenType,
                        dupIntegrityRid);
                    return null;
                }

                // CreateProcessWithTokenW impoe limite estrito de 1024 caracteres em lpCommandLine
                // (StringCchLengthW retorna STRSAFE_E_INVALID_PARAMETER = 0x80070057 / -2147024809 acima de 1024).
                // Grava o script em arquivo .ps1 no diretorio isolado do teste e passa buffer mutavel (StringBuilder).
                scriptPath = Path.Combine(workDir, "child_medium_" + Guid.NewGuid().ToString("N") + ".ps1");
                File.WriteAllText(scriptPath, script, new UTF8Encoding(true));

                string cmdText = "\"" + psExe + "\" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + scriptPath + "\"";
                if (cmdText.Length > CreateProcessWithTokenMaxCmdChars)
                {
                    try { File.Delete(scriptPath); } catch { }
                    error = string.Format(
                        "lpCommandLine excede o limite maximo de {0} caracteres de CreateProcessWithTokenW (len={1}).",
                        CreateProcessWithTokenMaxCmdChars,
                        cmdText.Length);
                    return null;
                }

                StringBuilder cmdLine = new StringBuilder(cmdText, Math.Max(cmdText.Length + 1, CreateProcessWithTokenMaxCmdChars));

                STARTUPINFO_TEST si = new STARTUPINFO_TEST();
                si.cb = Marshal.SizeOf(typeof(STARTUPINFO_TEST));
                PROCESS_INFORMATION_TEST pi;

                bool created = CreateProcessWithTokenW(
                    hDup,
                    0,
                    psExe,
                    cmdLine,
                    CREATE_NO_WINDOW,
                    IntPtr.Zero,
                    null,
                    ref si,
                    out pi);
                int createErr = created ? 0 : Marshal.GetLastWin32Error();

                if (!created)
                {
                    try { File.Delete(scriptPath); } catch { }
                    error = string.Format(
                        "CreateProcessWithTokenW falhou (Win32={0} / 0x{1:X8}, cmdLen={2}, tokenType={3}, tokenRid=0x{4:X}).",
                        createErr,
                        unchecked((uint)createErr),
                        cmdText.Length,
                        dupTokenType,
                        dupIntegrityRid);
                    return null;
                }

                pid = pi.dwProcessId;
                IntPtr hChildProcess = pi.hProcess;
                IntPtr hChildThread = pi.hThread;
                pi.hProcess = IntPtr.Zero;
                pi.hThread = IntPtr.Zero;

                if (hChildThread != IntPtr.Zero && hChildThread != Kernel32Api.INVALID_HANDLE_VALUE)
                {
                    Kernel32Api.CloseHandle(hChildThread);
                }

                if (hChildProcess == IntPtr.Zero || hChildProcess == Kernel32Api.INVALID_HANDLE_VALUE)
                {
                    error = "CreateProcessWithTokenW retornou sucesso mas sem handle de processo valido.";
                    return null;
                }

                try
                {
                    // Transfere ownership exclusivo de hChildProcess para NativeChildProcess (evita Process.GetProcessById().ExitCode)
                    return new NativeChildProcess(hChildProcess, pid);
                }
                catch
                {
                    Kernel32Api.CloseHandle(hChildProcess);
                    throw;
                }
            }
            catch (Exception ex)
            {
                if (!string.IsNullOrEmpty(scriptPath))
                {
                    try { if (File.Exists(scriptPath)) File.Delete(scriptPath); } catch { }
                }
                error = ex.Message;
                return null;
            }
            finally
            {
                if (pTmlBuf != IntPtr.Zero) Marshal.FreeHGlobal(pTmlBuf);
                if (pMedSid != IntPtr.Zero) Kernel32Api.LocalFree(pMedSid);
                if (hDup != IntPtr.Zero) Kernel32Api.CloseHandle(hDup);
                if (hToken != IntPtr.Zero) Kernel32Api.CloseHandle(hToken);
            }
        }

        private static void Sec01_ConcurrentAncestorSwapAttemptDuringTraversal_NeverWritesOutsideTarget()
        {
            string work = CreateIsolatedTempDir();
            try
            {
                string externalTarget = Path.Combine(work, "external_evil_target");
                Directory.CreateDirectory(externalTarget);

                // Valida previamente que o ambiente permite mklink /J (NTFS real fora do sandbox)
                string probeJunc = Path.Combine(work, "probe_junc");
                string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
                ProcessExecutionResult probe = StartupService.RunProcessWithTimeout(
                    cmdExe,
                    string.Format("/c mklink /J \"{0}\" \"{1}\"", probeJunc, externalTarget),
                    5000);
                if (probe.ExitCode != 0 || !Directory.Exists(probeJunc))
                {
                    throw new TestSkippedException("Ambiente atual nao permitiu criar junction via mklink /J: " + probe.CombinedOutput);
                }
                try { Directory.Delete(probeJunc, false); } catch { }

                // Executa varias rodadas concorrentes: thread atacante tenta renomear o ancestral e colocar junction
                // apontando para externalTarget enquanto a thread principal cria subdiretorios e salva config.json.
                for (int round = 0; round < 6; round++)
                {
                    string anc = Path.Combine(work, "anc_" + round);
                    string movedAnc = Path.Combine(work, "anc_moved_" + round);
                    Directory.CreateDirectory(anc);
                    string targetLeaf = Path.Combine(Path.Combine(anc, "mid_" + round), "leaf_" + round);

                    bool stopAttacker = false;
                    Thread attacker = new Thread(new ThreadStart(delegate
                    {
                        while (!Volatile.Read(ref stopAttacker))
                        {
                            try
                            {
                                if (Directory.Exists(anc) && !Directory.Exists(movedAnc))
                                {
                                    Directory.Move(anc, movedAnc);
                                    StartupService.RunProcessWithTimeout(
                                        cmdExe,
                                        string.Format("/c mklink /J \"{0}\" \"{1}\"", anc, externalTarget),
                                        2000);
                                }
                            }
                            catch
                            {
                                // Bloqueado pelo handle fixado do ancestral no NTFS (comportamento esperado!)
                            }
                            Thread.Sleep(1);
                        }
                    }));

                    attacker.Start();
                    try
                    {
                        ConfigService svc = new ConfigService(targetLeaf);
                        string err;
                        svc.Save(new AppConfig { AutoCleanRamThreshold = 82 }, out err);
                    }
                    finally
                    {
                        Volatile.Write(ref stopAttacker, true);
                        attacker.Join(5000);
                    }

                    // Invariante absoluta: NENHUM diretorio ou arquivo pode ter sido criado dentro de externalTarget!
                    Assert.Equal(0, Directory.GetDirectories(externalTarget).Length, "Nenhum subdiretorio pode ser criado no destino externo da junction (round " + round + ").");
                    Assert.Equal(0, Directory.GetFiles(externalTarget).Length, "Nenhum arquivo pode ser escrito no destino externo da junction (round " + round + ").");
                }
            }
            finally
            {
                CleanupDir(work);
            }
        }

        private static void Sec01_IntermediateComponentFailureAndHandleCleanup_DoesNotLeakHandles()
        {
            string work = CreateIsolatedTempDir();
            try
            {
                // 1. Falha intermediaria: arquivo regular ocupando o lugar de um diretorio ancestral
                string fileBlocker = Path.Combine(work, "not_a_directory");
                File.WriteAllText(fileBlocker, "blocker");
                string blockedPath = Path.Combine(Path.Combine(fileBlocker, "sub"), "leaf");

                ConfigService blockedSvc = new ConfigService(blockedPath);
                string saveErr;
                Assert.False(blockedSvc.Save(new AppConfig(), out saveErr), "Save deve falhar quando componente intermediario e um arquivo.");
                Assert.NotNull(saveErr, "Erro diagnostico deve ser informado.");

                ConfigLoadResult loadRes = blockedSvc.LoadWithDiagnostics();
                Assert.Equal(ConfigLoadSource.FallbackDefaults, loadRes.Source, "Load deve retornar FallbackDefaults quando componente intermediario falha.");
                Assert.Equal(ConfigSyncState.UnsyncedFallback, loadRes.Config.SyncState, "Fallback de erro na cadeia deve ser UnsyncedFallback.");

                // 2. Verifica fechamento deterministico de handles em multiplas iteracoes de sucesso e falha
                int handlesBefore = Process.GetCurrentProcess().HandleCount;
                for (int i = 0; i < 30; i++)
                {
                    string sub = Path.Combine(Path.Combine(work, "iter_" + i), "nested");
                    ConfigService iterSvc = new ConfigService(sub);
                    Assert.True(iterSvc.Save(new AppConfig { AutoCleanRamThreshold = 75 + (i % 10) }), "Save iteracao " + i);
                    AppConfig loaded = iterSvc.Load();
                    Assert.Equal(ConfigSyncState.SyncedWithDisk, loaded.SyncState, "Load iteracao " + i);

                    // Tambem exercita caminho de falha intermediaria no loop
                    string dummyErr;
                    blockedSvc.Save(new AppConfig(), out dummyErr);

                    // Se qualquer handle de diretorio/ancestral tivesse vazado aberto, Directory.Delete falharia no NTFS!
                    Directory.Delete(Path.Combine(work, "iter_" + i), true);
                    Assert.False(Directory.Exists(Path.Combine(work, "iter_" + i)), "Diretorio deveria ser removido imediatamente (zero handle leak).");
                }

                GC.Collect();
                GC.WaitForPendingFinalizers();
                int handlesAfter = Process.GetCurrentProcess().HandleCount;
                // Tolerancia generosa para variacoes do CLR/OS, mas detecta vazamento linear (30 * ~6 handles = 180+)
                Assert.True((handlesAfter - handlesBefore) < 80, string.Format("Possivel vazamento de handles detectado (antes={0}, depois={1}).", handlesBefore, handlesAfter));
            }
            finally
            {
                CleanupDir(work);
            }
        }

        private class FaultInjectingFileOps : IConfigFileOperations
        {
            public bool FailWrite;
            public bool FailReplaceWithIO;
            public bool ThrowPlatformNotSupportedOnReplace;
            public bool FailMoveToConfigPath;

            public void WriteAllBytesWithFlush(string path, byte[] data)
            {
                if (FailWrite)
                {
                    // Simula gravacao parcial seguida de falha de I/O
                    File.WriteAllBytes(path, new byte[] { 0x7B, 0x22 });
                    throw new IOException("Falha simulada durante gravacao em disco.");
                }

                using (FileStream fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.None))
                {
                    fs.Write(data, 0, data.Length);
                    fs.Flush(true);
                }
            }

            public void ReplaceFile(string sourceTempPath, string destinationPath, string backupPath)
            {
                if (ThrowPlatformNotSupportedOnReplace)
                {
                    throw new PlatformNotSupportedException("ReplaceFile simulado como nao suportado.");
                }
                if (FailReplaceWithIO)
                {
                    throw new IOException("Falha simulada durante File.Replace.");
                }
                File.Replace(sourceTempPath, destinationPath, backupPath, true);
            }

            public void MoveFile(string sourcePath, string destinationPath)
            {
                if (FailMoveToConfigPath &&
                    destinationPath.EndsWith("config.json", StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException("Falha simulada ao mover arquivo temporario para config.json.");
                }
                File.Move(sourcePath, destinationPath);
            }

            public void CopyFile(string sourcePath, string destinationPath, bool overwrite)
            {
                File.Copy(sourcePath, destinationPath, overwrite);
            }

            public void DeleteFileIfExists(string path)
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }
    }
}
