using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using SystemReduct.Native;
using SystemReduct.Services;

namespace SystemReduct.Tests
{
    public static class ProcessProtectionTests
    {
        private const string Suite = "ProcessProtectionTests";

        public static void Register(TestRegistry reg)
        {
            // Comportamento atual valido
            reg.AddBehavior(Suite, "IsProtected_BlocksSystemPidsZeroToFour", IsProtected_BlocksSystemPidsZeroToFour);
            reg.AddBehavior(Suite, "IsProtected_BlocksEmptyOrNullName", IsProtected_BlocksEmptyOrNullName);
            reg.AddBehavior(Suite, "IsProtected_BlocksCoreWindowsAndSelfProcesses", IsProtected_BlocksCoreWindowsAndSelfProcesses);
            reg.AddBehavior(Suite, "IsProtected_AllowsNormalUserProcessNames", IsProtected_AllowsNormalUserProcessNames);

            // Regressoes promovidas na Subetapa 4.2 (AUD4-MEM-01)
            reg.AddRegression(Suite, "AUD_SEC_03_ProtectsExtendedWin10Win11AndAntiCheatProcesses", AUD_SEC_03_ProtectsExtendedWin10Win11AndAntiCheatProcesses);
            reg.AddRegression(Suite, "ADD_03_MemoryReducerTrimSingleProcessRejectsProtectedProcess", ADD_03_MemoryReducerTrimSingleProcessRejectsProtectedProcess);

            // Regressoes de seguranca, fallback, concorrencia e descarte do MemoryReducer (Subetapa 4.2)
            reg.AddRegression(Suite, "MemoryReducer_TrimSingleProcess_ExcludesForegroundAndSpoofedAndUnreadableProcesses", MemoryReducer_TrimSingleProcess_ExcludesForegroundAndSpoofedAndUnreadableProcesses);
            reg.AddRegression(Suite, "MemoryReducer_TrimSingleProcess_SucceedsOnDisposableBackgroundChildProcess", MemoryReducer_TrimSingleProcess_SucceedsOnDisposableBackgroundChildProcess);
            reg.AddRegression(Suite, "MemoryReducer_CleanMemory_SkipsIndividualFallbackWhenGlobalWorkingSetsSucceeds", MemoryReducer_CleanMemory_SkipsIndividualFallbackWhenGlobalWorkingSetsSucceeds);
            reg.AddRegression(Suite, "MemoryReducer_CleanMemory_UsesProtectedFallbackOnlyWhenGlobalFails", MemoryReducer_CleanMemory_UsesProtectedFallbackOnlyWhenGlobalFails);
            reg.AddRegression(Suite, "MemoryReducer_CleanMemory_BlocksConcurrentReentryAndRecoversAfterException", MemoryReducer_CleanMemory_BlocksConcurrentReentryAndRecoversAfterException);
            reg.AddRegression(Suite, "MemoryReducer_IsAdministratorAndOperations_DisposeResourcesWithoutHandleLeak", MemoryReducer_IsAdministratorAndOperations_DisposeResourcesWithoutHandleLeak);

            // Regressoes de auditoria independente (Subetapa 4.4: TOCTOU/PID-reuse, path spoofing e corrida em EnsurePrivileges)
            reg.AddRegression(Suite, "MemoryReducer_TrimAndFallback_RejectPidReuseToctouAndPathQualifiedSpoofing", MemoryReducer_TrimAndFallback_RejectPidReuseToctouAndPathQualifiedSpoofing);
            reg.AddRegression(Suite, "MemoryReducer_EnsurePrivileges_ConcurrentCallersWaitUntilCompletion", MemoryReducer_EnsurePrivileges_ConcurrentCallersWaitUntilCompletion);
            reg.AddRegression(Suite, "FIN_AUD4_LOW_02_MemoryReducer_InvalidCreationTime_RejectedFailClosedBeforeTrim", FIN_AUD4_LOW_02_MemoryReducer_InvalidCreationTime_RejectedFailClosedBeforeTrim);
        }

        private static void IsProtected_BlocksSystemPidsZeroToFour()
        {
            Assert.True(ProcessCatalog.IsProtectedSystemProcess("qualquer", 0), "PID 0 deve ser protegido.");
            Assert.True(ProcessCatalog.IsProtectedSystemProcess("qualquer", 4), "PID 4 deve ser protegido.");
            Assert.True(ProcessCatalog.IsProtectedSystemProcess("qualquer", -1), "PID negativo deve ser protegido.");
        }

        private static void IsProtected_BlocksEmptyOrNullName()
        {
            Assert.True(ProcessCatalog.IsProtectedSystemProcess("", 1234), "Nome vazio deve ser protegido.");
            Assert.True(ProcessCatalog.IsProtectedSystemProcess("   ", 1234), "Nome somente espacos deve ser protegido.");
            Assert.True(ProcessCatalog.IsProtectedSystemProcess(null, 1234), "Nome null deve ser protegido.");
            Assert.True(ProcessCatalog.IsProtectedSystemProcess(".exe", 1234), "Apenas extensao .exe deve ser protegido.");
        }

