using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using System.Threading;

namespace ZeroDeskHost
{
    /// <summary>
    /// Built-in Windows Service (LocalSystem in Session 0) that launches and supervises
    /// ZeroDeskHost.exe --worker inside the active interactive user session (Session 1+)
    /// with NT AUTHORITY\SYSTEM token — enabling full capture & input on UAC Secure Desktop
    /// ("Controle de Conta de Usuário") and the Windows Lock Screen, just like commercial remote desktop tools.
    /// </summary>
    public class ZeroDeskWindowsService : ServiceBase
    {
        public const string ServiceNameConst = "ZeroDeskService";

        private volatile bool _stop;
        private Thread _supervisorThread;
        private Process _workerProc;
        private uint _workerSessionId = 0xFFFFFFFF;
        private readonly object _workerLock = new object();

        public ZeroDeskWindowsService()
        {
            this.ServiceName = ServiceNameConst;
            this.CanStop = true;
            this.CanShutdown = true;
            this.CanHandleSessionChangeEvent = true;
            this.AutoLog = false;
        }

        protected override void OnStart(string[] args)
        {
            _stop = false;
            _supervisorThread = new Thread(SupervisorLoop)
            {
                IsBackground = true,
                Name = "ZeroDesk-SvcSupervisor"
            };
            _supervisorThread.Start();
        }

        protected override void OnStop()
        {
            _stop = true;
            KillWorker();
        }

        protected override void OnShutdown()
        {
            _stop = true;
            KillWorker();
        }

        protected override void OnSessionChange(SessionChangeDescription changeDescription)
        {
            base.OnSessionChange(changeDescription);
            if (changeDescription.Reason == SessionChangeReason.ConsoleConnect ||
                changeDescription.Reason == SessionChangeReason.SessionLogon)
            {
                uint active = WTSGetActiveConsoleSessionId();
                if (active != 0xFFFFFFFF && active != _workerSessionId)
                {
                    KillWorker();
                }
            }
        }

        private void SupervisorLoop()
        {
            string exePath = Process.GetCurrentProcess().MainModule.FileName;
            while (!_stop)
            {
                try
                {
                    uint sessionId = WTSGetActiveConsoleSessionId();
                    if (sessionId == 0xFFFFFFFF)
                    {
                        Thread.Sleep(1000);
                        continue;
                    }

                    bool needSpawn = false;
                    lock (_workerLock)
                    {
                        if (_workerProc == null || _workerProc.HasExited || _workerSessionId != sessionId)
                        {
                            needSpawn = true;
                        }
                    }

                    if (needSpawn)
                    {
                        KillWorker();
                        int pid = LaunchSystemWorkerInSession(sessionId, exePath, "--worker --minimized");
                        if (pid > 0)
                        {
                            lock (_workerLock)
                            {
                                try { _workerProc = Process.GetProcessById(pid); } catch { _workerProc = null; }
                                _workerSessionId = sessionId;
                            }
                        }
                    }
                }
                catch { }

                for (int i = 0; i < 15 && !_stop; i++) Thread.Sleep(100);
            }
            KillWorker();
        }

        private void KillWorker()
        {
            lock (_workerLock)
            {
                if (_workerProc != null)
                {
                    try
                    {
                        if (!_workerProc.HasExited)
                        {
                            _workerProc.Kill();
                            _workerProc.WaitForExit(2000);
                        }
                    }
                    catch { }
                    try { _workerProc.Dispose(); } catch { }
                    _workerProc = null;
                }
                _workerSessionId = 0xFFFFFFFF;
            }
        }

        // === Win32 CreateProcessAsUser into active interactive session with SYSTEM privileges ===

        private const uint TOKEN_ALL_ACCESS = 0x000F01FF;
        private const int SecurityImpersonation = 2;
        private const int TokenPrimary = 1;
        private const int TokenSessionId = 12;
        private const uint CREATE_NO_WINDOW = 0x08000000;
        private const uint NORMAL_PRIORITY_CLASS = 0x00000020;

