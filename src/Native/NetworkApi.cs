using System.Runtime.InteropServices;

namespace SystemReduct.Native
{
    /// <summary>
    /// API dnsapi.dll para limpar cache DNS do sistema.
    /// </summary>
    public static class NetworkApi
    {
        [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
        public static extern bool DnsFlushResolverCache();
    }
}
