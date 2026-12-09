using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using SystemReduct.Native;
using SystemReduct.Services;

namespace SystemReduct.Tests
{
    public static class CpuMemoryHardeningTests
    {
        private const string Suite = "CpuMemoryHardeningTests";

        public static void Register(TestRegistry reg)
        {
            // Identidade de processos (PID + CreationTime)
            reg.AddRegression(Suite, "Identity_PidAndCreationTime_ExactPrecisionAndInvalidRejection", Identity_PidAndCreationTime_ExactPrecisionAndInvalidRejection);
            reg.AddRegression(Suite, "Identity_ExitedAndPidReuse_NeverModifyNewProcess", Identity_ExitedAndPidReuse_NeverModifyNewProcess);

            // Job Objects — ciclo de vida, falhas parciais e concorrencia
            reg.AddRegression(Suite, "JobObject_PartialFailure_ConfigOrAssignFails_RevertsAndClosesHandles", JobObject_PartialFailure_ConfigOrAssignFails_RevertsAndClosesHandles);
            reg.AddRegression(Suite, "JobObject_ConcurrentSetCpuCap_CreatesSingleJobWithoutDuplicates", JobObject_ConcurrentSetCpuCap_CreatesSingleJobWithoutDuplicates);
            reg.AddRegression(Suite, "JobObject_ConcurrentSetAndRemoveCpuCap_NoUseAfterCloseAndNoLeaks", JobObject_ConcurrentSetAndRemoveCpuCap_NoUseAfterCloseAndNoLeaks);
            reg.AddRegression(Suite, "JobObject_RealDisposableChild_ApplyUpdateRemoveAndNoHandleLeak", JobObject_RealDisposableChild_ApplyUpdateRemoveAndNoHandleLeak);

            // Restauracao exata de prioridade e afinidade
            reg.AddRegression(Suite, "Restore_EcoQoSAndAffinity_PreservesCustomValuesAndHandlesFailures", Restore_EcoQoSAndAffinity_PreservesCustomValuesAndHandlesFailures);
            reg.AddRegression(Suite, "Restore_RealDisposableChild_EcoQoSPriorityAndCustomAffinityRestored", Restore_RealDisposableChild_EcoQoSPriorityAndCustomAffinityRestored);
            reg.AddRegression(Suite, "Restore_ProBalance_DetectsPidReuseAndRestoresOriginalPriority", Restore_ProBalance_DetectsPidReuseAndRestoresOriginalPriority);

            // DiskNetworkReducer — identidade e limpeza de _lowIoEntries
            reg.AddRegression(Suite, "DiskIo_IdentityAndPrune_PreventsUnboundedGrowthAndPidReuseLeak", DiskIo_IdentityAndPrune_PreventsUnboundedGrowthAndPidReuseLeak);
            reg.AddRegression(Suite, "DiskIo_RealDisposableChild_SetVeryLowAndRestoreNormal", DiskIo_RealDisposableChild_SetVeryLowAndRestoreNormal);

            // Integracao entre componentes e auditoria de seguranca/concorrencia (Subetapa 4.4)
            reg.AddRegression(Suite, "Integration_RealChild_MemoryCpuAndDiskAllOperateAndRestoreCleanly", Integration_RealChild_MemoryCpuAndDiskAllOperateAndRestoreCleanly);
            reg.AddRegression(Suite, "Integration_RealChild_ProcessExitWhileTrackedByCpuAndDisk_PrunesCleanlyWithoutLeaks", Integration_RealChild_ProcessExitWhileTrackedByCpuAndDisk_PrunesCleanlyWithoutLeaks);
            reg.AddRegression(Suite, "Integration_SelfPidAndProtectedProcesses_ConsistentRejectionAcrossAllServices", Integration_SelfPidAndProtectedProcesses_ConsistentRejectionAcrossAllServices);
            reg.AddRegression(Suite, "Integration_CrossComponent_ProBalanceEcoQoSAndAffinityCoordination", Integration_CrossComponent_ProBalanceEcoQoSAndAffinityCoordination);
            reg.AddRegression(Suite, "Integration_CpuAndDisk_MultiThreadSetRemovePruneAndDisposeStress_NoLeaksOrDuplicateJobs", Integration_CpuAndDisk_MultiThreadSetRemovePruneAndDisposeStress_NoLeaksOrDuplicateJobs);
            reg.AddRegression(Suite, "Integration_RealChild_ConcurrentMemoryCpuDiskOperations_NoDeadlockAndNoHandleLeak", Integration_RealChild_ConcurrentMemoryCpuDiskOperations_NoDeadlockAndNoHandleLeak);

            // Regressoes cirurgicas da Auditoria Final da Etapa 4 (FIN-AUD4-MED-01 e FIN-AUD4-LOW-01)
            reg.AddRegression(Suite, "FIN_AUD4_MED_01_ReapplyEcoQoS_TransientPriorityFailure_PreservesOriginalPriority", FIN_AUD4_MED_01_ReapplyEcoQoS_TransientPriorityFailure_PreservesOriginalPriority);
            reg.AddRegression(Suite, "FIN_AUD4_MED_01_DisposeDuringSetEfficiencyMode_RollsBackMutationsDeterministically", FIN_AUD4_MED_01_DisposeDuringSetEfficiencyMode_RollsBackMutationsDeterministically);
            reg.AddRegression(Suite, "FIN_AUD4_MED_01_DisposeDuringSetAffinityMask_RollsBackAffinityDeterministically", FIN_AUD4_MED_01_DisposeDuringSetAffinityMask_RollsBackAffinityDeterministically);
            reg.AddRegression(Suite, "FIN_AUD4_LOW_01_DiskIo_IsLowIoActivePrune_CleansIdleGateAndPreservesActiveGate", FIN_AUD4_LOW_01_DiskIo_IsLowIoActivePrune_CleansIdleGateAndPreservesActiveGate);
        }

        private static Process StartDisposableIdleChild()
        {
            string cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            Assert.True(File.Exists(cmdExe), "cmd.exe nao encontrado em System32.");

            ProcessStartInfo psi = new ProcessStartInfo(cmdExe, "/c set /p _wait=");
            psi.CreateNoWindow = true;
            psi.UseShellExecute = false;
            psi.RedirectStandardInput = true;
            psi.RedirectStandardOutput = true;
            psi.WindowStyle = ProcessWindowStyle.Hidden;

            Process child = Process.Start(psi);
            Assert.NotNull(child, "Processo filho descartavel deveria iniciar.");
            Thread.Sleep(150);
            Assert.False(child.HasExited, "Processo filho descartavel deveria permanecer ativo.");
            return child;
        }

        private static void StopDisposableChild(Process child)
        {
            if (child == null) return;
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
            try { child.Dispose(); } catch { }
        }

        private static void Identity_PidAndCreationTime_ExactPrecisionAndInvalidRejection()
        {
            ProcessIdentity a = new ProcessIdentity(5000, 133500000000000001L);
            ProcessIdentity b = new ProcessIdentity(5000, 133500000000000002L);
            ProcessIdentity same = new ProcessIdentity(5000, 133500000000000001L);

            Assert.True(a.IsValid, "Identidade valida deve retornar IsValid=true.");
            Assert.True(a == same && a.Equals(same), "Identidades iguais devem coincidir.");
            Assert.True(a != b && !a.Equals(b), "Diferenca de 100 ns no CreationTime deve distinguir dois processos no mesmo PID.");
            Assert.False(new ProcessIdentity(4, 133500000000000001L).IsValid, "PID 4 nao pode ser identidade manipulavel valida.");
            Assert.False(new ProcessIdentity(0, 133500000000000001L).IsValid, "PID 0 nao pode ser identidade manipulavel valida.");
            Assert.False(new ProcessIdentity(5000, 0).IsValid, "CreationTime 0 deve ser invalido.");

            FakeCpuReducerOps ops = new FakeCpuReducerOps();
            // PID 5000 ausente (inexistente/inacessivel) e PID 5001 marcado como encerrado
            ops.Processes[5001] = new FakeProcState(5001, 1001L, "worker", true, ProcessPriorityClass.Normal, new IntPtr(0xF));

            using (CpuReducer cpu = new CpuReducer(ops))
            {
                Assert.False(cpu.SetCpuCap(5000, "worker", 30), "PID inacessivel deve ser rejeitado em SetCpuCap.");
                Assert.False(cpu.SetCpuCap(5001, "worker", 30), "Processo encerrado deve ser rejeitado em SetCpuCap.");
                Assert.False(cpu.SetEfficiencyMode(5000, "worker", true), "PID inacessivel deve ser rejeitado em SetEfficiencyMode.");
                Assert.False(cpu.SetAffinityMask(5001, "worker", true), "Processo encerrado deve ser rejeitado em SetAffinityMask.");
                Assert.Equal(0, cpu.ActiveJobHandleCount, "Nenhum Job deve ser criado para processos invalidos.");
                Assert.Equal(0, ops.OpenJobHandles.Count, "Nenhum handle nativo deve permanecer aberto.");
            }
        }