        private static void IsProtected_BlocksCoreWindowsAndSelfProcesses()
        {
            string[] core = new string[] { "System", "csrss", "LSASS", "dwm", "audiodg", "svchost", "explorer", "SystemReduct" };
            for (int i = 0; i < core.Length; i++)
            {
                Assert.True(ProcessCatalog.IsProtectedSystemProcess(core[i], 5000), "Processo critico deveria estar protegido: " + core[i]);
            }
        }

        private static void IsProtected_AllowsNormalUserProcessNames()
        {
            string[] userApps = new string[] { "notepad", "notepad.exe", "chrome", "firefox", "code", "vlc", "steam" };
            for (int i = 0; i < userApps.Length; i++)
            {
                Assert.False(ProcessCatalog.IsProtectedSystemProcess(userApps[i], 5000), "Aplicacao comum de usuario nao deveria ser bloqueada: " + userApps[i]);
            }
        }

        private static void AUD_SEC_03_ProtectsExtendedWin10Win11AndAntiCheatProcesses()
        {
            string[] extended = new string[]
            {
                // Defender / seguranca
                "MsMpEng", "MsMpEng.exe", "NisSrv", "SecurityHealthService", "MpDefenderCoreService", "MsSense", "SgrmBroker", "smartscreen",
                // Windows 10/11 criticos
                "LsaIso", "Secure System", "vmmem", "vmmemWSL", "StartMenuExperienceHost", "ShellExperienceHost", "TextInputHost", "ctfmon", "conhost", "WmiPrvSE", "spoolsv", "RuntimeBroker",
                // Anti-cheats
                "EasyAntiCheat", "EasyAntiCheat_EOS", "BEService", "BEDaisy", "vgc", "vgtray", "FACEITClient", "FACEITService", "PnkBstrA", "PnkBstrB",
                // Normalizacao com espacos e sufixo .exe
                "  dwm.exe  ", "  EASYANTICHEAT.EXE "
            };

            for (int i = 0; i < extended.Length; i++)
            {
                Assert.True(
                    ProcessCatalog.IsProtectedSystemProcess(extended[i], 6000),
                    "Processo critico/seguranca/anti-cheat deveria estar protegido: " + extended[i]);
            }
        }

        private static void ADD_03_MemoryReducerTrimSingleProcessRejectsProtectedProcess()
        {
            FakeMemoryReducerOps ops = new FakeMemoryReducerOps();
            ops.CurrentPid = 9001;
            ops.CurrentSessionId = 1;
            ops.ForegroundPid = 8888;
            ops.ProcessMetadata[5000] = new MemoryProcessCandidate { Pid = 5000, Name = "MsMpEng", SessionId = 1, CreationFileTimeUtc = 133500000000005000L, MetadataReadable = true };
            ops.ProcessMetadata[5001] = new MemoryProcessCandidate { Pid = 5001, Name = "EasyAntiCheat", SessionId = 1, CreationFileTimeUtc = 133500000000005001L, MetadataReadable = true };
            ops.ProcessMetadata[5002] = new MemoryProcessCandidate { Pid = 5002, Name = "dwm", SessionId = 1, CreationFileTimeUtc = 133500000000005002L, MetadataReadable = true };

            MemoryReducer reducer = new MemoryReducer(ops);

            Assert.False(reducer.TrimSingleProcess(0, "Idle"), "PID 0 deve ser rejeitado.");
            Assert.False(reducer.TrimSingleProcess(4, "System"), "PID 4 deve ser rejeitado.");
            Assert.False(reducer.TrimSingleProcess(9001, "worker"), "Autoprotecao do processo atual deve rejeitar proprio PID.");
            Assert.False(reducer.TrimSingleProcess(5000, "MsMpEng"), "MsMpEng deve ser rejeitado.");
            Assert.False(reducer.TrimSingleProcess(5001, "EasyAntiCheat"), "EasyAntiCheat deve ser rejeitado.");
            Assert.False(reducer.TrimSingleProcess(5002, "dwm.exe"), "dwm.exe deve ser rejeitado.");
            Assert.Equal(0, ops.TrimmedPids.Count, "Nenhuma chamada a TrimProcessWorkingSet pode ocorrer para processos protegidos.");

            // Valida tambem diretamente na instancia real sem abrir nenhum processo critico do SO
            MemoryReducer realReducer = new MemoryReducer();
            Assert.False(realReducer.TrimSingleProcess(0, "Idle"), "Instancia real deve rejeitar PID 0.");
            Assert.False(realReducer.TrimSingleProcess(4, "System"), "Instancia real deve rejeitar PID 4.");
            Assert.False(realReducer.TrimSingleProcess(Process.GetCurrentProcess().Id, "self"), "Instancia real deve rejeitar proprio PID.");
            Assert.False(realReducer.TrimSingleProcess(65432, "MsMpEng"), "Instancia real deve rejeitar MsMpEng.");
            Assert.False(realReducer.TrimSingleProcess(65433, "EasyAntiCheat"), "Instancia real deve rejeitar EasyAntiCheat.");
        }

