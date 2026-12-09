using System.Collections.Generic;
using SystemReduct.Services;

namespace SystemReduct.Tests
{
    public static class RuleEngineTests
    {
        private const string Suite = "RuleEngineTests";

        public static void Register(TestRegistry reg)
        {
            // Comportamento atual valido (puro, sem tocar em processos reais do usuario)
            reg.AddBehavior(Suite, "UpsertRule_NormalizesExeSuffixAndStoresRule", UpsertRule_NormalizesExeSuffixAndStoresRule);
            reg.AddBehavior(Suite, "UpsertRule_RejectsNullEmptyAndProtectedProcesses", UpsertRule_RejectsNullEmptyAndProtectedProcesses);
            reg.AddBehavior(Suite, "GetRulesSnapshot_ReturnsSortedClonesIsolatedFromEngine", GetRulesSnapshot_ReturnsSortedClonesIsolatedFromEngine);
            reg.AddBehavior(Suite, "HasActiveRule_ReflectsEnabledAndToggleState", HasActiveRule_ReflectsEnabledAndToggleState);
            reg.AddBehavior(Suite, "LoadRules_FiltersOutProtectedProcesses", LoadRules_FiltersOutProtectedProcesses);
            reg.AddBehavior(Suite, "ProcessRule_FingerprintChangesWhenFieldsChange", ProcessRule_FingerprintChangesWhenFieldsChange);

            // Caracterizacao segura do defeito AUD-RULE-02 usando PID inexistente (nao toca em nenhum processo real)
            reg.AddCharacterization(Suite, "AUD_RULE_02_EnforceOnNonExistentPid_CurrentlyMarksEnforcedDespiteFailure", AUD_RULE_02_EnforceOnNonExistentPid_CurrentlyMarksEnforcedDespiteFailure);

            // Regressoes futuras planejadas para a Etapa 6
            reg.AddPendingRegression(Suite, "AUD_RULE_01_ProfileRevertDoesNotDisablePermanentRule", "Pendente Etapa 6 (fix/rule-engine-coordination)");
            reg.AddPendingRegression(Suite, "AUD_RULE_01_UncheckingHalfCoresAffinityRestoresOriginalAffinity", "Pendente Etapa 6 (fix/rule-engine-coordination)");
            reg.AddPendingRegression(Suite, "AUD_RULE_02_EnforceDoesNotMarkFailedRuleAsEnforced", "Pendente Etapa 6 (fix/rule-engine-coordination)");
        }

        private static void UpsertRule_NormalizesExeSuffixAndStoresRule()
        {
            RuleEngine eng = new RuleEngine();
            ProcessRule r = new ProcessRule();
            r.ProcessName = "  MyApp.exe ";
            r.EcoQoS = true;
            r.CpuCapPercent = 30;

            string err;
            bool ok = eng.UpsertRule(r, out err);

            Assert.True(ok, "UpsertRule deveria aceitar regra valida.");
            Assert.Null(err, "Nao deveria retornar mensagem de erro.");
            Assert.True(eng.HasActiveRule("myapp"), "Busca de regra deve ser case-insensitive e sem .exe.");
            Assert.Equal(1, eng.ActiveRuleCount, "ActiveRuleCount deveria ser 1.");
        }

        private static void UpsertRule_RejectsNullEmptyAndProtectedProcesses()
        {
            RuleEngine eng = new RuleEngine();
            string err;

            Assert.False(eng.UpsertRule(null, out err), "Regra null deve ser rejeitada.");

            ProcessRule empty = new ProcessRule();
            empty.ProcessName = "   ";
            Assert.False(eng.UpsertRule(empty, out err), "Nome vazio deve ser rejeitado.");

            ProcessRule prot = new ProcessRule();
            prot.ProcessName = "dwm.exe";
            prot.EcoQoS = true;
            Assert.False(eng.UpsertRule(prot, out err), "Processo protegido dwm.exe deve ser rejeitado.");
            Assert.Equal(0, eng.ActiveRuleCount, "Nenhuma regra invalida deve ser armazenada.");
        }