        private static void Identity_ExitedAndPidReuse_NeverModifyNewProcess()
        {
            FakeCpuReducerOps ops = new FakeCpuReducerOps();
            ops.ProcessorCount = 8;
            // Processo A no PID 6000 (CreationTime = 1000) com prioridade AboveNormal e afinidade custom 0x3
            ops.Processes[6000] = new FakeProcState(6000, 1000L, "appA", false, ProcessPriorityClass.AboveNormal, new IntPtr(0x3));

            using (CpuReducer cpu = new CpuReducer(ops))
            {
                Assert.True(cpu.SetCpuCap(6000, "appA", 35), "Cap inicial no Processo A deve suceder.");
                Assert.True(cpu.SetEfficiencyMode(6000, "appA", true), "EcoQoS inicial no Processo A deve suceder.");
                Assert.True(cpu.SetAffinityMask(6000, "appA", true), "Afinidade 50% inicial no Processo A deve suceder.");

                Assert.Equal(35, cpu.GetCpuCapPercent(6000), "Cap deve constar ativo para Processo A.");
                Assert.True(cpu.IsEcoQoSActive(6000), "EcoQoS deve constar ativo para Processo A.");
                Assert.True(cpu.HasSavedAffinity(6000), "Afinidade original deve constar salva para Processo A.");

                // Simula encerramento do Processo A e reutilizacao imediata do PID 6000 pelo Processo B (CreationTime = 2000)
                FakeProcState procB = new FakeProcState(6000, 2000L, "appB", false, ProcessPriorityClass.High, new IntPtr(0x5));
                ops.Processes[6000] = procB;
                ops.PrioritySetCalls = 0;
                ops.AffinitySetCalls = 0;
                ops.EcoSetCalls = 0;

                // Tentar restaurar EcoQoS e Afinidade para o PID 6000 DEVE detectar PID reuse e NAO tocar no Processo B!
                Assert.False(cpu.SetEfficiencyMode(6000, "appA", false), "EcoQoS OFF deve detectar PID reuse e recusar restauracao no Processo B.");
                Assert.False(cpu.SetAffinityMask(6000, "appA", false), "SetAffinityMask(false) deve detectar PID reuse e recusar restauracao no Processo B.");

                Assert.Equal(ProcessPriorityClass.High, procB.Priority, "Prioridade do Processo B nao pode ser alterada.");
                Assert.Equal(new IntPtr(0x5), procB.Affinity, "Afinidade do Processo B nao pode ser alterada.");
                Assert.Equal(0, ops.PrioritySetCalls, "Nenhuma chamada SetPriorityClass pode ocorrer no Processo B.");
                Assert.Equal(0, ops.AffinitySetCalls, "Nenhuma chamada SetAffinityMask pode ocorrer no Processo B.");
                Assert.Equal(0, ops.EcoSetCalls, "Nenhuma chamada SetEcoQoS pode ocorrer no Processo B.");

                // GetCpuCapPercent deve detectar PID reuse, podar o Job antigo e fechar o handle obsoleto
                Assert.Equal(0, cpu.GetCpuCapPercent(6000), "Processo B nao deve herdar Cap do Processo A.");
                Assert.Equal(0, cpu.ActiveJobHandleCount, "Job obsoleto do Processo A deve ter sido removido.");
                Assert.Equal(0, ops.OpenJobHandles.Count, "Handle do Job obsoleto do Processo A deve ter sido fechado.");
            }
        }

        private static void JobObject_PartialFailure_ConfigOrAssignFails_RevertsAndClosesHandles()
        {
            FakeCpuReducerOps ops = new FakeCpuReducerOps();
            ops.Processes[6100] = new FakeProcState(6100, 5555L, "worker", false, ProcessPriorityClass.Normal, new IntPtr(0xF));

            using (CpuReducer cpu = new CpuReducer(ops))
            {
                // Caso 1: CreateJobObject sucede, mas SetInformationJobObject falha -> fecha handle e nao registra
                ops.FailSetJobRate = true;
                Assert.False(cpu.SetCpuCap(6100, "worker", 40), "Falha na configuracao do Job deve retornar false.");
                Assert.Equal(0, cpu.ActiveJobHandleCount, "Nenhum Job deve permanecer registrado apos falha de configuracao.");
                Assert.Equal(0, ops.OpenJobHandles.Count, "Handle do Job deve ser fechado no rollback.");
                Assert.Equal(0, cpu.GetCpuCapPercent(6100), "Cap deve permanecer 0.");

                // Caso 2: CreateJobObject e SetInformationJobObject sucedem, mas AssignProcessToJobObject falha -> desativa limite, fecha handle e nao registra
                ops.FailSetJobRate = false;
                ops.FailAssignJob = true;
                Assert.False(cpu.SetCpuCap(6100, "worker", 40), "Falha na associacao ao Job deve retornar false.");
                Assert.Equal(0, cpu.ActiveJobHandleCount, "Nenhum Job deve permanecer registrado apos falha de associacao.");
                Assert.Equal(0, ops.OpenJobHandles.Count, "Handle do Job deve ser fechado apos falha de associacao.");
                Assert.True(ops.JobDisableCalls >= 1, "Rollback deve desativar controle de taxa antes de fechar handle.");

                // Caso 3: Recuperacao normal apos limpar falhas
                ops.FailAssignJob = false;
                Assert.True(cpu.SetCpuCap(6100, "worker", 40), "SetCpuCap deve suceder quando operacoes nativas funcionam.");
                Assert.Equal(1, cpu.ActiveJobHandleCount, "Deve haver exatamente 1 Job ativo.");
                Assert.Equal(1, ops.OpenJobHandles.Count, "Deve haver exatamente 1 handle de Job aberto.");
            }

            Assert.Equal(0, ops.OpenJobHandles.Count, "Dispose deve fechar todos os handles de Job.");
        }

        private static void JobObject_ConcurrentSetCpuCap_CreatesSingleJobWithoutDuplicates()
        {
            FakeCpuReducerOps ops = new FakeCpuReducerOps();
            ops.Processes[6200] = new FakeProcState(6200, 7777L, "busyapp", false, ProcessPriorityClass.Normal, new IntPtr(0xF));
            ops.JobCreateDelayMs = 15;

            using (CpuReducer cpu = new CpuReducer(ops))
            {
                const int threadCount = 8;
                Thread[] threads = new Thread[threadCount];
                using (ManualResetEventSlim startGate = new ManualResetEventSlim(false))
                {
                    int failures = 0;
                    for (int i = 0; i < threadCount; i++)
                    {
                        int cap = 20 + (i * 5);
                        threads[i] = new Thread(new ThreadStart(delegate
                        {
                            startGate.Wait(5000);
                            if (!cpu.SetCpuCap(6200, "busyapp", cap))
                            {
                                Interlocked.Increment(ref failures);
                            }
                        }));
                        threads[i].Start();
                    }

                    startGate.Set();
                    for (int i = 0; i < threadCount; i++)
                    {
                        Assert.True(threads[i].Join(10000), "Thread concorrente de SetCpuCap deveria concluir.");
                    }

                    Assert.Equal(0, failures, "Todas as chamadas concorrentes de SetCpuCap devem concluir sem erro.");
                }

                Assert.Equal(1, ops.JobsCreatedCount, "Chamadas simultaneas para o mesmo PID devem criar EXATAMENTE 1 Job Object (sem duplicatas).");
                Assert.Equal(1, cpu.ActiveJobHandleCount, "Deve haver exatamente 1 Job registrado.");
                Assert.Equal(1, ops.OpenJobHandles.Count, "Deve haver exatamente 1 handle aberto.");
                Assert.Equal(0, ops.UseAfterCloseCount, "Nenhum handle pode ser usado apos fechamento.");
            }

            Assert.Equal(0, ops.OpenJobHandles.Count, "Dispose deve liberar o unico Job aberto.");
        }

        private static void JobObject_ConcurrentSetAndRemoveCpuCap_NoUseAfterCloseAndNoLeaks()
        {
            FakeCpuReducerOps ops = new FakeCpuReducerOps();
            ops.Processes[6300] = new FakeProcState(6300, 8888L, "stressapp", false, ProcessPriorityClass.Normal, new IntPtr(0xF));

            using (CpuReducer cpu = new CpuReducer(ops))
            {
                Exception workerEx = null;
                using (ManualResetEventSlim startGate = new ManualResetEventSlim(false))
                {
                    Thread setter = new Thread(new ThreadStart(delegate
                    {
                        try
                        {
                            startGate.Wait(5000);
                            for (int i = 0; i < 60; i++)
                            {
                                cpu.SetCpuCap(6300, "stressapp", 25 + (i % 50));
                            }
                        }
                        catch (Exception ex)
                        {
                            Interlocked.CompareExchange(ref workerEx, ex, null);
                        }
                    }));

                    Thread remover = new Thread(new ThreadStart(delegate
                    {
                        try
                        {
                            startGate.Wait(5000);
                            for (int i = 0; i < 60; i++)
                            {
                                cpu.RemoveCpuCap(6300, "stressapp");
                            }
                        }
                        catch (Exception ex)
                        {
                            Interlocked.CompareExchange(ref workerEx, ex, null);
                        }
                    }));

                    setter.Start();
                    remover.Start();
                    startGate.Set();

                    Assert.True(setter.Join(10000), "Thread setter deve terminar.");
                    Assert.True(remover.Join(10000), "Thread remover deve terminar.");
                    Assert.Null(workerEx, "Nenhuma excecao ou use-after-close pode ocorrer na concorrencia Set/Remove: " + (workerEx != null ? workerEx.Message : ""));
                }

                // Idempotencia de remocoes repetidas
                Assert.True(cpu.RemoveCpuCap(6300, "stressapp"), "RemoveCpuCap final deve ser idempotente.");
                Assert.True(cpu.RemoveCpuCap(6300, "stressapp"), "Segunda chamada a RemoveCpuCap deve ser idempotente.");
                Assert.Equal(0, ops.UseAfterCloseCount, "ZERO usos de handle apos fechamento permitidos.");
                Assert.Equal(0, cpu.ActiveJobHandleCount, "Nenhum Job deve permanecer registrado apos RemoveCpuCap.");
                Assert.Equal(0, ops.OpenJobHandles.Count, "Nenhum handle de Job deve vazar.");
            }
        }

