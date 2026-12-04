using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ZeroDeskHost
{
    public class TrayUI : Form
    {
        private readonly HostConfig _cfg;
        private readonly NetworkServer _server;
        private NotifyIcon _trayIcon;
        private bool _reallyExit;

        private Label _lblStatusBadge;
        private Label _lblHostId;
        private TextBox _txtPin;
        private Label _lblNetInfo;
        private Label _lblTelemetry;
        private PictureBox _picQr;
        private Button _btnTunnel;
        private CheckBox _chkAutoStart;
        private CheckBox _chkAudio;
        private ComboBox _cmbQuality;
        private ToolStripMenuItem _menuAutoStart;

        private static readonly Color BgDark = Color.FromArgb(15, 17, 26);
        private static readonly Color CardBg = Color.FromArgb(24, 28, 42);
        private static readonly Color Accent = Color.FromArgb(0, 229, 160);
        private static readonly Color AccentBlue = Color.FromArgb(64, 156, 255);
        private static readonly Color TextMain = Color.FromArgb(240, 244, 252);
        private static readonly Color TextSub = Color.FromArgb(148, 160, 184);
        private static readonly Color BorderCol = Color.FromArgb(42, 49, 72);

        public TrayUI(HostConfig cfg, NetworkServer server, bool startMinimized, string updatedToVersion)
        {
            _cfg = cfg;
            _server = server;

            Icon appIcon = LoadEmbeddedIcon();
            this.Icon = appIcon;
            this.Text = "ZeroDesk v" + BuildInfo.Version + " — Controle Remoto Ultra-Rápido";
            this.Size = new Size(680, 520);
            this.FormBorderStyle = FormBorderStyle.FixedSingle;
            this.MaximizeBox = false;
            this.StartPosition = FormStartPosition.CenterScreen;
            this.BackColor = BgDark;
            this.ForeColor = TextMain;
            this.Font = new Font("Segoe UI", 9.5f);

            BuildLayout();
            BuildTray(appIcon);
            RefreshQrCode();
            RefreshNetworkLabels();

            // Automatically enable Windows boot auto-start (background tray mode) on first run
            if (!_cfg.AutoStartInitialized)
            {
                _cfg.AutoStartInitialized = true;
                _cfg.Save();
                SetAutoStart(true);
                _chkAutoStart.Checked = true;
            }

            // Minimize cleanly to System Tray when user clicks the window minimize button
            this.Resize += (s, e) =>
            {
                if (this.WindowState == FormWindowState.Minimized)
                {
                    this.Hide();
                    this.ShowInTaskbar = false;
                }
            };

            _server.OnStatsUpdated += stats => BeginInvokeSafe(() => UpdateStatsUi(stats));
            _server.OnLog += msg => BeginInvokeSafe(() => RefreshNetworkLabels());

            // Refresh network info periodically until tunnel/STUN finishes
            var t = new System.Windows.Forms.Timer { Interval = 2500 };
            t.Tick += (s, e) => RefreshNetworkLabels();
            t.Start();

            if (startMinimized)
            {
                this.WindowState = FormWindowState.Minimized;
                this.ShowInTaskbar = false;
                this.Load += (s, e) => this.Hide();
            }

            if (!string.IsNullOrEmpty(updatedToVersion))
            {
                string verLabel = updatedToVersion.StartsWith("v", StringComparison.OrdinalIgnoreCase)
                    ? updatedToVersion
                    : "v" + updatedToVersion;
                var popupTimer = new System.Windows.Forms.Timer { Interval = 450 };
                popupTimer.Tick += (s, e) =>
                {
                    popupTimer.Stop();
                    popupTimer.Dispose();
                    ShowToast("ZeroDesk atualizado automaticamente para " + verLabel + "!");
                    ShowUpdatedPopup(verLabel);
                };
                popupTimer.Start();
            }
        }

        private void BeginInvokeSafe(Action a)
        {
            try
            {
                if (!this.IsDisposed && this.IsHandleCreated) this.BeginInvoke(a);
            }
            catch { }
        }

        private void BuildLayout()
        {
            // Header
            var lblTitle = new Label
            {
                Text = "ZeroDesk Host  v" + BuildInfo.Version,
                Font = new Font("Segoe UI Semibold", 17f),
                ForeColor = TextMain,
                Location = new Point(22, 16),
                AutoSize = true
            };
            this.Controls.Add(lblTitle);

            var lblSub = new Label
            {
                Text = ServiceHelper.IsRunningAsSystem()
                    ? "Modo Serviço SYSTEM (UAC & Tela de Bloqueio Ativos)  •  Sem VPN"
                    : "Intel Quick Sync H.264  •  Auto-Update Ativo  •  Sem VPN",
                Font = new Font("Segoe UI", 8.8f),
                ForeColor = ServiceHelper.IsRunningAsSystem() ? Accent : TextSub,
                Location = new Point(24, 48),
                AutoSize = true
            };
            this.Controls.Add(lblSub);

            _lblStatusBadge = new Label
            {
                Text = "● Pronto — Aguardando Android",
                Font = new Font("Segoe UI Semibold", 9f),
                ForeColor = Accent,
                BackColor = Color.FromArgb(18, 48, 42),
                TextAlign = ContentAlignment.MiddleCenter,
                Location = new Point(410, 22),
                Size = new Size(235, 30)
            };
            this.Controls.Add(_lblStatusBadge);

            // Left Card: Credentials & Network
            var leftCard = new Panel
            {
                Location = new Point(22, 78),
                Size = new Size(375, 275),
                BackColor = CardBg
            };
            leftCard.Paint += DrawCardBorder;
            this.Controls.Add(leftCard);

            leftCard.Controls.Add(new Label
            {
                Text = "ID DESTE NOTEBOOK",
                Font = new Font("Segoe UI Semibold", 8f),
                ForeColor = TextSub,
                Location = new Point(16, 14),
                AutoSize = true
            });

            _lblHostId = new Label
            {
                Text = _cfg.HostId,
                Font = new Font("Consolas", 19f, FontStyle.Bold),
                ForeColor = Accent,
                Location = new Point(14, 34),
                AutoSize = true
            };
            leftCard.Controls.Add(_lblHostId);

            var btnCopyId = MakeFlatButton("Copiar ID", new Point(265, 36), new Size(92, 30), Color.FromArgb(36, 44, 66));
            btnCopyId.Click += (s, e) =>
            {
                Clipboard.SetText(_cfg.HostId);
                ShowToast("ID copiado: " + _cfg.HostId);
            };
            leftCard.Controls.Add(btnCopyId);

            leftCard.Controls.Add(new Label
            {
                Text = "PIN DE PROTEÇÃO (6 DÍGITOS)",
                Font = new Font("Segoe UI Semibold", 8f),
                ForeColor = TextSub,
                Location = new Point(16, 82),
                AutoSize = true
            });

            _txtPin = new TextBox
            {
                Text = _cfg.Pin,
                Font = new Font("Consolas", 15f, FontStyle.Bold),
                BackColor = BgDark,
                ForeColor = TextMain,
                BorderStyle = BorderStyle.FixedSingle,
                MaxLength = 12,
                Location = new Point(16, 102),
                Size = new Size(145, 32)
            };
            leftCard.Controls.Add(_txtPin);

            var btnSavePin = MakeFlatButton("Salvar", new Point(170, 103), new Size(84, 30), AccentBlue);
            btnSavePin.Click += (s, e) =>
            {
                string p = _txtPin.Text.Trim();
                if (p.Length < 4)
                {
                    MessageBox.Show("O PIN deve ter pelo menos 4 caracteres.", "ZeroDesk", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                _cfg.Pin = p;
                _cfg.Save();
                RefreshQrCode();
                ShowToast("PIN atualizado e salvo!");
            };
            leftCard.Controls.Add(btnSavePin);

            var btnNewPin = MakeFlatButton("Novo PIN", new Point(262, 103), new Size(95, 30), Color.FromArgb(36, 44, 66));
            btnNewPin.Click += (s, e) =>
            {
                _cfg.Pin = HostConfig.GeneratePin();
                _cfg.Save();
                _txtPin.Text = _cfg.Pin;
                RefreshQrCode();
                ShowToast("Novo PIN gerado!");
            };
            leftCard.Controls.Add(btnNewPin);

            leftCard.Controls.Add(new Label
            {
                Text = "CONECTIVIDADE (WI-FI LOCAL + INTERNET SEM VPN)",
                Font = new Font("Segoe UI Semibold", 8f),
                ForeColor = TextSub,
                Location = new Point(16, 152),
                AutoSize = true
            });

            _lblNetInfo = new Label
            {
                Text = "Detectando rede...",
                Font = new Font("Segoe UI", 8.8f),
                ForeColor = TextMain,
                Location = new Point(16, 174),
                Size = new Size(342, 48)
            };
            leftCard.Controls.Add(_lblNetInfo);

            _btnTunnel = MakeFlatButton("Ativar Túnel 4G/CGNAT (Sem VPN)", new Point(16, 228), new Size(341, 32), Color.FromArgb(30, 58, 95));
            _btnTunnel.Click += (s, e) =>
            {
                if (NatTraversal.FindCloudflaredPath() != null)
                {
                    _server.Nat.StartCloudflaredIfPresent();
                    ShowToast("Túnel Internet reiniciado.");
                }
                else
                {
                    _btnTunnel.Enabled = false;
                    _btnTunnel.Text = "Baixando cloudflared (~35 MB)...";
                    _server.Nat.DownloadAndStartCloudflaredAsync(msg => BeginInvokeSafe(() =>
                    {
                        _btnTunnel.Text = msg;
                        if (NatTraversal.FindCloudflaredPath() != null)
                        {
                            _btnTunnel.Enabled = true;
                            RefreshNetworkLabels();
                        }
                    }));
                }
            };
            leftCard.Controls.Add(_btnTunnel);

            // Right Card: QR Code Pairing
            var rightCard = new Panel
            {
                Location = new Point(410, 78),
                Size = new Size(235, 275),
                BackColor = CardBg
            };
            rightCard.Paint += DrawCardBorder;
            this.Controls.Add(rightCard);

            rightCard.Controls.Add(new Label
            {
                Text = "PAREAR COM ANDROID",
                Font = new Font("Segoe UI Semibold", 8.5f),
                ForeColor = TextSub,
                TextAlign = ContentAlignment.MiddleCenter,
                Location = new Point(10, 12),
                Size = new Size(215, 20)
            });

            _picQr = new PictureBox
            {
                Location = new Point(28, 36),
                Size = new Size(180, 180),
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = Color.White
            };
            rightCard.Controls.Add(_picQr);

            rightCard.Controls.Add(new Label
            {
                Text = "Abra ZeroDesk no celular e\nescaneie o QR Code ou digite\no ID + PIN acima.",
                Font = new Font("Segoe UI", 8.2f),
                ForeColor = TextSub,
                TextAlign = ContentAlignment.MiddleCenter,
                Location = new Point(10, 222),
                Size = new Size(215, 45)
            });

            // Bottom Strip: Settings + Telemetry
            _chkAutoStart = new CheckBox
            {
                Text = "Iniciar com o Windows",
                Checked = IsAutoStartEnabled(),
                ForeColor = TextMain,
                Location = new Point(24, 365),
                AutoSize = true
            };
            _chkAutoStart.CheckedChanged += (s, e) => SetAutoStart(_chkAutoStart.Checked);
            this.Controls.Add(_chkAutoStart);

            _chkAudio = new CheckBox
            {
                Text = "Transmitir áudio",
                Checked = _cfg.EnableAudio,
                ForeColor = TextMain,
                Location = new Point(190, 365),
                AutoSize = true
            };
            _chkAudio.CheckedChanged += (s, e) =>
            {
                _cfg.EnableAudio = _chkAudio.Checked;
                _cfg.Save();
            };
            this.Controls.Add(_chkAudio);

            this.Controls.Add(new Label
            {
                Text = "Qualidade:",
                ForeColor = TextSub,
                Location = new Point(340, 367),
                AutoSize = true
            });

            _cmbQuality = new ComboBox
            {
                DropDownStyle = ComboBoxStyle.DropDownList,
                BackColor = CardBg,
                ForeColor = TextMain,
                FlatStyle = FlatStyle.Flat,
                Location = new Point(412, 363),
                Size = new Size(233, 26)
            };
            _cmbQuality.Items.Add("Ultra-Rápido (Nativo 60 FPS • 4 Mbps)");
            _cmbQuality.Items.Add("Equilibrado (720p 60 FPS • 3 Mbps)");
            _cmbQuality.Items.Add("Economia 4G (540p 30 FPS • 1.5 Mbps)");
            _cmbQuality.SelectedIndex = 0;
            _cmbQuality.SelectedIndexChanged += (s, e) =>
            {
                if (_cmbQuality.SelectedIndex == 0) { _cfg.TargetFps = 60; _cfg.BitrateMbps = 4; _cfg.MaxWidth = 0; _cfg.MaxHeight = 0; }
                else if (_cmbQuality.SelectedIndex == 1) { _cfg.TargetFps = 60; _cfg.BitrateMbps = 3; _cfg.MaxWidth = 1280; _cfg.MaxHeight = 720; }
                else { _cfg.TargetFps = 30; _cfg.BitrateMbps = 2; _cfg.MaxWidth = 960; _cfg.MaxHeight = 540; }
                _cfg.Save();
            };
            this.Controls.Add(_cmbQuality);

            _lblTelemetry = new Label
            {
                Text = "Aguardando conexão  •  Encoder em standby (0% CPU/GPU)",
                Font = new Font("Segoe UI", 8.5f),
                ForeColor = TextSub,
                Location = new Point(24, 398),
                Size = new Size(620, 22)
            };
            this.Controls.Add(_lblTelemetry);

            // Action strip: Reverse Control (Control Android / PC) + Developer Support / About
            var btnRemoteControl = MakeFlatButton("📱 Controlar Android ou Outro PC", new Point(22, 428), new Size(295, 36), Color.FromArgb(0, 175, 125));
            btnRemoteControl.ForeColor = Color.FromArgb(7, 19, 24);
            btnRemoteControl.Font = new Font("Segoe UI Semibold", 9.5f);
            btnRemoteControl.Click += (s, e) =>
            {
                var viewer = new RemoteViewerForm(this.Icon);
                viewer.Show();
            };
            this.Controls.Add(btnRemoteControl);

            var btnSupport = MakeFlatButton("❤️ Apoiar Desenvolvedor & Sobre", new Point(330, 428), new Size(315, 36), Color.FromArgb(30, 41, 64));
            btnSupport.Font = new Font("Segoe UI Semibold", 9.2f);
            btnSupport.Click += (s, e) => ShowSupportAndAboutDialog();
            this.Controls.Add(btnSupport);
        }

        private void ShowSupportAndAboutDialog()
        {
            using (var dlg = new Form())
            {
                dlg.Icon = this.Icon;
                dlg.Text = "Sobre & Apoio ao Desenvolvedor — ZeroDesk";
                dlg.Size = new Size(490, 390);
                dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                dlg.MaximizeBox = false;
                dlg.MinimizeBox = false;
                dlg.StartPosition = FormStartPosition.CenterParent;
                dlg.BackColor = BgDark;
                dlg.ForeColor = TextMain;
                dlg.Font = new Font("Segoe UI", 9.2f);

                dlg.Controls.Add(new Label
                {
                    Text = "⚡ ZeroDesk v" + BuildInfo.Version,
                    Font = new Font("Segoe UI Semibold", 15f),
                    ForeColor = Accent,
                    Location = new Point(20, 16),
                    AutoSize = true
                });

                dlg.Controls.Add(new Label
                {
                    Text = "Desenvolvido por Mark Martins (@MarkMartinns)  •  Licença MIT",
                    ForeColor = TextSub,
                    Location = new Point(22, 48),
                    AutoSize = true
                });

                var btnGh = MakeFlatButton("🌐 Abrir GitHub (@MarkMartinns)", new Point(22, 76), new Size(430, 32), Color.FromArgb(30, 41, 64));
                btnGh.Click += (s, e) =>
                {
                    try { System.Diagnostics.Process.Start("https://github.com/MarkMartinns/ZeroDesk"); } catch { }
                };
                dlg.Controls.Add(btnGh);

                dlg.Controls.Add(new Label
                {
                    Text = "❤️ Apoie o desenvolvimento independente:\nO ZeroDesk é gratuito, open-source e sem anúncios. Se ele te ajuda no dia a dia,\nqualquer contribuição ajuda a manter e evoluir o projeto!",
                    ForeColor = TextMain,
                    Location = new Point(22, 122),
                    Size = new Size(435, 58)
                });

                const string usdt = "0x657d8ad06ef005e590d865deb250c132d6b41881";
                const string btc = "14jUUczHn9KrGJNCuFCR6GaEXgsUniri46";

                dlg.Controls.Add(new Label { Text = "USDT (ERC-20):", ForeColor = Accent, Font = new Font("Segoe UI Semibold", 8.8f), Location = new Point(22, 188), AutoSize = true });
                var txtUsdt = new TextBox { Text = usdt, ReadOnly = true, BackColor = CardBg, ForeColor = TextMain, BorderStyle = BorderStyle.FixedSingle, Font = new Font("Consolas", 8.8f), Location = new Point(22, 208), Size = new Size(340, 24) };
                dlg.Controls.Add(txtUsdt);
                var btnCopyUsdt = MakeFlatButton("Copiar", new Point(370, 206), new Size(82, 26), AccentBlue);
                btnCopyUsdt.Click += (s, e) => { Clipboard.SetText(usdt); btnCopyUsdt.Text = "Copiado!"; };
                dlg.Controls.Add(btnCopyUsdt);

                dlg.Controls.Add(new Label { Text = "Bitcoin (BTC):", ForeColor = Accent, Font = new Font("Segoe UI Semibold", 8.8f), Location = new Point(22, 246), AutoSize = true });
                var txtBtc = new TextBox { Text = btc, ReadOnly = true, BackColor = CardBg, ForeColor = TextMain, BorderStyle = BorderStyle.FixedSingle, Font = new Font("Consolas", 8.8f), Location = new Point(22, 266), Size = new Size(340, 24) };
                dlg.Controls.Add(txtBtc);
                var btnCopyBtc = MakeFlatButton("Copiar", new Point(370, 264), new Size(82, 26), AccentBlue);
                btnCopyBtc.Click += (s, e) => { Clipboard.SetText(btc); btnCopyBtc.Text = "Copiado!"; };
                dlg.Controls.Add(btnCopyBtc);

                var btnClose = MakeFlatButton("Fechar", new Point(352, 310), new Size(100, 30), Color.FromArgb(36, 44, 66));
                btnClose.Click += (s, e) => dlg.Close();
                dlg.Controls.Add(btnClose);

                dlg.ShowDialog(this);
            }
        }

        private void BuildTray(Icon icon)
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("Abrir ZeroDesk Host", null, (s, e) => RestoreFromTray());
            menu.Items.Add("Copiar ID e PIN", null, (s, e) =>
            {
                Clipboard.SetText("ID: " + _cfg.HostId + " | PIN: " + _cfg.Pin);
                ShowToast("ID e PIN copiados!");
            });
            menu.Items.Add(new ToolStripSeparator());
            _menuAutoStart = new ToolStripMenuItem("Iniciar com o Windows")
            {
                Checked = IsAutoStartEnabled(),
                CheckOnClick = true
            };
            _menuAutoStart.Click += (s, e) =>
            {
                SetAutoStart(_menuAutoStart.Checked);
                _chkAutoStart.Checked = _menuAutoStart.Checked;
            };
            menu.Items.Add(_menuAutoStart);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Sair completamente", null, (s, e) =>
            {
                _reallyExit = true;
                _trayIcon.Visible = false;
                if (ServiceHelper.IsRunningAsSystem())
                {
                    // Stop SCM service cleanly so Windows doesn't auto-respawn worker when user explicitly exits
                    try
                    {
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = "sc.exe",
                            Arguments = "stop " + ZeroDeskWindowsService.ServiceNameConst,
                            UseShellExecute = false,
                            CreateNoWindow = true
                        });
                    }
                    catch { }
                }
                Application.Exit();
            });

            _trayIcon = new NotifyIcon
            {
                Icon = icon,
                Text = "ZeroDesk Host (" + _cfg.HostId + ")",
                ContextMenuStrip = menu,
                Visible = true
            };
            _trayIcon.DoubleClick += (s, e) => RestoreFromTray();
        }

        public void RestoreFromTraySafe()
        {
            BeginInvokeSafe(() => RestoreFromTray());
        }

        public void ShowUpdateProgressToast(string msg)
        {
            BeginInvokeSafe(() => ShowToast(msg));
        }

        private void RestoreFromTray()
        {
            this.ShowInTaskbar = true;
            this.Show();
            this.WindowState = FormWindowState.Normal;
            this.TopMost = true;
            this.Activate();
            this.TopMost = false;
        }

        private void ShowUpdatedPopup(string versionLabel)
        {
            try
            {
                using (var dlg = new Form())
                {
                    dlg.Text = "ZeroDesk Atualizado";
                    dlg.Icon = this.Icon;
                    dlg.Size = new Size(440, 220);
                    dlg.FormBorderStyle = FormBorderStyle.FixedDialog;
                    dlg.MaximizeBox = false;
                    dlg.MinimizeBox = false;
                    dlg.StartPosition = FormStartPosition.CenterScreen;
                    dlg.TopMost = true;
                    dlg.BackColor = BgDark;
                    dlg.ForeColor = TextMain;
                    dlg.Font = new Font("Segoe UI", 9.5f);

                    dlg.Controls.Add(new Label
                    {
                        Text = "⚡ ZeroDesk atualizado para " + versionLabel + "!",
                        Font = new Font("Segoe UI Semibold", 13.5f),
                        ForeColor = Accent,
                        Location = new Point(22, 20),
                        AutoSize = true
                    });

                    dlg.Controls.Add(new Label
                    {
                        Text = "A atualização automática foi instalada com sucesso.\n\nO ZeroDesk Host já está ativo em segundo plano na bandeja do sistema e pronto para receber conexões remotas.",
                        Font = new Font("Segoe UI", 9.3f),
                        ForeColor = TextSub,
                        Location = new Point(22, 56),
                        Size = new Size(384, 72)
                    });

                    var btnOpen = MakeFlatButton("Abrir Painel", new Point(22, 136), new Size(165, 36), Accent);
                    btnOpen.ForeColor = Color.FromArgb(7, 19, 24);
                    btnOpen.Click += (s, e) =>
                    {
                        dlg.Close();
                        RestoreFromTray();
                    };
                    dlg.Controls.Add(btnOpen);

                    var btnOk = MakeFlatButton("OK (Continuar em 2º plano)", new Point(198, 136), new Size(206, 36), Color.FromArgb(30, 41, 59));
                    btnOk.Click += (s, e) => dlg.Close();
                    dlg.Controls.Add(btnOk);

                    dlg.AcceptButton = btnOk;
                    dlg.ShowDialog();
                }
            }
            catch { }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_reallyExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                this.Hide();
                this.ShowInTaskbar = false;
                ShowToast("ZeroDesk continua rodando na bandeja do sistema.");
                return;
            }
            if (_trayIcon != null) _trayIcon.Visible = false;
            base.OnFormClosing(e);
        }

        private void RefreshQrCode()
        {
            try
            {
                var lans = NatTraversal.GetLocalLanIps();
                string ip = lans.Count > 0 ? lans[0] : "";
                string payload = string.Format("ZD|{0}|{1}|{2}|{3}|{4}",
                    _cfg.HostId,
                    _cfg.Pin,
                    (_cfg.HostName ?? "Notebook").Replace("|", ""),
                    ip,
                    _cfg.TcpPort);
                var old = _picQr.Image;
                _picQr.Image = QrGenerator.RenderBitmap(payload, 5, 3);
                if (old != null) old.Dispose();
            }
            catch { }
        }

        private void RefreshNetworkLabels()
        {
            var lans = NatTraversal.GetLocalLanIps();
            string lanText = lans.Count > 0 ? lans[0] + ":" + _cfg.TcpPort : "Sem Wi-Fi";
            string stunText = (_server.Nat != null && !string.IsNullOrEmpty(_server.Nat.PublicIp))
                ? _server.Nat.PublicIp + ":" + _server.Nat.PublicPort + (_server.Nat.UpnpMapped ? " (UPnP)" : " (STUN)")
                : "Conectando STUN...";
            string tunText = (_server.Nat != null && !string.IsNullOrEmpty(_server.Nat.TunnelUrl))
                ? "Ativo (Funciona em 4G/CGNAT)"
                : (NatTraversal.FindCloudflaredPath() != null ? "Iniciando túnel..." : "Opcional (clique abaixo)");

            _lblNetInfo.Text = "Wi-Fi Local: " + lanText + "\nInternet P2P: " + stunText + "\nTúnel Fallback: " + tunText;

            if (_server.Nat != null && !string.IsNullOrEmpty(_server.Nat.TunnelUrl))
            {
                _btnTunnel.Text = "✓ Túnel Internet 4G/CGNAT Ativo (Sem VPN)";
                _btnTunnel.BackColor = Color.FromArgb(18, 66, 52);
                _btnTunnel.Enabled = true;
            }
            else if (NatTraversal.FindCloudflaredPath() != null && _btnTunnel.Enabled)
            {
                _btnTunnel.Text = "Reiniciar Túnel Internet (Sem VPN)";
            }
        }

        private void UpdateStatsUi(ServerStats st)
        {
            if (st.ClientConnected)
            {
                _lblStatusBadge.Text = "● Conectado (" + st.ClientTransport + ")";
                _lblStatusBadge.ForeColor = Color.FromArgb(0, 255, 175);
                _lblStatusBadge.BackColor = Color.FromArgb(14, 64, 48);
                _lblTelemetry.Text = string.Format("{0}  •  {1:F0} FPS  •  Encode: {2:F1} ms  •  {3} kbps  •  {4}",
                    st.IsHardwareEncoder ? "⚡ " + st.EncoderName : st.EncoderName,
                    st.Fps, st.AvgEncodeMs, st.BitrateKbps, st.ClientEndpoint);
            }
            else
            {
                _lblStatusBadge.Text = "● Pronto — Aguardando Android";
                _lblStatusBadge.ForeColor = Accent;
                _lblStatusBadge.BackColor = Color.FromArgb(18, 48, 42);
                _lblTelemetry.Text = "Aguardando conexão  •  Encoder em standby (0% CPU/GPU)";
            }
        }

        public void ExitSilentlyForUpdate()
        {
            BeginInvokeSafe(() =>
            {
                _reallyExit = true;
                try { if (_trayIcon != null) _trayIcon.Visible = false; } catch { }
                Application.Exit();
            });
        }

        private void ShowToast(string text)
        {
            try { _trayIcon.ShowBalloonTip(2000, "ZeroDesk Host", text, ToolTipIcon.Info); } catch { }
        }

        private static Button MakeFlatButton(string text, Point loc, Size sz, Color bg)
        {
            var b = new Button
            {
                Text = text,
                Location = loc,
                Size = sz,
                FlatStyle = FlatStyle.Flat,
                BackColor = bg,
                ForeColor = TextMain,
                Font = new Font("Segoe UI Semibold", 8.8f),
                Cursor = Cursors.Hand
            };
            b.FlatAppearance.BorderColor = BorderCol;
            b.FlatAppearance.BorderSize = 1;
            return b;
        }

        private static void DrawCardBorder(object sender, PaintEventArgs e)
        {
            var p = sender as Panel;
            if (p == null) return;
            using (var pen = new Pen(BorderCol, 1))
            {
                e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
            }
        }

        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "ZeroDeskHost";
        private const string TaskName = "ZeroDeskHost";

        private static bool IsAutoStartEnabled()
        {
            if (ServiceHelper.IsServiceInstalled()) return true;
            try
            {
                var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "schtasks.exe",
                    Arguments = "/Query /TN \"" + TaskName + "\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
                if (p != null)
                {
                    p.WaitForExit(2000);
                    if (p.ExitCode == 0) return true;
                }
            }
            catch { }
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false))
                {
                    return key != null && key.GetValue(RunValueName) != null;
                }
            }
            catch { return false; }
        }

        private void SetAutoStart(bool enable)
        {
            try
            {
                if (enable)
                {
                    if (!ServiceHelper.IsServiceInstalled())
                    {
                        ServiceHelper.InstallAndStartService(Application.ExecutablePath);
                    }
                }
                else
                {
                    if (ServiceHelper.IsServiceInstalled())
                    {
                        ServiceHelper.UninstallService();
                    }
                    var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "schtasks.exe",
                        Arguments = "/Delete /TN \"" + TaskName + "\" /F",
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                    if (p != null) p.WaitForExit(2500);
                }

                using (var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true))
                {
                    if (key != null) key.DeleteValue(RunValueName, false);
                }
                if (_menuAutoStart != null) _menuAutoStart.Checked = enable;
            }
            catch { }
        }

        private static Icon LoadEmbeddedIcon()
        {
            try
            {
                Icon ico = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (ico != null) return ico;
            }
            catch { }
            return CreateZeroDeskIcon();
        }

        private static Icon CreateZeroDeskIcon()
        {
            using (var bmp = new Bitmap(32, 32))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (var bg = new SolidBrush(Color.FromArgb(15, 23, 42)))
                        g.FillEllipse(bg, 1, 1, 30, 30);
                    using (var pen = new Pen(Accent, 2.2f))
                        g.DrawEllipse(pen, 2, 2, 28, 28);
                    // Lightning bolt inside circle
                    PointF[] bolt = {
                        new PointF(18, 6), new PointF(10, 17), new PointF(16, 17),
                        new PointF(14, 26), new PointF(22, 14), new PointF(16, 14)
                    };
                    using (var br = new SolidBrush(Accent))
                        g.FillPolygon(br, bolt);
                }
                IntPtr hIcon = bmp.GetHicon();
                return Icon.FromHandle(hIcon);
            }
        }
    }
}