        private static void MemoryReducer_TrimSingleProcess_ExcludesForegroundAndSpoofedAndUnreadableProcesses()
        {
            FakeMemoryReducerOps ops = new FakeMemoryReducerOps();
            ops.CurrentPid = 9001;
            ops.CurrentSessionId = 1;
            ops.ForegroundPid = 7001;

            // 7001: processo comum, mas em primeiro plano -> deve ser excluido
            ops.ProcessMetadata[7001] = new MemoryProcessCandidate { Pid = 7001, Name = "notepad", SessionId = 1, CreationFileTimeUtc = 133500000000007001L, MetadataReadable = true };
            // 7002: caller passa nome falso "notepad", mas SO revela "MsMpEng" -> deve ser bloqueado
            ops.ProcessMetadata[7002] = new MemoryProcessCandidate { Pid = 7002, Name = "MsMpEng", SessionId = 1, CreationFileTimeUtc = 133500000000007002L, MetadataReadable = true };
            // 7003: servico rodando em Session 0 enquanto app roda em Session 1 -> deve ser bloqueado
            ops.ProcessMetadata[7003] = new MemoryProcessCandidate { Pid = 7003, Name = "customsvc", SessionId = 0, CreationFileTimeUtc = 133500000000007003L, MetadataReadable = true };
            // 7004: metadados ilegiveis (ausente no dicionario) -> fail-closed
            // 7005: processo legitimo de usuario em segundo plano na Session 1 -> permitido
            ops.ProcessMetadata[7005] = new MemoryProcessCandidate { Pid = 7005, Name = "notepad", SessionId = 1, CreationFileTimeUtc = 133500000000007005L, MetadataReadable = true };

            MemoryReducer reducer = new MemoryReducer(ops);

            Assert.False(reducer.TrimSingleProcess(7001, "notepad"), "Processo em primeiro plano deve ser excluido da reducao individual.");
            Assert.False(reducer.TrimSingleProcess(7002, "notepad"), "Nome forjado pelo caller nao pode burlar verificacao real de metadados do processo.");
            Assert.False(reducer.TrimSingleProcess(7003, "customsvc"), "Servico em Session 0 deve ser bloqueado quando app roda em sessao interativa.");
            Assert.False(reducer.TrimSingleProcess(7004, "notepad"), "Erro ao consultar metadados deve falhar fechado (nao assumir seguro).");

            Assert.True(reducer.TrimSingleProcess(7005, "notepad"), "Processo legitimo de usuario em segundo plano deve ser reduzido.");
            Assert.Equal(1, ops.TrimmedPids.Count, "Apenas o processo seguro 7005 deve ter sido reduzido.");
            Assert.Equal(7005, ops.TrimmedPids[0], "PID reduzido deve ser exatamente 7005.");
        }

        private static void MemoryReducer_TrimSingleProcess_SucceedsOnDisposableBackgroundChildProcess()
        {
            string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            Assert.True(File.Exists(cmdExe), "cmd.exe nao encontrado em System32.");

            // Processo filho bloqueado em leitura de stdin (sem rede, sem janela, funciona em sandbox e NTFS real)
            ProcessStartInfo psi = new ProcessStartInfo(cmdExe, "/c set /p _wait=");
            psi.CreateNoWindow = true;
            psi.UseShellExecute = false;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;

            using (Process child = Process.Start(psi))
            {
                Assert.NotNull(child, "Processo filho descartavel deveria iniciar.");
                try
                {
                    Thread.Sleep(150);
                    Assert.False(child.HasExited, "Processo filho descartavel deveria permanecer ativo para teste.");

                    MemoryReducer realReducer = new MemoryReducer();
                    bool ok = realReducer.TrimSingleProcess(child.Id, child.ProcessName);
                    Assert.True(ok, "TrimSingleProcess real deve reduzir Working Set de processo filho descartavel em segundo plano.");
                }
                finally
                {
                    try { child.StandardInput.Close(); } catch { }
                    try
                    {
                        if (!child.HasExited)
                        {
                            child.Kill();
                            child.WaitForExit(3000);
                        }
                    }
                    catch
                    {
                    }
                }
            }
        }

