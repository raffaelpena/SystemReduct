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

        [DllImport("powrprof.dll")]
        public static extern uint PowerGetActiveScheme(IntPtr UserRootPowerKey, out IntPtr ActivePolicyGuid);

        [DllImport("powrprof.dll")]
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
    }
}
