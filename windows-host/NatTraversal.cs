using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace ZeroDeskHost
{
    public class NatTraversal : IDisposable
    {
        private readonly HostConfig _cfg;
        private readonly UdpClient _sharedUdp;
        private readonly object _udpSendLock;
        private readonly Action<IPEndPoint> _onPunchPeer;
        private readonly Action<string> _onStatusChanged;

        public string PublicIp { get; private set; }
        public int PublicPort { get; private set; }
        public bool UpnpMapped { get; private set; }
        public string TunnelUrl { get; private set; }
        public string StatusSummary { get; private set; }

        private volatile bool _stop;
        private Thread _stunThread;
        private Thread _sigThread;
        private Process _cloudflaredProc;

        // Pending STUN transaction matching
        private readonly object _stunLock = new object();
        private byte[] _pendingStunTxId;
        private ManualResetEventSlim _stunWaiter = new ManualResetEventSlim(false);
        private IPEndPoint _stunMappedResult;

        private static readonly string[] StunServers = {
            "stun.l.google.com:19302",
            "stun1.l.google.com:19302",
            "stun.cloudflare.com:3478"
        };

        public NatTraversal(HostConfig cfg, UdpClient sharedUdp, object udpSendLock, Action<IPEndPoint> onPunchPeer, Action<string> onStatusChanged)
        {
            _cfg = cfg;
            _sharedUdp = sharedUdp;
            _udpSendLock = udpSendLock;
            _onPunchPeer = onPunchPeer;
            _onStatusChanged = onStatusChanged;
            StatusSummary = "Inicializando rede...";
        }

        public void Start()
        {
            // Enable TLS 1.2 for .NET Framework 4.x HTTPS calls (ntfy.sh / GitHub)
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls; } catch { }

            _stop = false;

            if (_cfg.EnableInternetP2P)
            {
                _stunThread = new Thread(StunAndUpnpLoop) { IsBackground = true, Name = "ZeroDesk-STUN" };
                _stunThread.Start();

                _sigThread = new Thread(SignalingLoop) { IsBackground = true, Name = "ZeroDesk-Signaling" };
                _sigThread.Start();
            }

            if (_cfg.EnableTunnelFallback)
            {
                if (FindCloudflaredPath() != null)
                {
                    StartCloudflaredIfPresent();
                }
                else
                {
                    // Auto-provision cloudflared in background if missing (e.g. standalone run)
                    DownloadAndStartCloudflaredAsync(msg => { if (_onStatusChanged != null) _onStatusChanged(msg); });
                }
            }
        }

        public static List<string> GetLocalLanIps()
        {
            var result = new List<string>();
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    string desc = (ni.Description ?? "").ToLowerInvariant();
                    if (desc.Contains("virtual") || desc.Contains("vmware") || desc.Contains("vbox") || desc.Contains("hyper-v")) continue;

                    var props = ni.GetIPProperties();
                    foreach (var ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        string ip = ua.Address.ToString();
                        if (ip.StartsWith("169.254.") || ip == "127.0.0.1") continue;
                        result.Add(ip);
                    }
                }
            }
            catch { }
            return result;
        }

        /// <summary>
        /// Called by NetworkServer UDP receive loop when a packet has STUN magic cookie (0x2112A442 at bytes 4..7).
        /// </summary>
        public bool TryHandleStunPacket(byte[] data)
        {
            if (data == null || data.Length < 20) return false;
            if (data[4] != 0x21 || data[5] != 0x12 || data[6] != 0xA4 || data[7] != 0x42) return false;
            if (data[0] != 0x01 || data[1] != 0x01) return true; // Binding Success Response = 0x0101

            lock (_stunLock)
            {
                if (_pendingStunTxId == null) return true;
                for (int i = 0; i < 12; i++)
                {
                    if (data[8 + i] != _pendingStunTxId[i]) return true;
                }

                IPEndPoint parsed = ParseStunMappedAddress(data);
                if (parsed != null)
                {
                    _stunMappedResult = parsed;
                    _stunWaiter.Set();
                }
            }
            return true;
        }

        private static IPEndPoint ParseStunMappedAddress(byte[] data)
        {
            int msgLen = (data[2] << 8) | data[3];
            int end = Math.Min(data.Length, 20 + msgLen);
            int pos = 20;
            while (pos + 4 <= end)
            {
                int attrType = (data[pos] << 8) | data[pos + 1];
                int attrLen = (data[pos + 2] << 8) | data[pos + 3];
                pos += 4;
                if (pos + attrLen > end) break;

                if (attrType == 0x0020 && attrLen >= 8 && data[pos + 1] == 0x01) // XOR-MAPPED-ADDRESS IPv4
                {
                    int xport = ((data[pos + 2] << 8) | data[pos + 3]) ^ 0x2112;
                    byte[] ip = new byte[4];
                    ip[0] = (byte)(data[pos + 4] ^ 0x21);
                    ip[1] = (byte)(data[pos + 5] ^ 0x12);
                    ip[2] = (byte)(data[pos + 6] ^ 0xA4);
                    ip[3] = (byte)(data[pos + 7] ^ 0x42);
                    return new IPEndPoint(new IPAddress(ip), xport);
                }
                if (attrType == 0x0001 && attrLen >= 8 && data[pos + 1] == 0x01) // MAPPED-ADDRESS IPv4
                {
                    int port = (data[pos + 2] << 8) | data[pos + 3];
                    byte[] ip = new byte[4];
                    Buffer.BlockCopy(data, pos + 4, ip, 0, 4);
                    return new IPEndPoint(new IPAddress(ip), port);
                }

                pos += (attrLen + 3) & ~3; // 4-byte aligned
            }
            return null;
        }

        public bool QueryStunNow()
        {
            foreach (string server in StunServers)
            {
                try
                {
                    string[] parts = server.Split(':');
                    var addrs = Dns.GetHostAddresses(parts[0]);
                    IPAddress ipv4 = null;
                    foreach (var a in addrs) if (a.AddressFamily == AddressFamily.InterNetwork) { ipv4 = a; break; }
                    if (ipv4 == null) continue;

                    int port = int.Parse(parts[1]);
                    byte[] txId = Crypto.RandomBytes(12);
                    byte[] req = new byte[20];
                    req[0] = 0x00; req[1] = 0x01; // Binding Request
                    req[2] = 0x00; req[3] = 0x00;
                    req[4] = 0x21; req[5] = 0x12; req[6] = 0xA4; req[7] = 0x42; // Magic cookie
                    Buffer.BlockCopy(txId, 0, req, 8, 12);

                    lock (_stunLock)
                    {
                        _pendingStunTxId = txId;
                        _stunMappedResult = null;
                        _stunWaiter.Reset();
                    }

                    lock (_udpSendLock)
                    {
                        _sharedUdp.Send(req, req.Length, new IPEndPoint(ipv4, port));
                    }

                    if (_stunWaiter.Wait(1800))
                    {
                        IPEndPoint res;
                        lock (_stunLock) res = _stunMappedResult;
                        if (res != null)
                        {
                            PublicIp = res.Address.ToString();
                            PublicPort = res.Port;
                            UpdateStatus();
                            return true;
                        }
                    }
                }
                catch { }
            }
            return false;
        }

        private void StunAndUpnpLoop()
        {
            // Try UPnP automatic port forwarding once on startup
            TryUpnpMapPorts();

            while (!_stop)
            {
                QueryStunNow();
                // Keep NAT UDP mapping warm every 22 seconds
                for (int i = 0; i < 22 && !_stop; i++) Thread.Sleep(1000);
            }
        }

        private void TryUpnpMapPorts()
        {
            try
            {
                var lanIps = GetLocalLanIps();
                if (lanIps.Count == 0) return;
                string localIp = lanIps[0];

                string ssdp =
                    "M-SEARCH * HTTP/1.1\r\n" +
                    "HOST: 239.255.255.250:1900\r\n" +
                    "ST: urn:schemas-upnp-org:device:InternetGatewayDevice:1\r\n" +
                    "MAN: \"ssdp:discover\"\r\n" +
                    "MX: 2\r\n\r\n";

                string locationUrl = null;
                using (var udp = new UdpClient())
                {
                    udp.Client.ReceiveTimeout = 2000;
                    byte[] req = Encoding.ASCII.GetBytes(ssdp);
                    udp.Send(req, req.Length, new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900));
                    var ep = new IPEndPoint(IPAddress.Any, 0);
                    byte[] resp = udp.Receive(ref ep);
                    string txt = Encoding.ASCII.GetString(resp);
                    var m = Regex.Match(txt, @"LOCATION:\s*(http[^\r\n]+)", RegexOptions.IgnoreCase);
                    if (m.Success) locationUrl = m.Groups[1].Value.Trim();
                }

                if (string.IsNullOrEmpty(locationUrl)) return;

                string xml;
                using (var wc = new WebClient()) xml = wc.DownloadString(locationUrl);

                var svcMatch = Regex.Match(xml, @"<serviceType>(urn:schemas-upnp-org:service:WAN(?:IP|PPP)Connection:\d)</serviceType>[\s\S]*?<controlURL>([^<]+)</controlURL>", RegexOptions.IgnoreCase);
                if (!svcMatch.Success) return;

                string serviceType = svcMatch.Groups[1].Value.Trim();
                string controlPath = svcMatch.Groups[2].Value.Trim();
                var baseUri = new Uri(locationUrl);
                string controlUrl = controlPath.StartsWith("http") ? controlPath : new Uri(baseUri, controlPath).ToString();

                bool okTcp = UpnpAddMapping(controlUrl, serviceType, _cfg.TcpPort, "TCP", localIp);
                bool okUdp = UpnpAddMapping(controlUrl, serviceType, _cfg.UdpPort, "UDP", localIp);
                UpnpMapped = okTcp || okUdp;
                UpdateStatus();
            }
            catch { }
        }

        private static bool UpnpAddMapping(string controlUrl, string serviceType, int port, string proto, string internalIp)
        {
            try
            {
                string soap =
                    "<?xml version=\"1.0\"?>" +
                    "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
                    "<s:Body><u:AddPortMapping xmlns:u=\"" + serviceType + "\">" +
                    "<NewRemoteHost></NewRemoteHost>" +
                    "<NewExternalPort>" + port + "</NewExternalPort>" +
                    "<NewProtocol>" + proto + "</NewProtocol>" +
                    "<NewInternalPort>" + port + "</NewInternalPort>" +
                    "<NewInternalClient>" + internalIp + "</NewInternalClient>" +
                    "<NewEnabled>1</NewEnabled>" +
                    "<NewPortMappingDescription>ZeroDesk</NewPortMappingDescription>" +
                    "<NewLeaseDuration>3600</NewLeaseDuration>" +
                    "</u:AddPortMapping></s:Body></s:Envelope>";

                var req = (HttpWebRequest)WebRequest.Create(controlUrl);
                req.Method = "POST";
                req.Timeout = 2500;
                req.ContentType = "text/xml; charset=\"utf-8\"";
                req.Headers.Add("SOAPACTION", "\"" + serviceType + "#AddPortMapping\"");
                byte[] body = Encoding.UTF8.GetBytes(soap);
                req.ContentLength = body.Length;
                using (var s = req.GetRequestStream()) s.Write(body, 0, body.Length);
                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    return ((int)resp.StatusCode >= 200 && (int)resp.StatusCode < 300);
                }
            }
            catch { return false; }
        }

        // Encrypted signaling listener via ntfy.sh (Zero VPN, Zero Account!)
        private void SignalingLoop()
        {
            while (!_stop)
            {
                try
                {
                    string topic = Crypto.ComputeRendezvousTopic(_cfg.HostId);
                    string url = _cfg.SignalingBaseUrl + "/" + topic + "-c2h/json?since=5s";
                    var req = (HttpWebRequest)WebRequest.Create(url);
                    req.Timeout = 30000;
                    req.ReadWriteTimeout = 90000;
                    req.KeepAlive = true;

                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var reader = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        while (!_stop)
                        {
                            string line = reader.ReadLine();
                            if (line == null) break;
                            if (line.Length < 10) continue;

                            // Extract "message":"..." from ntfy JSON event line
                            string encPayload = ExtractJsonString(line, "message");
                            if (string.IsNullOrEmpty(encPayload)) continue;

                            string plain = Crypto.DecryptSignaling(encPayload, _cfg.HostId, _cfg.Pin);
                            if (string.IsNullOrEmpty(plain)) continue;

                            HandleSignalingRequest(plain, topic);
                        }
                    }
                }
                catch
                {
                    for (int i = 0; i < 3 && !_stop; i++) Thread.Sleep(1000);
                }
            }
        }

        private void HandleSignalingRequest(string plain, string topic)
        {
            // Plaintext format: CONNECT|<reqId>|<clientPubIp>|<clientPubPort>
            string[] parts = plain.Split('|');
            if (parts.Length < 4 || parts[0] != "CONNECT") return;

            string reqId = parts[1];
            string cIp = parts[2];
            int cPort;
            int.TryParse(parts[3], out cPort);

            // Refresh STUN right now so our external IP:Port mapping is fresh!
            QueryStunNow();

            // Send encrypted OFFER back to client on <topic>-h2c
            var lanIps = GetLocalLanIps();
            string lanCsv = string.Join(",", lanIps.ToArray());
            string offerPlain = string.Format(
                "OFFER|{0}|{1}|{2}|{3}|{4}|{5}|{6}|{7}",
                reqId,
                (_cfg.HostName ?? "Notebook").Replace("|", ""),
                lanCsv,
                _cfg.TcpPort,
                PublicIp ?? "",
                PublicPort,
                TunnelUrl ?? "",
                UpnpMapped ? "1" : "0");

            string encOffer = Crypto.EncryptSignaling(offerPlain, _cfg.HostId, _cfg.Pin);
            PostSignaling(_cfg.SignalingBaseUrl + "/" + topic + "-h2c", encOffer);

            // Simultaneously start UDP hole punching to client's STUN endpoint!
            IPAddress parsedClientIp;
            if (cPort > 0 && IPAddress.TryParse(cIp, out parsedClientIp) && _onPunchPeer != null)
            {
                _onPunchPeer(new IPEndPoint(parsedClientIp, cPort));
            }
        }

        private static void PostSignaling(string url, string bodyText)
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "POST";
                req.Timeout = 5000;
                req.ContentType = "text/plain";
                byte[] b = Encoding.UTF8.GetBytes(bodyText);
                req.ContentLength = b.Length;
                using (var s = req.GetRequestStream()) s.Write(b, 0, b.Length);
                using (var resp = (HttpWebResponse)req.GetResponse()) { }
            }
            catch { }
        }

        private static string ExtractJsonString(string json, string key)
        {
            var m = Regex.Match(json, "\"" + key + "\"\\s*:\\s*\"([^\"]+)\"");
            return m.Success ? m.Groups[1].Value : null;
        }

        public static string FindCloudflaredPath()
        {
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            string p1 = Path.Combine(exeDir, "cloudflared.exe");
            if (File.Exists(p1)) return p1;

            string programData = Path.Combine(HostConfig.SharedDataDir, "cloudflared.exe");
            if (File.Exists(programData)) return programData;

            string progFiles = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ZeroDesk", "cloudflared.exe");
            if (File.Exists(progFiles)) return progFiles;

            string appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ZeroDesk", "cloudflared.exe");
            if (File.Exists(appData)) return appData;

            return null;
        }

        public void StartCloudflaredIfPresent()
        {
            string path = FindCloudflaredPath();
            if (path == null)
            {
                UpdateStatus();
                return;
            }
            StopCloudflared();

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = path,
                    Arguments = "tunnel --no-autoupdate --url http://127.0.0.1:" + _cfg.TcpPort,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true
                };
                _cloudflaredProc = new Process { StartInfo = psi, EnableRaisingEvents = true };
                _cloudflaredProc.ErrorDataReceived += OnCloudflaredLog;
                _cloudflaredProc.OutputDataReceived += OnCloudflaredLog;
                _cloudflaredProc.Start();
                _cloudflaredProc.BeginErrorReadLine();
                _cloudflaredProc.BeginOutputReadLine();
            }
            catch { }
        }

        private void OnCloudflaredLog(object sender, DataReceivedEventArgs e)
        {
            if (string.IsNullOrEmpty(e.Data)) return;
            var m = Regex.Match(e.Data, @"https://([a-z0-9-]+\.trycloudflare\.com)", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                TunnelUrl = "wss://" + m.Groups[1].Value + "/ws";
                UpdateStatus();
            }
        }

        public void DownloadAndStartCloudflaredAsync(Action<string> onProgress)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (onProgress != null) onProgress("Baixando Cloudflare Tunnel (sem VPN)...");
                    string dir = HostConfig.SharedDataDir;
                    if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    string target = Path.Combine(dir, "cloudflared.exe");
                    string tmp = target + ".tmp";

                    using (var wc = new WebClient())
                    {
                        wc.Headers.Add("User-Agent", "ZeroDeskHost");
                        wc.DownloadFile("https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-windows-amd64.exe", tmp);
                    }
                    if (File.Exists(target)) File.Delete(target);
                    File.Move(tmp, target);

                    if (onProgress != null) onProgress("Iniciando Túnel Internet...");
                    StartCloudflaredIfPresent();
                }
                catch (Exception ex)
                {
                    if (onProgress != null) onProgress("Erro ao baixar túnel: " + ex.Message);
                }
            });
        }

        private void StopCloudflared()
        {
            try
            {
                if (_cloudflaredProc != null && !_cloudflaredProc.HasExited)
                {
                    _cloudflaredProc.Kill();
                }
            }
            catch { }
            _cloudflaredProc = null;
            TunnelUrl = null;
        }

        private void UpdateStatus()
        {
            var sb = new StringBuilder();
            var lans = GetLocalLanIps();
            sb.Append("Wi-Fi: ").Append(lans.Count > 0 ? lans[0] : "Offline");
            if (!string.IsNullOrEmpty(PublicIp))
                sb.Append("  •  P2P STUN: OK");
            if (!string.IsNullOrEmpty(TunnelUrl))
                sb.Append("  •  Túnel 4G/CGNAT: Ativo");
            else if (FindCloudflaredPath() != null)
                sb.Append("  •  Túnel: Conectando...");
            StatusSummary = sb.ToString();
            var cb = _onStatusChanged;
            if (cb != null) cb(StatusSummary);
        }

        public void Dispose()
        {
            _stop = true;
            StopCloudflared();
            try { _stunWaiter.Set(); } catch { }
        }
    }
}