        private static void JobObject_RealDisposableChild_ApplyUpdateRemoveAndNoHandleLeak()
        {
            int handlesBefore = Process.GetCurrentProcess().HandleCount;

            using (CpuReducer cpu = new CpuReducer())
            {
                for (int round = 0; round < 3; round++)
                {
                    Process child = StartDisposableIdleChild();
                    try
                    {
                        int pid = child.Id;
                        string name = child.ProcessName;

                        bool applied = cpu.SetCpuCap(pid, name, 45);
                        Assert.True(applied, "SetCpuCap real (45%) deve funcionar em processo filho descartavel (round " + round + ").");
                        Assert.Equal(45, cpu.GetCpuCapPercent(pid), "GetCpuCapPercent deve refletir 45%.");
                        Assert.Equal(1, cpu.ActiveJobHandleCount, "ActiveJobHandleCount deve ser 1.");

                        bool updated = cpu.SetCpuCap(pid, name, 30);
                        Assert.True(updated, "Atualizacao de SetCpuCap para 30% deve reutilizar o mesmo Job.");
                        Assert.Equal(30, cpu.GetCpuCapPercent(pid), "GetCpuCapPercent deve refletir 30%.");
                        Assert.Equal(1, cpu.ActiveJobHandleCount, "Atualizacao nao pode duplicar Job handle.");

                        bool removed = cpu.RemoveCpuCap(pid, name);
                        Assert.True(removed, "RemoveCpuCap deve remover limite e fechar handle.");
                        Assert.Equal(0, cpu.GetCpuCapPercent(pid), "Cap deve voltar para 0.");
                        Assert.Equal(0, cpu.ActiveJobHandleCount, "ActiveJobHandleCount deve voltar para 0.");

                        // Reaplica e encerra o filho abruptamente para validar PruneDeadProcesses()
                        Assert.True(cpu.SetCpuCap(pid, name, 50), "Reaplicacao antes de encerrar filho deve suceder.");
                    }
                    finally
                    {
                        StopDisposableChild(child);
                    }

                    int pruned = cpu.PruneDeadProcesses();
                    Assert.True(pruned >= 1, "PruneDeadProcesses deve detectar processo filho encerrado e fechar Job obsoleto.");
                    Assert.Equal(0, cpu.ActiveJobHandleCount, "ActiveJobHandleCount deve ser 0 apos podar filho morto.");
                }
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            int handlesAfter = Process.GetCurrentProcess().HandleCount;
            Assert.True(
                (handlesAfter - handlesBefore) < 50,
                string.Format("Possivel vazamento de handles em ciclos de Job Objects (antes={0}, depois={1}).", handlesBefore, handlesAfter));
        }

        private static void Restore_EcoQoSAndAffinity_PreservesCustomValuesAndHandlesFailures()
        {
            FakeCpuReducerOps ops = new FakeCpuReducerOps();
            ops.ProcessorCount = 8;
            FakeProcState proc = new FakeProcState(6400, 9999L, "customapp", false, ProcessPriorityClass.AboveNormal, new IntPtr(0x05));
            ops.Processes[6400] = proc;

            using (CpuReducer cpu = new CpuReducer(ops))
            {
                // 1. EcoQoS ON -> salva AboveNormal e baixa para Idle
                Assert.True(cpu.SetEfficiencyMode(6400, "customapp", true), "EcoQoS ON deve suceder.");
                Assert.Equal(ProcessPriorityClass.Idle, proc.Priority, "EcoQoS ON deve baixar prioridade para Idle.");

                // Falha simulada na restauracao de prioridade -> NAO pode declarar sucesso falso!
                ops.FailSetPriority = true;
                Assert.False(cpu.SetEfficiencyMode(6400, "customapp", false), "Falha ao restaurar prioridade original deve retornar false.");
                Assert.True(cpu.IsEcoQoSActive(6400), "Registro nao deve ser descartado enquanto restauracao falhar.");

                // Restaura com sucesso -> volta EXATAMENTE para AboveNormal (nao Normal!)
                ops.FailSetPriority = false;
                Assert.True(cpu.SetEfficiencyMode(6400, "customapp", false), "EcoQoS OFF deve restaurar prioridade original.");
                Assert.Equal(ProcessPriorityClass.AboveNormal, proc.Priority, "Prioridade restaurada deve ser exatamente AboveNormal.");
                Assert.False(cpu.IsEcoQoSActive(6400), "Registro de EcoQoS deve ser removido apos restauracao.");

                // 2. Afinidade 50% -> salva mascara custom 0x05 e aplica segunda metade (0xF0 em 8 cores)
                Assert.True(cpu.SetAffinityMask(6400, "customapp", true), "SetAffinityMask(true) deve suceder.");
                Assert.Equal(new IntPtr(0xF0), proc.Affinity, "Mascara 50% para 8 nucleos deve ser 0xF0.");

                // Falha na restauracao de afinidade -> retorna false sem falso sucesso
                ops.FailSetAffinity = true;
                Assert.False(cpu.SetAffinityMask(6400, "customapp", false), "Falha ao restaurar afinidade deve retornar false.");

                // Restaura com sucesso -> volta EXATAMENTE para 0x05 (nao 0xFF!)
                ops.FailSetAffinity = false;
                Assert.True(cpu.SetAffinityMask(6400, "customapp", false), "SetAffinityMask(false) deve restaurar afinidade original.");
                Assert.Equal(new IntPtr(0x05), proc.Affinity, "Afinidade deve voltar exatamente para 0x05.");
                Assert.False(cpu.HasSavedAffinity(6400), "Registro de afinidade deve ser removido apos restauracao.");

                // Chamada repetida de remocao (idempotente) nao sobrescreve afinidade personalizada 0x05
                ops.AffinitySetCalls = 0;
                Assert.True(cpu.SetAffinityMask(6400, "customapp", false), "Remocao repetida sem registro salvo deve ser idempotente.");
                Assert.Equal(0, ops.AffinitySetCalls, "Remocao idempotente nao deve alterar afinidade do processo.");
                Assert.Equal(new IntPtr(0x05), proc.Affinity, "Afinidade customizada 0x05 deve permanecer intacta.");
            }
        }

        private static void Restore_RealDisposableChild_EcoQoSPriorityAndCustomAffinityRestored()
        {
            Process child = StartDisposableIdleChild();
            try
            {
                int pid = child.Id;
                string name = child.ProcessName;

                // Define prioridade inicial personalizada (BelowNormal) e afinidade personalizada (CPU 0 = 0x1)
                child.PriorityClass = ProcessPriorityClass.BelowNormal;
                IntPtr customMask = new IntPtr(1);
                if (Environment.ProcessorCount >= 2)
                {
                    child.ProcessorAffinity = customMask;
                }

                using (CpuReducer cpu = new CpuReducer())
                {
                    // EcoQoS real em processo filho descartavel -> restaura exatamente BelowNormal
                    bool ecoOn = cpu.SetEfficiencyMode(pid, name, true);
                    Assert.True(ecoOn, "SetEfficiencyMode(true) real deve funcionar no processo filho descartavel.");
                    child.Refresh();
                    Assert.Equal(ProcessPriorityClass.Idle, child.PriorityClass, "Prioridade durante EcoQoS ON deve ser Idle.");

                    bool ecoOff = cpu.SetEfficiencyMode(pid, name, false);
                    Assert.True(ecoOff, "SetEfficiencyMode(false) real deve restaurar prioridade original.");
                    child.Refresh();
                    Assert.Equal(ProcessPriorityClass.BelowNormal, child.PriorityClass, "Prioridade real deve voltar exatamente para BelowNormal (nao Normal).");

                    // Afinidade real em processo filho descartavel (quando houver >= 2 cores) -> restaura 0x1
                    if (Environment.ProcessorCount >= 2)
                    {
                        bool affOn = cpu.SetAffinityMask(pid, name, true);
                        Assert.True(affOn, "SetAffinityMask(true) real deve funcionar no processo filho.");
                        child.Refresh();
                        Assert.False(child.ProcessorAffinity == customMask, "Afinidade durante 50% cores deve diferir de 0x1.");

                        bool affOff = cpu.SetAffinityMask(pid, name, false);
                        Assert.True(affOff, "SetAffinityMask(false) real deve restaurar afinidade original.");
                        child.Refresh();
                        Assert.Equal(customMask, child.ProcessorAffinity, "Afinidade real deve voltar exatamente para 0x1.");
                    }
                }
            }
            finally
            {
                StopDisposableChild(child);
            }
        }

        private static void Restore_ProBalance_DetectsPidReuseAndRestoresOriginalPriority()
        {
            FakeCpuReducerOps ops = new FakeCpuReducerOps();
            FakeProcState procA = new FakeProcState(6500, 3000L, "heavyA", false, ProcessPriorityClass.AboveNormal, new IntPtr(0xF));
            ops.Processes[6500] = procA;

            using (CpuReducer cpu = new CpuReducer(ops))
            {
                cpu.ProBalanceEnabled = true;
                cpu.ProBalanceThresholdPercent = 20.0;

                List<ProcessItem> highLoad = new List<ProcessItem>();
                highLoad.Add(new ProcessItem { Pid = 6500, Name = "heavyA", CpuPercent = 45.0, IsProtected = false });
                cpu.TickProBalance(highLoad);

                Assert.True(cpu.IsProBalanceActive(6500), "ProBalance deve rebaixar heavyA.");
                Assert.Equal(ProcessPriorityClass.BelowNormal, procA.Priority, "heavyA deve ser rebaixado para BelowNormal.");

                // 1. Caso normal: carga cai -> restaura exatamente AboveNormal
                List<ProcessItem> lowLoad = new List<ProcessItem>();
                lowLoad.Add(new ProcessItem { Pid = 6500, Name = "heavyA", CpuPercent = 2.0, IsProtected = false });
                cpu.TickProBalance(lowLoad);

                Assert.False(cpu.IsProBalanceActive(6500), "ProBalance deve liberar heavyA apos normalizacao.");
                Assert.Equal(ProcessPriorityClass.AboveNormal, procA.Priority, "heavyA deve voltar para AboveNormal.");

                // 2. Caso PID reuse: rebaixa heavyA novamente, depois PID 6500 vira newProcB (CreationTime=4000, Priority=High)
                cpu.TickProBalance(highLoad);
                Assert.True(cpu.IsProBalanceActive(6500), "heavyA deve ser rebaixado novamente.");

                FakeProcState procB = new FakeProcState(6500, 4000L, "newProcB", false, ProcessPriorityClass.High, new IntPtr(0xF));
                ops.Processes[6500] = procB;
                ops.PrioritySetCalls = 0;

                cpu.RestoreAllProBalance();
                Assert.Equal(ProcessPriorityClass.High, procB.Priority, "RestoreAllProBalance nao pode alterar prioridade do processo que reutilizou o PID.");
                Assert.Equal(0, ops.PrioritySetCalls, "Nenhuma chamada SetPriorityClass pode ocorrer no PID reutilizado.");
                Assert.Equal(0, cpu.ProBalanceActiveCount, "Registro obsoleto do ProBalance deve ter sido removido.");
            }
        }

        private static void DiskIo_IdentityAndPrune_PreventsUnboundedGrowthAndPidReuseLeak()
        {
            FakeIoOps ops = new FakeIoOps();
            ops.Processes[7000] = new FakeProcState(7000, 1111L, "downloader", false, ProcessPriorityClass.Normal, new IntPtr(0xF));

            DiskNetworkReducer disk = new DiskNetworkReducer(ops);

            // Aplica VeryLow no Processo A (PID 7000 @ 1111)
            Assert.True(disk.SetProcessIoPriority(7000, "downloader", NtApi.IoPriorityVeryLow), "SetProcessIoPriority(VeryLow) deve suceder.");
            Assert.True(disk.IsLowIoActive(7000), "IsLowIoActive deve retornar true para mesma identidade.");
            Assert.Equal(1, disk.TrackedLowIoCount, "TrackedLowIoCount deve ser 1.");

            // Simula reutilizacao do PID 7000 pelo Processo B (CreationTime = 2222)
            ops.Processes[7000] = new FakeProcState(7000, 2222L, "otherapp", false, ProcessPriorityClass.Normal, new IntPtr(0xF));
            ops.SetCalls = 0;

            // Tentar restaurar Normal no PID 7000 DEVE detectar PID reuse e NAO chamar NtSetInformationProcess no Processo B!
            Assert.False(disk.SetProcessIoPriority(7000, "downloader", NtApi.IoPriorityNormal), "Restauracao de I/O em PID reutilizado deve ser abortada.");
            Assert.Equal(0, ops.SetCalls, "NtSetInformationProcess nao pode ser chamado no processo que reutilizou o PID.");
            Assert.Equal(0, disk.TrackedLowIoCount, "Registro obsoleto deve ter sido removido.");
            Assert.False(disk.IsLowIoActive(7000), "Processo B nao pode herdar flag LowIo do Processo A.");

            // Teste de nao-crescimento indefinido: 50 processos entram em VeryLow e depois encerram -> auto-prune + PruneDeadIoProcesses
            for (int i = 0; i < 50; i++)
            {
                int pid = 7100 + i;
                ops.Processes[pid] = new FakeProcState(pid, 50000L + i, "job_" + i, false, ProcessPriorityClass.Normal, new IntPtr(0xF));
                Assert.True(disk.SetProcessIoPriority(pid, "job_" + i, NtApi.IoPriorityVeryLow), "Aplicacao VeryLow iteracao " + i);
                // Encerra imediatamente o processo anterior para simular rotatividade
                ops.Processes[pid].Exited = true;
            }

            // Auto-prune ao atingir limiar (>= 32) ja deve ter impedido acumulo de todos os 50
            Assert.True(disk.TrackedLowIoCount < 32, "Auto-prune deve impedir crescimento indefinido de _lowIoEntries (atual=" + disk.TrackedLowIoCount + ").");
            disk.PruneDeadIoProcesses();
            Assert.Equal(0, disk.TrackedLowIoCount, "PruneDeadIoProcesses deve zerar todos os PIDs encerrados.");
        }

        private static void DiskIo_RealDisposableChild_SetVeryLowAndRestoreNormal()
        {
            Process child = StartDisposableIdleChild();
            try
            {
                int pid = child.Id;
                string name = child.ProcessName;

                DiskNetworkReducer disk = new DiskNetworkReducer();
                bool setLow = disk.SetProcessIoPriority(pid, name, NtApi.IoPriorityVeryLow);
                Assert.True(setLow, "SetProcessIoPriority(VeryLow) real deve funcionar em processo filho descartavel.");
                Assert.True(disk.IsLowIoActive(pid), "IsLowIoActive deve refletir VeryLow ativo.");

                bool restored = disk.SetProcessIoPriority(pid, name, NtApi.IoPriorityNormal);
                Assert.True(restored, "SetProcessIoPriority(Normal) real deve restaurar processo filho.");
                Assert.False(disk.IsLowIoActive(pid), "IsLowIoActive deve voltar a false apos restauracao.");
                Assert.Equal(0, disk.TrackedLowIoCount, "TrackedLowIoCount deve voltar a 0.");

                // Reaplica e encerra o filho -> IsLowIoActive deve detectar processo morto e limpar registro
                Assert.True(disk.SetProcessIoPriority(pid, name, NtApi.IoPriorityVeryLow), "Reaplicacao VeryLow deve suceder.");
                StopDisposableChild(child);
                child = null;

                Assert.False(disk.IsLowIoActive(pid), "IsLowIoActive deve retornar false apos encerramento do filho.");
                Assert.Equal(0, disk.TrackedLowIoCount, "Registro de filho encerrado deve ser podado.");
            }
            finally
            {
                StopDisposableChild(child);
            }
        }

        private static void Integration_RealChild_MemoryCpuAndDiskAllOperateAndRestoreCleanly()
        {
            int handlesBefore = Process.GetCurrentProcess().HandleCount;
            Process child = StartDisposableIdleChild();
            try
            {
                int pid = child.Id;
                string name = child.ProcessName;

                child.PriorityClass = ProcessPriorityClass.BelowNormal;
                IntPtr customMask = new IntPtr(1);
                bool multiCore = Environment.ProcessorCount >= 2;
                if (multiCore)
                {
                    child.ProcessorAffinity = customMask;
                }

                MemoryReducer mem = new MemoryReducer();
                DiskNetworkReducer disk = new DiskNetworkReducer();
                using (CpuReducer cpu = new CpuReducer())
                {
                    Assert.True(mem.TrimSingleProcess(pid, name), "MemoryReducer.TrimSingleProcess deve operar no processo filho real.");
                    Assert.True(cpu.SetCpuCap(pid, name, 40), "CpuReducer.SetCpuCap(40%) deve operar no mesmo filho real.");
                    Assert.True(cpu.SetEfficiencyMode(pid, name, true), "CpuReducer.SetEfficiencyMode(true) deve operar no mesmo filho real.");
                    if (multiCore)
                    {
                        Assert.True(cpu.SetAffinityMask(pid, name, true), "CpuReducer.SetAffinityMask(true) deve operar no mesmo filho real.");
                    }
                    Assert.True(disk.SetProcessIoPriority(pid, name, NtApi.IoPriorityVeryLow), "DiskNetworkReducer.SetProcessIoPriority(VeryLow) deve operar no mesmo filho real.");

                    // Confirma estados observaveis no SO e nos servicos
                    child.Refresh();
                    Assert.Equal(ProcessPriorityClass.Idle, child.PriorityClass, "Prioridade observavel deve ser Idle com EcoQoS ativo.");
                    if (multiCore)
                    {
                        Assert.False(child.ProcessorAffinity == customMask, "Afinidade observavel deve ter mudado da mascara customizada.");
                    }
                    Assert.Equal(40, cpu.GetCpuCapPercent(pid), "CpuCapPercent deve refletir 40%.");
                    Assert.True(cpu.IsEcoQoSActive(pid), "EcoQoS deve estar ativo.");
                    Assert.True(disk.IsLowIoActive(pid), "LowIo deve estar ativo.");

                    // Reverte todos os controles em ordem cruzada e confirma restauracao exata no SO
                    Assert.True(disk.SetProcessIoPriority(pid, name, NtApi.IoPriorityNormal), "Restauracao de I/O deve suceder.");
                    Assert.True(cpu.RemoveCpuCap(pid, name), "Remocao de CpuCap deve suceder.");
                    if (multiCore)
                    {
                        Assert.True(cpu.SetAffinityMask(pid, name, false), "Restauracao de afinidade deve suceder.");
                    }
                    Assert.True(cpu.SetEfficiencyMode(pid, name, false), "Desativacao de EcoQoS deve restaurar prioridade original.");

                    child.Refresh();
                    Assert.Equal(ProcessPriorityClass.BelowNormal, child.PriorityClass, "Prioridade observavel deve retornar exatamente para BelowNormal.");
                    if (multiCore)
                    {
                        Assert.Equal(customMask, child.ProcessorAffinity, "Afinidade observavel deve retornar exatamente para 0x1.");
                    }
                    Assert.Equal(0, cpu.GetCpuCapPercent(pid), "CpuCapPercent deve retornar a 0.");
                    Assert.Equal(0, cpu.ActiveJobHandleCount, "ActiveJobHandleCount deve ser 0.");
                    Assert.Equal(0, cpu.TrackedEcoQosCount, "TrackedEcoQosCount deve ser 0.");
                    Assert.Equal(0, cpu.TrackedAffinityCount, "TrackedAffinityCount deve ser 0.");
                    Assert.Equal(0, disk.TrackedLowIoCount, "TrackedLowIoCount deve ser 0.");
                }
            }
            finally
            {
                StopDisposableChild(child);
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            int handlesAfter = Process.GetCurrentProcess().HandleCount;
            Assert.True(
                (handlesAfter - handlesBefore) < 50,
                string.Format("Possivel vazamento de handles na integracao Memory+CPU+Disk (antes={0}, depois={1}).", handlesBefore, handlesAfter));
        }

        private static void Integration_RealChild_ProcessExitWhileTrackedByCpuAndDisk_PrunesCleanlyWithoutLeaks()
        {
            int handlesBefore = Process.GetCurrentProcess().HandleCount;
            Process child = StartDisposableIdleChild();
            int pid = child.Id;
            string name = child.ProcessName;

            MemoryReducer mem = new MemoryReducer();
            DiskNetworkReducer disk = new DiskNetworkReducer();
            using (CpuReducer cpu = new CpuReducer())
            {
                try
                {
                    Assert.True(cpu.SetCpuCap(pid, name, 45), "SetCpuCap inicial deve suceder.");
                    Assert.True(cpu.SetEfficiencyMode(pid, name, true), "EcoQoS inicial deve suceder.");
                    if (Environment.ProcessorCount >= 2)
                    {
                        Assert.True(cpu.SetAffinityMask(pid, name, true), "Afinidade inicial deve suceder.");
                    }
                    Assert.True(disk.SetProcessIoPriority(pid, name, NtApi.IoPriorityVeryLow), "LowIo inicial deve suceder.");
                }
                finally
                {
                    // Encerra o processo filho abruptamente enquanto ambos os componentes mantem estado
                    StopDisposableChild(child);
                    child = null;
                }

                // Todos os componentes devem lidar de forma segura com o processo encerrado
                Assert.False(mem.TrimSingleProcess(pid, name), "MemoryReducer deve falhar fechado em processo encerrado.");
                Assert.False(disk.SetProcessIoPriority(pid, name, NtApi.IoPriorityNormal), "DiskNetworkReducer deve falhar em processo encerrado e limpar registro.");
                Assert.True(cpu.SetEfficiencyMode(pid, name, false), "EcoQoS OFF em processo ja encerrado deve limpar registro obsoleto.");
                Assert.True(cpu.SetAffinityMask(pid, name, false), "Afinidade OFF em processo ja encerrado deve limpar registro obsoleto.");

                cpu.PruneDeadProcesses();
                disk.PruneDeadIoProcesses();

                Assert.Equal(0, cpu.ActiveJobHandleCount, "Job Object de processo encerrado deve ser podado e fechado.");
                Assert.Equal(0, cpu.TrackedEcoQosCount, "EcoQoS de processo encerrado deve ser removido.");
                Assert.Equal(0, cpu.TrackedAffinityCount, "Afinidade de processo encerrado deve ser removida.");
                Assert.Equal(0, disk.TrackedLowIoCount, "LowIo de processo encerrado deve ser removido.");
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            int handlesAfter = Process.GetCurrentProcess().HandleCount;
            Assert.True(
                (handlesAfter - handlesBefore) < 50,
                string.Format("Possivel vazamento de handles apos encerramento de processo rastreado (antes={0}, depois={1}).", handlesBefore, handlesAfter));
        }

        private static void Integration_SelfPidAndProtectedProcesses_ConsistentRejectionAcrossAllServices()
        {
            int selfPid = Process.GetCurrentProcess().Id;
            MemoryReducer mem = new MemoryReducer();
            DiskNetworkReducer disk = new DiskNetworkReducer();

            using (CpuReducer cpu = new CpuReducer())
            {
                // Autoprotecao por PID atual mesmo quando o nome informado e forjado ("worker")
                Assert.False(mem.TrimSingleProcess(selfPid, "worker"), "MemoryReducer deve bloquear proprio PID.");
                Assert.False(cpu.SetCpuCap(selfPid, "worker", 50), "CpuReducer.SetCpuCap deve bloquear proprio PID.");
                Assert.False(cpu.SetEfficiencyMode(selfPid, "worker", true), "CpuReducer.SetEfficiencyMode deve bloquear proprio PID.");
                Assert.False(cpu.SetAffinityMask(selfPid, "worker", true), "CpuReducer.SetAffinityMask deve bloquear proprio PID.");
                Assert.False(cpu.SetPriority(selfPid, "worker", Kernel32Api.BELOW_NORMAL_PRIORITY_CLASS, "BelowNormal"), "CpuReducer.SetPriority deve bloquear proprio PID.");
                Assert.False(disk.SetProcessIoPriority(selfPid, "worker", NtApi.IoPriorityVeryLow), "DiskNetworkReducer deve bloquear proprio PID.");

                // Rejeicao consistente de PIDs criticos, processos de seguranca, anti-cheat e caminhos qualificados
                int[] testPids = new int[] { 0, 4, 65001, 65002, 65003 };
                string[] testNames = new string[] { "Idle", "System", "MsMpEng", "EasyAntiCheat", @"C:\Windows\System32\lsass.exe" };
                for (int i = 0; i < testPids.Length; i++)
                {
                    Assert.False(mem.TrimSingleProcess(testPids[i], testNames[i]), "MemoryReducer deve rejeitar " + testNames[i]);
                    Assert.False(cpu.SetCpuCap(testPids[i], testNames[i], 30), "CpuReducer.SetCpuCap deve rejeitar " + testNames[i]);
                    Assert.False(cpu.SetEfficiencyMode(testPids[i], testNames[i], true), "CpuReducer.SetEfficiencyMode deve rejeitar " + testNames[i]);
                    Assert.False(cpu.SetAffinityMask(testPids[i], testNames[i], true), "CpuReducer.SetAffinityMask deve rejeitar " + testNames[i]);
                    Assert.False(disk.SetProcessIoPriority(testPids[i], testNames[i], NtApi.IoPriorityVeryLow), "DiskNetworkReducer deve rejeitar " + testNames[i]);
                }

                Assert.Equal(0, cpu.ActiveJobHandleCount, "Nenhum Job deve ser criado para processos bloqueados.");
                Assert.Equal(0, disk.TrackedLowIoCount, "Nenhum registro de I/O deve ser criado para processos bloqueados.");
            }
        }

        private static void Integration_CrossComponent_ProBalanceEcoQoSAndAffinityCoordination()
        {
            FakeCpuReducerOps ops = new FakeCpuReducerOps();
            ops.ProcessorCount = 8;
            FakeProcState proc = new FakeProcState(7500, 9090L, "renderapp", false, ProcessPriorityClass.AboveNormal, new IntPtr(0x05));
            ops.Processes[7500] = proc;

            using (CpuReducer cpu = new CpuReducer(ops))
            {
                cpu.ProBalanceEnabled = true;
                cpu.ProBalanceThresholdPercent = 20.0;

                // 1. ProBalance rebaixa AboveNormal -> BelowNormal
                List<ProcessItem> highLoad = new List<ProcessItem>();
                highLoad.Add(new ProcessItem { Pid = 7500, Name = "renderapp", CpuPercent = 50.0, IsProtected = false });
                cpu.TickProBalance(highLoad);
                Assert.True(cpu.IsProBalanceActive(7500), "ProBalance deve ativar para renderapp.");
                Assert.Equal(ProcessPriorityClass.BelowNormal, proc.Priority, "ProBalance deve rebaixar para BelowNormal.");

                // 2. Afinidade e restrita enquanto ProBalance esta ativo
                Assert.True(cpu.SetAffinityMask(7500, "renderapp", true), "SetAffinityMask(true) deve suceder.");
                Assert.Equal(new IntPtr(0xF0), proc.Affinity, "Afinidade deve ir para 0xF0.");

                // 3. EcoQoS ON assume posse da prioridade original AboveNormal e libera registro do ProBalance
                Assert.True(cpu.SetEfficiencyMode(7500, "renderapp", true), "EcoQoS ON deve suceder.");
                Assert.Equal(ProcessPriorityClass.Idle, proc.Priority, "EcoQoS ON deve definir Idle.");
                Assert.False(cpu.IsProBalanceActive(7500), "EcoQoS deve assumir controle do PID e limpar registro do ProBalance.");

                // 4. Novo tick do ProBalance com CPU baixa (1%) NAO pode sobrescrever Idle enquanto EcoQoS esta ativo!
                List<ProcessItem> lowLoad = new List<ProcessItem>();
                lowLoad.Add(new ProcessItem { Pid = 7500, Name = "renderapp", CpuPercent = 1.0, IsProtected = false });
                cpu.TickProBalance(lowLoad);
                Assert.Equal(ProcessPriorityClass.Idle, proc.Priority, "TickProBalance nao pode clobber prioridade Idle enquanto EcoQoS esta ativo.");

                // 5. Novo pico de CPU enquanto EcoQoS esta ativo tambem NAO deve reativar ProBalance sobre EcoQoS
                cpu.TickProBalance(highLoad);
                Assert.False(cpu.IsProBalanceActive(7500), "ProBalance nao deve sobrescrever processo em EcoQoS.");
                Assert.Equal(ProcessPriorityClass.Idle, proc.Priority, "Prioridade deve permanecer Idle.");

                // 6. Restaurar afinidade nao afeta prioridade Idle nem EcoQoS
                Assert.True(cpu.SetAffinityMask(7500, "renderapp", false), "SetAffinityMask(false) deve restaurar afinidade.");
                Assert.Equal(new IntPtr(0x05), proc.Affinity, "Afinidade deve voltar exatamente para 0x05.");
                Assert.Equal(ProcessPriorityClass.Idle, proc.Priority, "Restaurar afinidade nao pode alterar prioridade do EcoQoS.");

                // 7. Desativar EcoQoS restaura exatamente a prioridade original anterior ao ProBalance (AboveNormal!)
                Assert.True(cpu.SetEfficiencyMode(7500, "renderapp", false), "EcoQoS OFF deve restaurar prioridade original.");
                Assert.Equal(ProcessPriorityClass.AboveNormal, proc.Priority, "Prioridade deve voltar exatamente para AboveNormal (anterior ao ProBalance).");
            }
        }

        private static void Integration_CpuAndDisk_MultiThreadSetRemovePruneAndDisposeStress_NoLeaksOrDuplicateJobs()
        {
            FakeCpuReducerOps cpuOps = new FakeCpuReducerOps();
            cpuOps.ProcessorCount = 8;
            cpuOps.JobCreateDelayMs = 2;
            cpuOps.Processes[7600] = new FakeProcState(7600, 123456L, "stressworker", false, ProcessPriorityClass.Normal, new IntPtr(0x0F));

            FakeIoOps ioOps = new FakeIoOps();
            ioOps.Processes[7600] = new FakeProcState(7600, 123456L, "stressworker", false, ProcessPriorityClass.Normal, new IntPtr(0x0F));

            DiskNetworkReducer disk = new DiskNetworkReducer(ioOps);
            CpuReducer cpu = new CpuReducer(cpuOps);
            Exception workerEx = null;

            using (ManualResetEventSlim startGate = new ManualResetEventSlim(false))
            {
                Thread[] workers = new Thread[6];
                workers[0] = new Thread(new ThreadStart(delegate
                {
                    try
                    {
                        startGate.Wait(5000);
                        for (int i = 0; i < 40; i++) cpu.SetCpuCap(7600, "stressworker", 20 + (i % 60));
                    }
                    catch (Exception ex) { Interlocked.CompareExchange(ref workerEx, ex, null); }
                }));
                workers[1] = new Thread(new ThreadStart(delegate
                {
                    try
                    {
                        startGate.Wait(5000);
                        for (int i = 0; i < 40; i++) cpu.SetCpuCap(7600, "stressworker", 30 + (i % 50));
                    }
                    catch (Exception ex) { Interlocked.CompareExchange(ref workerEx, ex, null); }
                }));
                workers[2] = new Thread(new ThreadStart(delegate
                {
                    try
                    {
                        startGate.Wait(5000);
                        for (int i = 0; i < 40; i++) cpu.RemoveCpuCap(7600, "stressworker");
                    }
                    catch (Exception ex) { Interlocked.CompareExchange(ref workerEx, ex, null); }
                }));
                workers[3] = new Thread(new ThreadStart(delegate
                {
                    try
                    {
                        startGate.Wait(5000);
                        for (int i = 0; i < 40; i++)
                        {
                            cpu.PruneDeadProcesses();
                            cpu.GetCpuCapPercent(7600);
                        }
                    }
                    catch (Exception ex) { Interlocked.CompareExchange(ref workerEx, ex, null); }
                }));
                workers[4] = new Thread(new ThreadStart(delegate
                {
                    try
                    {
                        startGate.Wait(5000);
                        for (int i = 0; i < 30; i++)
                        {
                            cpu.SetEfficiencyMode(7600, "stressworker", (i % 2) == 0);
                            cpu.SetAffinityMask(7600, "stressworker", (i % 2) == 0);
                        }
                    }
                    catch (Exception ex) { Interlocked.CompareExchange(ref workerEx, ex, null); }
                }));
                workers[5] = new Thread(new ThreadStart(delegate
                {
                    try
                    {
                        startGate.Wait(5000);
                        for (int i = 0; i < 40; i++)
                        {
                            disk.SetProcessIoPriority(7600, "stressworker", (i % 2) == 0 ? NtApi.IoPriorityVeryLow : NtApi.IoPriorityNormal);
                            disk.PruneDeadIoProcesses();
                        }
                    }
                    catch (Exception ex) { Interlocked.CompareExchange(ref workerEx, ex, null); }
                }));

                for (int i = 0; i < workers.Length; i++) workers[i].Start();
                startGate.Set();

                // Aciona Dispose concorrentemente durante a execucao das threads para validar ausencia de vazamento pos-Dispose
                Thread.Sleep(25);
                cpu.Dispose();

                for (int i = 0; i < workers.Length; i++)
                {
                    Assert.True(workers[i].Join(15000), "Thread de estresse " + i + " deveria encerrar sem deadlock.");
                }
            }

            Assert.Null(workerEx, "Nenhuma excecao ou use-after-close pode ocorrer sob estresse concorrente: " + (workerEx != null ? workerEx.Message : ""));
            Assert.Equal(0, cpuOps.UseAfterCloseCount, "ZERO use-after-close ou double-close permitidos.");
            Assert.Equal(0, cpu.ActiveJobHandleCount, "ActiveJobHandleCount deve ser 0 apos Dispose concorrente.");
            Assert.Equal(0, cpuOps.OpenJobHandles.Count, "ZERO handles de Job podem vazar apos Dispose concorrente.");
            Assert.Equal(0, cpu.TrackedEcoQosCount, "TrackedEcoQosCount deve ser 0 apos Dispose.");
            Assert.Equal(0, cpu.TrackedAffinityCount, "TrackedAffinityCount deve ser 0 apos Dispose.");

            disk.SetProcessIoPriority(7600, "stressworker", NtApi.IoPriorityNormal);
            Assert.Equal(0, disk.TrackedLowIoCount, "TrackedLowIoCount deve retornar a 0.");
        }

        private static void Integration_RealChild_ConcurrentMemoryCpuDiskOperations_NoDeadlockAndNoHandleLeak()
        {
            int handlesBefore = Process.GetCurrentProcess().HandleCount;
            Process child = StartDisposableIdleChild();
            try
            {
                int pid = child.Id;
                string name = child.ProcessName;

                MemoryReducer mem = new MemoryReducer();
                DiskNetworkReducer disk = new DiskNetworkReducer();
                using (CpuReducer cpu = new CpuReducer())
                {
                    Exception workerEx = null;
                    using (ManualResetEventSlim startGate = new ManualResetEventSlim(false))
                    {
                        Thread tMem = new Thread(new ThreadStart(delegate
                        {
                            try
                            {
                                startGate.Wait(5000);
                                for (int i = 0; i < 8; i++) mem.TrimSingleProcess(pid, name);
                            }
                            catch (Exception ex) { Interlocked.CompareExchange(ref workerEx, ex, null); }
                        }));
                        Thread tCpuCap = new Thread(new ThreadStart(delegate
                        {
                            try
                            {
                                startGate.Wait(5000);
                                for (int i = 0; i < 8; i++)
                                {
                                    cpu.SetCpuCap(pid, name, 30 + (i * 5));
                                    cpu.GetCpuCapPercent(pid);
                                }
                            }
                            catch (Exception ex) { Interlocked.CompareExchange(ref workerEx, ex, null); }
                        }));
                        Thread tCpuPrune = new Thread(new ThreadStart(delegate
                        {
                            try
                            {
                                startGate.Wait(5000);
                                for (int i = 0; i < 8; i++)
                                {
                                    cpu.PruneDeadProcesses();
                                    cpu.IsEcoQoSActive(pid);
                                }
                            }
                            catch (Exception ex) { Interlocked.CompareExchange(ref workerEx, ex, null); }
                        }));
                        Thread tDisk = new Thread(new ThreadStart(delegate
                        {
                            try
                            {
                                startGate.Wait(5000);
                                for (int i = 0; i < 8; i++)
                                {
                                    disk.SetProcessIoPriority(pid, name, (i % 2 == 0) ? NtApi.IoPriorityVeryLow : NtApi.IoPriorityNormal);
                                    disk.IsLowIoActive(pid);
                                }
                            }
                            catch (Exception ex) { Interlocked.CompareExchange(ref workerEx, ex, null); }
                        }));

                        tMem.Start();
                        tCpuCap.Start();
                        tCpuPrune.Start();
                        tDisk.Start();
                        startGate.Set();

                        Assert.True(tMem.Join(15000), "Thread MemoryReducer deve concluir sem deadlock.");
                        Assert.True(tCpuCap.Join(15000), "Thread CpuReducer Cap deve concluir sem deadlock.");
                        Assert.True(tCpuPrune.Join(15000), "Thread CpuReducer Prune deve concluir sem deadlock.");
                        Assert.True(tDisk.Join(15000), "Thread DiskNetworkReducer deve concluir sem deadlock.");
                        Assert.Null(workerEx, "Operacoes concorrentes reais nao devem lancar excecao: " + (workerEx != null ? workerEx.Message : ""));
                    }

                    Assert.True(cpu.RemoveCpuCap(pid, name), "RemoveCpuCap final deve suceder.");
                    Assert.True(disk.SetProcessIoPriority(pid, name, NtApi.IoPriorityNormal), "Restauracao final de I/O deve suceder.");
                    Assert.Equal(0, cpu.ActiveJobHandleCount, "ActiveJobHandleCount deve ser 0.");
                    Assert.Equal(0, disk.TrackedLowIoCount, "TrackedLowIoCount deve ser 0.");
                }
            }
            finally
            {
                StopDisposableChild(child);
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            int handlesAfter = Process.GetCurrentProcess().HandleCount;
            Assert.True(
                (handlesAfter - handlesBefore) < 50,
                string.Format("Possivel vazamento de handles em concorrencia real Memory+CPU+Disk (antes={0}, depois={1}).", handlesBefore, handlesAfter));
        }

        private static void FIN_AUD4_MED_01_ReapplyEcoQoS_TransientPriorityFailure_PreservesOriginalPriority()
        {
            FakeCpuReducerOps ops = new FakeCpuReducerOps();
            FakeProcState proc = new FakeProcState(7801, 800001L, "renderjob", false, ProcessPriorityClass.AboveNormal, new IntPtr(0x0F));
            ops.Processes[7801] = proc;

            using (CpuReducer cpu = new CpuReducer(ops))
            {
                // 1. Primeira ativacao de EcoQoS salva AboveNormal e baixa para Idle
                Assert.True(cpu.SetEfficiencyMode(7801, "renderjob", true), "Primeira ativacao de EcoQoS deve suceder.");
                Assert.True(cpu.IsEcoQoSActive(7801), "EcoQoS deve estar registrado.");
                Assert.True(proc.EcoQoSEnabled, "EcoQoS nativo deve estar habilitado.");
                Assert.Equal(ProcessPriorityClass.Idle, proc.Priority, "Prioridade deve ter sido reduzida para Idle.");

                // 2. Segunda chamada com falha transitoria em TrySetPriorityClass(Idle) NAO pode apagar AboveNormal salvo!
                ops.FailSetPriority = true;
                Assert.True(cpu.SetEfficiencyMode(7801, "renderjob", true), "Reaplicacao de EcoQoS deve concluir sem descartar estado original.");
                Assert.True(cpu.IsEcoQoSActive(7801), "EcoQoS deve continuar ativo.");

                // 3. Desativacao restaura EXATAMENTE AboveNormal (este passo falharia antes da correcao FIN-AUD4-MED-01)
                ops.FailSetPriority = false;
                Assert.True(cpu.SetEfficiencyMode(7801, "renderjob", false), "EcoQoS OFF deve restaurar prioridade original.");
                Assert.False(proc.EcoQoSEnabled, "EcoQoS nativo deve ser desativado.");
                Assert.Equal(ProcessPriorityClass.AboveNormal, proc.Priority, "Prioridade original AboveNormal deve ser preservada e restaurada apos falha transitoria de reaplicacao.");
                Assert.False(cpu.IsEcoQoSActive(7801), "Registro deve ser removido apos restauracao.");

                // 4. Garantia contra PID reuse apos reaplicacao: processo novo com outro CreationTime nao pode herdar AboveNormal
                Assert.True(cpu.SetEfficiencyMode(7801, "renderjob", true), "Nova ativacao no processo original.");
                FakeProcState reused = new FakeProcState(7801, 900002L, "newapp", false, ProcessPriorityClass.High, new IntPtr(0x0F));
                reused.EcoQoSEnabled = false;
                ops.Processes[7801] = reused;

                Assert.False(cpu.SetEfficiencyMode(7801, "renderjob", false), "PID reutilizado deve ser rejeitado em EcoQoS OFF.");
                Assert.Equal(ProcessPriorityClass.High, reused.Priority, "Prioridade do novo processo (PID reuse) nao pode ser modificada.");
            }
        }

        private static void FIN_AUD4_MED_01_DisposeDuringSetEfficiencyMode_RollsBackMutationsDeterministically()
        {
            // Caso 1: mesma identidade viva -> Dispose vence antes do commit -> rollback restaura EcoQoS=false e Priority=AboveNormal
            FakeCpuReducerOps ops = new FakeCpuReducerOps();
            FakeProcState proc = new FakeProcState(7802, 810001L, "videoenc", false, ProcessPriorityClass.AboveNormal, new IntPtr(0x0F));
            ops.Processes[7802] = proc;

            CpuReducer cpu = new CpuReducer(ops);
            using (ManualResetEventSlim mutatedBarrier = new ManualResetEventSlim(false))
            using (ManualResetEventSlim allowCommitBarrier = new ManualResetEventSlim(false))
            {
                bool armed = true;
                ops.OnAfterSetPriority = delegate(int pid, ProcessPriorityClass targetPrio)
                {
                    if (armed && pid == 7802 && targetPrio == ProcessPriorityClass.Idle)
                    {
                        armed = false;
                        mutatedBarrier.Set();
                        allowCommitBarrier.Wait(5000);
                    }
                };

                bool? applyResult = null;
                Exception workerEx = null;
                Thread t = new Thread(new ThreadStart(delegate
                {
                    try
                    {
                        applyResult = cpu.SetEfficiencyMode(7802, "videoenc", true);
                    }
                    catch (Exception ex)
                    {
                        workerEx = ex;
                    }
                }));

                t.Start();
                Assert.True(mutatedBarrier.Wait(5000), "SetEfficiencyMode deveria atingir a barreira apos mutacao nativa e antes do commit.");
                Assert.True(proc.EcoQoSEnabled, "EcoQoS deve estar aplicado antes do Dispose.");
                Assert.Equal(ProcessPriorityClass.Idle, proc.Priority, "Prioridade deve estar em Idle antes do Dispose.");

                cpu.Dispose();
                allowCommitBarrier.Set();

                Assert.True(t.Join(5000), "Thread de SetEfficiencyMode deveria encerrar sem deadlock.");
                Assert.Null(workerEx, "Nenhuma excecao inesperada deve ocorrer: " + (workerEx != null ? workerEx.Message : ""));
                Assert.True(applyResult.HasValue && !applyResult.Value, "SetEfficiencyMode interrompido por Dispose deve retornar false.");
                Assert.False(proc.EcoQoSEnabled, "Rollback de Dispose deve reverter EcoQoS para false.");
                Assert.Equal(ProcessPriorityClass.AboveNormal, proc.Priority, "Rollback de Dispose deve restaurar exatamente AboveNormal.");
                Assert.Equal(0, cpu.TrackedEcoQosCount, "Nenhuma entrada deve permanecer registrada apos Dispose.");
                Assert.Equal(0, ops.OpenJobHandles.Count, "Nenhum handle pode vazar.");
            }

            // Caso 2: PID reutilizado antes do rollback -> rollback NAO pode modificar o novo processo
            FakeCpuReducerOps opsReuse = new FakeCpuReducerOps();
            FakeProcState procA = new FakeProcState(7802, 810002L, "oldproc", false, ProcessPriorityClass.AboveNormal, new IntPtr(0x0F));
            opsReuse.Processes[7802] = procA;

            CpuReducer cpuReuse = new CpuReducer(opsReuse);
            using (ManualResetEventSlim mutatedBarrier = new ManualResetEventSlim(false))
            using (ManualResetEventSlim allowCommitBarrier = new ManualResetEventSlim(false))
            {
                bool armed = true;
                opsReuse.OnAfterSetPriority = delegate(int pid, ProcessPriorityClass targetPrio)
                {
                    if (armed && pid == 7802 && targetPrio == ProcessPriorityClass.Idle)
                    {
                        armed = false;
                        mutatedBarrier.Set();
                        allowCommitBarrier.Wait(5000);
                    }
                };

                Thread t = new Thread(new ThreadStart(delegate
                {
                    cpuReuse.SetEfficiencyMode(7802, "oldproc", true);
                }));
                t.Start();

                Assert.True(mutatedBarrier.Wait(5000), "Barreira deveria disparar antes do commit.");

                // Substitui PID 7802 por novo processo B antes do rollback
                FakeProcState procB = new FakeProcState(7802, 999999L, "brandnew", false, ProcessPriorityClass.High, new IntPtr(0x0F));
                procB.EcoQoSEnabled = true;
                opsReuse.Processes[7802] = procB;

                cpuReuse.Dispose();
                allowCommitBarrier.Set();
                Assert.True(t.Join(5000), "Thread deveria concluir sem deadlock.");

                Assert.Equal(ProcessPriorityClass.High, procB.Priority, "Rollback de Dispose nao pode alterar prioridade do processo B (PID reuse).");
                Assert.True(procB.EcoQoSEnabled, "Rollback de Dispose nao pode alterar EcoQoS do processo B (PID reuse).");
            }
        }

        private static void FIN_AUD4_MED_01_DisposeDuringSetAffinityMask_RollsBackAffinityDeterministically()
        {
            // Caso 1: mesma identidade viva -> Dispose vence antes do commit -> rollback restaura mascara original 0x05
            FakeCpuReducerOps ops = new FakeCpuReducerOps();
            ops.ProcessorCount = 8;
            FakeProcState proc = new FakeProcState(7803, 820001L, "compiler", false, ProcessPriorityClass.Normal, new IntPtr(0x05));
            ops.Processes[7803] = proc;

            CpuReducer cpu = new CpuReducer(ops);
            using (ManualResetEventSlim mutatedBarrier = new ManualResetEventSlim(false))
            using (ManualResetEventSlim allowCommitBarrier = new ManualResetEventSlim(false))
            {
                bool armed = true;
                ops.OnAfterSetAffinity = delegate(int pid, IntPtr appliedMask)
                {
                    if (armed && pid == 7803 && appliedMask == new IntPtr(0xF0))
                    {
                        armed = false;
                        mutatedBarrier.Set();
                        allowCommitBarrier.Wait(5000);
                    }
                };

                bool? applyResult = null;
                Exception workerEx = null;
                Thread t = new Thread(new ThreadStart(delegate
                {
                    try
                    {
                        applyResult = cpu.SetAffinityMask(7803, "compiler", true);
                    }
                    catch (Exception ex)
                    {
                        workerEx = ex;
                    }
                }));

                t.Start();
                Assert.True(mutatedBarrier.Wait(5000), "SetAffinityMask deveria pausar apos aplicar 0xF0 e antes do commit.");
                Assert.Equal(new IntPtr(0xF0), proc.Affinity, "Mascara 0xF0 deve estar aplicada antes do Dispose.");

                cpu.Dispose();
                allowCommitBarrier.Set();

                Assert.True(t.Join(5000), "Thread de SetAffinityMask deve encerrar sem deadlock.");
                Assert.Null(workerEx, "Nenhuma excecao inesperada deve ocorrer: " + (workerEx != null ? workerEx.Message : ""));
                Assert.True(applyResult.HasValue && !applyResult.Value, "SetAffinityMask interrompido por Dispose deve retornar false.");
                Assert.Equal(new IntPtr(0x05), proc.Affinity, "Rollback de Dispose deve restaurar exatamente a mascara original 0x05.");
                Assert.Equal(0, cpu.TrackedAffinityCount, "Nenhuma entrada de afinidade pode permanecer apos Dispose.");
            }

            // Caso 2: PID reuse antes do rollback -> nao pode tocar no novo processo
            FakeCpuReducerOps opsReuse = new FakeCpuReducerOps();
            opsReuse.ProcessorCount = 8;
            opsReuse.Processes[7803] = new FakeProcState(7803, 820002L, "oldcomp", false, ProcessPriorityClass.Normal, new IntPtr(0x05));

            CpuReducer cpuReuse = new CpuReducer(opsReuse);
            using (ManualResetEventSlim mutatedBarrier = new ManualResetEventSlim(false))
            using (ManualResetEventSlim allowCommitBarrier = new ManualResetEventSlim(false))
            {
                bool armed = true;
                opsReuse.OnAfterSetAffinity = delegate(int pid, IntPtr appliedMask)
                {
                    if (armed && pid == 7803 && appliedMask == new IntPtr(0xF0))
                    {
                        armed = false;
                        mutatedBarrier.Set();
                        allowCommitBarrier.Wait(5000);
                    }
                };

                Thread t = new Thread(new ThreadStart(delegate
                {
                    cpuReuse.SetAffinityMask(7803, "oldcomp", true);
                }));
                t.Start();

                Assert.True(mutatedBarrier.Wait(5000), "Barreira deveria disparar antes do commit.");
                FakeProcState procB = new FakeProcState(7803, 988888L, "newcomp", false, ProcessPriorityClass.Normal, new IntPtr(0x03));
                opsReuse.Processes[7803] = procB;

                cpuReuse.Dispose();
                allowCommitBarrier.Set();
                Assert.True(t.Join(5000), "Thread deve encerrar sem deadlock.");
                Assert.Equal(new IntPtr(0x03), procB.Affinity, "Rollback de afinidade apos Dispose nao pode alterar processo B (PID reuse).");
            }
        }

        private static void FIN_AUD4_LOW_01_DiskIo_IsLowIoActivePrune_CleansIdleGateAndPreservesActiveGate()
        {
            FieldInfo gatesField = typeof(DiskNetworkReducer).GetField("_lowIoPidGates", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(gatesField, "Campo interno _lowIoPidGates deve existir em DiskNetworkReducer.");

            // Parte A: processo filho real descartavel -> VeryLow -> encerra -> poda via IsLowIoActive limpa entrada e gate ocioso
            DiskNetworkReducer realDisk = new DiskNetworkReducer();
            IDictionary realGates = (IDictionary)gatesField.GetValue(realDisk);
            Process child = StartDisposableIdleChild();
            int childPid = child.Id;
            string childName = child.ProcessName;
            try
            {
                Assert.True(realDisk.SetProcessIoPriority(childPid, childName, NtApi.IoPriorityVeryLow), "VeryLow real deve suceder no filho.");
                Assert.True(realGates.Contains(childPid), "Gate deve existir enquanto entrada LowIo esta ativa.");
            }
            finally
            {
                StopDisposableChild(child);
                child = null;
            }

            Assert.False(realDisk.IsLowIoActive(childPid), "IsLowIoActive deve detectar filho morto e retornar false.");
            Assert.Equal(0, realDisk.TrackedLowIoCount, "Entrada de estado deve ser removida por IsLowIoActive.");
            Assert.False(realGates.Contains(childPid), "Gate ocioso (RefCount == 0) deve ser removido de _lowIoPidGates na poda por IsLowIoActive.");
            Assert.Equal(0, realGates.Count, "Dicionario _lowIoPidGates nao deve reter chaves orfas.");

            // Parte B: gate com RefCount > 0 NAO pode ser removido prematuramente durante IsLowIoActive
            FakeIoOps ioOps = new FakeIoOps();
            ioOps.Processes[7901] = new FakeProcState(7901, 551100L, "ioworker", false, ProcessPriorityClass.Normal, new IntPtr(0x0F));
            DiskNetworkReducer mockDisk = new DiskNetworkReducer(ioOps);
            IDictionary mockGates = (IDictionary)gatesField.GetValue(mockDisk);

            Assert.True(mockDisk.SetProcessIoPriority(7901, "ioworker", NtApi.IoPriorityVeryLow), "Aplicacao inicial VeryLow deve suceder.");

            using (ManualResetEventSlim insideIoGate = new ManualResetEventSlim(false))
            using (ManualResetEventSlim releaseIoGate = new ManualResetEventSlim(false))
            {
                ioOps.OnBeforeSetIo = delegate(int pid)
                {
                    if (pid == 7901)
                    {
                        insideIoGate.Set();
                        releaseIoGate.Wait(5000);
                    }
                };

                Thread worker = new Thread(new ThreadStart(delegate
                {
                    mockDisk.SetProcessIoPriority(7901, "ioworker", NtApi.IoPriorityNormal);
                }));
                worker.Start();

                Assert.True(insideIoGate.Wait(5000), "Thread worker deve estar dentro de SetProcessIoPriority segurando RefCount > 0.");

                // Simula processo encerrando enquanto worker ainda segura o gate (RefCount == 1)
                ioOps.Processes[7901].Exited = true;
                Assert.False(mockDisk.IsLowIoActive(7901), "IsLowIoActive deve remover entrada obsoleta.");
                Assert.True(mockGates.Contains(7901), "Gate com RefCount > 0 NAO pode ser removido prematuramente por IsLowIoActive.");

                releaseIoGate.Set();
                Assert.True(worker.Join(5000), "Thread worker deve concluir sem deadlock.");
            }

            Assert.Equal(0, mockDisk.TrackedLowIoCount, "Nenhuma entrada de estado deve restar.");
            Assert.False(mockGates.Contains(7901), "Apos worker liberar o gate (RefCount == 0), o gate deve ser removido.");
            Assert.Equal(0, mockGates.Count, "_lowIoPidGates deve voltar a ficar vazio.");
        }

        private sealed class FakeProcState
        {
            public int Pid;
            public long CreationFt;
            public string Name;
            public bool Exited;
            public bool EcoQoSEnabled;
            public ProcessPriorityClass Priority;
            public IntPtr Affinity;

            public FakeProcState(int pid, long creationFt, string name, bool exited, ProcessPriorityClass prio, IntPtr affinity)
            {
                Pid = pid;
                CreationFt = creationFt;
                Name = name;
                Exited = exited;
                Priority = prio;
                Affinity = affinity;
            }
        }

        private sealed class FakeCpuReducerOps : ICpuReducerOperations
        {
            private readonly object _lock = new object();
            private long _nextJobId = 100;

            public readonly Dictionary<int, FakeProcState> Processes = new Dictionary<int, FakeProcState>();
            public readonly HashSet<IntPtr> OpenJobHandles = new HashSet<IntPtr>();
            public readonly HashSet<IntPtr> ClosedJobHandles = new HashSet<IntPtr>();

            public int ProcessorCount = 8;
            public int CurrentPid = 9999;
            public int ForegroundPid = -1;
            public bool FailSetJobRate;
            public bool FailAssignJob;
            public bool FailSetPriority;
            public bool FailSetAffinity;
            public int JobCreateDelayMs;
            public Action<int, ProcessPriorityClass> OnAfterSetPriority;
            public Action<int, IntPtr> OnAfterSetAffinity;

            public int JobsCreatedCount;
            public int JobDisableCalls;
            public int UseAfterCloseCount;
            public int PrioritySetCalls;
            public int AffinitySetCalls;
            public int EcoSetCalls;

            public bool TryInspectProcess(int pid, out ProcessIdentity identity, out string actualProcessName, out bool hasExited)
            {
                identity = new ProcessIdentity(0, 0);
                actualProcessName = null;
                hasExited = true;
                lock (_lock)
                {
                    FakeProcState st;
                    if (!Processes.TryGetValue(pid, out st)) return false;
                    hasExited = st.Exited;
                    if (st.Exited) return false;
                    identity = new ProcessIdentity(st.Pid, st.CreationFt);
                    actualProcessName = st.Name;
                    return true;
                }
            }

            public bool TrySetEcoQoS(int pid, ProcessIdentity expectedIdentity, bool enable, out int win32Error)
            {
                win32Error = 0;
                lock (_lock)
                {
                    EcoSetCalls++;
                    FakeProcState st;
                    if (!Processes.TryGetValue(pid, out st) || st.Exited || st.CreationFt != expectedIdentity.CreationFileTimeUtc)
                    {
                        win32Error = 87;
                        return false;
                    }
                    st.EcoQoSEnabled = enable;
                    return true;
                }
            }

            public bool TryGetPriorityClass(int pid, ProcessIdentity expectedIdentity, out ProcessPriorityClass priorityClass, out string error)
            {
                priorityClass = ProcessPriorityClass.Normal;
                error = null;
                lock (_lock)
                {
                    FakeProcState st;
                    if (!Processes.TryGetValue(pid, out st) || st.Exited || st.CreationFt != expectedIdentity.CreationFileTimeUtc)
                    {
                        error = "Identidade invalida.";
                        return false;
                    }
                    priorityClass = st.Priority;
                    return true;
                }
            }

            public bool TrySetPriorityClass(int pid, ProcessIdentity expectedIdentity, ProcessPriorityClass priorityClass, out string error)
            {
                error = null;
                bool ok = false;
                lock (_lock)
                {
                    PrioritySetCalls++;
                    if (FailSetPriority)
                    {
                        error = "Falha simulada SetPriorityClass.";
                        return false;
                    }
                    FakeProcState st;
                    if (!Processes.TryGetValue(pid, out st) || st.Exited || st.CreationFt != expectedIdentity.CreationFileTimeUtc)
                    {
                        error = "Identidade invalida.";
                        return false;
                    }
                    st.Priority = priorityClass;
                    ok = true;
                }

                if (ok && OnAfterSetPriority != null)
                {
                    OnAfterSetPriority(pid, priorityClass);
                }
                return ok;
            }

            public bool TrySetPriorityClassNative(int pid, ProcessIdentity expectedIdentity, uint priorityClass, out int win32Error)
            {
                win32Error = 0;
                string err;
                bool ok = TrySetPriorityClass(pid, expectedIdentity, ProcessPriorityClass.Normal, out err);
                if (!ok) win32Error = 5;
                return ok;
            }

            public bool TryGetAffinityMask(int pid, ProcessIdentity expectedIdentity, out IntPtr affinityMask, out string error)
            {
                affinityMask = IntPtr.Zero;
                error = null;
                lock (_lock)
                {
                    FakeProcState st;
                    if (!Processes.TryGetValue(pid, out st) || st.Exited || st.CreationFt != expectedIdentity.CreationFileTimeUtc)
                    {
                        error = "Identidade invalida.";
                        return false;
                    }
                    affinityMask = st.Affinity;
                    return true;
                }
            }

            public bool TrySetAffinityMask(int pid, ProcessIdentity expectedIdentity, IntPtr affinityMask, out string error)
            {
                error = null;
                bool ok = false;
                lock (_lock)
                {
                    AffinitySetCalls++;
                    if (FailSetAffinity)
                    {
                        error = "Falha simulada SetAffinityMask.";
                        return false;
                    }
                    FakeProcState st;
                    if (!Processes.TryGetValue(pid, out st) || st.Exited || st.CreationFt != expectedIdentity.CreationFileTimeUtc)
                    {
                        error = "Identidade invalida.";
                        return false;
                    }
                    st.Affinity = affinityMask;
                    ok = true;
                }

                if (ok && OnAfterSetAffinity != null)
                {
                    OnAfterSetAffinity(pid, affinityMask);
                }
                return ok;
            }

            public IntPtr CreateJobObject(out int win32Error)
            {
                if (JobCreateDelayMs > 0) Thread.Sleep(JobCreateDelayMs);
                win32Error = 0;
                lock (_lock)
                {
                    IntPtr h = new IntPtr(_nextJobId++);
                    OpenJobHandles.Add(h);
                    JobsCreatedCount++;
                    return h;
                }
            }

            public bool TrySetJobCpuRateControl(IntPtr hJob, bool enableHardCap, int maxPercent, out int win32Error)
            {
                win32Error = 0;
                lock (_lock)
                {
                    if (!OpenJobHandles.Contains(hJob))
                    {
                        UseAfterCloseCount++;
                        throw new InvalidOperationException("USE-AFTER-CLOSE detectado em TrySetJobCpuRateControl!");
                    }
                    if (!enableHardCap)
                    {
                        JobDisableCalls++;
                        return true;
                    }
                    if (FailSetJobRate)
                    {
                        win32Error = 87;
                        return false;
                    }
                    return true;
                }
            }

            public bool TryAssignProcessToJobObject(IntPtr hJob, int pid, ProcessIdentity expectedIdentity, out int win32Error)
            {
                win32Error = 0;
                lock (_lock)
                {
                    if (!OpenJobHandles.Contains(hJob))
                    {
                        UseAfterCloseCount++;
                        throw new InvalidOperationException("USE-AFTER-CLOSE detectado em TryAssignProcessToJobObject!");
                    }
                    if (FailAssignJob)
                    {
                        win32Error = 5;
                        return false;
                    }
                    FakeProcState st;
                    if (!Processes.TryGetValue(pid, out st) || st.Exited || st.CreationFt != expectedIdentity.CreationFileTimeUtc)
                    {
                        win32Error = 87;
                        return false;
                    }
                    return true;
                }
            }

            public void CloseJobHandle(IntPtr hJob)
            {
                lock (_lock)
                {
                    if (!OpenJobHandles.Remove(hJob))
                    {
                        UseAfterCloseCount++;
                        throw new InvalidOperationException("DOUBLE-CLOSE ou handle desconhecido em CloseJobHandle!");
                    }
                    ClosedJobHandles.Add(hJob);
                }
            }

            public int GetProcessorCount() { return ProcessorCount; }
            public int GetCurrentProcessId() { return CurrentPid; }
            public int GetForegroundPid() { return ForegroundPid; }
        }

        private sealed class FakeIoOps : IProcessIoPriorityOperations
        {
            private readonly object _lock = new object();
            public readonly Dictionary<int, FakeProcState> Processes = new Dictionary<int, FakeProcState>();
            public int CurrentPid = 9999;
            public int SetCalls;
            public Action<int> OnBeforeSetIo;

            public int GetCurrentProcessId() { return CurrentPid; }

            public bool TryInspectProcess(int pid, out ProcessIdentity identity, out string actualProcessName, out bool hasExited)
            {
                identity = new ProcessIdentity(0, 0);
                actualProcessName = null;
                hasExited = true;
                lock (_lock)
                {
                    FakeProcState st;
                    if (!Processes.TryGetValue(pid, out st)) return false;
                    hasExited = st.Exited;
                    if (st.Exited) return false;
                    identity = new ProcessIdentity(st.Pid, st.CreationFt);
                    actualProcessName = st.Name;
                    return true;
                }
            }

            public bool TrySetProcessIoPriority(int pid, ProcessIdentity expectedIdentity, int ioPriority, out int ntStatus)
            {
                if (OnBeforeSetIo != null)
                {
                    OnBeforeSetIo(pid);
                }

                lock (_lock)
                {
                    SetCalls++;
                    FakeProcState st;
                    if (!Processes.TryGetValue(pid, out st) || st.Exited || st.CreationFt != expectedIdentity.CreationFileTimeUtc)
                    {
                        ntStatus = unchecked((int)0xC000000D);
                        return false;
                    }
                    ntStatus = 0;
                    return true;
                }
            }
        }
    }
}
