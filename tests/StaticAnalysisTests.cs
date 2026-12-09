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

            // Regressoes da Etapa 4.1 (AUD4-SEC-01: cobertura global de System32 no assembly, todos os P/Invokes e centralizacao de DestroyIcon)
            reg.AddRegression(Suite, "AUD_SEC_04_AssemblyEnforcesSystem32DllSearchPathAndCentralizesPInvoke", AUD_SEC_04_AssemblyEnforcesSystem32DllSearchPathAndCentralizesPInvoke);
            reg.AddRegression(Suite, "AUD_SEC_04_AllNativeTypesPrelinkAndExecuteSafelyFromSystem32", AUD_SEC_04_AllNativeTypesPrelinkAndExecuteSafelyFromSystem32);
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

        private static void AUD_SEC_04_AssemblyEnforcesSystem32DllSearchPathAndCentralizesPInvoke()
        {
            Assembly asm = typeof(SystemReduct.Program).Assembly;

            // 1. Valida presenca do atributo global DefaultDllImportSearchPaths(System32) no assembly
            object[] asmAttrs = asm.GetCustomAttributes(typeof(DefaultDllImportSearchPathsAttribute), false);
            Assert.Equal(1, asmAttrs.Length, "Assembly SystemReduct deve declarar [assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)].");
            DefaultDllImportSearchPathsAttribute asmSearchAttr = (DefaultDllImportSearchPathsAttribute)asmAttrs[0];
            Assert.Equal(DllImportSearchPath.System32, asmSearchAttr.Paths, "Politica global do assembly deve ser DllImportSearchPath.System32.");

            // 2. Varredura exaustiva por reflexao em TODOS os tipos do assembly (inclui UI, Services e tipos aninhados)
            string[] allowedSystemDlls = new string[]
            {
                "kernel32.dll",
                "ntdll.dll",
                "advapi32.dll",
                "psapi.dll",
                "user32.dll",
                "powrprof.dll",
                "dnsapi.dll"
            };

            Type[] allTypes = asm.GetTypes();
            int totalPInvokes = 0;
            int destroyIconPInvokes = 0;
            bool sawPowerApi = false;
            bool sawHotkeyApi = false;
            bool sawNetworkApi = false;
            bool sawKernel32Api = false;
            bool sawNtApi = false;

            BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            for (int t = 0; t < allTypes.Length; t++)
            {
                Type type = allTypes[t];
                MethodInfo[] methods = type.GetMethods(flags);
                for (int i = 0; i < methods.Length; i++)
                {
                    MethodInfo m = methods[i];
                    bool isPInvoke = (m.Attributes & MethodAttributes.PinvokeImpl) != 0;
                    object[] dllAttrs = m.GetCustomAttributes(typeof(DllImportAttribute), false);
                    if (!isPInvoke && dllAttrs.Length == 0) continue;

                    totalPInvokes++;

                    // Nenhum P/Invoke pode residir fora da camada SystemReduct.Native (bloqueia P/Invokes inline na UI/Services)
                    Assert.Equal(
                        "SystemReduct.Native",
                        type.Namespace,
                        "P/Invoke fora da camada SystemReduct.Native nao permitido: " + type.FullName + "." + m.Name);

                    // Defesa em profundidade: todo P/Invoke tambem deve carregar [DefaultDllImportSearchPaths(System32)] explicito
                    object[] searchAttrs = m.GetCustomAttributes(typeof(DefaultDllImportSearchPathsAttribute), false);
                    Assert.Equal(
                        1,
                        searchAttrs.Length,
                        "P/Invoke sem [DefaultDllImportSearchPaths(System32)] explicito: " + type.Name + "." + m.Name);
                    Assert.Equal(
                        DllImportSearchPath.System32,
                        ((DefaultDllImportSearchPathsAttribute)searchAttrs[0]).Paths,
                        "Politica de busca deve ser System32 em " + type.Name + "." + m.Name);

                    // Valida DLL alvo permitida (sem caminhos relativos ou DLLs externas)
                    Assert.True(dllAttrs.Length == 1, "DllImportAttribute ausente em metodo P/Invoke: " + type.Name + "." + m.Name);
                    DllImportAttribute dllImport = (DllImportAttribute)dllAttrs[0];
                    bool dllAllowed = false;
                    for (int d = 0; d < allowedSystemDlls.Length; d++)
                    {
                        if (string.Equals(dllImport.Value, allowedSystemDlls[d], StringComparison.OrdinalIgnoreCase))
                        {
                            dllAllowed = true;
                            break;
                        }
                    }
                    Assert.True(dllAllowed, "DLL nativa inesperada em " + type.Name + "." + m.Name + ": " + dllImport.Value);

                    if (type == typeof(SystemReduct.Native.PowerApi)) sawPowerApi = true;
                    if (type == typeof(SystemReduct.Native.HotkeyApi)) sawHotkeyApi = true;
                    if (type == typeof(SystemReduct.Native.NetworkApi)) sawNetworkApi = true;
                    if (type == typeof(SystemReduct.Native.Kernel32Api)) sawKernel32Api = true;
                    if (type == typeof(SystemReduct.Native.NtApi)) sawNtApi = true;

                    if (string.Equals(m.Name, "DestroyIcon", StringComparison.Ordinal))
                    {
                        destroyIconPInvokes++;
                    }
                }
            }

            Assert.True(totalPInvokes >= 43, "Esperado auditar pelo menos 43 metodos P/Invoke no assembly (encontrados: " + totalPInvokes + ").");
            Assert.True(sawKernel32Api && sawNtApi && sawPowerApi && sawHotkeyApi && sawNetworkApi, "Todos os wrappers de SystemReduct.Native devem conter P/Invokes auditados.");

            // 3. Valida ausencia de DestroyIcon em MainWindow e centralizacao exata em Kernel32Api
            MethodInfo mainWindowDestroyIcon = typeof(SystemReduct.UI.MainWindow).GetMethod(
                "DestroyIcon",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance);
            Assert.Null(mainWindowDestroyIcon, "MainWindow nao deve mais declarar P/Invoke inline DestroyIcon.");

            Assert.Equal(1, destroyIconPInvokes, "Deve existir exatamente uma declaracao centralizada de DestroyIcon no assembly.");

            MethodInfo centralDestroyIcon = typeof(SystemReduct.Native.Kernel32Api).GetMethod(
                "DestroyIcon",
                BindingFlags.Public | BindingFlags.Static);
            Assert.NotNull(centralDestroyIcon, "Kernel32Api.DestroyIcon deve estar centralizado como metodo public static.");
            Assert.Equal(typeof(bool), centralDestroyIcon.ReturnType, "DestroyIcon deve retornar bool.");

            ParameterInfo[] destroyParams = centralDestroyIcon.GetParameters();
            Assert.Equal(1, destroyParams.Length, "DestroyIcon deve aceitar exatamente 1 parametro.");
            Assert.Equal(typeof(IntPtr), destroyParams[0].ParameterType, "Parametro de DestroyIcon deve ser IntPtr.");

            DllImportAttribute destroyDllAttr = (DllImportAttribute)centralDestroyIcon.GetCustomAttributes(typeof(DllImportAttribute), false)[0];
            Assert.Equal("user32.dll", destroyDllAttr.Value.ToLowerInvariant(), "DestroyIcon deve importar de user32.dll.");
            Assert.Equal(CallingConvention.Winapi, destroyDllAttr.CallingConvention, "DestroyIcon deve preservar CallingConvention.Winapi.");
            Assert.True(
                string.IsNullOrEmpty(destroyDllAttr.EntryPoint) || string.Equals(destroyDllAttr.EntryPoint, "DestroyIcon", StringComparison.Ordinal),
                "EntryPoint de DestroyIcon deve permanecer DestroyIcon.");
        }

        private static void AUD_SEC_04_AllNativeTypesPrelinkAndExecuteSafelyFromSystem32()
        {
            // 1. Prelink de todos os wrappers nativos comprova resolucao de DLL + EntryPoint em System32 em runtime sem efeitos colaterais
            Marshal.PrelinkAll(typeof(SystemReduct.Native.Kernel32Api));
            Marshal.PrelinkAll(typeof(SystemReduct.Native.NtApi));
            Marshal.PrelinkAll(typeof(SystemReduct.Native.PowerApi));
            Marshal.PrelinkAll(typeof(SystemReduct.Native.HotkeyApi));
            Marshal.PrelinkAll(typeof(SystemReduct.Native.NetworkApi));

            // 2. Execucao somente-leitura de PowerApi (powrprof.dll)
            Guid activeScheme = SystemReduct.Native.PowerApi.GetActivePowerScheme();
            Assert.False(activeScheme == Guid.Empty, "PowerApi.GetActivePowerScheme deve carregar powrprof.dll de System32 e retornar plano valido.");

            uint avgMhz;
            uint maxMhz;
            SystemReduct.Native.PowerApi.GetCpuFrequencies(out avgMhz, out maxMhz);

            // 3. Execucao real de Kernel32Api.DestroyIcon (user32.dll) em HICON descartavel criado em memoria
            using (Bitmap bmp = new Bitmap(16, 16))
            {
                IntPtr hIcon = bmp.GetHicon();
                Assert.True(hIcon != IntPtr.Zero, "Bitmap.GetHicon deveria gerar um HICON valido.");
                bool destroyed = SystemReduct.Native.Kernel32Api.DestroyIcon(hIcon);
                Assert.True(destroyed, "Kernel32Api.DestroyIcon deve liberar o HICON com sucesso (Win32=" + Marshal.GetLastWin32Error() + ").");
            }
        }
    }
}