        private static void MemoryReducer_CleanMemory_SkipsIndividualFallbackWhenGlobalWorkingSetsSucceeds()
        {
            FakeMemoryReducerOps ops = new FakeMemoryReducerOps();
            ops.IsAdmin = true;
            ops.MemoryListStatus = 0; // STATUS_SUCCESS
            ops.FileCacheStatus = 0;
            ops.CombineStatus = 0;
            ops.RegistryStatus = 0;
            ops.BeforeMb = 8000.0;
            ops.AfterMb = 7200.0;
            ops.EnumeratedProcesses.Add(new MemoryProcessCandidate { Pid = 4001, Name = "notepad", SessionId = 1, CreationFileTimeUtc = 133500000000004001L, MetadataReadable = true });

            MemoryReducer reducer = new MemoryReducer(ops);
            MemoryCleanOptions opt = new MemoryCleanOptions();
            opt.WorkingSets = true;
            opt.SystemFileCache = false;
            opt.StandbyList = false;
            opt.CombineMemory = false;
            opt.RegistryCache = false;

            MemoryCleanResult res = reducer.CleanMemory(opt);

            Assert.False(res.SkippedBecauseBusy, "Limpeza nao deveria ser pulada.");
            Assert.False(res.UsedIndividualWorkingSetFallback, "Fallback individual NAO pode executar quando MemoryEmptyWorkingSets global tem sucesso.");
            Assert.Equal(1, res.OperationsAttempted, "Deve registrar 1 operacao tentada.");
            Assert.Equal(1, res.OperationsSucceeded, "Deve registrar 1 operacao concluida.");
            Assert.Equal(0, ops.EnumerateCalls, "EnumerateProcesses nao deve ser chamado quando o comando global sucede.");
            Assert.Equal(0, ops.TrimmedPids.Count, "Nenhum processo individual deve ser reduzido de forma redundante.");
            Assert.Equal(800.0, res.FreedMb, "FreedMb deve refletir a diferenca medida.");
        }

        private static void MemoryReducer_CleanMemory_UsesProtectedFallbackOnlyWhenGlobalFails()
        {
            FakeMemoryReducerOps ops = new FakeMemoryReducerOps();
            ops.IsAdmin = false;
            ops.CurrentPid = 9001;
            ops.CurrentSessionId = 1;
            ops.ForegroundPid = 4010;
            ops.MemoryListStatus = unchecked((int)0xC0000061); // STATUS_PRIVILEGE_NOT_HELD
            ops.BeforeMb = 6000.0;
            ops.AfterMb = 5850.0;

            ops.EnumeratedProcesses.Add(new MemoryProcessCandidate { Pid = 0, Name = "Idle", SessionId = 0, CreationFileTimeUtc = 0, MetadataReadable = true });
            ops.EnumeratedProcesses.Add(new MemoryProcessCandidate { Pid = 4, Name = "System", SessionId = 0, CreationFileTimeUtc = 0, MetadataReadable = true });
            ops.EnumeratedProcesses.Add(new MemoryProcessCandidate { Pid = 9001, Name = "SystemReduct", SessionId = 1, CreationFileTimeUtc = 133500000000009001L, MetadataReadable = true });
            ops.EnumeratedProcesses.Add(new MemoryProcessCandidate { Pid = 4010, Name = "notepad", SessionId = 1, CreationFileTimeUtc = 133500000000004010L, MetadataReadable = true }); // foreground
            ops.EnumeratedProcesses.Add(new MemoryProcessCandidate { Pid = 4011, Name = "MsMpEng", SessionId = 1, CreationFileTimeUtc = 133500000000004011L, MetadataReadable = true });
            ops.EnumeratedProcesses.Add(new MemoryProcessCandidate { Pid = 4012, Name = "EasyAntiCheat", SessionId = 1, CreationFileTimeUtc = 133500000000004012L, MetadataReadable = true });
            ops.EnumeratedProcesses.Add(new MemoryProcessCandidate { Pid = 4013, Name = "dwm", SessionId = 1, CreationFileTimeUtc = 133500000000004013L, MetadataReadable = true });
            ops.EnumeratedProcesses.Add(new MemoryProcessCandidate { Pid = 4014, Name = "svc_session0", SessionId = 0, CreationFileTimeUtc = 133500000000004014L, MetadataReadable = true });
            ops.EnumeratedProcesses.Add(new MemoryProcessCandidate { Pid = 4015, Name = null, SessionId = 1, CreationFileTimeUtc = 0, MetadataReadable = false });
            ops.EnumeratedProcesses.Add(new MemoryProcessCandidate { Pid = 4020, Name = "chrome", SessionId = 1, CreationFileTimeUtc = 133500000000004020L, MetadataReadable = true }); // safe
            ops.EnumeratedProcesses.Add(new MemoryProcessCandidate { Pid = 4021, Name = "notepad", SessionId = 1, CreationFileTimeUtc = 133500000000004021L, MetadataReadable = true }); // safe

            MemoryReducer reducer = new MemoryReducer(ops);
            MemoryCleanOptions opt = new MemoryCleanOptions();
            opt.WorkingSets = true;

            MemoryCleanResult res = reducer.CleanMemory(opt);

            Assert.True(res.UsedIndividualWorkingSetFallback, "Fallback individual deve rodar quando comando global falha.");
            Assert.Equal(1, ops.EnumerateCalls, "EnumerateProcesses deve ser chamado uma vez no fallback.");
            Assert.Equal(2, res.UserProcessesTrimmed, "Apenas os 2 processos seguros em segundo plano devem ser reduzidos.");
            Assert.Equal(9, res.UserProcessesSkippedProtected, "Todos os 9 processos protegidos/primeiro plano/Session 0/ilegiveis devem ser ignorados.");
            Assert.Equal(2, ops.TrimmedPids.Count, "Lista de PIDs reduzidos deve conter apenas 2 entradas.");
            Assert.True(ops.TrimmedPids.Contains(4020) && ops.TrimmedPids.Contains(4021), "Somente PIDs 4020 e 4021 devem receber EmptyWorkingSet.");
            Assert.Equal(1, res.OperationsSucceeded, "Fallback com sucesso deve contabilizar 1 operacao concluida.");
        }

