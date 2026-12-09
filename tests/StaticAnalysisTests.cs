using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace SystemReduct.Tests
{
    public static class StaticAnalysisTests
    {
        private const string Suite = "StaticAnalysisTests";

        public static void Register(TestRegistry reg, string exePath)
        {
            string resolvedExe = ResolveExePath(exePath);

            // Comportamento atual valido do binario compilado
            reg.AddBehavior(Suite, "Binary_ExistsAndTargetsX64", delegate { Binary_ExistsAndTargetsX64(resolvedExe); });
            reg.AddBehavior(Suite, "Binary_HasExpectedVersionMetadata", delegate { Binary_HasExpectedVersionMetadata(resolvedExe); });
            reg.AddBehavior(Suite, "Binary_HasEmbeddedIcon", delegate { Binary_HasEmbeddedIcon(resolvedExe); });

            // Caracterizacao dos itens de P/Invoke antes da Etapa 2
            reg.AddCharacterization(Suite, "AUD_SEC_04_AssemblyCurrentlyLacksDefaultDllImportSearchPaths", delegate { AUD_SEC_04_AssemblyCurrentlyLacksDefaultDllImportSearchPaths(); });
            reg.AddCharacterization(Suite, "AUD_SEC_04_MainWindowCurrentlyDeclaresDestroyIconPInvoke", delegate { AUD_SEC_04_MainWindowCurrentlyDeclaresDestroyIconPInvoke(); });

            // Regressao futura para protecao contra DLL hijacking e centralizacao de P/Invoke
            reg.AddPendingRegression(Suite, "AUD_SEC_04_AssemblyEnforcesSystem32DllSearchPathAndCentralizesPInvoke", "Pendente Etapa 2 (fix/security-hardening)");
        }

        private static string ResolveExePath(string provided)
        {
            if (!string.IsNullOrEmpty(provided) && File.Exists(provided)) return provided;
            return typeof(SystemReduct.Program).Assembly.Location;
        }

        private static void Binary_ExistsAndTargetsX64(string exePath)
        {
            Assert.True(File.Exists(exePath), "Executavel nao encontrado: " + exePath);

            Assembly asm = typeof(SystemReduct.Program).Assembly;
            PortableExecutableKinds peKind;
            ImageFileMachine machine;
            asm.ManifestModule.GetPEKind(out peKind, out machine);

            Assert.Equal(ImageFileMachine.AMD64, machine, "Executavel deve ser compilado como x64 (AMD64).");
        }

        private static void Binary_HasExpectedVersionMetadata(string exePath)
        {
            FileVersionInfo vi = FileVersionInfo.GetVersionInfo(exePath);
            Assert.Equal("SystemReduct", vi.ProductName, "ProductName deve ser SystemReduct.");
            Assert.Equal("1.0.0.0", vi.FileVersion, "FileVersion deve ser 1.0.0.0.");
        }

        private static void Binary_HasEmbeddedIcon(string exePath)
        {
            using (Icon icon = Icon.ExtractAssociatedIcon(exePath))
            {
                Assert.NotNull(icon, "Icone embutido nao encontrado no executavel.");
                Assert.True(icon.Width > 0 && icon.Height > 0, "Dimensoes do icone devem ser positivas.");
            }
        }

        private static void AUD_SEC_04_AssemblyCurrentlyLacksDefaultDllImportSearchPaths()
        {
            Assembly asm = typeof(SystemReduct.Program).Assembly;
            object[] attrs = asm.GetCustomAttributes(typeof(DefaultDllImportSearchPathsAttribute), false);
            // Caracterizacao AUD-SEC-04: atributo de protecao contra DLL hijacking ainda ausente antes da Etapa 2
            Assert.Equal(0, attrs.Length, "Caracterizacao AUD-SEC-04: atualmente assembly ainda nao possui DefaultDllImportSearchPaths.");
        }

        private static void AUD_SEC_04_MainWindowCurrentlyDeclaresDestroyIconPInvoke()
        {
            MethodInfo mi = typeof(SystemReduct.UI.MainWindow).GetMethod(
                "DestroyIcon",
                BindingFlags.NonPublic | BindingFlags.Static);
            // Caracterizacao AUD-SEC-04: DestroyIcon ainda declarado inline em MainWindow antes da Etapa 2
            Assert.NotNull(mi, "Caracterizacao AUD-SEC-04: DestroyIcon ainda esta em MainWindow.");
        }
    }
}
