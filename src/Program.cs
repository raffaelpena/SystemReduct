using System;
using System.Threading;
using System.Windows;
using SystemReduct.UI;

namespace SystemReduct
{
    public static class Program
    {
        private static Mutex _singleInstanceMutex;

        [STAThread]
        public static void Main(string[] args)
        {
            bool startMinimized = false;
            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (string.Equals(args[i], "--minimized", StringComparison.OrdinalIgnoreCase))
                    {
                        startMinimized = true;
                        break;
                    }
                }
            }

            bool createdNew;
            _singleInstanceMutex = new Mutex(true, "Global\\SystemReduct_SingleInstance_Mutex", out createdNew);
            if (!createdNew)
            {
                if (!startMinimized)
                {
                    MessageBox.Show(
                        "O SystemReduct ja esta em execucao (verifique tambem a bandeja do sistema).",
                        "SystemReduct",
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
                return;
            }

            try
            {
                Application app = new Application();
                app.ShutdownMode = ShutdownMode.OnMainWindowClose;
                MainWindow window = new MainWindow(startMinimized);
                app.MainWindow = window;

                if (startMinimized)
                {
                    window.EnsureHiddenHandleForTray();
                    app.Run();
                }
                else
                {
                    app.Run(window);
                }
            }
            finally
            {
                if (_singleInstanceMutex != null)
                {
                    _singleInstanceMutex.ReleaseMutex();
                    _singleInstanceMutex.Dispose();
                }
            }
        }
    }
}
