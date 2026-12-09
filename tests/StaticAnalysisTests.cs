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

            // Regressoes da Etapa 2 (Prioridade 3: DefaultDllImportSearchPaths System32 em Kernel32Api e NtApi)
            reg.AddRegression(Suite, "AUD_SEC_04_Kernel32ApiAndNtApiEnforceSystem32SearchPath", AUD_SEC_04_Kernel32ApiAndNtApiEnforceSystem32SearchPath);
            reg.AddRegression(Suite, "AUD_SEC_04_NativeSystem32ApisLoadAndExecuteReadOnly", AUD_SEC_04_NativeSystem32ApisLoadAndExecuteReadOnly);

            // Caracterizacao dos itens de P/Invoke fora do escopo da Etapa 2 (PowerApi/NetworkApi/HotkeyApi/MainWindow)
            reg.AddCharacterization(Suite, "AUD_SEC_04_AssemblyCurrentlyLacksDefaultDllImportSearchPaths", delegate { AUD_SEC_04_AssemblyCurrentlyLacksDefaultDllImportSearchPaths(); });
            reg.AddCharacterization(Suite, "AUD_SEC_04_MainWindowCurrentlyDeclaresDestroyIconPInvoke", delegate { AUD_SEC_04_MainWindowCurrentlyDeclaresDestroyIconPInvoke(); });

            // Regressao futura para abrangencia de assembly + centralizacao de DestroyIcon
            reg.AddPendingRegression(Suite, "AUD_SEC_04_AssemblyEnforcesSystem32DllSearchPathAndCentralizesPInvoke", "Pendente etapa posterior (fora do escopo de Kernel32Api/NtApi da Etapa 2)");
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

        private static void AUD_SEC_04_Kernel32ApiAndNtApiEnforceSystem32SearchPath()
        {
            Type[] auditedTypes = new Type[]
            {
                typeof(SystemReduct.Native.Kernel32Api),
                typeof(SystemReduct.Native.NtApi)
            };

            int checkedCount = 0;
            for (int t = 0; t < auditedTypes.Length; t++)
            {
                MethodInfo[] methods = auditedTypes[t].GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                for (int i = 0; i < methods.Length; i++)
                {
                    object[] dllAttrs = methods[i].GetCustomAttributes(typeof(DllImportAttribute), false);
                    if (dllAttrs.Length == 0) continue;

                    checkedCount++;
                    object[] searchAttrs = methods[i].GetCustomAttributes(typeof(DefaultDllImportSearchPathsAttribute), false);
                    Assert.True(
                        searchAttrs.Length == 1,
                        "Metodo P/Invoke sem DefaultDllImportSearchPaths: " + auditedTypes[t].Name + "." + methods[i].Name);

                    DefaultDllImportSearchPathsAttribute attr = (DefaultDllImportSearchPathsAttribute)searchAttrs[0];
                    Assert.Equal(
                        DllImportSearchPath.System32,
                        attr.Paths,
                        "Politica deve ser DllImportSearchPath.System32 em " + auditedTypes[t].Name + "." + methods[i].Name);
                }
            }

            Assert.True(checkedCount >= 20, "Esperado verificar pelo menos 20 metodos P/Invoke em Kernel32Api e NtApi (encontrados: " + checkedCount + ").");
        }

        private static void AUD_SEC_04_NativeSystem32ApisLoadAndExecuteReadOnly()
        {
            // kernel32.dll
            SystemReduct.Native.Kernel32Api.MEMORYSTATUSEX mem = new SystemReduct.Native.Kernel32Api.MEMORYSTATUSEX();
            mem.dwLength = (uint)Marshal.SizeOf(typeof(SystemReduct.Native.Kernel32Api.MEMORYSTATUSEX));
            Assert.True(SystemReduct.Native.Kernel32Api.GlobalMemoryStatusEx(ref mem), "kernel32.dll GlobalMemoryStatusEx falhou.");
            Assert.True(mem.ullTotalPhys > 0, "Total de RAM fisica deve ser > 0.");

            // psapi.dll
            SystemReduct.Native.Kernel32Api.PERFORMANCE_INFORMATION perf;
            uint perfSize = (uint)Marshal.SizeOf(typeof(SystemReduct.Native.Kernel32Api.PERFORMANCE_INFORMATION));
            Assert.True(SystemReduct.Native.Kernel32Api.GetPerformanceInfo(out perf, perfSize), "psapi.dll GetPerformanceInfo falhou.");

            // advapi32.dll (somente leitura: TOKEN_QUERY)
            IntPtr token;
            Assert.True(
                SystemReduct.Native.Kernel32Api.OpenProcessToken(
                    SystemReduct.Native.Kernel32Api.GetCurrentProcess(),
                    SystemReduct.Native.Kernel32Api.TOKEN_QUERY,
                    out token),
                "advapi32.dll OpenProcessToken(TOKEN_QUERY) falhou.");
            if (token != IntPtr.Zero) SystemReduct.Native.Kernel32Api.CloseHandle(token);

            // user32.dll (somente leitura)
            SystemReduct.Native.Kernel32Api.GetForegroundWindow();

            // ntdll.dll (somente leitura: SystemProcessorPerformanceInformation)
            int cores = Math.Max(1, Environment.ProcessorCount);
            int size = Marshal.SizeOf(typeof(SystemReduct.Native.NtApi.SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION)) * cores;
            IntPtr ptr = Marshal.AllocHGlobal(size);
            try
            {
                int retLen;
                int status = SystemReduct.Native.NtApi.NtQuerySystemInformation(
                    SystemReduct.Native.NtApi.SystemProcessorPerformanceInformation,
                    ptr,
                    size,
                    out retLen);
                Assert.True(SystemReduct.Native.NtApi.IsSuccess(status), "ntdll.dll NtQuerySystemInformation falhou: " + SystemReduct.Native.NtApi.FormatNtStatus(status));
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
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
