using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace ZeroDeskHost
{
    /// <summary>
    /// Windows Reverse Client / Viewer — controls any Android phone (or another Windows PC)
    /// running ZeroDesk over Wi-Fi Local TCP or Internet P2P UDP (STUN, no VPN).
    /// </summary>
    public class RemoteViewerForm : Form
    {
        private static readonly Color BgDark = Color.FromArgb(11, 14, 23);
        private static readonly Color CardBg = Color.FromArgb(21, 27, 43);
        private static readonly Color Accent = Color.FromArgb(0, 229, 160);
        private static readonly Color TextMain = Color.FromArgb(241, 245, 249);
        private static readonly Color TextSub = Color.FromArgb(148, 163, 184);
        private static readonly Color BorderCol = Color.FromArgb(37, 48, 74);

        // Connection bar
        private TextBox _txtTarget; // HostID (ZD-xxxx-xxxx) OR LAN IP
        private TextBox _txtPin;
        private Button _btnConnect;
        private ComboBox _cmbDiscovered;
        private Label _lblStatus;

        // Video canvas & Android nav bar
        private DoubleBufferedPanel _canvas;
        private Panel _navBar;
        private Button _btnMute;

        // Live session state
        private readonly object _bmpLock = new object();
        private Bitmap _currentFrame;
        private Rectangle _videoDrawRect = Rectangle.Empty;
        private int _remoteW = 720, _remoteH = 1280;

        private volatile bool _stop;
        private volatile bool _connected;
        private Thread _netThread;
        private Thread _discThread;
        private TcpClient _tcp;
        private Stream _tcpStream;
        private volatile bool _isWebSocket;
        private readonly object _sendLock = new object();

        // UDP P2P state
        private UdpClient _udp;
        private IPEndPoint _udpPeer;
        private uint _udpToken;
        private byte[] _streamKey;
        private int _inputSeq = 1;
        private readonly object _clipLock = new object();
        private string _lastSyncedClipboard = "";
        private uint _lastClipboardSeq;

        private H264Decoder _decoder;
        private AudioOutPlayer _audioPlayer;
        private int _fpsCount;
        private long _lastRttMs;
        private string _activeMode = "";
        private readonly List<DiscoveredPeer> _peers = new List<DiscoveredPeer>();

        private class DiscoveredPeer
        {
            public string HostId, Name, Ip, Platform;
            public int TcpPort;
            public override string ToString()
            {
                string ico = Platform == "AND" ? "[Android] " : "[PC] ";
                return ico + Name + " (" + HostId + " • " + Ip + ")";
            }
        }

        private class DoubleBufferedPanel : Panel
        {
            public DoubleBufferedPanel()
            {
                this.DoubleBuffered = true;
                this.SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer, true);
            }
        }

        public RemoteViewerForm(Icon icon)
        {
            this.Icon = icon;
            this.Text = "ZeroDesk Viewer — Controlar Android ou PC";
            this.Size = new Size(560, 820);
            this.MinimumSize = new Size(420, 560);
            this.StartPosition = FormStartPosition.CenterScreen;
            this.BackColor = BgDark;
            this.ForeColor = TextMain;
            this.Font = new Font("Segoe UI", 9.2f);
            this.KeyPreview = true;

            BuildUi();
            StartLanDiscovery();

            var fpsTimer = new System.Windows.Forms.Timer { Interval = 1000 };
            fpsTimer.Tick += (s, e) =>
            {
                int fps = Interlocked.Exchange(ref _fpsCount, 0);
                if (_connected)
                {
                    _lblStatus.Text = string.Format("● {0}  •  {1} FPS  •  {2} ms  •  {3}x{4}",
                        _activeMode, fps, _lastRttMs > 0 ? _lastRttMs.ToString() : "--", _remoteW, _remoteH);
                    _lblStatus.ForeColor = Accent;
                }
            };
            fpsTimer.Start();
        }

        private void BuildUi()
        {
            // Top bar: Connection controls
            var topPanel = new Panel
            {
                Dock = DockStyle.Top,
                Height = 98,
                BackColor = CardBg,
                Padding = new Padding(10)
            };
            this.Controls.Add(topPanel);

            var lblDisc = new Label { Text = "Dispositivos no Wi-Fi:", ForeColor = TextSub, Location = new Point(12, 10), AutoSize = true };
            topPanel.Controls.Add(lblDisc);

            _cmbDiscovered = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = BgDark,
                ForeColor = TextMain,
                FlatStyle = FlatStyle.Flat,
                Location = new Point(145, 7),
                Size = new Size(385, 24),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            _cmbDiscovered.SelectedIndexChanged += (s, e) =>
            {
                var p = _cmbDiscovered.SelectedItem as DiscoveredPeer;
                if (p != null) _txtTarget.Text = p.Ip;
            };
            topPanel.Controls.Add(_cmbDiscovered);

            topPanel.Controls.Add(new Label { Text = "ID ou IP:", ForeColor = TextSub, Location = new Point(12, 41), AutoSize = true });
            _txtTarget = new TextBox
            {
                Text = "",
                BackColor = BgDark,
                ForeColor = TextMain,
                BorderStyle = BorderStyle.FixedSingle,
                Location = new Point(70, 38),
                Size = new Size(195, 24)
            };
            topPanel.Controls.Add(_txtTarget);

            topPanel.Controls.Add(new Label { Text = "PIN:", ForeColor = TextSub, Location = new Point(275, 41), AutoSize = true });
            _txtPin = new TextBox
            {
                Text = "",
                BackColor = BgDark,
                ForeColor = TextMain,
                BorderStyle = BorderStyle.FixedSingle,
                UseSystemPasswordChar = true,
                Location = new Point(310, 38),
                Size = new Size(95, 24)
            };
            topPanel.Controls.Add(_txtPin);

            _btnConnect = MakeBtn("Conectar", new Point(415, 36), new Size(115, 28), Color.FromArgb(0, 180, 128), Color.FromArgb(7, 19, 24));
            _btnConnect.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnConnect.Click += (s, e) =>
            {
                if (_connected || (_netThread != null && _netThread.IsAlive)) DisconnectSession();
                else StartConnection();
            };
            topPanel.Controls.Add(_btnConnect);

            _lblStatus = new Label
            {
                Text = "Selecione um dispositivo acima ou digite o ID (ZD-xxxx-xxxx) + PIN",
                ForeColor = TextSub,
                Font = new Font("Segoe UI", 8.5f),
                Location = new Point(12, 71),
                Size = new Size(520, 20),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            topPanel.Controls.Add(_lblStatus);

            // Bottom Android Navigation Bar
            _navBar = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = 44,
                BackColor = CardBg
            };
            this.Controls.Add(_navBar);

            var navFlow = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.LeftToRight,
                Padding = new Padding(8, 6, 8, 6),
                WrapContents = false
            };
            _navBar.Controls.Add(navFlow);

            Action<string, byte> addNav = (lbl, act) =>
            {
                var b = MakeBtn(lbl, Point.Empty, new Size(94, 30), Color.FromArgb(30, 41, 59), TextMain);
                b.Margin = new Padding(0, 0, 6, 0);
                b.Click += (s, e) => SendInput(new byte[] { Protocol.INPUT_ANDROID_NAV, act }, true);
                navFlow.Controls.Add(b);
            };
            addNav("◀ Voltar", 0);
            addNav("● Início", 1);
            addNav("▢ Recentes", 2);
            addNav("🔔 Notif.", 3);

            _btnMute = MakeBtn("🔊 Som", Point.Empty, new Size(82, 30), Color.FromArgb(30, 41, 59), TextMain);
            _btnMute.Click += (s, e) =>
            {
                if (_audioPlayer != null)
                {
                    _audioPlayer.Muted = !_audioPlayer.Muted;
                    _btnMute.Text = _audioPlayer.Muted ? "🔇 Mudo" : "🔊 Som";
                }
            };
            navFlow.Controls.Add(_btnMute);

            // Center Video Canvas
            _canvas = new DoubleBufferedPanel
            {
                Dock = DockStyle.Fill,
                BackColor = Color.Black,
                Cursor = Cursors.Hand
            };
            _canvas.Paint += OnCanvasPaint;
            _canvas.MouseDown += OnCanvasMouseDown;
            _canvas.MouseMove += OnCanvasMouseMove;
            _canvas.MouseUp += OnCanvasMouseUp;
            _canvas.MouseWheel += OnCanvasMouseWheel;
            this.Controls.Add(_canvas);
            _canvas.BringToFront();
        }

        private void OnCanvasPaint(object sender, PaintEventArgs e)
        {
            lock (_bmpLock)
            {
                if (_currentFrame == null)
                {
                    using (var br = new SolidBrush(TextSub))
                    {
                        var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                        e.Graphics.DrawString("ZeroDesk Viewer\n\nNo Android, toque em 'Compartilhar Tela' para aparecer aqui\nou digite o ID + PIN acima.",
                            new Font("Segoe UI", 10.5f), br, _canvas.ClientRectangle, sf);
                    }
                    _videoDrawRect = Rectangle.Empty;
                    return;
                }

                int cw = _canvas.ClientSize.Width;
                int ch = _canvas.ClientSize.Height;
                int bw = _currentFrame.Width;
                int bh = _currentFrame.Height;
                if (cw <= 0 || ch <= 0 || bw <= 0 || bh <= 0) return;

                double scale = Math.Min((double)cw / bw, (double)ch / bh);
                int dw = (int)(bw * scale);
                int dh = (int)(bh * scale);
                int dx = (cw - dw) / 2;
                int dy = (ch - dh) / 2;
                _videoDrawRect = new Rectangle(dx, dy, dw, dh);

                e.Graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                e.Graphics.DrawImage(_currentFrame, _videoDrawRect);
            }
        }

        private bool _mouseDownOnCanvas;

        private bool MapCanvasToNorm(int x, int y, out ushort nx, out ushort ny)
        {
            nx = 0; ny = 0;
            if (_videoDrawRect.Width <= 0 || _videoDrawRect.Height <= 0) return false;
            double rx = (double)(x - _videoDrawRect.X) / _videoDrawRect.Width;
            double ry = (double)(y - _videoDrawRect.Y) / _videoDrawRect.Height;
            if (rx < 0) rx = 0; else if (rx > 1) rx = 1;
            if (ry < 0) ry = 0; else if (ry > 1) ry = 1;
            nx = (ushort)(rx * 65535.0);
            ny = (ushort)(ry * 65535.0);
            return true;
        }

        private void OnCanvasMouseDown(object sender, MouseEventArgs e)
        {
            if (!_connected) return;
            _canvas.Focus();
            ushort nx, ny;
            if (!MapCanvasToNorm(e.X, e.Y, out nx, out ny)) return;

            byte btn = e.Button == MouseButtons.Right ? (byte)1 : (e.Button == MouseButtons.Middle ? (byte)2 : (byte)0);
            if (btn == 0) _mouseDownOnCanvas = true;

            byte[] move = new byte[5];
            move[0] = Protocol.INPUT_MOUSE_MOVE_ABS;
            Protocol.WriteU16(move, 1, nx);
            Protocol.WriteU16(move, 3, ny);
            SendInput(move, false);
            SendInput(new byte[] { Protocol.INPUT_MOUSE_BTN, btn, 1 }, true);
        }

        private void OnCanvasMouseMove(object sender, MouseEventArgs e)
        {
            if (!_connected || !_mouseDownOnCanvas) return;
            ushort nx, ny;
            if (!MapCanvasToNorm(e.X, e.Y, out nx, out ny)) return;
            byte[] move = new byte[5];
            move[0] = Protocol.INPUT_MOUSE_MOVE_ABS;
            Protocol.WriteU16(move, 1, nx);
            Protocol.WriteU16(move, 3, ny);
            SendInput(move, false);
        }

        private void OnCanvasMouseUp(object sender, MouseEventArgs e)
        {
            if (!_connected) return;
            byte btn = e.Button == MouseButtons.Right ? (byte)1 : (e.Button == MouseButtons.Middle ? (byte)2 : (byte)0);
            if (btn == 0) _mouseDownOnCanvas = false;

            ushort nx, ny;
            if (MapCanvasToNorm(e.X, e.Y, out nx, out ny))
            {
                byte[] move = new byte[5];
                move[0] = Protocol.INPUT_MOUSE_MOVE_ABS;
                Protocol.WriteU16(move, 1, nx);
                Protocol.WriteU16(move, 3, ny);
                SendInput(move, false);
            }
            SendInput(new byte[] { Protocol.INPUT_MOUSE_BTN, btn, 0 }, true);
        }

        private void OnCanvasMouseWheel(object sender, MouseEventArgs e)
        {
            if (!_connected) return;
            byte[] w = new byte[5];
            w[0] = Protocol.INPUT_MOUSE_WHEEL;
            Protocol.WriteI16(w, 1, (short)e.Delta);
            Protocol.WriteI16(w, 3, 0);
            SendInput(w, false);
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            if (_connected && !_txtTarget.Focused && !_txtPin.Focused)
            {
                if (e.KeyChar == '\b')
                {
                    SendVkTap(0x08);
                    e.Handled = true;
                }
                else if (e.KeyChar == '\r')
                {
                    SendVkTap(0x0D);
                    e.Handled = true;
                }
                else if (!char.IsControl(e.KeyChar))
                {
                    byte[] utf16 = Encoding.Unicode.GetBytes(e.KeyChar.ToString());
                    byte[] pay = new byte[3 + utf16.Length];
                    pay[0] = Protocol.INPUT_KEY_UNICODE;
                    Protocol.WriteU16(pay, 1, (ushort)utf16.Length);
                    Buffer.BlockCopy(utf16, 0, pay, 3, utf16.Length);
                    SendInput(pay, true);
                    e.Handled = true;
                }
            }
            base.OnKeyPress(e);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (_connected && !_txtTarget.Focused && !_txtPin.Focused)
            {
                if (e.KeyCode == Keys.Escape)
                {
                    SendInput(new byte[] { Protocol.INPUT_ANDROID_NAV, 0 }, true); // Back
                    e.Handled = true;
                }
            }
            base.OnKeyDown(e);
        }

        private void SendVkTap(ushort vk)
        {
            byte[] down = new byte[5]; down[0] = Protocol.INPUT_KEY_VK; Protocol.WriteU16(down, 1, vk); down[3] = 1;
            byte[] up = new byte[5]; up[0] = Protocol.INPUT_KEY_VK; Protocol.WriteU16(up, 1, vk); up[3] = 0;
            SendInput(down, true);
            SendInput(up, true);
        }

        // === LAN Discovery ===

        private void StartLanDiscovery()
        {
            _discThread = new Thread(() =>
            {
                byte[] probe = Encoding.UTF8.GetBytes("ZD_DISCOVER");
                while (!_stop)
                {
                    try
                    {
                        using (var udp = new UdpClient())
                        {
                            udp.EnableBroadcast = true;
                            udp.Client.ReceiveTimeout = 600;
                            udp.Send(probe, probe.Length, new IPEndPoint(IPAddress.Broadcast, 59002));
                            var sw = Stopwatch.StartNew();
                            var found = new List<DiscoveredPeer>();
                            while (sw.ElapsedMilliseconds < 800 && !_stop)
                            {
                                try
                                {
                                    var ep = new IPEndPoint(IPAddress.Any, 0);
                                    byte[] data = udp.Receive(ref ep);
                                    string txt = Encoding.UTF8.GetString(data);
                                    if (txt.StartsWith("ZD_HOST|"))
                                    {
                                        string[] p = txt.Split('|');
                                        if (p.Length >= 7)
                                        {
                                            string ip = ep.Address.ToString();
                                            // Skip our own machine's LAN IP so user sees Androids / other PCs cleanly
                                            var myIps = NatTraversal.GetLocalLanIps();
                                            if (myIps.Contains(ip)) continue;
                                            found.Add(new DiscoveredPeer
                                            {
                                                HostId = p[1],
                                                Name = p[2],
                                                Ip = ip,
                                                TcpPort = int.Parse(p[3]),
                                                Platform = p.Length >= 8 ? p[7] : "WIN"
                                            });
                                        }
                                    }
                                }
                                catch { break; }
                            }
                            if (found.Count > 0)
                            {
                                BeginInvokeSafe(() =>
                                {
                                    string prevSel = _cmbDiscovered.SelectedItem != null ? _cmbDiscovered.SelectedItem.ToString() : null;
                                    _peers.Clear();
                                    _peers.AddRange(found);
                                    _cmbDiscovered.Items.Clear();
                                    foreach (var item in _peers) _cmbDiscovered.Items.Add(item);
                                    if (_cmbDiscovered.Items.Count > 0 && string.IsNullOrEmpty(_txtTarget.Text))
                                    {
                                        _cmbDiscovered.SelectedIndex = 0;
                                    }
                                    else if (prevSel != null)
                                    {
                                        for (int i = 0; i < _cmbDiscovered.Items.Count; i++)
                                            if (_cmbDiscovered.Items[i].ToString() == prevSel) { _cmbDiscovered.SelectedIndex = i; break; }
                                    }
                                });
                            }
                        }
                    }
                    catch { }
                    for (int i = 0; i < 3 && !_stop; i++) Thread.Sleep(1000);
                }
            }) { IsBackground = true, Name = "ZeroDesk-ViewerDisc" };
            _discThread.Start();
        }

        // === Connection Engine (LAN Direct TCP + Internet P2P UDP STUN without VPN!) ===

        private void StartConnection()
        {
            string target = _txtTarget.Text.Trim();
            string pin = _txtPin.Text.Trim();
            if (string.IsNullOrEmpty(target) || pin.Length < 4)
            {
                SetStatus("Informe o ID (ou IP) e o PIN do dispositivo.", Color.Orange);
                return;
            }

            _btnConnect.Text = "Desconectar";
            _btnConnect.BackColor = Color.FromArgb(185, 28, 28);
            _btnConnect.ForeColor = TextMain;

            _decoder = new H264Decoder(720, 1280);
            _audioPlayer = new AudioOutPlayer();

            _netThread = new Thread(() => RunClient(target, pin)) { IsBackground = true, Name = "ZeroDesk-ViewerNet" };
            _netThread.Start();
        }

        private void RunClient(string target, string pin)
        {
            try
            {
                IPAddress ipCheck;
                if (IPAddress.TryParse(target, out ipCheck))
                {
                    SetStatus("Conectando via Wi-Fi Local (" + target + ")...", Accent);
                    if (ConnectRawTcp(target, 59000, pin, "⚡ Wi-Fi Local")) return;
                    SetStatus("Não foi possível conectar a " + target + ". Verifique se o compartilhamento está ativo.", Color.OrangeRed);
                    return;
                }

                // Connect by HostID (ZD-xxxx-xxxx) via Encrypted Signaling + LAN / P2P UDP STUN!
                string hostId = Crypto.NormalizeHostId(target);
                SetStatus("Localizando " + hostId + " (Wi-Fi / Internet sem VPN)...", Accent);

                using (var udp = new UdpClient(0))
                {
                    IPEndPoint myStun = QueryStun(udp);
                    string cIp = myStun != null ? myStun.Address.ToString() : "";
                    int cPort = myStun != null ? myStun.Port : 0;

                    string offerLine = RequestHostOffer(hostId, pin, cIp, cPort);
                    if (string.IsNullOrEmpty(offerLine))
                    {
                        SetStatus("Dispositivo offline ou PIN incorreto.", Color.OrangeRed);
                        return;
                    }

                    // OFFER|<reqId>|<name>|<lanCsv>|<tcpPort>|<pubIp>|<pubPort>|<tunnelUrl>|<upnpOk>
                    string[] parts = offerLine.Split('|');
                    if (parts.Length < 9) { SetStatus("Resposta inválida.", Color.OrangeRed); return; }

                    int tcpPort = 59000; int.TryParse(parts[4], out tcpPort);
                    string[] lanIps = parts[3].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                    foreach (string lip in lanIps)
                    {
                        SetStatus("Testando Wi-Fi Local (" + lip + ")...", Accent);
                        if (ConnectRawTcp(lip, tcpPort, pin, "⚡ Wi-Fi Local")) return;
                    }

                    int pubPort = 0; int.TryParse(parts[6], out pubPort);
                    if (!string.IsNullOrEmpty(parts[5]) && pubPort > 0)
                    {
                        SetStatus("Conectando P2P Direto (UDP sem VPN)...", Accent);
                        if (ConnectP2pUdp(udp, parts[5], pubPort, pin)) return;
                    }

                    // Tier 2b: UPnP direct TCP
                    if (parts[8] == "1" && !string.IsNullOrEmpty(parts[5]))
                    {
                        SetStatus("Conectando P2P Direto (UPnP TCP)...", Accent);
                        if (ConnectRawTcp(parts[5], tcpPort, pin, "🌐 P2P Direto")) return;
                    }

                    // Tier 3: Cloudflare Quick Tunnel (WSS WebSocket — pierces 100% of 4G/CGNAT!)
                    string tunnelUrl = parts[7];
                    if (!string.IsNullOrEmpty(tunnelUrl))
                    {
                        SetStatus("Conectando via Túnel 4G/CGNAT (sem VPN)...", Accent);
                        if (ConnectWebSocket(tunnelUrl, pin)) return;
                        if (!_stop)
                        {
                            SetStatus("Aguardando Túnel 4G/CGNAT propagar...", Accent);
                            Thread.Sleep(2200);
                            if (!_stop && ConnectWebSocket(tunnelUrl, pin)) return;
                        }
                    }

                    SetStatus("Não foi possível alcançar o dispositivo (CGNAT restrito). Aguarde o Túnel 4G/CGNAT ficar ativo.", Color.OrangeRed);
                }
            }
            catch (Exception ex)
            {
                SetStatus("Erro: " + ex.Message, Color.OrangeRed);
            }
            finally
            {
                DisconnectSession();
            }
        }

        private bool ConnectRawTcp(string ip, int port, string pin, string modeLabel)
        {
            TcpClient tc = null;
            try
            {
                tc = new TcpClient { NoDelay = true, ReceiveBufferSize = 256 * 1024, SendBufferSize = 65536 };
                var ar = tc.BeginConnect(ip, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(1400)) { tc.Close(); return false; }
                tc.EndConnect(ar);

                var ns = tc.GetStream();
                ns.ReadTimeout = 6000;
                ns.Write(Protocol.MagicTcp, 0, 4);

                byte[] chalHdr = ReadExact(ns, 10);
                if (chalHdr == null || chalHdr[0] != Protocol.MSG_AUTH_CHALLENGE) { tc.Close(); return false; }
                byte[] chalPay = ReadExact(ns, (int)Protocol.ReadU32(chalHdr, 6));
                if (chalPay == null || chalPay.Length < 16) { tc.Close(); return false; }

                byte[] sNonce = new byte[16]; Buffer.BlockCopy(chalPay, 0, sNonce, 0, 16);
                byte[] cNonce = Crypto.RandomBytes(16);
                byte[] hmac = Crypto.ComputeAuthHmac(pin, sNonce, cNonce);
                byte[] resp = new byte[48];
                Buffer.BlockCopy(cNonce, 0, resp, 0, 16);
                Buffer.BlockCopy(hmac, 0, resp, 16, 32);
                byte[] authFrame = Protocol.BuildStreamFrame(Protocol.MSG_AUTH_RESPONSE, 0, 0, resp);
                ns.Write(authFrame, 0, authFrame.Length);

                byte[] okHdr = ReadExact(ns, 10);
                if (okHdr == null) { tc.Close(); return false; }
                if (okHdr[0] == Protocol.MSG_AUTH_FAIL)
                {
                    SetStatus("PIN incorreto!", Color.OrangeRed);
                    tc.Close();
                    return true; // stop trying other endpoints
                }
                if (okHdr[0] != Protocol.MSG_AUTH_OK) { tc.Close(); return false; }
                byte[] okPay = ReadExact(ns, (int)Protocol.ReadU32(okHdr, 6));
                if (okPay != null && okPay.Length >= 12)
                {
                    _remoteW = Protocol.ReadU16(okPay, 4);
                    _remoteH = Protocol.ReadU16(okPay, 6);
                }

                _tcp = tc;
                _tcpStream = ns;
                _isWebSocket = false;
                _activeMode = modeLabel;
                _connected = true;
                ns.ReadTimeout = 15000;

                StartPingLoop();
                SendControl(Protocol.MSG_REQ_IDR, new byte[0]);

                while (!_stop && _connected)
                {
                    byte[] h = ReadExact(ns, 10);
                    if (h == null) break;
                    byte mt = h[0], fl = h[1];
                    int len = (int)Protocol.ReadU32(h, 6);
                    if (len < 0 || len > 4 * 1024 * 1024) break;
                    byte[] pay = len > 0 ? ReadExact(ns, len) : new byte[0];
                    if (pay == null) break;
                    HandleIncoming(mt, fl, pay);
                }
                return true;
            }
            catch
            {
                try { if (tc != null) tc.Close(); } catch { }
                return _connected;
            }
        }

        private bool ConnectWebSocket(string wsUrl, string pin)
        {
            TcpClient tc = null;
            Stream st = null;
            try
            {
                var uri = new Uri(wsUrl);
                bool useTls = uri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase);
                int port = uri.IsDefaultPort ? (useTls ? 443 : 80) : uri.Port;
                string path = string.IsNullOrEmpty(uri.PathAndQuery) ? "/ws" : uri.PathAndQuery;

                tc = new TcpClient { NoDelay = true, ReceiveBufferSize = 256 * 1024, SendBufferSize = 65536 };
                var ar = tc.BeginConnect(uri.Host, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(6000)) { tc.Close(); return false; }
                tc.EndConnect(ar);

                Stream baseStream = tc.GetStream();
                if (useTls)
                {
                    var ssl = new SslStream(baseStream, false);
                    ssl.AuthenticateAsClient(uri.Host, null, SslProtocols.Tls12, false);
                    st = ssl;
                }
                else
                {
                    st = baseStream;
                }
                st.ReadTimeout = 8000;
                st.WriteTimeout = 8000;

                string wsKey = Convert.ToBase64String(Crypto.RandomBytes(16));
                string req =
                    "GET " + path + " HTTP/1.1\r\n" +
                    "Host: " + uri.Host + "\r\n" +
                    "Upgrade: websocket\r\n" +
                    "Connection: Upgrade\r\n" +
                    "Sec-WebSocket-Key: " + wsKey + "\r\n" +
                    "Sec-WebSocket-Version: 13\r\n" +
                    "User-Agent: ZeroDeskViewer\r\n\r\n";
                byte[] reqBytes = Encoding.ASCII.GetBytes(req);
                st.Write(reqBytes, 0, reqBytes.Length);
                st.Flush();

                var sb = new StringBuilder();
                byte[] one = new byte[1];
                int guard = 0;
                while (guard++ < 4096)
                {
                    int r = st.Read(one, 0, 1);
                    if (r <= 0) { tc.Close(); return false; }
                    sb.Append((char)one[0]);
                    if (sb.Length >= 4 && sb[sb.Length - 4] == '\r' && sb[sb.Length - 3] == '\n' && sb[sb.Length - 2] == '\r' && sb[sb.Length - 1] == '\n')
                        break;
                }
                string respHdr = sb.ToString();
                if (!respHdr.StartsWith("HTTP/1.1 101", StringComparison.OrdinalIgnoreCase))
                {
                    tc.Close();
                    return false;
                }

                byte mt, fl;
                byte[] chalPay = ReadWsMessage(st, out mt, out fl);
                if (chalPay == null || mt != Protocol.MSG_AUTH_CHALLENGE || chalPay.Length < 16) { tc.Close(); return false; }

                byte[] sNonce = new byte[16]; Buffer.BlockCopy(chalPay, 0, sNonce, 0, 16);
                byte[] cNonce = Crypto.RandomBytes(16);
                byte[] hmac = Crypto.ComputeAuthHmac(pin, sNonce, cNonce);
                byte[] resp = new byte[48];
                Buffer.BlockCopy(cNonce, 0, resp, 0, 16);
                Buffer.BlockCopy(hmac, 0, resp, 16, 32);
                WriteWsFrame(st, Protocol.BuildStreamFrame(Protocol.MSG_AUTH_RESPONSE, 0, 0, resp));

                byte[] okPay = ReadWsMessage(st, out mt, out fl);
                if (okPay == null) { tc.Close(); return false; }
                if (mt == Protocol.MSG_AUTH_FAIL)
                {
                    SetStatus("PIN incorreto!", Color.OrangeRed);
                    tc.Close();
                    return true;
                }
                if (mt != Protocol.MSG_AUTH_OK) { tc.Close(); return false; }
                if (okPay.Length >= 12)
                {
                    _remoteW = Protocol.ReadU16(okPay, 4);
                    _remoteH = Protocol.ReadU16(okPay, 6);
                }

                _tcp = tc;
                _tcpStream = st;
                _isWebSocket = true;
                _activeMode = "☁️ Túnel 4G/CGNAT";
                _connected = true;
                st.ReadTimeout = 20000;

                StartPingLoop();
                SendControl(Protocol.MSG_REQ_IDR, new byte[0]);

                while (!_stop && _connected)
                {
                    byte[] pay = ReadWsMessage(st, out mt, out fl);
                    if (pay == null) break;
                    HandleIncoming(mt, fl, pay);
                }
                return true;
            }
            catch
            {
                try { if (tc != null) tc.Close(); } catch { }
                return _connected;
            }
        }

        private void WriteWsFrame(Stream s, byte[] payload)
        {
            byte[] mask = Crypto.RandomBytes(4);
            int len = payload.Length;
            byte[] hdr;
            if (len <= 125)
            {
                hdr = new byte[] { 0x82, (byte)(0x80 | len), mask[0], mask[1], mask[2], mask[3] };
            }
            else if (len <= 65535)
            {
                hdr = new byte[] { 0x82, (byte)(0x80 | 126), (byte)(len >> 8), (byte)len, mask[0], mask[1], mask[2], mask[3] };
            }
            else
            {
                hdr = new byte[] { 0x82, (byte)(0x80 | 127), 0, 0, 0, 0, (byte)(len >> 24), (byte)(len >> 16), (byte)(len >> 8), (byte)len, mask[0], mask[1], mask[2], mask[3] };
            }
            byte[] masked = new byte[len];
            for (int i = 0; i < len; i++) masked[i] = (byte)(payload[i] ^ mask[i & 3]);
            s.Write(hdr, 0, hdr.Length);
            if (len > 0) s.Write(masked, 0, len);
            s.Flush();
        }

        private byte[] ReadWsMessage(Stream s, out byte msgType, out byte flags)
        {
            msgType = 0; flags = 0;
            MemoryStream fragMs = null;
            while (true)
            {
                byte[] h2 = ReadExact(s, 2);
                if (h2 == null) return null;
                bool fin = (h2[0] & 0x80) != 0;
                int opcode = h2[0] & 0x0F;
                bool masked = (h2[1] & 0x80) != 0;
                long plen = h2[1] & 0x7F;
                if (plen == 126)
                {
                    byte[] ext = ReadExact(s, 2);
                    if (ext == null) return null;
                    plen = (ext[0] << 8) | ext[1];
                }
                else if (plen == 127)
                {
                    byte[] ext = ReadExact(s, 8);
                    if (ext == null) return null;
                    plen = Protocol.ReadI64(ext, 0);
                }
                if (plen < 0 || plen > 4 * 1024 * 1024) return null;
                byte[] maskKey = masked ? ReadExact(s, 4) : null;
                byte[] data = plen == 0 ? new byte[0] : ReadExact(s, (int)plen);
                if (data == null) return null;
                if (masked && maskKey != null)
                {
                    for (int i = 0; i < data.Length; i++) data[i] ^= maskKey[i & 3];
                }

                if (opcode == 0x8) return null; // Close
                if (opcode == 0x9) // Ping -> masked Pong
                {
                    int pLen = Math.Min(125, data.Length);
                    byte[] mask = Crypto.RandomBytes(4);
                    byte[] pong = new byte[6 + pLen];
                    pong[0] = 0x8A; pong[1] = (byte)(0x80 | pLen);
                    Buffer.BlockCopy(mask, 0, pong, 2, 4);
                    for (int i = 0; i < pLen; i++) pong[6 + i] = (byte)(data[i] ^ mask[i & 3]);
                    try { lock (_sendLock) { s.Write(pong, 0, pong.Length); s.Flush(); } } catch { }
                    continue;
                }
                if (opcode == 0xA) continue; // Pong

                byte[] full;
                if (!fin)
                {
                    if (fragMs == null) fragMs = new MemoryStream();
                    if (data.Length > 0) fragMs.Write(data, 0, data.Length);
                    continue;
                }
                else if (fragMs != null)
                {
                    if (data.Length > 0) fragMs.Write(data, 0, data.Length);
                    full = fragMs.ToArray();
                    fragMs.Dispose();
                    fragMs = null;
                }
                else
                {
                    full = data;
                }

                if (full.Length < 10) continue;
                msgType = full[0];
                flags = full[1];
                uint innerLen = Protocol.ReadU32(full, 6);
                if (10 + innerLen > full.Length) return null;
                byte[] inner = new byte[innerLen];
                if (innerLen > 0) Buffer.BlockCopy(full, 10, inner, 0, (int)innerLen);
                return inner;
            }
        }

        private bool ConnectP2pUdp(UdpClient udp, string pubIp, int pubPort, string pin)
        {
            try
            {
                var peer = new IPEndPoint(IPAddress.Parse(pubIp), pubPort);
                udp.Client.ReceiveTimeout = 160;

                byte[] punch = BuildUdpPkt(0, Protocol.MSG_UDP_PUNCH, 0, 0, 0, 1, Protocol.MagicTcp, null);
                byte[] sNonce = null;
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 2800 && !_stop && sNonce == null)
                {
                    udp.Send(punch, punch.Length, peer);
                    try
                    {
                        var ep = new IPEndPoint(IPAddress.Any, 0);
                        byte[] d = udp.Receive(ref ep);
                        if (d.Length >= Protocol.UDP_HEADER_SIZE && d[4] == Protocol.MSG_AUTH_CHALLENGE)
                        {
                            int pl = Protocol.ReadU16(d, 14);
                            if (pl >= 16) { sNonce = new byte[16]; Buffer.BlockCopy(d, Protocol.UDP_HEADER_SIZE, sNonce, 0, 16); }
                        }
                    }
                    catch { }
                }
                if (sNonce == null) return false;

                byte[] cNonce = Crypto.RandomBytes(16);
                byte[] hmac = Crypto.ComputeAuthHmac(pin, sNonce, cNonce);
                byte[] resp = new byte[48];
                Buffer.BlockCopy(cNonce, 0, resp, 0, 16);
                Buffer.BlockCopy(hmac, 0, resp, 16, 32);
                byte[] authPkt = BuildUdpPkt(0, Protocol.MSG_AUTH_RESPONSE, 0, 0, 0, 1, resp, null);

                byte[] okPay = null;
                sw.Restart();
                while (sw.ElapsedMilliseconds < 2200 && !_stop && okPay == null)
                {
                    udp.Send(authPkt, authPkt.Length, peer);
                    try
                    {
                        var ep = new IPEndPoint(IPAddress.Any, 0);
                        byte[] d = udp.Receive(ref ep);
                        if (d.Length >= Protocol.UDP_HEADER_SIZE)
                        {
                            if (d[4] == Protocol.MSG_AUTH_FAIL) { SetStatus("PIN incorreto!", Color.OrangeRed); return true; }
                            if (d[4] == Protocol.MSG_AUTH_OK)
                            {
                                int pl = Protocol.ReadU16(d, 14);
                                if (pl >= 14) { okPay = new byte[pl]; Buffer.BlockCopy(d, Protocol.UDP_HEADER_SIZE, okPay, 0, pl); }
                            }
                        }
                    }
                    catch { }
                }
                if (okPay == null) return false;

                _udp = udp;
                _udpPeer = peer;
                _udpToken = Protocol.ReadU32(okPay, 0);
                _remoteW = Protocol.ReadU16(okPay, 4);
                _remoteH = Protocol.ReadU16(okPay, 6);
                _streamKey = Crypto.DeriveStreamKey(pin, sNonce, cNonce);
                _activeMode = "🌐 P2P Direto (UDP)";
                _connected = true;

                StartPingLoop();
                udp.Client.ReceiveTimeout = 5000;

                long curFid = -1; byte curFl = 0; int curCnt = 0, curRecv = 0, curBytes = 0; byte[][] frags = null;
                int lastTick = Environment.TickCount;

                while (!_stop && _connected)
                {
                    try
                    {
                        var ep = new IPEndPoint(IPAddress.Any, 0);
                        byte[] d = udp.Receive(ref ep);
                        lastTick = Environment.TickCount;
                        if (d.Length < Protocol.UDP_HEADER_SIZE) continue;
                        if (Protocol.ReadU32(d, 0) != _udpToken) continue;

                        byte mt = d[4], fl = d[5];
                        uint fid = Protocol.ReadU32(d, 6);
                        ushort fidx = Protocol.ReadU16(d, 10);
                        ushort fcnt = Protocol.ReadU16(d, 12);
                        ushort plen = Protocol.ReadU16(d, 14);
                        if (Protocol.UDP_HEADER_SIZE + plen > d.Length) continue;

                        byte[] pay = new byte[plen];
                        Buffer.BlockCopy(d, Protocol.UDP_HEADER_SIZE, pay, 0, plen);
                        if ((fl & Protocol.FLAG_ENCRYPTED) != 0 && _streamKey != null)
                        {
                            ulong nonce64 = ((ulong)mt << 56) | ((ulong)fid << 16) | fidx;
                            Crypto.ChaCha20Xor(_streamKey, nonce64, pay, 0, pay.Length);
                        }

                        if (mt != Protocol.MSG_VIDEO) { HandleIncoming(mt, fl, pay); continue; }
                        if (fcnt == 0 || fidx >= fcnt || fid < curFid) continue;
                        if (fid > curFid)
                        {
                            if (curFid >= 0 && curRecv < curCnt) SendControl(Protocol.MSG_REQ_IDR, new byte[0]);
                            curFid = fid; curFl = fl; curCnt = fcnt; curRecv = 0; curBytes = 0;
                            frags = new byte[fcnt][];
                        }
                        if (frags != null && frags[fidx] == null)
                        {
                            frags[fidx] = pay; curRecv++; curBytes += pay.Length;
                        }
                        if (frags != null && curRecv == curCnt)
                        {
                            byte[] full = new byte[curBytes];
                            int pos = 0;
                            foreach (var part in frags) { Buffer.BlockCopy(part, 0, full, pos, part.Length); pos += part.Length; }
                            HandleIncoming(Protocol.MSG_VIDEO, curFl, full);
                            frags = null;
                        }
                    }
                    catch (SocketException)
                    {
                        if (unchecked(Environment.TickCount - lastTick) > 15000) break;
                    }
                }
                return true;
            }
            catch { return _connected; }
        }

        private void HandleIncoming(byte mt, byte flags, byte[] payload)
        {
            if (mt == Protocol.MSG_VIDEO)
            {
                bool isKey = (flags & Protocol.FLAG_KEYFRAME) != 0;
                var dec = _decoder;
                if (dec == null) return;
                Bitmap bmp = dec.DecodeFrame(payload, isKey);
                if (bmp != null)
                {
                    _remoteW = bmp.Width;
                    _remoteH = bmp.Height;
                    lock (_bmpLock)
                    {
                        if (_currentFrame != null) _currentFrame.Dispose();
                        _currentFrame = bmp;
                    }
                    Interlocked.Increment(ref _fpsCount);
                    BeginInvokeSafe(() => _canvas.Invalidate());
                }
            }
            else if (mt == Protocol.MSG_AUDIO)
            {
                var ap = _audioPlayer;
                if (ap != null) ap.PlayAdpcmPacket(payload);
            }
            else if (mt == Protocol.MSG_PONG && payload.Length >= 8)
            {
                long t0 = Protocol.ReadI64(payload, 0);
                _lastRttMs = Math.Max(1, (long)((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency));
            }
            else if (mt == Protocol.MSG_CTRL && payload.Length >= 2 && payload[0] == Protocol.CTRL_CLIPBOARD)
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

        private void StartPingLoop()
        {
            _lastClipboardSeq = ClipboardHelper.GetSequenceNumber();
            ThreadPool.QueueUserWorkItem(_ =>
            {
                int tick = 0;
                while (!_stop && _connected)
                {
                    if ((tick % 3) == 0)
                    {
                        byte[] p = new byte[8];
                        Protocol.WriteI64(p, 0, Stopwatch.GetTimestamp());
                        SendControl(Protocol.MSG_PING, p);
                    }
                    try
                    {
                        uint seq = ClipboardHelper.GetSequenceNumber();
                        if (seq != _lastClipboardSeq)
                        {
                            string txt = null;
                            bool send = false;
                            lock (_clipLock)
                            {
                                _lastClipboardSeq = seq;
                                if (ClipboardHelper.TryGetUnicodeText(out txt) && txt != _lastSyncedClipboard)
                                {
                                    _lastSyncedClipboard = txt;
                                    send = true;
                                }
                            }
                            if (send && !string.IsNullOrEmpty(txt))
                            {
                                byte[] pay = ClipboardHelper.BuildClipboardPayload(txt, _tcpStream == null);
                                if (pay != null) SendControl(Protocol.MSG_CTRL, pay);
                            }
                        }
                    }
                    catch { }
                    tick++;
                    Thread.Sleep(330);
                }
            });
        }

        private void SendInput(byte[] payload, bool reliable)
        {
            if (!_connected) return;
            uint seq = reliable ? unchecked((uint)Interlocked.Increment(ref _inputSeq)) : 0;
            SendMessage(Protocol.MSG_INPUT, seq, payload);
        }

        private void SendControl(byte msgType, byte[] payload)
        {
            if (!_connected) return;
            SendMessage(msgType, 0, payload);
        }

        private void SendMessage(byte msgType, uint seq, byte[] payload)
        {
            try
            {
                lock (_sendLock)
                {
                    if (_tcpStream != null)
                    {
                        byte[] f = Protocol.BuildStreamFrame(msgType, 0, seq, payload);
                        if (_isWebSocket) WriteWsFrame(_tcpStream, f);
                        else _tcpStream.Write(f, 0, f.Length);
                    }
                    else if (_udp != null && _udpPeer != null && _udpToken != 0)
                    {
                        byte fl = payload.Length > 0 ? Protocol.FLAG_ENCRYPTED : (byte)0;
                        byte[] pkt = BuildUdpPkt(_udpToken, msgType, fl, seq, 0, 1, payload, fl != 0 ? _streamKey : null);
                        _udp.Send(pkt, pkt.Length, _udpPeer);
                    }
                }
            }
            catch { }
        }

        private static byte[] BuildUdpPkt(uint token, byte mt, byte fl, uint fid, ushort fidx, ushort fcnt, byte[] pay, byte[] key)
        {
            byte[] pkt = new byte[Protocol.UDP_HEADER_SIZE + pay.Length];
            Protocol.WriteU32(pkt, 0, token);
            pkt[4] = mt; pkt[5] = fl;
            Protocol.WriteU32(pkt, 6, fid);
            Protocol.WriteU16(pkt, 10, fidx);
            Protocol.WriteU16(pkt, 12, fcnt);
            Protocol.WriteU16(pkt, 14, (ushort)pay.Length);
            if (pay.Length > 0)
            {
                Buffer.BlockCopy(pay, 0, pkt, Protocol.UDP_HEADER_SIZE, pay.Length);
                if ((fl & Protocol.FLAG_ENCRYPTED) != 0 && key != null)
                {
                    ulong n64 = ((ulong)mt << 56) | ((ulong)fid << 16) | fidx;
                    Crypto.ChaCha20Xor(key, n64, pkt, Protocol.UDP_HEADER_SIZE, pay.Length);
                }
            }
            return pkt;
        }

        private static IPEndPoint QueryStun(UdpClient udp)
        {
            try
            {
                var addrs = Dns.GetHostAddresses("stun.l.google.com");
                IPAddress ip4 = null;
                foreach (var a in addrs) if (a.AddressFamily == AddressFamily.InterNetwork) { ip4 = a; break; }
                if (ip4 == null) return null;

                byte[] req = new byte[20];
                req[0] = 0x00; req[1] = 0x01;
                req[4] = 0x21; req[5] = 0x12; req[6] = 0xA4; req[7] = 0x42;
                byte[] tx = Crypto.RandomBytes(12);
                Buffer.BlockCopy(tx, 0, req, 8, 12);

                udp.Client.ReceiveTimeout = 1800;
                udp.Send(req, req.Length, new IPEndPoint(ip4, 19302));
                var ep = new IPEndPoint(IPAddress.Any, 0);
                byte[] resp = udp.Receive(ref ep);
                if (resp.Length < 20 || resp[0] != 0x01 || resp[1] != 0x01) return null;
                int end = Math.Min(resp.Length, 20 + ((resp[2] << 8) | resp[3]));
                int pos = 20;
                while (pos + 4 <= end)
                {
                    int at = (resp[pos] << 8) | resp[pos + 1];
                    int al = (resp[pos + 2] << 8) | resp[pos + 3];
                    pos += 4;
                    if (pos + al > end) break;
                    if (at == 0x0020 && al >= 8 && resp[pos + 1] == 0x01)
                    {
                        int p = (((resp[pos + 2] << 8) | resp[pos + 3]) ^ 0x2112);
                        byte[] ip = { (byte)(resp[pos + 4] ^ 0x21), (byte)(resp[pos + 5] ^ 0x12), (byte)(resp[pos + 6] ^ 0xA4), (byte)(resp[pos + 7] ^ 0x42) };
                        return new IPEndPoint(new IPAddress(ip), p);
                    }
                    pos += (al + 3) & ~3;
                }
            }
            catch { }
            return null;
        }

        private static string RequestHostOffer(string hostId, string pin, string cIp, int cPort)
        {
            string topic = Crypto.ComputeRendezvousTopic(hostId);
            string reqId = Guid.NewGuid().ToString("N").Substring(0, 8);
            string offerResult = null;
            var done = new ManualResetEventSlim(false);
            HttpWebRequest subReq = null;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    subReq = (HttpWebRequest)WebRequest.Create("https://ntfy.sh/" + topic + "-h2c/json?since=2s");
                    subReq.Timeout = 8000;
                    subReq.ReadWriteTimeout = 8000;
                    using (var resp = (HttpWebResponse)subReq.GetResponse())
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        string line;
                        while ((line = sr.ReadLine()) != null)
                        {
                            var m = Regex.Match(line, "\"message\"\\s*:\\s*\"([^\"]+)\"");
                            if (!m.Success) continue;
                            string plain = Crypto.DecryptSignaling(m.Groups[1].Value, hostId, pin);
                            if (plain != null && plain.StartsWith("OFFER|" + reqId + "|"))
                            {
                                offerResult = plain;
                                done.Set();
                                break;
                            }
                        }
                    }
                }
                catch { }
                finally { done.Set(); }
            });

            Thread.Sleep(250);
            try
            {
                string enc = Crypto.EncryptSignaling("CONNECT|" + reqId + "|" + cIp + "|" + cPort, hostId, pin);
                var req = (HttpWebRequest)WebRequest.Create("https://ntfy.sh/" + topic + "-c2h");
                req.Method = "POST";
                req.Timeout = 5000;
                req.ContentType = "text/plain";
                byte[] b = Encoding.UTF8.GetBytes(enc);
                req.ContentLength = b.Length;
                using (var s = req.GetRequestStream()) s.Write(b, 0, b.Length);
                using (var r = (HttpWebResponse)req.GetResponse()) { }
            }
            catch { }

            done.Wait(7000);
            try { if (subReq != null) subReq.Abort(); } catch { }
            return offerResult;
        }

        private static byte[] ReadExact(Stream ns, int count)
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

        private void DisconnectSession()
        {
            _connected = false;
            try { if (_tcp != null) _tcp.Close(); } catch { }
            _tcp = null; _tcpStream = null; _isWebSocket = false;
            _udp = null; _udpPeer = null; _udpToken = 0;
            try { if (_decoder != null) _decoder.Dispose(); } catch { }
            _decoder = null;
            try { if (_audioPlayer != null) _audioPlayer.Dispose(); } catch { }
            _audioPlayer = null;
            BeginInvokeSafe(() =>
            {
                _btnConnect.Text = "Conectar";
                _btnConnect.BackColor = Color.FromArgb(0, 180, 128);
                _btnConnect.ForeColor = Color.FromArgb(7, 19, 24);
            });
        }

        private void SetStatus(string msg, Color col)
        {
            BeginInvokeSafe(() => { _lblStatus.Text = msg; _lblStatus.ForeColor = col; });
        }

        private void BeginInvokeSafe(Action a)
        {
            try { if (!IsDisposed && IsHandleCreated) BeginInvoke(a); } catch { }
        }

        private static Button MakeBtn(string txt, Point loc, Size sz, Color bg, Color fg)
        {
            var b = new Button
            {
                Text = txt,
                Location = loc,
                Size = sz,
                FlatStyle = FlatStyle.Flat,
                BackColor = bg,
                ForeColor = fg,
                Font = new Font("Segoe UI Semibold", 8.6f),
                Cursor = Cursors.Hand
            };
            b.FlatAppearance.BorderColor = BorderCol;
            b.FlatAppearance.BorderSize = 1;
            return b;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            _stop = true;
            DisconnectSession();
            lock (_bmpLock) { if (_currentFrame != null) { _currentFrame.Dispose(); _currentFrame = null; } }
            base.OnFormClosing(e);
        }
    }
}
