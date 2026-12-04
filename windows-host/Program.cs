using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Threading;
using System.Windows.Forms;

namespace ZeroDeskHost
{
    static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        private const string SingleInstanceMutexName = "Global\\ZeroDeskHost_SingleInstance_v3";
        private const string ShowWindowEventName = "Global\\ZeroDeskHost_ShowWindow_Event_v3";

        private static Mutex _singleInstanceMutex;
        private static EventWaitHandle _showWindowEvent;

        [STAThread]
        static void Main(string[] args)
        {
            bool isServiceMode = false;
            bool isWorkerMode = false;
            bool noServiceAutoInstall = false;
            bool installServiceOnly = false;
            bool uninstallServiceOnly = false;
            bool startMinimized = false;
            string updatedToVersion = null;

            if (args != null)
            {
                foreach (string a in args)
                {
                    if (a.Equals("--service", StringComparison.OrdinalIgnoreCase)) isServiceMode = true;
                    else if (a.Equals("--worker", StringComparison.OrdinalIgnoreCase)) isWorkerMode = true;
                    else if (a.Equals("--no-service", StringComparison.OrdinalIgnoreCase)) noServiceAutoInstall = true;
                    else if (a.Equals("--install-service", StringComparison.OrdinalIgnoreCase)) installServiceOnly = true;
                    else if (a.Equals("--uninstall-service", StringComparison.OrdinalIgnoreCase)) uninstallServiceOnly = true;
                    else if (a.Equals("--minimized", StringComparison.OrdinalIgnoreCase)) startMinimized = true;
                    else if (a.StartsWith("--updated=", StringComparison.OrdinalIgnoreCase))
                        updatedToVersion = a.Substring("--updated=".Length).Trim();
                }
            }

            // Mode 1: Running inside Windows SCM (Session 0 as NT AUTHORITY\SYSTEM)
            if (isServiceMode)
            {
                ServiceBase.Run(new ZeroDeskWindowsService());
                return;
            }

            // Mode 2: CLI helpers for installing/uninstalling ZeroDeskService
            if (uninstallServiceOnly)
            {
                ServiceHelper.UninstallService();
                return;
            }
            if (installServiceOnly)
            {
                if (!string.IsNullOrEmpty(updatedToVersion))
                {
                    try { File.WriteAllText(HostConfig.UpdatedFlagPath, updatedToVersion); } catch { }
                }
                HostConfig.LoadOrCreate(); // Migrate user HostId/PIN to ProgramData BEFORE service starts!
                ServiceHelper.InstallAndStartService(Application.ExecutablePath);
                return;
            }

            // Mode 3: Normal interactive launch or Session-1 SYSTEM worker
            bool createdNew = TryAcquireSingleInstanceMutex();
            if (!createdNew)
            {
                // Already running (in System Tray or as SYSTEM Service worker) -> bring its window to front!
                if (!SignalExistingWindowToShow())
                {
                    MessageBox.Show(
                        "ZeroDesk Host já está em execução na bandeja do sistema (próximo ao relógio).",
                        "ZeroDesk Host", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                return;
            }

            // If user opened ZeroDeskHost.exe directly (as Admin) instead of via Service:
            // automatically migrate config and elevate into ZeroDeskService (SYSTEM) so UAC Secure Desktop works!
            if (!isWorkerMode && !noServiceAutoInstall && !ServiceHelper.IsRunningAsSystem())
            {
                try
                {
                    HostConfig.LoadOrCreate(); // Preserve user's HostId & PIN in ProgramData first
                    if (!string.IsNullOrEmpty(updatedToVersion))
                    {
                        try { File.WriteAllText(HostConfig.UpdatedFlagPath, updatedToVersion); } catch { }
                    }

                    // Release mutex before starting service so the Session-1 SYSTEM worker can claim it cleanly!
                    ReleaseSingleInstanceMutex();
                    if (ServiceHelper.InstallAndStartService(Application.ExecutablePath))
                    {
                        // Wait up to 4s for Session-1 SYSTEM worker to start, then open its window unless --minimized!
                        for (int i = 0; i < 20; i++)
                        {
                            Thread.Sleep(200);
                            if (startMinimized) return;
                            if (SignalExistingWindowToShow()) return;
                        }
                        return;
                    }
                    // Fallback: service install unavailable -> re-acquire mutex and run directly
                    if (!TryAcquireSingleInstanceMutex()) return;
                }
                catch
                {
                    if (!TryAcquireSingleInstanceMutex()) return;
                }
            }

            // Check if an auto-update just completed via ZeroDeskService
            if (string.IsNullOrEmpty(updatedToVersion))
            {
                try
                {
                    if (File.Exists(HostConfig.UpdatedFlagPath))
                    {
                        updatedToVersion = File.ReadAllText(HostConfig.UpdatedFlagPath).Trim();
                        File.Delete(HostConfig.UpdatedFlagPath);
                    }
                }
                catch { }
            }

            try { SetProcessDPIAware(); } catch { }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.ThreadException += (s, e) => { };

            _showWindowEvent = CreateCrossPrivilegeShowEvent();

            try
            {
                HostConfig cfg = HostConfig.LoadOrCreate();
                using (var server = new NetworkServer(cfg))
                {
                    server.Start();
                    var ui = new TrayUI(cfg, server, startMinimized, updatedToVersion);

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
                if (!isWorkerMode)
                {
                    MessageBox.Show(
                        "Não foi possível iniciar o ZeroDesk Host:\n\n" + ex.Message,
                        "ZeroDesk Host — Erro ao Iniciar",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                }
            }
            finally
            {
                try { if (_showWindowEvent != null) _showWindowEvent.Close(); } catch { }
                ReleaseSingleInstanceMutex();
            }
        }

        private static bool TryAcquireSingleInstanceMutex()
        {
            try
            {
                var sec = new MutexSecurity();
                sec.AddAccessRule(new MutexAccessRule(
                    new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                    MutexRights.FullControl,
                    AccessControlType.Allow));
                bool createdNew;
                _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out createdNew, sec);
                if (!createdNew)
                {
                    _singleInstanceMutex.Close();
                    _singleInstanceMutex = null;
                }
                return createdNew;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
            catch
            {
                bool createdNew;
                _singleInstanceMutex = new Mutex(true, SingleInstanceMutexName, out createdNew);
                return createdNew;
            }
        }

        private static void ReleaseSingleInstanceMutex()
        {
            try
            {
                if (_singleInstanceMutex != null)
                {
                    try { _singleInstanceMutex.ReleaseMutex(); } catch { }
                    _singleInstanceMutex.Close();
                    _singleInstanceMutex = null;
                }
            }
            catch { }
        }

        private static EventWaitHandle CreateCrossPrivilegeShowEvent()
        {
            try
            {
                var sec = new EventWaitHandleSecurity();
                sec.AddAccessRule(new EventWaitHandleAccessRule(
                    new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                    EventWaitHandleRights.Modify | EventWaitHandleRights.Synchronize,
                    AccessControlType.Allow));
                bool created;
                return new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName, out created, sec);
            }
            catch
            {
                try { return new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName); }
                catch { return null; }
            }
        }

        private static bool SignalExistingWindowToShow()
        {
            try
            {
                using (var ev = EventWaitHandle.OpenExisting(ShowWindowEventName, EventWaitHandleRights.Modify))
                {
                    ev.Set();
                    return true;
                }
            }
            catch { return false; }
        }
    }
}
