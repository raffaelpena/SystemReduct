using System;
using System.Collections.Generic;

namespace SystemReduct.Services
{
    public class ApiLogEntry
    {
        public string Timestamp { get; set; }
        public string Component { get; set; }
        public string ApiCall { get; set; }
        public string Result { get; set; }
        public bool Success { get; set; }
    }

    /// <summary>
    /// Registrador em tempo real de todas as chamadas Win32/NT executadas pelo aplicativo,
    /// permitindo estudar exatamente o que acontece por baixo dos panos.
    /// </summary>
    public static class ApiLogger
    {
        private static readonly object Sync = new object();
        private static readonly List<ApiLogEntry> Entries = new List<ApiLogEntry>();
        private const int MaxEntries = 300;

        public static event Action<ApiLogEntry> OnEntryAdded;

        public static void Log(string component, string apiCall, string result, bool success)
        {
            ApiLogEntry entry = new ApiLogEntry();
            entry.Timestamp = DateTime.Now.ToString("HH:mm:ss.fff");
            entry.Component = component;
            entry.ApiCall = apiCall;
            entry.Result = result;
            entry.Success = success;

            lock (Sync)
            {
                Entries.Add(entry);
                if (Entries.Count > MaxEntries)
                {
                    Entries.RemoveAt(0);
                }
            }

            Action<ApiLogEntry> handler = OnEntryAdded;
            if (handler != null)
            {
                handler(entry);
            }
        }

        public static List<ApiLogEntry> GetSnapshot()
        {
            lock (Sync)
            {
                return new List<ApiLogEntry>(Entries);
            }
        }

        public static void Clear()
        {
            lock (Sync)
            {
                Entries.Clear();
            }
        }
    }
}
