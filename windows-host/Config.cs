using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ZeroDeskHost
{
    public class HostConfig
    {
        public string HostId = "";
        public string HostName = Environment.MachineName;
        public string Pin = "";
        public int TcpPort = 59000;
        public int UdpPort = 59001;
        public int DiscoveryPort = 59002;
        public int TargetFps = 60;
        public int BitrateMbps = 4; // 1..12 Mbps
        public int MaxWidth = 0;    // 0 = native
        public int MaxHeight = 0;
        public bool EnableAudio = true;
        public bool EnableInternetP2P = true;
        public bool EnableTunnelFallback = true;
        public bool AutoStartInitialized = false;
        public string SignalingBaseUrl = "https://ntfy.sh";

        public static string SharedDataDir
        {
            get
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "ZeroDesk");
                try { if (!Directory.Exists(dir)) Directory.CreateDirectory(dir); } catch { }
                return dir;
            }
        }

        public static string UpdatedFlagPath
        {
            get { return Path.Combine(SharedDataDir, "just_updated.txt"); }
        }

        private static string ConfigPath
        {
            get
            {
                string sharedFile = Path.Combine(SharedDataDir, "host-config.ini");
                if (!File.Exists(sharedFile))
                {
                    MigrateLegacyUserConfigIfPresent(sharedFile);
                }
                return sharedFile;
            }
        }

        private static void MigrateLegacyUserConfigIfPresent(string targetSharedFile)
        {
            try
            {
                // 1. Check current user's %APPDATA%\ZeroDesk\host-config.ini
                string userFile = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "ZeroDesk", "host-config.ini");
                if (File.Exists(userFile))
                {
                    File.Copy(userFile, targetSharedFile, false);
                    return;
                }

                // 2. If running as SYSTEM service for the first time, preserve existing user's HostId & PIN
                string usersRoot = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory), "Users");
                if (Directory.Exists(usersRoot))
                {
                    foreach (string profileDir in Directory.GetDirectories(usersRoot))
                    {
                        string candidate = Path.Combine(profileDir, "AppData", "Roaming", "ZeroDesk", "host-config.ini");
                        if (File.Exists(candidate))
                        {
                            File.Copy(candidate, targetSharedFile, false);
                            return;
                        }
                    }
                }
            }
            catch { }
        }

        public static HostConfig LoadOrCreate()
        {
            var cfg = new HostConfig();
            try
            {
                if (File.Exists(ConfigPath))
                {
                    foreach (string rawLine in File.ReadAllLines(ConfigPath, Encoding.UTF8))
                    {
                        string line = rawLine.Trim();
                        if (line.Length == 0 || line.StartsWith("#")) continue;
                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;
                        string k = line.Substring(0, eq).Trim();
                        string v = line.Substring(eq + 1).Trim();
                        switch (k)
                        {
                            case "HostId": cfg.HostId = v; break;
                            case "HostName": if (v.Length > 0) cfg.HostName = v; break;
                            case "Pin": cfg.Pin = v; break;
                            case "TcpPort": int tp; if (int.TryParse(v, out tp) && tp > 1024) cfg.TcpPort = tp; break;
                            case "UdpPort": int up; if (int.TryParse(v, out up) && up > 1024) cfg.UdpPort = up; break;
                            case "TargetFps": int fps; if (int.TryParse(v, out fps) && fps >= 15 && fps <= 60) cfg.TargetFps = fps; break;
                            case "BitrateMbps": int br; if (int.TryParse(v, out br) && br >= 1 && br <= 16) cfg.BitrateMbps = br; break;
                            case "MaxWidth": int mw; if (int.TryParse(v, out mw) && mw >= 0) cfg.MaxWidth = mw; break;
                            case "MaxHeight": int mh; if (int.TryParse(v, out mh) && mh >= 0) cfg.MaxHeight = mh; break;
                            case "EnableAudio": bool ea; if (bool.TryParse(v, out ea)) cfg.EnableAudio = ea; break;
                            case "EnableInternetP2P": bool ep; if (bool.TryParse(v, out ep)) cfg.EnableInternetP2P = ep; break;
                            case "EnableTunnelFallback": bool et; if (bool.TryParse(v, out et)) cfg.EnableTunnelFallback = et; break;
                            case "AutoStartInitialized": bool asi; if (bool.TryParse(v, out asi)) cfg.AutoStartInitialized = asi; break;
                            case "SignalingBaseUrl": if (v.StartsWith("http")) cfg.SignalingBaseUrl = v.TrimEnd('/'); break;
                        }
                    }
                }
            }
            catch { }

            bool dirty = false;
            if (string.IsNullOrEmpty(cfg.HostId))
            {
                cfg.HostId = GenerateHostId();
                dirty = true;
            }
            if (string.IsNullOrEmpty(cfg.Pin) || cfg.Pin.Length < 4)
            {
                cfg.Pin = GeneratePin();
                dirty = true;
            }
            if (dirty) cfg.Save();
            return cfg;
        }

        public void Save()
        {
            try
            {
                var sb = new StringBuilder();
                sb.AppendLine("# ZeroDesk Host Configuration");
                sb.AppendLine("HostId=" + HostId);
                sb.AppendLine("HostName=" + HostName);
                sb.AppendLine("Pin=" + Pin);
                sb.AppendLine("TcpPort=" + TcpPort);
                sb.AppendLine("UdpPort=" + UdpPort);
                sb.AppendLine("TargetFps=" + TargetFps);
                sb.AppendLine("BitrateMbps=" + BitrateMbps);
                sb.AppendLine("MaxWidth=" + MaxWidth);
                sb.AppendLine("MaxHeight=" + MaxHeight);
                sb.AppendLine("EnableAudio=" + EnableAudio);
                sb.AppendLine("EnableInternetP2P=" + EnableInternetP2P);
                sb.AppendLine("EnableTunnelFallback=" + EnableTunnelFallback);
                sb.AppendLine("AutoStartInitialized=" + AutoStartInitialized);
                sb.AppendLine("SignalingBaseUrl=" + SignalingBaseUrl);
                File.WriteAllText(ConfigPath, sb.ToString(), Encoding.UTF8);
            }
            catch { }
        }

        public static string GenerateHostId()
        {
            byte[] b = new byte[4];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(b);
            uint n1 = (uint)(((b[0] << 8) | b[1]) % 9000 + 1000);
            uint n2 = (uint)(((b[2] << 8) | b[3]) % 9000 + 1000);
            return "ZD-" + n1 + "-" + n2;
        }

        public static string GeneratePin()
        {
            byte[] b = new byte[4];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(b);
            uint val = BitConverter.ToUInt32(b, 0) % 900000 + 100000;
            return val.ToString("D6");
        }
    }
}
