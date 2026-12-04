using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace ZeroDeskHost
{
    public class ServerStats
    {
        public bool ClientConnected;
        public string ClientTransport;
        public string ClientEndpoint;
        public string EncoderName;
        public bool IsHardwareEncoder;
        public double Fps;
        public double AvgEncodeMs;
        public int BitrateKbps;
    }

    public class NetworkServer : IDisposable
    {
        [DllImport("winmm.dll")]
        private static extern uint timeBeginPeriod(uint uPeriod);
        [DllImport("winmm.dll")]
        private static extern uint timeEndPeriod(uint uPeriod);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetHandleInformation(IntPtr hObject, uint dwMask, uint dwFlags);
        private const uint HANDLE_FLAG_INHERIT = 1;

        private static void PreventHandleInheritance(Socket s)
        {
            try
            {
                if (s != null) SetHandleInformation(s.Handle, HANDLE_FLAG_INHERIT, 0);
            }
            catch { }
        }

        private static void KillOrphanedCloudflared()
        {
            try
            {
                foreach (var p in Process.GetProcessesByName("cloudflared"))
                {
                    try { p.Kill(); p.WaitForExit(1000); } catch { }
                }
            }
            catch { }
        }

        private readonly HostConfig _cfg;
        private TcpListener _tcpListener;
        private UdpClient _udpMedia;
        private UdpClient _udpDiscovery;
        private readonly object _udpSendLock = new object();

        public NatTraversal Nat { get; private set; }
        public event Action<ServerStats> OnStatsUpdated;
        public event Action<string> OnLog;

        private volatile bool _stop;
        private Thread _tcpAcceptThread;
        private Thread _udpRecvThread;
        private Thread _discThread;
        private Thread _streamThread;
        private Thread _clipThread;

        private readonly object _clipLock = new object();
        private string _lastSyncedClipboard = "";
        private uint _lastClipboardSeq;

        private AudioCapture _audio;

        // Active authenticated session (single-user low-latency focus, new authenticated login cleanly replaces stale session)
        private readonly object _sessionLock = new object();
        private ClientSession _activeSession;
        private volatile bool _forceKeyframe;
        private volatile bool _inputTriggeredFrame;
        private volatile int _lastInputCursorTick;
        private volatile bool _audioEnabledByClient = true;
        private volatile int _qualityPreset = 0; // 0=Ultra, 1=Balanced, 2=Mobile
        private volatile bool _encoderReconfigNeeded;

        private int _videoFrameSeq;
        private int _audioFrameSeq;

        public NetworkServer(HostConfig cfg)
        {
            _cfg = cfg;
        }

        private void Log(string msg)
        {
            var cb = OnLog;
            if (cb != null) cb(msg);
        }

        public void Start()
        {
            timeBeginPeriod(1);
            _stop = false;

            // 1. Bind TCP listener (Raw LAN TCP + WebSocket Tunnel auto-detect on same port!)
            // Prevent socket inheritance so child processes (e.g. cloudflared.exe) can NEVER hold port 59000 after restart!
            bool tcpBound = false;
            int desiredTcp = _cfg.TcpPort > 0 ? _cfg.TcpPort : 59000;
            for (int attempt = 0; attempt < 6 && !tcpBound; attempt++)
            {
                try
                {
                    var tl = new TcpListener(IPAddress.Any, desiredTcp);
                    tl.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    tl.Start();
                    PreventHandleInheritance(tl.Server);
                    _tcpListener = tl;
                    _cfg.TcpPort = desiredTcp;
                    tcpBound = true;
                }
                catch (SocketException)
                {
                    if (attempt == 0) KillOrphanedCloudflared();
                    Thread.Sleep(350);
                }
            }
            if (!tcpBound)
            {
                // Fallback to next available port (59003..59025) so ZeroDesk NEVER crashes on startup!
                for (int p = 59003; p <= 59025 && !tcpBound; p++)
                {
                    try
                    {
                        var tl = new TcpListener(IPAddress.Any, p);
                        tl.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                        tl.Start();
                        PreventHandleInheritance(tl.Server);
                        _tcpListener = tl;
                        _cfg.TcpPort = p;
                        tcpBound = true;
                    }
                    catch { }
                }
            }
            if (!tcpBound)
            {
                var tl = new TcpListener(IPAddress.Any, 0);
                tl.Start();
                PreventHandleInheritance(tl.Server);
                _tcpListener = tl;
                _cfg.TcpPort = ((IPEndPoint)tl.LocalEndpoint).Port;
            }
            _tcpAcceptThread = new Thread(TcpAcceptLoop) { IsBackground = true, Name = "ZeroDesk-TcpAccept" };
            _tcpAcceptThread.Start();

            // 2. Bind UDP media + STUN socket (non-inheritable + automatic retry/fallback)
            bool udpBound = false;
            int desiredUdp = _cfg.UdpPort > 0 ? _cfg.UdpPort : 59001;
            for (int attempt = 0; attempt < 5 && !udpBound; attempt++)
            {
                try
                {
                    var uc = new UdpClient();
                    uc.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    uc.Client.Bind(new IPEndPoint(IPAddress.Any, desiredUdp));
                    PreventHandleInheritance(uc.Client);
                    _udpMedia = uc;
                    _cfg.UdpPort = desiredUdp;
                    udpBound = true;
                }
                catch (SocketException)
                {
                    if (attempt == 0) KillOrphanedCloudflared();
                    Thread.Sleep(300);
                }
            }
            if (!udpBound)
            {
                var uc = new UdpClient(0);
                PreventHandleInheritance(uc.Client);
                _udpMedia = uc;
                _cfg.UdpPort = ((IPEndPoint)uc.Client.LocalEndPoint).Port;
            }
            _udpMedia.Client.SendBufferSize = 512 * 1024;
            _udpMedia.Client.ReceiveBufferSize = 512 * 1024;
            try
            {
                // Suppress Windows UDP ICMP Port Unreachable SocketException (SIO_UDP_CONNRESET)
                const int SIO_UDP_CONNRESET = -1744830452;
                _udpMedia.Client.IOControl((IOControlCode)SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null);
            }
            catch { }

            _udpRecvThread = new Thread(UdpReceiveLoop) { IsBackground = true, Name = "ZeroDesk-UdpRecv" };
            _udpRecvThread.Start();

            // 3. Bind LAN Discovery Responder
            try
            {
                _udpDiscovery = new UdpClient();
                _udpDiscovery.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _udpDiscovery.Client.Bind(new IPEndPoint(IPAddress.Any, _cfg.DiscoveryPort));
                PreventHandleInheritance(_udpDiscovery.Client);
                _discThread = new Thread(DiscoveryLoop) { IsBackground = true, Name = "ZeroDesk-Discovery" };
                _discThread.Start();
            }
            catch (Exception ex) { Log("Aviso descoberta LAN: " + ex.Message); }

            // 4. Start NAT traversal (STUN + UPnP + Encrypted Signaling + Cloudflare Tunnel)
            Nat = new NatTraversal(_cfg, _udpMedia, _udpSendLock, StartUdpPunchBurst, s => Log(s));
            Nat.Start();

            // 5. Start Audio capture (only sends when client is connected)
            _audio = new AudioCapture();
            _audio.OnAudioPacket += HandleAudioPacket;
            if (_cfg.EnableAudio) _audio.Start();

            // 6. Start on-demand capture & hardware H.264 streaming loop
            _streamThread = new Thread(VideoStreamLoop) { IsBackground = true, Name = "ZeroDesk-Video", Priority = ThreadPriority.AboveNormal };
            _streamThread.Start();

            // 7. Start zero-overhead bidirectional clipboard watcher (active only while client is connected!)
            _lastClipboardSeq = ClipboardHelper.GetSequenceNumber();
            _clipThread = new Thread(ClipboardSyncLoop) { IsBackground = true, Name = "ZeroDesk-Clipboard" };
            _clipThread.Start();

            Log("Servidor ZeroDesk ativo nas portas TCP " + _cfg.TcpPort + " / UDP " + _cfg.UdpPort);
        }

        private void DiscoveryLoop()
        {
            while (!_stop)
            {
                try
                {
                    var ep = new IPEndPoint(IPAddress.Any, 0);
                    byte[] data = _udpDiscovery.Receive(ref ep);
                    string msg = Encoding.UTF8.GetString(data);
                    if (msg.StartsWith("ZD_DISCOVER"))
                    {
                        int sw = System.Windows.Forms.Screen.PrimaryScreen.Bounds.Width;
                        int sh = System.Windows.Forms.Screen.PrimaryScreen.Bounds.Height;
                        string reply = string.Format("ZD_HOST|{0}|{1}|{2}|{3}|{4}|{5}|WIN",
                            _cfg.HostId,
                            (_cfg.HostName ?? "Notebook").Replace("|", ""),
                            _cfg.TcpPort,
                            _cfg.UdpPort,
                            sw, sh);
                        byte[] rb = Encoding.UTF8.GetBytes(reply);
                        _udpDiscovery.Send(rb, rb.Length, ep);
                    }
                }
                catch { if (!_stop) Thread.Sleep(100); }
            }
        }

        private void TcpAcceptLoop()
        {
            while (!_stop)
            {
                try
                {
                    TcpClient tc = _tcpListener.AcceptTcpClient();
                    tc.NoDelay = true;
                    tc.SendBufferSize = 131072;
                    tc.ReceiveBufferSize = 65536;
                    ThreadPool.QueueUserWorkItem(_ => HandleTcpClient(tc));
                }
                catch { if (!_stop) Thread.Sleep(100); }
            }
        }

        private void HandleTcpClient(TcpClient tc)
        {
            ClientSession session = null;
            try
            {
                NetworkStream ns = tc.GetStream();
                tc.ReceiveTimeout = 8000;

                // Read first 4 bytes to auto-detect Raw TCP ("ZD01") vs WebSocket HTTP Upgrade ("GET ")
                byte[] magic = ReadExact(ns, 4);
                if (magic == null) { tc.Close(); return; }

                bool isWebSocket = false;
                if (magic[0] == (byte)'G' && magic[1] == (byte)'E' && magic[2] == (byte)'T' && magic[3] == (byte)' ')
                {
                    if (!CompleteWebSocketHandshake(ns)) { tc.Close(); return; }
                    isWebSocket = true;
                }
                else if (magic[0] == (byte)'Z' && magic[1] == (byte)'D' && magic[2] == (byte)'0' && magic[3] == (byte)'1')
                {
                    isWebSocket = false;
                }
                else
                {
                    tc.Close();
                    return;
                }

                // Perform PIN Challenge-Response Auth
                byte[] serverNonce = Crypto.RandomBytes(16);
                int sw = System.Windows.Forms.Screen.PrimaryScreen.Bounds.Width;
                int sh = System.Windows.Forms.Screen.PrimaryScreen.Bounds.Height;

                byte[] chalPayload = new byte[22];
                Buffer.BlockCopy(serverNonce, 0, chalPayload, 0, 16);
                Protocol.WriteU16(chalPayload, 16, (ushort)sw);
                Protocol.WriteU16(chalPayload, 18, (ushort)sh);
                chalPayload[20] = (byte)_cfg.TargetFps;
                chalPayload[21] = (byte)(_cfg.EnableAudio ? 1 : 0);

                SendStreamMessage(ns, isWebSocket, Protocol.MSG_AUTH_CHALLENGE, 0, 0, chalPayload);

                // Receive AUTH_RESPONSE
                byte msgType, flags;
                uint fid;
                byte[] resp = ReadStreamMessage(ns, isWebSocket, out msgType, out flags, out fid);
                if (resp == null || msgType != Protocol.MSG_AUTH_RESPONSE || resp.Length < 48)
                {
                    tc.Close();
                    return;
                }

                byte[] clientNonce = new byte[16];
                byte[] clientHmac = new byte[32];
                Buffer.BlockCopy(resp, 0, clientNonce, 0, 16);
                Buffer.BlockCopy(resp, 16, clientHmac, 0, 32);

                byte[] expected = Crypto.ComputeAuthHmac(_cfg.Pin, serverNonce, clientNonce);
                if (!Crypto.ConstantTimeEquals(clientHmac, expected))
                {
                    SendStreamMessage(ns, isWebSocket, Protocol.MSG_AUTH_FAIL, 0, 0, new byte[0]);
                    Log("Tentativa de conexão rejeitada (PIN incorreto) de " + tc.Client.RemoteEndPoint);
                    tc.Close();
                    return;
                }

                // Authenticated!
                uint token = BitConverter.ToUInt32(Crypto.RandomBytes(4), 0);
                if (token == 0) token = 1;
                byte[] streamKey = Crypto.DeriveStreamKey(_cfg.Pin, serverNonce, clientNonce);

                session = new ClientSession
                {
                    Tcp = tc,
                    Stream = ns,
                    IsWebSocket = isWebSocket,
                    Token = token,
                    StreamKey = streamKey,
                    EndpointStr = tc.Client.RemoteEndPoint.ToString(),
                    TransportName = isWebSocket ? "Túnel Internet (WSS)" : "Wi-Fi Local / USB (TCP)",
                    LastActivityTick = Environment.TickCount
                };

                byte[] okPayload = new byte[14];
                Protocol.WriteU32(okPayload, 0, token);
                Protocol.WriteU16(okPayload, 4, (ushort)sw);
                Protocol.WriteU16(okPayload, 6, (ushort)sh);
                Protocol.WriteU16(okPayload, 8, (ushort)sw);
                Protocol.WriteU16(okPayload, 10, (ushort)sh);
                okPayload[12] = (byte)_cfg.TargetFps;
                okPayload[13] = (byte)(_cfg.EnableAudio ? 1 : 0);

                SendStreamMessage(ns, isWebSocket, Protocol.MSG_AUTH_OK, 0, 0, okPayload);

                SetActiveSession(session);
                Log("Conectado via " + session.TransportName + " (" + session.EndpointStr + ")");

                tc.ReceiveTimeout = 15000;
                // Read loop for input, pings, control messages
                while (!_stop && !session.Closed)
                {
                    byte mType, mFlags;
                    uint mFid;
                    byte[] payload = ReadStreamMessage(ns, isWebSocket, out mType, out mFlags, out mFid);
                    if (payload == null) break;
                    session.LastActivityTick = Environment.TickCount;
                    HandleIncomingControlOrInput(session, mType, mFlags, mFid, payload);
                }
            }
            catch { }
            finally
            {
                if (session != null) ClearActiveSession(session);
                try { tc.Close(); } catch { }
            }
        }

        private void StartUdpPunchBurst(IPEndPoint peer)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Log("Iniciando UDP Hole Punching P2P para " + peer);
                byte[] pkt = new byte[Protocol.UDP_HEADER_SIZE + 4];
                Protocol.WriteU32(pkt, 0, 0);
                pkt[4] = Protocol.MSG_UDP_PUNCH;
                Protocol.WriteU16(pkt, 14, 4);
                Buffer.BlockCopy(Protocol.MagicTcp, 0, pkt, 16, 4);

                for (int i = 0; i < 35 && !_stop; i++)
                {
                    try
                    {
                        lock (_udpSendLock) _udpMedia.Send(pkt, pkt.Length, peer);
                    }
                    catch { }
                    Thread.Sleep(100);
                }
            });
        }

        // Pending UDP auth challenges by peer endpoint
        private readonly Dictionary<string, byte[]> _udpChallenges = new Dictionary<string, byte[]>();

        private void UdpReceiveLoop()
        {
            while (!_stop)
            {
                try
                {
                    var ep = new IPEndPoint(IPAddress.Any, 0);
                    byte[] data = _udpMedia.Receive(ref ep);
                    if (data == null || data.Length < 4) continue;

                    // Check STUN response first (Magic cookie 0x2112A442 at bytes 4..7)
                    if (data.Length >= 20 && data[4] == 0x21 && data[5] == 0x12 && data[6] == 0xA4 && data[7] == 0x42)
                    {
                        if (Nat != null) Nat.TryHandleStunPacket(data);
                        continue;
                    }

                    if (data.Length < Protocol.UDP_HEADER_SIZE) continue;

                    uint token = Protocol.ReadU32(data, 0);
                    byte msgType = data[4];
                    byte flags = data[5];
                    uint frameId = Protocol.ReadU32(data, 6);
                    ushort payloadLen = Protocol.ReadU16(data, 14);
                    if (Protocol.UDP_HEADER_SIZE + payloadLen > data.Length) continue;

                    string epKey = ep.ToString();

                    if (msgType == Protocol.MSG_UDP_PUNCH)
                    {
                        // Reply with AUTH_CHALLENGE right away so P2P UDP handshake finishes in 1 RTT!
                        byte[] nonce;
                        lock (_udpChallenges)
                        {
                            if (!_udpChallenges.TryGetValue(epKey, out nonce))
                            {
                                nonce = Crypto.RandomBytes(16);
                                _udpChallenges[epKey] = nonce;
                            }
                        }
                        int sw = System.Windows.Forms.Screen.PrimaryScreen.Bounds.Width;
                        int sh = System.Windows.Forms.Screen.PrimaryScreen.Bounds.Height;
                        byte[] chal = new byte[22];
                        Buffer.BlockCopy(nonce, 0, chal, 0, 16);
                        Protocol.WriteU16(chal, 16, (ushort)sw);
                        Protocol.WriteU16(chal, 18, (ushort)sh);
                        chal[20] = (byte)_cfg.TargetFps;
                        chal[21] = (byte)(_cfg.EnableAudio ? 1 : 0);

                        SendUdpPacket(ep, 0, Protocol.MSG_AUTH_CHALLENGE, 0, 0, 0, 1, chal, 0, chal.Length, null);
                        continue;
                    }

                    if (msgType == Protocol.MSG_AUTH_RESPONSE && payloadLen >= 48)
                    {
                        byte[] serverNonce;
                        lock (_udpChallenges)
                        {
                            if (!_udpChallenges.TryGetValue(epKey, out serverNonce)) continue;
                        }
                        byte[] clientNonce = new byte[16];
                        byte[] clientHmac = new byte[32];
                        Buffer.BlockCopy(data, Protocol.UDP_HEADER_SIZE, clientNonce, 0, 16);
                        Buffer.BlockCopy(data, Protocol.UDP_HEADER_SIZE + 16, clientHmac, 0, 32);

                        byte[] expected = Crypto.ComputeAuthHmac(_cfg.Pin, serverNonce, clientNonce);
                        if (!Crypto.ConstantTimeEquals(clientHmac, expected))
                        {
                            SendUdpPacket(ep, 0, Protocol.MSG_AUTH_FAIL, 0, 0, 0, 1, new byte[0], 0, 0, null);
                            continue;
                        }

                        uint newToken = BitConverter.ToUInt32(Crypto.RandomBytes(4), 0);
                        if (newToken == 0) newToken = 1;
                        byte[] streamKey = Crypto.DeriveStreamKey(_cfg.Pin, serverNonce, clientNonce);

                        var session = new ClientSession
                        {
                            UdpPeer = ep,
                            Token = newToken,
                            StreamKey = streamKey,
                            EndpointStr = epKey,
                            TransportName = "P2P Direto (UDP)",
                            LastActivityTick = Environment.TickCount
                        };

                        int sw = System.Windows.Forms.Screen.PrimaryScreen.Bounds.Width;
                        int sh = System.Windows.Forms.Screen.PrimaryScreen.Bounds.Height;
                        byte[] okPayload = new byte[14];
                        Protocol.WriteU32(okPayload, 0, newToken);
                        Protocol.WriteU16(okPayload, 4, (ushort)sw);
                        Protocol.WriteU16(okPayload, 6, (ushort)sh);
                        Protocol.WriteU16(okPayload, 8, (ushort)sw);
                        Protocol.WriteU16(okPayload, 10, (ushort)sh);
                        okPayload[12] = (byte)_cfg.TargetFps;
                        okPayload[13] = (byte)(_cfg.EnableAudio ? 1 : 0);

                        // Send AUTH_OK twice for UDP reliability
                        SendUdpPacket(ep, newToken, Protocol.MSG_AUTH_OK, 0, 0, 0, 1, okPayload, 0, okPayload.Length, null);
                        SendUdpPacket(ep, newToken, Protocol.MSG_AUTH_OK, 0, 0, 0, 1, okPayload, 0, okPayload.Length, null);

                        SetActiveSession(session);
                        Log("Conectado via P2P Direto (UDP) com " + epKey);
                        continue;
                    }

                    // Authenticated UDP packets
                    ClientSession active;
                    lock (_sessionLock) active = _activeSession;
                    if (active == null || active.UdpPeer == null || active.Token != token) continue;

                    active.UdpPeer = ep; // update if NAT port roamed
                    active.LastActivityTick = Environment.TickCount;

                    byte[] payload = new byte[payloadLen];
                    Buffer.BlockCopy(data, Protocol.UDP_HEADER_SIZE, payload, 0, payloadLen);

                    if ((flags & Protocol.FLAG_ENCRYPTED) != 0 && active.StreamKey != null)
                    {
                        ulong nonce64 = ((ulong)msgType << 56) | ((ulong)frameId << 16);
                        Crypto.ChaCha20Xor(active.StreamKey, nonce64, payload, 0, payload.Length);
                    }

                    // Reliable ACK for non-move input/ctrl packets
                    if ((msgType == Protocol.MSG_INPUT || msgType == Protocol.MSG_CTRL) && frameId != 0)
                    {
                        byte[] ack = new byte[4];
                        Protocol.WriteU32(ack, 0, frameId);
                        SendUdpPacket(ep, active.Token, Protocol.MSG_UDP_ACK, 0, frameId, 0, 1, ack, 0, 4, null);
                        if (!active.MarkSeqProcessed(frameId)) continue; // deduplicate retries!
                    }

                    HandleIncomingControlOrInput(active, msgType, flags, frameId, payload);
                }
                catch { if (!_stop) Thread.Sleep(10); }
            }
        }

        private void HandleIncomingControlOrInput(ClientSession session, byte msgType, byte flags, uint frameId, byte[] payload)
        {
            switch (msgType)
            {
                case Protocol.MSG_INPUT:
                    InputInjector.HandleInputPacket(payload, 0, payload.Length);
                    _inputTriggeredFrame = true;
                    // Immediately echo real Windows cursor position so Android zoom locks dead-center on the arrow with ~2ms latency!
                    if (payload.Length >= 1 && (payload[0] == Protocol.INPUT_MOUSE_MOVE_REL || payload[0] == Protocol.INPUT_MOUSE_MOVE_ABS))
                    {
                        _lastInputCursorTick = Environment.TickCount;
                        ushort cnx, cny;
                        if (InputInjector.TryGetNormalizedCursor(out cnx, out cny))
                        {
                            byte[] cp = new byte[5];
                            cp[0] = Protocol.CTRL_CURSOR_POS;
                            Protocol.WriteU16(cp, 1, cnx);
                            Protocol.WriteU16(cp, 3, cny);
                            if (session.UdpPeer != null)
                                SendUdpPacket(session.UdpPeer, session.Token, Protocol.MSG_CTRL, Protocol.FLAG_ENCRYPTED, 0, 0, 1, cp, 0, cp.Length, session.StreamKey);
                            else
                                session.TryEnqueueControl(Protocol.MSG_CTRL, 0, 0, cp);
                        }
                    }
                    break;

                case Protocol.MSG_PING:
                    if (session.UdpPeer != null)
                        SendUdpPacket(session.UdpPeer, session.Token, Protocol.MSG_PONG, 0, frameId, 0, 1, payload, 0, payload.Length, null);
                    else
                        session.TryEnqueueControl(Protocol.MSG_PONG, 0, frameId, payload);
                    break;

                case Protocol.MSG_REQ_IDR:
                    _forceKeyframe = true;
                    break;

                case Protocol.MSG_CTRL:
                    if (payload.Length >= 2)
                    {
                        byte sub = payload[0];
                        if (sub == Protocol.CTRL_SET_QUALITY)
                        {
                            _qualityPreset = payload[1];
                            _encoderReconfigNeeded = true;
                            _forceKeyframe = true;
                        }
                        else if (sub == Protocol.CTRL_SET_AUDIO)
                        {
                            _audioEnabledByClient = (payload[1] != 0);
                        }
                        else if (sub == Protocol.CTRL_CLIPBOARD)
                        {
                            string incoming = ClipboardHelper.ParseClipboardPayload(payload);
                            if (!string.IsNullOrEmpty(incoming))
                            {
                                lock (_clipLock)
                                {
                                    if (incoming != _lastSyncedClipboard)
                                    {
                                        _lastSyncedClipboard = incoming;
                                        ClipboardHelper.TrySetUnicodeText(incoming);
                                        _lastClipboardSeq = ClipboardHelper.GetSequenceNumber();
                                    }
                                }
                            }
                        }
                    }
                    break;
            }
        }

        private void ClipboardSyncLoop()
        {
            while (!_stop)
            {
                try
                {
                    ClientSession s;
                    lock (_sessionLock) s = _activeSession;
                    if (s != null && !s.Closed)
                    {
                        uint seq = ClipboardHelper.GetSequenceNumber();
                        if (seq != _lastClipboardSeq)
                        {
                            string text;
                            bool shouldSend = false;
                            lock (_clipLock)
                            {
                                _lastClipboardSeq = seq;
                                if (ClipboardHelper.TryGetUnicodeText(out text) && text != _lastSyncedClipboard)
                                {
                                    _lastSyncedClipboard = text;
                                    shouldSend = true;
                                }
                                else
                                {
                                    text = null;
                                }
                            }
                            if (shouldSend && !string.IsNullOrEmpty(text))
                            {
                                bool isUdp = (s.UdpPeer != null);
                                byte[] pay = ClipboardHelper.BuildClipboardPayload(text, isUdp);
                                if (pay != null)
                                {
                                    if (isUdp)
                                        SendUdpPacket(s.UdpPeer, s.Token, Protocol.MSG_CTRL, Protocol.FLAG_ENCRYPTED, 0, 0, 1, pay, 0, pay.Length, s.StreamKey);
                                    else
                                        s.TryEnqueueControl(Protocol.MSG_CTRL, 0, 0, pay);
                                }
                            }
                        }
                    }
                    else
                    {
                        _lastClipboardSeq = ClipboardHelper.GetSequenceNumber();
                    }
                }
                catch { }
                Thread.Sleep(300);
            }
        }

        private void SetActiveSession(ClientSession s)
        {
            ClientSession old;
            lock (_sessionLock)
            {
                old = _activeSession;
                _activeSession = s;
                _audioEnabledByClient = _cfg.EnableAudio;
                _forceKeyframe = true;
            }
            if (old != null) old.Close();
        }

        private void ClearActiveSession(ClientSession s)
        {
            bool cleared = false;
            lock (_sessionLock)
            {
                if (_activeSession == s)
                {
                    _activeSession = null;
                    cleared = true;
                }
            }
            s.Close();
            if (cleared)
            {
                Log("Cliente desconectado (" + s.EndpointStr + ")");
                EmitStats(new ServerStats { ClientConnected = false });
            }
        }

        private void HandleAudioPacket(byte[] pkt)
        {
            if (!_audioEnabledByClient) return;
            ClientSession s;
            lock (_sessionLock) s = _activeSession;
            if (s == null || s.Closed) return;

            uint seq = unchecked((uint)Interlocked.Increment(ref _audioFrameSeq));
            if (s.UdpPeer != null)
            {
                SendUdpPacket(s.UdpPeer, s.Token, Protocol.MSG_AUDIO, Protocol.FLAG_ENCRYPTED, seq, 0, 1, pkt, 0, pkt.Length, s.StreamKey);
            }
            else
            {
                s.TrySendMedia(Protocol.MSG_AUDIO, 0, seq, pkt, false);
            }
        }

        private void VideoStreamLoop()
        {
            ScreenCapture capture = null;
            H264Encoder encoder = null;
            byte[] nv12 = null;
            var fpsSw = Stopwatch.StartNew();
            int fpsFrames = 0;
            double encMsSum = 0;
            long bytesSentPeriod = 0;
            int idleFramesWithoutChange = 0;
            ushort prevCurNx = 65535, prevCurNy = 65535;

            try
            {
                while (!_stop)
                {
                    ClientSession session;
                    lock (_sessionLock) session = _activeSession;

                    if (session == null || session.Closed)
                    {
                        // Release capture & GPU hardware encoder when idle so CPU/GPU = 0%!
                        if (encoder != null) { encoder.Dispose(); encoder = null; }
                        if (capture != null) { capture.Dispose(); capture = null; }
                        nv12 = null;
                        Thread.Sleep(50);
                        continue;
                    }

                    // Check UDP inactivity timeout (15s without ping/input)
                    if (session.UdpPeer != null && unchecked(Environment.TickCount - session.LastActivityTick) > 15000)
                    {
                        ClearActiveSession(session);
                        continue;
                    }

                    // Initialize or reconfigure capture & hardware H.264 encoder
                    if (capture == null || encoder == null || _encoderReconfigNeeded)
                    {
                        _encoderReconfigNeeded = false;
                        int targetFps = _cfg.TargetFps;
                        int targetBitrate = _cfg.BitrateMbps * 1000000;
                        int maxW = _cfg.MaxWidth;
                        int maxH = _cfg.MaxHeight;

                        if (_qualityPreset == 0) { targetFps = 60; targetBitrate = Math.Max(4000000, _cfg.BitrateMbps * 1000000); maxW = 0; maxH = 0; }
                        else if (_qualityPreset == 1) { targetFps = 60; targetBitrate = 2800000; maxW = 1280; maxH = 720; }
                        else if (_qualityPreset == 2) { targetFps = 30; targetBitrate = 1400000; maxW = 960; maxH = 540; }

                        if (capture == null) capture = new ScreenCapture(maxW, maxH);
                        else capture.SetTargetResolution(maxW, maxH);

                        if (encoder != null) encoder.Dispose();
                        encoder = new H264Encoder(capture.OutputWidth, capture.OutputHeight, targetFps, targetBitrate, true);
                        nv12 = new byte[capture.OutputWidth * capture.OutputHeight * 3 / 2];
                        _forceKeyframe = true;

                        // Notify client of exact output resolution
                        byte[] info = new byte[9];
                        info[0] = Protocol.CTRL_SCREEN_INFO;
                        Protocol.WriteU16(info, 1, (ushort)capture.ScreenWidth);
                        Protocol.WriteU16(info, 3, (ushort)capture.ScreenHeight);
                        Protocol.WriteU16(info, 5, (ushort)capture.OutputWidth);
                        Protocol.WriteU16(info, 7, (ushort)capture.OutputHeight);
                        if (session.UdpPeer != null)
                            SendUdpPacket(session.UdpPeer, session.Token, Protocol.MSG_CTRL, Protocol.FLAG_ENCRYPTED, 0, 0, 1, info, 0, info.Length, session.StreamKey);
                        else
                            session.TryEnqueueControl(Protocol.MSG_CTRL, 0, 0, info);

                        Log("Encoder ativo: " + encoder.EncoderName + " (" + encoder.Width + "x" + encoder.Height + " @ " + encoder.Fps + "fps, HW=" + encoder.IsHardware + ")");
                    }

                    long frameStartTick = Stopwatch.GetTimestamp();
                    int frameBudgetMs = Math.Max(8, 1000 / Math.Max(15, encoder.Fps));

                    bool needKey = _forceKeyframe;
                    bool hadInput = _inputTriggeredFrame;
                    if (hadInput) _inputTriggeredFrame = false;
                    bool forceCapture = needKey || hadInput || (idleFramesWithoutChange >= 30);

                    bool gotFrame = capture.CaptureNV12(nv12, Math.Min(frameBudgetMs, 12), forceCapture);
                    if (!gotFrame)
                    {
                        idleFramesWithoutChange++;
                        continue;
                    }
                    idleFramesWithoutChange = 0;

                    if (needKey) _forceKeyframe = false;

                    // Send cursor updates from capture loop ONLY when physical mouse moves locally (not during remote trackpad input),
                    // preventing 16ms-stale DXGI frame cursor echoes from fighting real-time input echoes and shaking the zoomed view!
                    bool remoteMouseQuiet = unchecked(Environment.TickCount - _lastInputCursorTick) > 180;
                    if (remoteMouseQuiet && (capture.LastCursorNormX != prevCurNx || capture.LastCursorNormY != prevCurNy))
                    {
                        prevCurNx = capture.LastCursorNormX;
                        prevCurNy = capture.LastCursorNormY;
                        byte[] cp = new byte[5];
                        cp[0] = Protocol.CTRL_CURSOR_POS;
                        Protocol.WriteU16(cp, 1, prevCurNx);
                        Protocol.WriteU16(cp, 3, prevCurNy);
                        if (session.UdpPeer != null)
                            SendUdpPacket(session.UdpPeer, session.Token, Protocol.MSG_CTRL, Protocol.FLAG_ENCRYPTED, 0, 0, 1, cp, 0, cp.Length, session.StreamKey);
                        else
                            session.TryEnqueueControl(Protocol.MSG_CTRL, 0, 0, cp);
                    }

                    var encSw = Stopwatch.StartNew();
                    var frames = encoder.EncodeFrame(nv12, needKey);
                    encSw.Stop();

                    foreach (var f in frames)
                    {
                        uint fid = unchecked((uint)Interlocked.Increment(ref _videoFrameSeq));
                        byte flags = f.IsKeyframe ? Protocol.FLAG_KEYFRAME : (byte)0;

                        if (session.UdpPeer != null)
                        {
                            SendUdpVideoFrame(session, fid, flags, f.Data);
                        }
                        else
                        {
                            bool sent = session.TrySendMedia(Protocol.MSG_VIDEO, flags, fid, f.Data, f.IsKeyframe);
                            if (!sent)
                            {
                                // Backpressure: dropped stale non-keyframe -> force fresh IDR next frame!
                                _forceKeyframe = true;
                            }
                        }

                        fpsFrames++;
                        encMsSum += encSw.Elapsed.TotalMilliseconds;
                        bytesSentPeriod += f.Data.Length;
                    }

                    // Telemetry update every 1 second
                    if (fpsSw.ElapsedMilliseconds >= 1000)
                    {
                        double sec = fpsSw.Elapsed.TotalSeconds;
                        EmitStats(new ServerStats
                        {
                            ClientConnected = true,
                            ClientTransport = session.TransportName,
                            ClientEndpoint = session.EndpointStr,
                            EncoderName = encoder.EncoderName,
                            IsHardwareEncoder = encoder.IsHardware,
                            Fps = fpsFrames / sec,
                            AvgEncodeMs = fpsFrames > 0 ? encMsSum / fpsFrames : 0,
                            BitrateKbps = (int)(bytesSentPeriod * 8 / 1000.0 / sec)
                        });
                        fpsSw.Restart();
                        fpsFrames = 0;
                        encMsSum = 0;
                        bytesSentPeriod = 0;
                    }

                    // Pace to target FPS without oversleeping
                    double elapsedMs = (Stopwatch.GetTimestamp() - frameStartTick) * 1000.0 / Stopwatch.Frequency;
                    int sleepMs = frameBudgetMs - (int)Math.Ceiling(elapsedMs);
                    if (sleepMs > 1) Thread.Sleep(sleepMs - 1);
                }
            }
            catch (Exception ex)
            {
                Log("Erro no loop de vídeo: " + ex.Message);
            }
            finally
            {
                if (encoder != null) encoder.Dispose();
                if (capture != null) capture.Dispose();
            }
        }

        private void SendUdpVideoFrame(ClientSession s, uint frameId, byte flags, byte[] data)
        {
            int maxChunk = Protocol.UDP_MAX_PAYLOAD;
            int totalFrags = (data.Length + maxChunk - 1) / maxChunk;
            if (totalFrags <= 0) totalFrags = 1;
            if (totalFrags > 600) return;

            byte sendFlags = (byte)(flags | Protocol.FLAG_ENCRYPTED);
            for (int i = 0; i < totalFrags; i++)
            {
                int off = i * maxChunk;
                int len = Math.Min(maxChunk, data.Length - off);
                SendUdpPacket(s.UdpPeer, s.Token, Protocol.MSG_VIDEO, sendFlags, frameId, (ushort)i, (ushort)totalFrags, data, off, len, s.StreamKey);
                if ((i & 15) == 15) Thread.Sleep(0); // gentle pacing for Wi-Fi/NAT router buffers
            }
        }

        private void SendUdpPacket(IPEndPoint peer, uint token, byte msgType, byte flags, uint frameId, ushort fragIdx, ushort fragCnt, byte[] payload, int off, int len, byte[] streamKey)
        {
            try
            {
                byte[] pkt = new byte[Protocol.UDP_HEADER_SIZE + len];
                Protocol.WriteU32(pkt, 0, token);
                pkt[4] = msgType;
                pkt[5] = flags;
                Protocol.WriteU32(pkt, 6, frameId);
                Protocol.WriteU16(pkt, 10, fragIdx);
                Protocol.WriteU16(pkt, 12, fragCnt);
                Protocol.WriteU16(pkt, 14, (ushort)len);
                if (len > 0 && payload != null)
                {
                    Buffer.BlockCopy(payload, off, pkt, Protocol.UDP_HEADER_SIZE, len);
                    if ((flags & Protocol.FLAG_ENCRYPTED) != 0 && streamKey != null)
                    {
                        ulong nonce64 = ((ulong)msgType << 56) | ((ulong)frameId << 16) | fragIdx;
                        Crypto.ChaCha20Xor(streamKey, nonce64, pkt, Protocol.UDP_HEADER_SIZE, len);
                    }
                }
                lock (_udpSendLock) _udpMedia.Send(pkt, pkt.Length, peer);
            }
            catch { }
        }

        private void EmitStats(ServerStats st)
        {
            var cb = OnStatsUpdated;
            if (cb != null) cb(st);
        }

        // === TCP & RFC 6455 WebSocket Framing ===

        private static bool CompleteWebSocketHandshake(NetworkStream ns)
        {
            // Read HTTP headers up to \r\n\r\n
            var sb = new StringBuilder("GET ");
            byte[] b = new byte[1];
            int guard = 0;
            while (guard++ < 4096)
            {
                int r = ns.Read(b, 0, 1);
                if (r <= 0) return false;
                sb.Append((char)b[0]);
                if (sb.Length >= 4 && sb[sb.Length - 4] == '\r' && sb[sb.Length - 3] == '\n' && sb[sb.Length - 2] == '\r' && sb[sb.Length - 1] == '\n')
                    break;
            }
            string headers = sb.ToString();
            string wsKey = null;
            foreach (string line in headers.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                {
                    wsKey = line.Substring("Sec-WebSocket-Key:".Length).Trim();
                    break;
                }
            }
            if (string.IsNullOrEmpty(wsKey))
            {
                // Simple HTTP health check response
                byte[] httpOk = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 11\r\n\r\nZeroDesk OK");
                ns.Write(httpOk, 0, httpOk.Length);
                return false;
            }

            string accept;
            using (var sha1 = SHA1.Create())
            {
                byte[] hash = sha1.ComputeHash(Encoding.ASCII.GetBytes(wsKey + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"));
                accept = Convert.ToBase64String(hash);
            }

            string resp =
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                "Sec-WebSocket-Accept: " + accept + "\r\n\r\n";
            byte[] rb = Encoding.ASCII.GetBytes(resp);
            ns.Write(rb, 0, rb.Length);
            ns.Flush();
            return true;
        }

        internal static void SendStreamMessage(NetworkStream ns, bool isWebSocket, byte msgType, byte flags, uint frameId, byte[] payload)
        {
            byte[] raw = Protocol.BuildStreamFrame(msgType, flags, frameId, payload);
            if (!isWebSocket)
            {
                ns.Write(raw, 0, raw.Length);
            }
            else
            {
                // RFC 6455 Server->Client unmasked Binary frame (opcode 0x82)
                int len = raw.Length;
                byte[] hdr;
                if (len <= 125)
                {
                    hdr = new byte[] { 0x82, (byte)len };
                }
                else if (len <= 65535)
                {
                    hdr = new byte[] { 0x82, 126, (byte)(len >> 8), (byte)len };
                }
                else
                {
                    hdr = new byte[] { 0x82, 127, 0, 0, 0, 0, (byte)(len >> 24), (byte)(len >> 16), (byte)(len >> 8), (byte)len };
                }
                ns.Write(hdr, 0, hdr.Length);
                ns.Write(raw, 0, raw.Length);
            }
        }

        private static byte[] ReadStreamMessage(NetworkStream ns, bool isWebSocket, out byte msgType, out byte flags, out uint frameId)
        {
            msgType = 0; flags = 0; frameId = 0;
            if (!isWebSocket)
            {
                byte[] hdr = ReadExact(ns, 10);
                if (hdr == null) return null;
                msgType = hdr[0];
                flags = hdr[1];
                frameId = Protocol.ReadU32(hdr, 2);
                uint len = Protocol.ReadU32(hdr, 6);
                if (len > 4 * 1024 * 1024) return null;
                return len == 0 ? new byte[0] : ReadExact(ns, (int)len);
            }
            else
            {
                while (true)
                {
                    byte[] h2 = ReadExact(ns, 2);
                    if (h2 == null) return null;
                    int opcode = h2[0] & 0x0F;
                    bool masked = (h2[1] & 0x80) != 0;
                    long plen = h2[1] & 0x7F;
                    if (plen == 126)
                    {
                        byte[] ext = ReadExact(ns, 2);
                        if (ext == null) return null;
                        plen = (ext[0] << 8) | ext[1];
                    }
                    else if (plen == 127)
                    {
                        byte[] ext = ReadExact(ns, 8);
                        if (ext == null) return null;
                        plen = Protocol.ReadI64(ext, 0);
                    }
                    if (plen < 0 || plen > 4 * 1024 * 1024) return null;
                    byte[] maskKey = masked ? ReadExact(ns, 4) : null;
                    byte[] data = plen == 0 ? new byte[0] : ReadExact(ns, (int)plen);
                    if (data == null) return null;
                    if (masked && maskKey != null)
                    {
                        for (int i = 0; i < data.Length; i++) data[i] ^= maskKey[i & 3];
                    }

                    if (opcode == 0x8) return null; // Close
                    if (opcode == 0x9) // WS Ping -> Pong
                    {
                        byte[] pong = new byte[2 + data.Length];
                        pong[0] = 0x8A; pong[1] = (byte)Math.Min(125, data.Length);
                        Buffer.BlockCopy(data, 0, pong, 2, Math.Min(125, data.Length));
                        try { ns.Write(pong, 0, pong.Length); } catch { }
                        continue;
                    }
                    if (opcode == 0xA) continue; // WS Pong
                    if (data.Length < 10) continue;

                    msgType = data[0];
                    flags = data[1];
                    frameId = Protocol.ReadU32(data, 2);
                    uint innerLen = Protocol.ReadU32(data, 6);
                    if (10 + innerLen > data.Length) return null;
                    byte[] inner = new byte[innerLen];
                    Buffer.BlockCopy(data, 10, inner, 0, (int)innerLen);
                    return inner;
                }
            }
        }

        private static byte[] ReadExact(NetworkStream ns, int count)
        {
            byte[] buf = new byte[count];
            int got = 0;
            while (got < count)
            {
                int r = ns.Read(buf, got, count - got);
                if (r <= 0) return null;
                got += r;
            }
            return buf;
        }

        public void Dispose()
        {
            _stop = true;
            try { if (_activeSession != null) _activeSession.Close(); } catch { }
            try { if (Nat != null) Nat.Dispose(); } catch { }
            try { if (_audio != null) _audio.Dispose(); } catch { }
            try { if (_tcpListener != null) _tcpListener.Stop(); } catch { }
            try { if (_udpMedia != null) _udpMedia.Close(); } catch { }
            try { if (_udpDiscovery != null) _udpDiscovery.Close(); } catch { }
            try { timeEndPeriod(1); } catch { }
        }

        private class ClientSession
        {
            public TcpClient Tcp;
            public NetworkStream Stream;
            public bool IsWebSocket;
            public IPEndPoint UdpPeer;
            public uint Token;
            public byte[] StreamKey;
            public string EndpointStr;
            public string TransportName;
            public volatile bool Closed;
            public int LastActivityTick;

            private readonly object _sendLock = new object();
            private readonly HashSet<uint> _seenSeqs = new HashSet<uint>();
            private readonly Queue<uint> _seenOrder = new Queue<uint>();

            public bool MarkSeqProcessed(uint seq)
            {
                lock (_seenSeqs)
                {
                    if (_seenSeqs.Contains(seq)) return false;
                    _seenSeqs.Add(seq);
                    _seenOrder.Enqueue(seq);
                    while (_seenOrder.Count > 256)
                    {
                        _seenSeqs.Remove(_seenOrder.Dequeue());
                    }
                    return true;
                }
            }

            public void TryEnqueueControl(byte msgType, byte flags, uint frameId, byte[] payload)
            {
                if (Closed || Stream == null) return;
                try
                {
                    lock (_sendLock)
                    {
                        if (!Closed) SendStreamMessage(Stream, IsWebSocket, msgType, flags, frameId, payload);
                    }
                }
                catch { Close(); }
            }

            public bool TrySendMedia(byte msgType, byte flags, uint frameId, byte[] payload, bool isKeyframe)
            {
                if (Closed || Stream == null) return false;
                bool lockTaken = false;
                try
                {
                    Monitor.TryEnter(_sendLock, isKeyframe ? 500 : 12, ref lockTaken);
                    if (!lockTaken) return false;
                    if (Closed) return false;
                    SendStreamMessage(Stream, IsWebSocket, msgType, flags, frameId, payload);
                    return true;
                }
                catch
                {
                    Close();
                    return false;
                }
                finally
                {
                    if (lockTaken) Monitor.Exit(_sendLock);
                }
            }

            public void Close()
            {
                Closed = true;
                try { if (Tcp != null) Tcp.Close(); } catch { }
            }
        }
    }
}
