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
        public static void Main()
        {
            bool createdNew;
            _singleInstanceMutex = new Mutex(true, "Global\\SystemReduct_SingleInstance_Mutex", out createdNew);
            if (!createdNew)
            {
                MessageBox.Show(
                    "O SystemReduct ja esta em execucao (verifique tambem a bandeja do sistema).",
                    "SystemReduct",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            try
            {
                Application app = new Application();
                app.ShutdownMode = ShutdownMode.OnMainWindowClose;
                MainWindow window = new MainWindow();
                app.Run(window);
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
