using System;
using System.Runtime.InteropServices;

namespace SystemReduct.Native
{
    /// <summary>
    /// API powrprof.dll para leitura e troca de Planos de Energia do Windows.
    /// </summary>
    public static class PowerApi
    {
        public static readonly Guid PowerSaverGuid = new Guid("a1841308-3541-4fab-bc81-f71556f20b4a");
        public static readonly Guid BalancedGuid = new Guid("381b4222-f694-41f0-9685-ff5bb260df2e");
        public static readonly Guid HighPerformanceGuid = new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");

        public const int ProcessorInformation = 11;

        [StructLayout(LayoutKind.Sequential)]
        public struct PROCESSOR_POWER_INFORMATION
        {
            public uint Number;
            public uint MaxMhz;
            public uint CurrentMhz;
            public uint MhzLimit;
            public uint MaxIdleState;
            public uint CurrentIdleState;
        }

        [DllImport("powrprof.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern uint CallNtPowerInformation(
            int InformationLevel,
            IntPtr InputBuffer,
            uint InputBufferLength,
            IntPtr OutputBuffer,
            uint OutputBufferLength);

        [DllImport("powrprof.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern uint PowerGetActiveScheme(IntPtr UserRootPowerKey, out IntPtr ActivePolicyGuid);

        [DllImport("powrprof.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern uint PowerSetActiveScheme(IntPtr UserRootPowerKey, ref Guid SchemeGuid);

        public static Guid GetActivePowerScheme()
        {
            IntPtr ptr = IntPtr.Zero;
            try
            {
                uint res = PowerGetActiveScheme(IntPtr.Zero, out ptr);
                if (res == 0 && ptr != IntPtr.Zero)
                {
                    return (Guid)Marshal.PtrToStructure(ptr, typeof(Guid));
                }
            }
            catch
            {
            }
            finally
            {
                if (ptr != IntPtr.Zero) Kernel32Api.LocalFree(ptr);
            }
            return Guid.Empty;
        }

        public static string GetPowerSchemeName(Guid guid)
        {
            if (guid == PowerSaverGuid) return "Economia de Energia";
            if (guid == BalancedGuid) return "Equilibrado";
            if (guid == HighPerformanceGuid) return "Alto Desempenho";
            if (guid == Guid.Empty) return "Desconhecido";
            return "Personalizado (" + guid.ToString().Substring(0, 8) + ")";
        }

        public static bool SetPowerScheme(Guid guid, out uint errorCode)
        {
            Guid target = guid;
            errorCode = PowerSetActiveScheme(IntPtr.Zero, ref target);
            return errorCode == 0;
        }

        public static bool GetCpuFrequencies(out uint avgCurrentMhz, out uint maxMhz)
        {
            avgCurrentMhz = 0;
            maxMhz = 0;

            int coreCount = Math.Max(1, Environment.ProcessorCount);
            int structSize = Marshal.SizeOf(typeof(PROCESSOR_POWER_INFORMATION));
            int totalSize = structSize * coreCount;
            IntPtr buffer = Marshal.AllocHGlobal(totalSize);
            try
            {
                uint status = CallNtPowerInformation(ProcessorInformation, IntPtr.Zero, 0, buffer, (uint)totalSize);
                if (status != 0) return false;

                ulong sumCurrent = 0;
                uint peakMax = 0;
                for (int i = 0; i < coreCount; i++)
                {
                    IntPtr elemPtr = new IntPtr(buffer.ToInt64() + (i * structSize));
                    PROCESSOR_POWER_INFORMATION info = (PROCESSOR_POWER_INFORMATION)
                        Marshal.PtrToStructure(elemPtr, typeof(PROCESSOR_POWER_INFORMATION));
                    sumCurrent += info.CurrentMhz;
                    if (info.MaxMhz > peakMax) peakMax = info.MaxMhz;
                }

                avgCurrentMhz = (uint)(sumCurrent / (ulong)coreCount);
                maxMhz = peakMax;
                return peakMax > 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }
}