        private static void MemoryReducer_CleanMemory_BlocksConcurrentReentryAndRecoversAfterException()
        {
            FakeMemoryReducerOps ops = new FakeMemoryReducerOps();
            ops.IsAdmin = true;
            ops.MemoryListStatus = 0;

            using (ManualResetEventSlim enteredFirst = new ManualResetEventSlim(false))
            using (ManualResetEventSlim releaseFirst = new ManualResetEventSlim(false))
            {
                ops.OnExecuteMemoryList = delegate(int cmd)
                {
                    enteredFirst.Set();
                    releaseFirst.Wait(5000);
                    throw new InvalidOperationException("Falha simulada durante limpeza para validar liberacao no finally.");
                };

                MemoryReducer reducer = new MemoryReducer(ops);
                MemoryCleanOptions opt = new MemoryCleanOptions();
                opt.WorkingSets = true;

                Exception thread1Exception = null;
                Thread t1 = new Thread(new ThreadStart(delegate
                {
                    try
                    {
                        reducer.CleanMemory(opt);
                    }
                    catch (Exception ex)
                    {
                        thread1Exception = ex;
                    }
                }));

                t1.Start();
                Assert.True(enteredFirst.Wait(5000), "Primeira limpeza deveria iniciar execucao.");

                // Segunda chamada concorrente deve ser bloqueada imediatamente sem aguardar nem executar operacoes
                MemoryCleanResult concurrentRes = reducer.CleanMemory(opt);
                Assert.True(concurrentRes.SkippedBecauseBusy, "Chamada concorrente a CleanMemory deve retornar SkippedBecauseBusy=true.");
                Assert.Equal(0, concurrentRes.OperationsAttempted, "Chamada bloqueada por concorrencia nao deve executar operacoes.");
                Assert.Equal(1, ops.MemoryListCalls, "Apenas a primeira chamada deve ter invocado ExecuteMemoryListCommand.");

                releaseFirst.Set();
                Assert.True(t1.Join(5000), "Primeira thread deveria encerrar.");
                Assert.NotNull(thread1Exception, "Excecao simulada deveria propagar sem ser engolida.");

                // Apos excecao na primeira chamada, o bloqueio DEVE ter sido liberado no finally
                ops.OnExecuteMemoryList = null;
                MemoryCleanResult afterRecovery = reducer.CleanMemory(opt);
                Assert.False(afterRecovery.SkippedBecauseBusy, "Apos excecao, bloqueio de reentrancia deve estar liberado.");
                Assert.Equal(1, afterRecovery.OperationsSucceeded, "Nova chamada apos recuperacao deve concluir normalmente.");
            }
        }