        [DllImport("kernel32.dll")]
        private static extern uint WTSGetActiveConsoleSessionId();

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool DuplicateTokenEx(
            IntPtr hExistingToken,
            uint dwDesiredAccess,
            IntPtr lpTokenAttributes,
            int ImpersonationLevel,
            int TokenType,
            out IntPtr phNewToken);

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool SetTokenInformation(
            IntPtr TokenHandle,
            int TokenInformationClass,
            ref uint TokenInformation,
            int TokenInformationLength);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcessAsUserW(
            IntPtr hToken,
            string lpApplicationName,
            string lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            bool bInheritHandles,
            uint dwCreationFlags,
            IntPtr lpEnvironment,
            string lpCurrentDirectory,
            ref STARTUPINFO lpStartupInfo,
            out PROCESS_INFORMATION lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct STARTUPINFO
        {
            public int cb;
            public string lpReserved;
            public string lpDesktop;
            public string lpTitle;
            public int dwX;
            public int dwY;
            public int dwXSize;
            public int dwYSize;
            public int dwXCountChars;
            public int dwYCountChars;
            public int dwFillAttribute;
            public int dwFlags;
            public short wShowWindow;
            public short cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public int dwProcessId;
            public int dwThreadId;
        }

        private static int LaunchSystemWorkerInSession(uint sessionId, string exePath, string arguments)
        {
            IntPtr hProcToken = IntPtr.Zero;
            IntPtr hDupToken = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(Process.GetCurrentProcess().Handle, TOKEN_ALL_ACCESS, out hProcToken))
                    return 0;

                if (!DuplicateTokenEx(hProcToken, TOKEN_ALL_ACCESS, IntPtr.Zero, SecurityImpersonation, TokenPrimary, out hDupToken))
                    return 0;

                uint targetSid = sessionId;
                if (!SetTokenInformation(hDupToken, TokenSessionId, ref targetSid, Marshal.SizeOf(typeof(uint))))
                    return 0;

                var si = new STARTUPINFO();
                si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
                si.lpDesktop = "winsta0\\default";

                PROCESS_INFORMATION pi;
                string cmdLine = "\"" + exePath + "\" " + arguments;
                string workDir = Path.GetDirectoryName(exePath);

                bool ok = CreateProcessAsUserW(
                    hDupToken,
                    exePath,
                    cmdLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    NORMAL_PRIORITY_CLASS | CREATE_NO_WINDOW,
                    IntPtr.Zero,
                    workDir,
                    ref si,
                    out pi);

                if (!ok) return 0;

                int pid = pi.dwProcessId;
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
                return pid;
            }
            catch { return 0; }
            finally
            {
                if (hDupToken != IntPtr.Zero) CloseHandle(hDupToken);
                if (hProcToken != IntPtr.Zero) CloseHandle(hProcToken);
            }
        }
    }

    public static class ServiceHelper
    {
        public static bool IsRunningAsSystem()
        {
            try
            {
                using (var id = WindowsIdentity.GetCurrent())
                {
                    return id != null && id.IsSystem;
                }
            }
            catch { return false; }
        }

        public static bool IsServiceInstalled()
        {
            try
            {
                using (var sc = new ServiceController(ZeroDeskWindowsService.ServiceNameConst))
                {
                    var st = sc.Status;
                    return true;
                }
            }
            catch { return false; }
        }

        public static bool IsServiceRunning()
        {
            try
            {
                using (var sc = new ServiceController(ZeroDeskWindowsService.ServiceNameConst))
                {
                    return sc.Status == ServiceControllerStatus.Running || sc.Status == ServiceControllerStatus.StartPending;
                }
            }
            catch { return false; }
        }

        public static bool InstallAndStartService(string exePath)
        {
            try
            {
                string binPath = "\\\"" + exePath + "\\\" --service";
                // Clean up legacy Task Scheduler auto-start so there are never duplicate launches
                RunHidden("schtasks.exe", "/Delete /TN \"ZeroDeskHost\" /F", 2500);

                if (!IsServiceInstalled())
                {
                    RunHidden("sc.exe", "create " + ZeroDeskWindowsService.ServiceNameConst +
                        " binPath= \"" + binPath + "\" start= auto DisplayName= \"ZeroDesk Remote Host\"", 4000);
                }
                else
                {
                    RunHidden("sc.exe", "config " + ZeroDeskWindowsService.ServiceNameConst +
                        " binPath= \"" + binPath + "\" start= auto", 4000);
                }

                RunHidden("sc.exe", "description " + ZeroDeskWindowsService.ServiceNameConst +
                    " \"ZeroDesk Remote Desktop Host (Suporte a UAC e Tela de Bloqueio)\"", 2500);
                RunHidden("sc.exe", "failure " + ZeroDeskWindowsService.ServiceNameConst +
                    " reset= 60 actions= restart/3000/restart/3000/restart/5000", 2500);

                if (!IsServiceRunning())
                {
                    RunHidden("sc.exe", "start " + ZeroDeskWindowsService.ServiceNameConst, 5000);
                }

                // Wait briefly for SCM to transition to Running
                for (int i = 0; i < 15; i++)
                {
                    if (IsServiceRunning()) return true;
                    Thread.Sleep(200);
                }
                return IsServiceRunning();
            }
            catch { return false; }
        }

        public static void UninstallService()
        {
            try
            {
                RunHidden("sc.exe", "stop " + ZeroDeskWindowsService.ServiceNameConst, 4000);
                Thread.Sleep(500);
                RunHidden("sc.exe", "delete " + ZeroDeskWindowsService.ServiceNameConst, 4000);
            }
            catch { }
        }

        private static int RunHidden(string fileName, string args, int timeoutMs)
        {
            try
            {
                var p = Process.Start(new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                });
                if (p != null)
                {
                    p.WaitForExit(timeoutMs);
                    return p.ExitCode;
                }
            }
            catch { }
            return -1;
        }
    }
}
