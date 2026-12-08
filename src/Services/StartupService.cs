using System;
using System.Diagnostics;
using Microsoft.Win32;

namespace SystemReduct.Services
{
    public class StartupStatus
    {
        public bool IsEnabled { get; set; }
        public bool IsElevatedTask { get; set; }
        public string ModeDescription { get; set; }
    }

    /// <summary>
    /// Gerencia a inicializacao automatica com o Windows:
    /// - Em Modo Administrador: usa o Agendador de Tarefas (schtasks /RL HIGHEST), iniciando ja elevado SEM prompt UAC (igual ao Mem Reduct).
    /// - Em Modo Usuario: usa a chave HKCU\Software\Microsoft\Windows\CurrentVersion\Run.
    /// Sempre inicia com o argumento --minimized para ir direto para a bandeja do sistema.
    /// </summary>
    public static class StartupService
    {
        private const string TaskName = "SystemReduct_AutoStart";
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "SystemReduct";

        public static StartupStatus GetStatus()
        {
            StartupStatus st = new StartupStatus();

            if (TaskExists())
            {
                st.IsEnabled = true;
                st.IsElevatedTask = true;
                st.ModeDescription = "Agendador de Tarefas (Admin sem UAC)";
                return st;
            }

            if (RegistryRunExists())
            {
                st.IsEnabled = true;
                st.IsElevatedTask = false;
                st.ModeDescription = "Registro do Usuario (HKCU\\Run)";
                return st;
            }

            st.IsEnabled = false;
            st.IsElevatedTask = false;
            st.ModeDescription = "Desativado";
            return st;
        }

        public static bool SetEnabled(bool enable, out string message)
        {
            string exePath = Process.GetCurrentProcess().MainModule.FileName;
            string command = string.Format("\"{0}\" --minimized", exePath);

            if (!enable)
            {
                RemoveRegistryRun();
                bool taskRemoved = DeleteScheduledTask();
                message = "Inicializacao com o Windows desativada.";
                ApiLogger.Log("STARTUP", "StartupService.Disable()", taskRemoved ? "Tarefa e Registro removidos" : "Registro removido", true);
                return true;
            }

            if (MemoryReducer.IsAdministrator())
            {
                string schOut;
                int exitCode = RunSchtasks(
                    string.Format("/Create /TN \"{0}\" /TR \"\\\"{1}\\\" --minimized\" /SC ONLOGON /RL HIGHEST /F", TaskName, exePath),
                    out schOut);

                if (exitCode == 0)
                {
                    RemoveRegistryRun();
                    message = "Inicializacao ativada via Agendador de Tarefas (iniciara como Admin sem UAC na bandeja).";
                    ApiLogger.Log("STARTUP", "schtasks /Create /RL HIGHEST (" + TaskName + ")", "OK (Admin sem UAC)", true);
                    return true;
                }

                ApiLogger.Log("STARTUP", "schtasks /Create (" + TaskName + ")", "Falhou (code=" + exitCode + "), tentando HKCU\\Run", false);
            }

            // Fallback / Modo Usuario: HKCU\...\Run
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    if (key == null)
                    {
                        message = "Nao foi possivel abrir HKCU\\...\\Run.";
                        return false;
                    }
                    key.SetValue(RunValueName, command, RegistryValueKind.String);
                }

                message = "Inicializacao ativada via Registro do Usuario (execute como Admin e reative para subir elevado sem UAC).";
                ApiLogger.Log("STARTUP", "Registry.SetValue(HKCU\\...\\Run\\SystemReduct)", "OK (--minimized)", true);
                return true;
            }
            catch (Exception ex)
            {
                message = "Falha ao configurar inicializacao: " + ex.Message;
                ApiLogger.Log("STARTUP", "StartupService.Enable()", "Erro: " + ex.Message, false);
                return false;
            }
        }

        private static bool TaskExists()
        {
            string output;
            int code = RunSchtasks("/Query /TN \"" + TaskName + "\"", out output);
            return code == 0;
        }

        private static bool DeleteScheduledTask()
        {
            if (!TaskExists()) return false;
            string output;
            int code = RunSchtasks("/Delete /TN \"" + TaskName + "\" /F", out output);
            return code == 0;
        }

        private static bool RegistryRunExists()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    if (key == null) return false;
                    return key.GetValue(RunValueName) != null;
                }
            }
            catch
            {
                return false;
            }
        }

        private static void RemoveRegistryRun()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    if (key != null && key.GetValue(RunValueName) != null)
                    {
                        key.DeleteValue(RunValueName, false);
                    }
                }
            }
            catch
            {
            }
        }

        private static int RunSchtasks(string arguments, out string output)
        {
            output = "";
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("schtasks.exe", arguments);
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    string stdout = p.StandardOutput.ReadToEnd();
                    string stderr = p.StandardError.ReadToEnd();
                    p.WaitForExit(5000);
                    output = (stdout + " " + stderr).Trim();
                    return p.ExitCode;
                }
            }
            catch (Exception ex)
            {
                output = ex.Message;
                return -1;
            }
        }
    }
}
