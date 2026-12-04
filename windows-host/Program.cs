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

        private const string SingleInstanceMutexName = "ZeroDeskHost_SingleInstance_v2";
        private const string ShowWindowEventName = "ZeroDeskHost_ShowWindow_Event_v2";

        private static Mutex _singleInstanceMutex;
        private static EventWaitHandle _showWindowEvent;

        [STAThread]
        static void Main(string[] args)
        {
            bool createdNew;
            _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out createdNew);
            if (!createdNew)
            {
                // Already running in System Tray -> signal it to immediately open its window to the front!
                bool signaled = false;
                try
                {
                    using (var ev = EventWaitHandle.OpenExisting(ShowWindowEventName))
                    {
                        ev.Set();
                        signaled = true;
                    }
                }
                catch { }

                if (!signaled)
                {
                    MessageBox.Show("ZeroDesk Host já está em execução na bandeja do sistema (canto inferior direito, próximo ao relógio).",
                        "ZeroDesk Host", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                return;
            }

            try { SetProcessDPIAware(); } catch { }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.ThreadException += (s, e) => { };

            bool startMinimized = false;
            string updatedToVersion = null;
            if (args != null)
            {
                foreach (string a in args)
                {
                    if (a.Equals("--minimized", StringComparison.OrdinalIgnoreCase))
                        startMinimized = true;
                    else if (a.StartsWith("--updated=", StringComparison.OrdinalIgnoreCase))
                        updatedToVersion = a.Substring("--updated=".Length).Trim();
                }
            }

            try
            {
                _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
            }
            catch { }

            try
            {
                HostConfig cfg = HostConfig.LoadOrCreate();
                using (var server = new NetworkServer(cfg))
                {
                    server.Start();
                    var ui = new TrayUI(cfg, server, startMinimized, updatedToVersion);

                    // Background listener so clicking the Desktop icon while minimized in tray instantly opens the window
                    if (_showWindowEvent != null)
                    {
                        var showThread = new Thread(() =>
                        {
                            while (true)
                            {
                                try
                                {
                                    if (!_showWindowEvent.WaitOne()) break;
                                    ui.RestoreFromTraySafe();
                                }
                                catch { break; }
                            }
                        }) { IsBackground = true, Name = "ZeroDesk-ShowListener" };
                        showThread.Start();
                    }

                    using (var updater = new HostUpdater(
                        msg => ui.ShowUpdateProgressToast(msg),
                        () => ui.ExitSilentlyForUpdate()))
                    {
                        updater.Start();
                        Application.Run(ui);
                    }
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "Não foi possível iniciar o ZeroDesk Host:\n\n" + ex.Message,
                    "ZeroDesk Host — Erro ao Iniciar",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
            finally
            {
                try { if (_showWindowEvent != null) _showWindowEvent.Close(); } catch { }
                try { if (_singleInstanceMutex != null) _singleInstanceMutex.ReleaseMutex(); } catch { }
            }
        }
    }
}
