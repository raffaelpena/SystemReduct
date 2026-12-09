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

            // Caracterizacao do defeito AUD-SEC-03 (lista incompleta antes da Etapa 2)
            reg.AddCharacterization(Suite, "AUD_SEC_03_DefenderAndAntiCheat_CurrentlyNotProtected", AUD_SEC_03_DefenderAndAntiCheat_CurrentlyNotProtected);

            // Regressoes futuras para a Etapa 2
            reg.AddPendingRegression(Suite, "AUD_SEC_03_ProtectsExtendedWin10Win11AndAntiCheatProcesses", "Pendente Etapa 2 (fix/security-hardening)");
            reg.AddPendingRegression(Suite, "ADD_03_MemoryReducerTrimSingleProcessRejectsProtectedProcess", "Pendente Etapa 2 (fix/security-hardening)");
        }

        private static void IsProtected_BlocksSystemPidsZeroToFour()
        {
            Assert.True(ProcessCatalog.IsProtectedSystemProcess("qualquer", 0), "PID 0 deve ser protegido.");
            Assert.True(ProcessCatalog.IsProtectedSystemProcess("qualquer", 4), "PID 4 deve ser protegido.");
        }

        private static void IsProtected_BlocksEmptyOrNullName()
        {
            Assert.True(ProcessCatalog.IsProtectedSystemProcess("", 1234), "Nome vazio deve ser protegido.");
            Assert.True(ProcessCatalog.IsProtectedSystemProcess(null, 1234), "Nome null deve ser protegido.");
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
            Assert.False(ProcessCatalog.IsProtectedSystemProcess("notepad", 5000), "notepad nao deveria ser bloqueado.");
            Assert.False(ProcessCatalog.IsProtectedSystemProcess("chrome", 5000), "chrome nao deveria ser bloqueado.");
        }

        private static void AUD_SEC_03_DefenderAndAntiCheat_CurrentlyNotProtected()
        {
            // Caracterizacao AUD-SEC-03: processos de seguranca e anti-cheat ainda ausentes da lista antes da Etapa 2
            Assert.False(ProcessCatalog.IsProtectedSystemProcess("MsMpEng", 5000), "Caracterizacao AUD-SEC-03: MsMpEng ainda nao protegido.");
            Assert.False(ProcessCatalog.IsProtectedSystemProcess("EasyAntiCheat", 5000), "Caracterizacao AUD-SEC-03: EasyAntiCheat ainda nao protegido.");
        }
    }
}
