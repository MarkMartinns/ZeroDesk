using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace ZeroDeskHost
{
    static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        private static Mutex _singleInstanceMutex;

        [STAThread]
        static void Main(string[] args)
        {
            bool createdNew;
            _singleInstanceMutex = new Mutex(true, "Global\\ZeroDeskHost_SingleInstance_v1", out createdNew);
            if (!createdNew)
            {
                MessageBox.Show("ZeroDesk Host já está em execução (verifique o ícone na bandeja do sistema).",
                    "ZeroDesk Host", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            try { SetProcessDPIAware(); } catch { }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool startMinimized = false;
            if (args != null)
            {
                foreach (string a in args)
                {
                    if (a.Equals("--minimized", StringComparison.OrdinalIgnoreCase)) startMinimized = true;
                }
            }

            HostConfig cfg = HostConfig.LoadOrCreate();
            using (var server = new NetworkServer(cfg))
            {
                server.Start();
                var ui = new TrayUI(cfg, server, startMinimized);
                using (var updater = new HostUpdater(null, () => ui.ExitSilentlyForUpdate()))
                {
                    updater.Start();
                    Application.Run(ui);
                }
            }
        }
    }
}