        private static void MemoryReducer_IsAdministratorAndOperations_DisposeResourcesWithoutHandleLeak()
        {
            int handlesBefore = Process.GetCurrentProcess().HandleCount;
            for (int i = 0; i < 60; i++)
            {
                MemoryReducer.IsAdministrator();
                MemoryReducer.GetUsedPhysicalMemoryMb();
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            int handlesAfter = Process.GetCurrentProcess().HandleCount;
            Assert.True(
                (handlesAfter - handlesBefore) < 40,
                string.Format("Possivel vazamento de handles em IsAdministrator/GetUsedPhysicalMemoryMb (antes={0}, depois={1}).", handlesBefore, handlesAfter));
        }

        private static void MemoryReducer_TrimAndFallback_RejectPidReuseToctouAndPathQualifiedSpoofing()
        {
            // 1. Nomes qualificados por caminho nao podem burlar ProcessCatalog.IsProtectedSystemProcess
            Assert.True(ProcessCatalog.IsProtectedSystemProcess(@"C:\Windows\System32\lsass.exe", 5000), "Caminho completo para lsass.exe deve ser protegido.");
            Assert.True(ProcessCatalog.IsProtectedSystemProcess(@"/system/MsMpEng.exe", 5000), "Caminho com barra para MsMpEng.exe deve ser protegido.");
            Assert.True(ProcessCatalog.IsProtectedSystemProcess(@"C:\Windows\System32\", 5000), "Caminho terminando em barra deve ser bloqueado (fail-closed).");

            // 2. TOCTOU / PID reuse entre TryGetProcessMetadata e TrimProcessWorkingSet
            FakeMemoryReducerOps ops = new FakeMemoryReducerOps();
            ops.CurrentPid = 9001;
            ops.CurrentSessionId = 1;
            ops.ProcessMetadata[7200] = new MemoryProcessCandidate
            {
                Pid = 7200,
                Name = "notepad",
                SessionId = 1,
                CreationFileTimeUtc = 100001L,
                MetadataReadable = true
            };
            ops.OnBeforeTrim = delegate(int pid)
            {
                // Simula encerramento e reutilizacao do PID 7200 por outro processo antes do EmptyWorkingSet
                ops.ProcessMetadata[7200] = new MemoryProcessCandidate
                {
                    Pid = 7200,
                    Name = "MsMpEng",
                    SessionId = 1,
                    CreationFileTimeUtc = 200002L,
                    MetadataReadable = true
                };
            };

            MemoryReducer reducer = new MemoryReducer(ops);
            Assert.False(reducer.TrimSingleProcess(7200, "notepad"), "TrimSingleProcess deve abortar quando PID e reutilizado entre inspecao e trim.");
            Assert.Equal(0, ops.TrimmedPids.Count, "Nenhum EmptyWorkingSet pode ser executado no processo que reutilizou o PID.");

            // 3. Mesmo cenario no fallback individual (EnumerateProcesses -> PID reuse antes do trim)
            ops.MemoryListStatus = unchecked((int)0xC0000061);
            ops.OnBeforeTrim = null;
            ops.EnumeratedProcesses.Add(new MemoryProcessCandidate
            {
                Pid = 7300,
                Name = "chrome",
                SessionId = 1,
                CreationFileTimeUtc = 300001L,
                MetadataReadable = true
            });
            // No momento do trim, PID 7300 ja pertence a outro processo (CreationFileTimeUtc diferente)
            ops.ProcessMetadata[7300] = new MemoryProcessCandidate
            {
                Pid = 7300,
                Name = "otherapp",
                SessionId = 1,
                CreationFileTimeUtc = 400002L,
                MetadataReadable = true
            };

            MemoryCleanOptions opt = new MemoryCleanOptions();
            opt.WorkingSets = true;
            MemoryCleanResult res = reducer.CleanMemory(opt);
            Assert.True(res.UsedIndividualWorkingSetFallback, "Fallback deve rodar quando comando global falha.");
            Assert.Equal(0, res.UserProcessesTrimmed, "Fallback nao pode reduzir processo cujo PID foi reutilizado apos EnumerateProcesses.");
            Assert.Equal(0, ops.TrimmedPids.Count, "TrimmedPids deve permanecer vazio em PID reuse.");
        }

        private static void MemoryReducer_EnsurePrivileges_ConcurrentCallersWaitUntilCompletion()
        {
            FakeMemoryReducerOps ops = new FakeMemoryReducerOps();
            ops.IsAdmin = true;

            using (ManualResetEventSlim firstEntered = new ManualResetEventSlim(false))
            using (ManualResetEventSlim releaseFirst = new ManualResetEventSlim(false))
            {
                ops.OnEnablePrivilege = delegate(string privName)
                {
                    firstEntered.Set();
                    releaseFirst.Wait(5000);
                };

                MemoryReducer reducer = new MemoryReducer(ops);
                int secondObservedCalls = -1;
                using (ManualResetEventSlim secondFinished = new ManualResetEventSlim(false))
                {
                    Thread t1 = new Thread(new ThreadStart(delegate
                    {
                        reducer.EnsurePrivileges();
                    }));
                    Thread t2 = new Thread(new ThreadStart(delegate
                    {
                        reducer.EnsurePrivileges();
                        secondObservedCalls = ops.EnablePrivilegeCalls;
                        secondFinished.Set();
                    }));

                    t1.Start();
                    Assert.True(firstEntered.Wait(5000), "Thread 1 deveria entrar em EnablePrivilege.");
                    t2.Start();

                    // Thread 2 NAO pode retornar prematuramente antes de Thread 1 concluir os privilegios
                    Assert.False(secondFinished.Wait(150), "EnsurePrivileges concorrente nao pode retornar antes de concluir AdjustTokenPrivileges.");

                    releaseFirst.Set();
                    Assert.True(t1.Join(5000), "Thread 1 deve concluir.");
                    Assert.True(t2.Join(5000), "Thread 2 deve concluir.");
                    Assert.Equal(3, secondObservedCalls, "Thread 2 deve observar todos os 3 privilegios ja processados ao retornar.");
                    Assert.Equal(3, ops.EnablePrivilegeCalls, "Os 3 privilegios devem ser solicitados exatamente uma vez.");
                }
            }
        }

        private static void FIN_AUD4_LOW_02_MemoryReducer_InvalidCreationTime_RejectedFailClosedBeforeTrim()
        {
            FakeMemoryReducerOps ops = new FakeMemoryReducerOps();
            ops.CurrentPid = 9001;
            ops.CurrentSessionId = 1;
            ops.MemoryListStatus = unchecked((int)0xC0000061);

            // 1. CreationFileTimeUtc == 0 e < 0 em TrimSingleProcess -> rejeitados ANTES de TrimProcessWorkingSet
            ops.ProcessMetadata[7401] = new MemoryProcessCandidate { Pid = 7401, Name = "notepad", SessionId = 1, CreationFileTimeUtc = 0, MetadataReadable = true };
            ops.ProcessMetadata[7402] = new MemoryProcessCandidate { Pid = 7402, Name = "notepad", SessionId = 1, CreationFileTimeUtc = -100L, MetadataReadable = true };
            ops.ProcessMetadata[7403] = new MemoryProcessCandidate { Pid = 7403, Name = "notepad", SessionId = 1, CreationFileTimeUtc = 133500000000007403L, MetadataReadable = true };

            MemoryReducer reducer = new MemoryReducer(ops);
            Assert.False(reducer.TrimSingleProcess(7401, "notepad"), "CreationFileTimeUtc == 0 deve ser rejeitado fail-closed.");
            Assert.False(reducer.TrimSingleProcess(7402, "notepad"), "CreationFileTimeUtc < 0 deve ser rejeitado fail-closed.");
            Assert.Equal(0, ops.TrimCalls, "TrimProcessWorkingSet nao pode ser chamado para CreationFileTimeUtc <= 0.");

            // Identidade valida correspondente -> permitido
            Assert.True(reducer.TrimSingleProcess(7403, "notepad"), "Identidade valida correspondente deve ser aceita.");
            Assert.Equal(1, ops.TrimmedPids.Count, "Apenas PID 7403 deve ser reduzido.");
            Assert.Equal(7403, ops.TrimmedPids[0], "PID reduzido deve ser 7403.");

            // 2. Fallback individual: 0, negativo, divergente (PID reuse) e valido correspondente
            ops.TrimmedPids.Clear();
            ops.TrimCalls = 0;
            ops.EnumeratedProcesses.Add(new MemoryProcessCandidate { Pid = 7411, Name = "chrome", SessionId = 1, CreationFileTimeUtc = 0, MetadataReadable = true });
            ops.EnumeratedProcesses.Add(new MemoryProcessCandidate { Pid = 7412, Name = "chrome", SessionId = 1, CreationFileTimeUtc = -5L, MetadataReadable = true });
            ops.EnumeratedProcesses.Add(new MemoryProcessCandidate { Pid = 7413, Name = "chrome", SessionId = 1, CreationFileTimeUtc = 133500000000007413L, MetadataReadable = true });
            ops.EnumeratedProcesses.Add(new MemoryProcessCandidate { Pid = 7414, Name = "chrome", SessionId = 1, CreationFileTimeUtc = 133500000000007414L, MetadataReadable = true });

            // 7413 mudou no SO (PID reuse); 7414 permanece identico
            ops.ProcessMetadata[7413] = new MemoryProcessCandidate { Pid = 7413, Name = "other", SessionId = 1, CreationFileTimeUtc = 133500000000099999L, MetadataReadable = true };
            ops.ProcessMetadata[7414] = new MemoryProcessCandidate { Pid = 7414, Name = "chrome", SessionId = 1, CreationFileTimeUtc = 133500000000007414L, MetadataReadable = true };

            MemoryCleanOptions opt = new MemoryCleanOptions();
            opt.WorkingSets = true;
            MemoryCleanResult res = reducer.CleanMemory(opt);
            Assert.Equal(1, res.UserProcessesTrimmed, "Apenas o candidato 7414 com identidade valida correspondente deve ser reduzido.");
            Assert.Equal(2, res.UserProcessesSkippedProtected, "Os 2 candidatos com CreationFileTimeUtc <= 0 devem ser bloqueados em IsSafeToTrimIndividualProcess.");
            Assert.Equal(2, ops.TrimCalls, "TrimProcessWorkingSet so deve ser chamado para candidatos com CreationFileTimeUtc > 0 (7413 e 7414).");
            Assert.Equal(1, ops.TrimmedPids.Count, "Apenas 7414 deve concluir o trim.");
            Assert.Equal(7414, ops.TrimmedPids[0], "PID reduzido no fallback deve ser 7414.");

            // 3. Validacao direta fail-closed em DefaultMemoryReducerOperations.TrimProcessWorkingSet para <= 0
            MemoryReducer realReducer = new MemoryReducer();
            FieldInfo opsField = typeof(MemoryReducer).GetField("_ops", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(opsField, "Campo interno _ops deve existir em MemoryReducer.");
            IMemoryReducerOperations defaultOps = (IMemoryReducerOperations)opsField.GetValue(realReducer);

            int errZero;
            Assert.False(defaultOps.TrimProcessWorkingSet(65000, 0, out errZero), "DefaultMemoryReducerOperations deve rejeitar CreationFileTimeUtc == 0.");
            Assert.Equal(87, errZero, "Codigo de erro para CreationFileTimeUtc == 0 deve ser ERROR_INVALID_PARAMETER (87).");

            int errNeg;
            Assert.False(defaultOps.TrimProcessWorkingSet(65000, -42L, out errNeg), "DefaultMemoryReducerOperations deve rejeitar CreationFileTimeUtc < 0.");
            Assert.Equal(87, errNeg, "Codigo de erro para CreationFileTimeUtc < 0 deve ser ERROR_INVALID_PARAMETER (87).");
        }

        private sealed class FakeMemoryReducerOps : IMemoryReducerOperations
        {
            public bool IsAdmin;
            public int CurrentPid = 9001;
            public int CurrentSessionId = 1;
            public int ForegroundPid = -1;
            public int MemoryListStatus = 0;
            public int FileCacheStatus = 0;
            public int CombineStatus = 0;
            public int RegistryStatus = 0;
            public double BeforeMb = 4096.0;
            public double AfterMb = 4096.0;
            public int EnumerateCalls;
            public int MemoryListCalls;
            public int EnablePrivilegeCalls;
            public int TrimCalls;
            public Func<int, int> OnExecuteMemoryList;
            public Action<int> OnBeforeTrim;
            public Action<string> OnEnablePrivilege;
            public readonly Dictionary<int, MemoryProcessCandidate> ProcessMetadata = new Dictionary<int, MemoryProcessCandidate>();
            public readonly List<MemoryProcessCandidate> EnumeratedProcesses = new List<MemoryProcessCandidate>();
            public readonly List<int> TrimmedPids = new List<int>();
            private int _memReadCount;

            public bool IsAdministrator() { return IsAdmin; }

            public bool EnablePrivilege(string privilegeName, out int win32Error)
            {
                if (OnEnablePrivilege != null)
                {
                    OnEnablePrivilege(privilegeName);
                }
                Interlocked.Increment(ref EnablePrivilegeCalls);
                win32Error = IsAdmin ? 0 : 1300;
                return IsAdmin;
            }

            public int ExecuteMemoryListCommand(int command)
            {
                Interlocked.Increment(ref MemoryListCalls);
                if (OnExecuteMemoryList != null)
                {
                    return OnExecuteMemoryList(command);
                }
                return MemoryListStatus;
            }

            public int FlushSystemFileCache() { return FileCacheStatus; }

            public int CombineMemoryLists(out ulong pagesCombined)
            {
                pagesCombined = CombineStatus >= 0 ? 42UL : 0UL;
                return CombineStatus;
            }

            public int FlushRegistryCache() { return RegistryStatus; }

            public double GetUsedPhysicalMemoryMb()
            {
                int n = Interlocked.Increment(ref _memReadCount);
                return (n % 2 == 1) ? BeforeMb : AfterMb;
            }

            public int GetForegroundPid() { return ForegroundPid; }
            public int GetCurrentProcessId() { return CurrentPid; }
            public int GetCurrentSessionId() { return CurrentSessionId; }

            public bool TryGetProcessMetadata(int pid, out string processName, out int sessionId, out long creationFileTimeUtc)
            {
                processName = null;
                sessionId = -1;
                creationFileTimeUtc = 0;
                MemoryProcessCandidate cand;
                if (!ProcessMetadata.TryGetValue(pid, out cand) || !cand.MetadataReadable)
                {
                    return false;
                }
                processName = cand.Name;
                sessionId = cand.SessionId;
                creationFileTimeUtc = cand.CreationFileTimeUtc;
                return true;
            }

            public List<MemoryProcessCandidate> EnumerateProcesses()
            {
                Interlocked.Increment(ref EnumerateCalls);
                return new List<MemoryProcessCandidate>(EnumeratedProcesses);
            }

            public bool TrimProcessWorkingSet(int pid, long expectedCreationFileTimeUtc, out int win32Error)
            {
                Interlocked.Increment(ref TrimCalls);
                win32Error = 0;
                if (expectedCreationFileTimeUtc <= 0)
                {
                    win32Error = 87;
                    return false;
                }

                if (OnBeforeTrim != null)
                {
                    OnBeforeTrim(pid);
                }

                MemoryProcessCandidate live;
                if (ProcessMetadata.TryGetValue(pid, out live))
                {
                    if (!live.MetadataReadable || live.CreationFileTimeUtc != expectedCreationFileTimeUtc)
                    {
                        win32Error = 87;
                        return false;
                    }
                }

                lock (TrimmedPids)
                {
                    TrimmedPids.Add(pid);
                }
                return true;
            }
        }
    }
}
