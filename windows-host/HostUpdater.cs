using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace ZeroDeskHost
{
    /// <summary>
    /// Silent background auto-updater for ZeroDeskHost.exe linked to GitHub Releases.
    /// Checks MarkMartinns/ZeroDesk releases/latest on startup and every 15 minutes;
    /// downloads, swaps the executable, and restarts silently with zero user prompts.
    /// </summary>
    public class HostUpdater : IDisposable
    {
        private const string LatestReleaseApi = "https://api.github.com/repos/MarkMartinns/ZeroDesk/releases/latest";
        private readonly Action<string> _onStatus;
        private readonly Action _onRequestSilentExit;
        private volatile bool _stop;
        private Thread _thread;

        public HostUpdater(Action<string> onStatus, Action onRequestSilentExit)
        {
            _onStatus = onStatus;
            _onRequestSilentExit = onRequestSilentExit;
        }

        public void Start()
        {
            _stop = false;
            _thread = new Thread(UpdateLoop) { IsBackground = true, Name = "ZeroDesk-AutoUpdater" };
            _thread.Start();
        }

        private void UpdateLoop()
        {
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls; } catch { }

            // Wait 4 seconds after startup before first check
            for (int i = 0; i < 4 && !_stop; i++) Thread.Sleep(1000);

            while (!_stop)
            {
                try
                {
                    CheckAndApplyUpdateSilently();
                }
                catch { }

                // Check every 15 minutes
                for (int i = 0; i < 900 && !_stop; i++) Thread.Sleep(1000);
            }
        }

        private void CheckAndApplyUpdateSilently()
        {
            string json = FetchLatestReleaseJson();
            if (string.IsNullOrEmpty(json)) return;

            var tagMatch = Regex.Match(json, "\"tag_name\"\\s*:\\s*\"([^\"]+)\"");
            if (!tagMatch.Success) return;

            string remoteTag = tagMatch.Groups[1].Value.Trim();
            string remoteVer = remoteTag.TrimStart('v', 'V').Trim();
            if (!IsNewerVersion(remoteVer, BuildInfo.Version)) return;

            // Find browser_download_url for ZeroDeskHost.exe
            string downloadUrl = null;
            var urlMatches = Regex.Matches(json, "\"browser_download_url\"\\s*:\\s*\"([^\"]+ZeroDeskHost\\.exe)\"", RegexOptions.IgnoreCase);
            if (urlMatches.Count > 0)
            {
                downloadUrl = urlMatches[0].Groups[1].Value.Replace("\\/", "/");
            }
            if (string.IsNullOrEmpty(downloadUrl)) return;

            string exePath = Application.ExecutablePath;
            string newPath = exePath + ".new";
            string tmpPath = exePath + ".dl";

            Notify("Baixando atualização automática " + remoteTag + "...");

            using (var wc = new WebClient())
            {
                wc.Headers.Add("User-Agent", "ZeroDeskHost/" + BuildInfo.Version);
                wc.DownloadFile(downloadUrl, tmpPath);
            }

            // Validate downloaded PE executable ("MZ" header and reasonable size)
            var fi = new FileInfo(tmpPath);
            if (!fi.Exists || fi.Length < 40000)
            {
                try { File.Delete(tmpPath); } catch { }
                return;
            }
            byte[] header = new byte[2];
            using (var fs = File.OpenRead(tmpPath))
            {
                if (fs.Read(header, 0, 2) != 2 || header[0] != (byte)'M' || header[1] != (byte)'Z')
                {
                    try { File.Delete(tmpPath); } catch { }
                    return;
                }
            }

            if (File.Exists(newPath)) File.Delete(newPath);
            File.Move(tmpPath, newPath);

            // Create hidden self-replacing helper script supporting BOTH Windows Service (SYSTEM/UAC) and standalone modes
            bool usingService = ServiceHelper.IsRunningAsSystem() || ServiceHelper.IsServiceRunning();
            if (usingService)
            {
                try { File.WriteAllText(HostConfig.UpdatedFlagPath, remoteTag, Encoding.UTF8); } catch { }
            }

            int pid = Process.GetCurrentProcess().Id;
            string scriptPath = Path.Combine(Path.GetTempPath(), "zerodesk_update_" + pid + ".cmd");
            string script;
            if (usingService)
            {
                script =
                    "@echo off\r\n" +
                    "setlocal\r\n" +
                    "sc stop ZeroDeskService >NUL 2>&1\r\n" +
                    "set /a tries=0\r\n" +
                    ":waitloop\r\n" +
                    "tasklist /FI \"PID eq " + pid + "\" 2>NUL | find /I \"" + pid + "\" >NUL\r\n" +
                    "if not errorlevel 1 (\r\n" +
                    "  set /a tries+=1\r\n" +
                    "  if %tries% LSS 25 (\r\n" +
                    "    ping 127.0.0.1 -n 2 >NUL\r\n" +
                    "    goto waitloop\r\n" +
                    "  )\r\n" +
                    "  taskkill /F /PID " + pid + " >NUL 2>&1\r\n" +
                    ")\r\n" +
                    "taskkill /F /IM cloudflared.exe >NUL 2>&1\r\n" +
                    "ping 127.0.0.1 -n 2 >NUL\r\n" +
                    "move /Y \"" + newPath + "\" \"" + exePath + "\" >NUL 2>&1\r\n" +
                    "if errorlevel 1 (\r\n" +
                    "  ping 127.0.0.1 -n 2 >NUL\r\n" +
                    "  move /Y \"" + newPath + "\" \"" + exePath + "\" >NUL 2>&1\r\n" +
                    ")\r\n" +
                    "ie4uinit.exe -show >NUL 2>&1\r\n" +
                    "sc start ZeroDeskService >NUL 2>&1\r\n" +
                    "del \"%~f0\" >NUL 2>&1\r\n";
            }
            else
            {
                script =
                    "@echo off\r\n" +
                    "setlocal\r\n" +
                    "set /a tries=0\r\n" +
                    ":waitloop\r\n" +
                    "tasklist /FI \"PID eq " + pid + "\" 2>NUL | find /I \"" + pid + "\" >NUL\r\n" +
                    "if not errorlevel 1 (\r\n" +
                    "  set /a tries+=1\r\n" +
                    "  if %tries% LSS 30 (\r\n" +
                    "    ping 127.0.0.1 -n 2 >NUL\r\n" +
                    "    goto waitloop\r\n" +
                    "  )\r\n" +
                    "  taskkill /F /PID " + pid + " >NUL 2>&1\r\n" +
                    ")\r\n" +
                    "taskkill /F /IM cloudflared.exe >NUL 2>&1\r\n" +
                    "move /Y \"" + newPath + "\" \"" + exePath + "\" >NUL 2>&1\r\n" +
                    "if errorlevel 1 (\r\n" +
                    "  ping 127.0.0.1 -n 2 >NUL\r\n" +
                    "  move /Y \"" + newPath + "\" \"" + exePath + "\" >NUL 2>&1\r\n" +
                    ")\r\n" +
                    "ie4uinit.exe -show >NUL 2>&1\r\n" +
                    "start \"\" \"" + exePath + "\" --minimized --updated=" + remoteTag + "\r\n" +
                    "del \"%~f0\" >NUL 2>&1\r\n";
            }

            File.WriteAllText(scriptPath, script, Encoding.ASCII);

            Notify("Instalando atualização " + remoteTag + " automaticamente...");

            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c \"" + scriptPath + "\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            Process.Start(psi);

            _stop = true;
            var exitCb = _onRequestSilentExit;
            if (exitCb != null) exitCb();
        }

        private static string FetchLatestReleaseJson()
        {
            var req = (HttpWebRequest)WebRequest.Create(LatestReleaseApi);
            req.Method = "GET";
            req.Timeout = 8000;
            req.ReadWriteTimeout = 8000;
            req.UserAgent = "ZeroDeskHost/" + BuildInfo.Version;
            req.Accept = "application/vnd.github+json";
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
            {
                return sr.ReadToEnd();
            }
        }

        public static bool IsNewerVersion(string remote, string local)
        {
            int[] r = ParseSemVer(remote);
            int[] l = ParseSemVer(local);
            for (int i = 0; i < 3; i++)
            {
                if (r[i] != l[i]) return r[i] > l[i];
            }
            return false;
        }

        private static int[] ParseSemVer(string v)
        {
            int[] res = new int[3];
            if (string.IsNullOrEmpty(v)) return res;
            string clean = v.Trim().TrimStart('v', 'V');
            int dash = clean.IndexOfAny(new[] { '-', '+' });
            if (dash > 0) clean = clean.Substring(0, dash);
            string[] parts = clean.Split('.');
            for (int i = 0; i < Math.Min(3, parts.Length); i++)
            {
                int val;
                if (int.TryParse(parts[i], out val)) res[i] = val;
            }
            return res;
        }

        private void Notify(string msg)
        {
            var cb = _onStatus;
            if (cb != null) cb(msg);
        }

        public void Dispose()
        {
            _stop = true;
        }
    }
}