        private static void GetRulesSnapshot_ReturnsSortedClonesIsolatedFromEngine()
        {
            RuleEngine eng = new RuleEngine();
            string err;

            ProcessRule rB = new ProcessRule();
            rB.ProcessName = "zeta";
            rB.EcoQoS = true;
            eng.UpsertRule(rB, out err);

            ProcessRule rA = new ProcessRule();
            rA.ProcessName = "alpha";
            rA.LowIoPriority = true;
            eng.UpsertRule(rA, out err);

            List<ProcessRule> snap = eng.GetRulesSnapshot();
            Assert.Equal(2, snap.Count, "Snapshot deve conter 2 regras.");
            Assert.Equal("alpha", snap[0].ProcessName, "Primeira regra deve ser alpha (ordenado).");
            Assert.Equal("zeta", snap[1].ProcessName, "Segunda regra deve ser zeta (ordenado).");

            // Mutar o clone nao deve afetar o estado interno da RuleEngine
            snap[0].Enabled = false;
            Assert.True(eng.HasActiveRule("alpha"), "Mutar clone do snapshot nao pode alterar RuleEngine.");
        }

        private static void HasActiveRule_ReflectsEnabledAndToggleState()
        {
            RuleEngine eng = new RuleEngine();
            string err;

            ProcessRule r = new ProcessRule();
            r.ProcessName = "sampleapp";
            r.EcoQoS = true;
            eng.UpsertRule(r, out err);
            Assert.True(eng.HasActiveRule("sampleapp"), "Regra recem-criada deve estar ativa.");

            // Passando lista vazia de processos: nao toca em nenhum processo do SO
            bool toggled = eng.ToggleRule("sampleapp", new List<ProcessItem>(), null, null);
            Assert.True(toggled, "ToggleRule deve retornar true.");
            Assert.False(eng.HasActiveRule("sampleapp"), "Regra pausada nao deve constar como ativa.");
            Assert.Equal(0, eng.ActiveRuleCount, "ActiveRuleCount deve cair para 0.");
        }

        private static void LoadRules_FiltersOutProtectedProcesses()
        {
            RuleEngine eng = new RuleEngine();
            List<ProcessRule> list = new List<ProcessRule>();

            ProcessRule r1 = new ProcessRule();
            r1.ProcessName = "csrss.exe";
            r1.EcoQoS = true;
            list.Add(r1);

            ProcessRule r2 = new ProcessRule();
            r2.ProcessName = "worker.exe";
            r2.EcoQoS = true;
            list.Add(r2);

            eng.LoadRules(list);
            Assert.Equal(1, eng.ActiveRuleCount, "Apenas a regra nao protegida deve ser carregada.");
            Assert.False(eng.HasActiveRule("csrss"), "csrss deve ser ignorado no LoadRules.");
            Assert.True(eng.HasActiveRule("worker"), "worker deve ser carregado e normalizado.");
        }

        private static void ProcessRule_FingerprintChangesWhenFieldsChange()
        {
            ProcessRule r = new ProcessRule();
            r.ProcessName = "app";
            r.EcoQoS = true;
            string fp1 = r.GetFingerprint();

            r.CpuCapPercent = 40;
            string fp2 = r.GetFingerprint();

            Assert.False(fp1 == fp2, "Fingerprint deve mudar ao alterar CpuCapPercent.");
        }

        private static void AUD_RULE_02_EnforceOnNonExistentPid_CurrentlyMarksEnforcedDespiteFailure()
        {
            // Usa PID deliberadamente inexistente (int.MaxValue - 3) -> OpenProcess falha sem tocar nenhum processo real
            RuleEngine eng = new RuleEngine();
            CpuReducer cpu = new CpuReducer();
            DiskNetworkReducer disk = new DiskNetworkReducer();
            MemoryReducer ram = new MemoryReducer();
            try
            {
                string err;
                ProcessRule r = new ProcessRule();
                r.ProcessName = "ghost_nonexistent_test_proc";
                r.EcoQoS = true;
                eng.UpsertRule(r, out err);

                ProcessItem ghost = new ProcessItem();
                ghost.Pid = int.MaxValue - 3;
                ghost.Name = "ghost_nonexistent_test_proc";
                ghost.IsProtected = false;

                List<ProcessItem> fakeList = new List<ProcessItem>();
                fakeList.Add(ghost);

                int applied = eng.Enforce(fakeList, cpu, disk, ram, false);

                // Caracterizacao AUD-RULE-02: atualmente ApplyRuleToProcess ignora retorno false e marca como aplicado
                Assert.Equal(1, applied, "Caracterizacao AUD-RULE-02: atualmente applied retorna 1 mesmo com OpenProcess falhando.");
                Assert.Equal(1, eng.EnforcedPidCount, "Caracterizacao AUD-RULE-02: atualmente EnforcedPidCount incrementa mesmo em falha.");
            }
            finally
            {
                cpu.Dispose();
            }
        }
    }
}
