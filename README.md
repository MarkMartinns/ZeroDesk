<p align="center">
  <img src="docs/banner.svg" alt="ZeroDesk — Controle Remoto Ultra-Rápido" width="100%" />
</p>

<p align="center">
  <img src="https://img.shields.io/badge/Windows_Host-C%23_%7C_102_KB-0078D4?style=for-the-badge&logo=windows&logoColor=white" alt="Windows Host" />
  <img src="https://img.shields.io/badge/Android_Client-Kotlin_%7C_API_24%2B-3DDC84?style=for-the-badge&logo=android&logoColor=071318" alt="Android Client" />
  <img src="https://img.shields.io/badge/Encode-Intel_Quick_Sync_H.264_(~3.3ms)-00E5A0?style=for-the-badge" alt="Hardware Encode" />
  <img src="https://img.shields.io/badge/Auto_Update-GitHub_Releases-A855F7?style=for-the-badge&logo=github&logoColor=white" alt="GitHub Auto-Update" />
  <img src="https://img.shields.io/badge/License-MIT-F59E0B?style=for-the-badge" alt="MIT License" />
</p>

<p align="center">
  <strong>Controle remoto ultraleve e de latência quase zero entre Windows e Android.</strong><br/>
  Captura por GPU no Windows, decodificação nativa por hardware no Android, áudio em tempo real e conexão automática sem VPN nem abertura manual de portas.
</p>

---

## ✨ Principais Recursos

| Recurso | Como funciona no ZeroDesk |
| :--- | :--- |
| ⚡ **Vídeo em Latência Quase Zero** | Captura via **DXGI Desktop Duplication** + codificação por hardware **Intel Quick Sync Video H.264 MFT** (`AVLowLatencyMode = true`, **0 B-frames**, ~3,3 ms/quadro) e decodificação direta em GPU no Android (`MediaCodec` → `SurfaceView` com `KEY_LOW_LATENCY` e zero jitter buffer). |
| 🌐 **Acesso Remoto Sem VPN** | Cascata inteligente em **3 camadas**: Wi-Fi Local direto → P2P UDP Hole Punching (STUN + UPnP) → Túnel Internet Fallback (`wss://` via Cloudflare Quick Tunnel) para redes 4G/5G com CGNAT restrito. |
| 🔊 **Áudio de Baixa Latência** | Captura **WASAPI Loopback** em blocos de 10 ms com compressão **IMA-ADPCM** (0 ms de atraso algorítmico e supressão de silêncio) reproduzida via `AudioTrack` em `PERFORMANCE_MODE_LOW_LATENCY`. |
| 🖱️ **Trackpad + Toque Direto** | Alternância instantânea na tela entre modo **Trackpad** (alta precisão com aceleração e gestos multi-toque) e modo **Toque Direto** (toque exato + pinça para zoom de até `3.5x`). |
| ⌨️ **Teclado PT-BR + Atalhos** | Teclado Android completo com injeção Unicode UTF-16 (acentos `ç`, `á`, `ã`, `é`, `ó` funcionam perfeitamente) + barra rápida retrátil (`Ctrl`, `Alt`, `Shift`, `Win`, `Esc`, `Tab`, `Alt+Tab`, `Ctrl+C/V/Z`, setas e `F1–F12`). |
| 🔒 **Segurança Ponta a Ponta** | Proteção por **PIN** via desafio-resposta **HMAC-SHA256** (o PIN nunca trafega em texto puro), sinalização cifrada com **AES-256-CBC + HMAC-SHA256**, P2P UDP cifrado com **ChaCha20** e túnel protegido via **TLS (`wss://`)**. |
| 🪶 **Host Invisível na Bandeja** | Executável único de **~102 KB** sem dependências externas, ícone na bandeja do sistema (*System Tray*), início automático opcional com o Windows, QR Code gerado nativamente e **0% de uso de CPU/GPU** em standby. |
| 🔄 **Auto-Update via GitHub Releases** | O app Android consulta automaticamente `releases/latest` neste repositório ao abrir (ou pelo botão `v1.0.0 ↻`), exibe as novidades, baixa o novo `.apk` com barra de progresso e abre o instalador nativo via `FileProvider`. |

---

## 🏗️ Arquitetura e Fluxo de Conexão

```mermaid
flowchart LR
    subgraph WIN["💻 Notebook Windows (ZeroDeskHost.exe)"]
        DXGI["DXGI Desktop Duplication\n+ Cursor Compositor"] --> QSV["Intel Quick Sync H.264\nAVLowLatencyMode (~3.3ms)"]
        WASAPI["WASAPI Loopback\n10ms Stereo"] --> ADPCM["IMA-ADPCM\n(0ms delay)"]
        INP["Win32 SendInput\nMouse + VK + Unicode"]
    end

    subgraph NET["🌐 Conexão Automática Sem VPN (3 Camadas)"]
        T1["1º Wi-Fi Local / USB\nRaw TCP_NODELAY (~10-25ms)"]
        T2["2º Internet P2P Direto\nUDP STUN/UPnP + ChaCha20 (~25-55ms)"]
        T3["3º Túnel 4G/CGNAT\nCloudflare WSS TLS (~45-90ms)"]
    end

    subgraph AND["📱 Celular Android (ZeroDesk.apk)"]
        MC["MediaCodec Hardware H.264\nKEY_LOW_LATENCY → SurfaceView"]
        AT["AudioTrack\nPERFORMANCE_MODE_LOW_LATENCY"]
        TOUCH["TouchController\nTrackpad / Toque Direto / Teclado"]
    end

    QSV --> NET
    ADPCM --> NET
    NET --> MC
    NET --> AT
    TOUCH --> NET
    NET --> INP
```

---

## 📊 Especificações Técnicas

| Componente | Detalhe |
| :--- | :--- |
| **Codificação de Vídeo (Windows)** | Hardware Intel Quick Sync H.264 MFT (`~3,3 ms/quadro` em `1366×768 @ 60 FPS`) + fallback automático Media Foundation |
| **Pipeline de Baixa Latência** | `AVLowLatencyMode`, **0 B-Frames** e **Zero Jitter Buffer** com descarte imediato de quadros atrasados |
| **Decodificação (Android)** | `MediaCodec` H.264 por hardware direto no `SurfaceView` (`KEY_LOW_LATENCY` + prioridade em tempo real) |
| **Áudio em Tempo Real** | WASAPI Loopback (10 ms) → Stereo IMA-ADPCM → `AudioTrack` (`PERFORMANCE_MODE_LOW_LATENCY`) |
| **Latência Típica** | **~8 – 15 ms** (Cabo USB) • **~10 – 25 ms** (Wi-Fi Local) • **~25 – 55 ms** (Internet P2P UDP) |
| **Host Windows** | Executável único de **~102 KB** sem dependências externas • **0% CPU / 0% GPU** em standby |

---

## 🚀 Instalação Rápida

> 💡 **Dica:** Os binários prontos ([`ZeroDesk.apk`](../../releases/latest) e [`ZeroDeskHost.exe`](../../releases/latest)) estão disponíveis diretamente na aba **[Releases](../../releases)** deste repositório — você pode baixar o APK direto pelo celular!

### 1️⃣ No Notebook (Windows 10/11)
1. Baixe **`ZeroDeskHost.exe`** na aba **[Releases](../../releases)** e execute (não exige instalação nem runtimes extras).
2. Quando o Firewall do Windows solicitar permissão, marque **Permitir acesso** (Redes Privadas e Públicas).
3. O painel exibirá seu **ID do Notebook**, **PIN de 6 dígitos** e um **QR Code** de pareamento.
4. *(Recomendado para 4G/5G com CGNAT)*: clique em **"Ativar Túnel 4G/CGNAT (Sem VPN)"** no painel para baixar e ativar automaticamente o `cloudflared.exe`.
5. Marque **"Iniciar com o Windows"** para mantê-lo sempre pronto na bandeja do sistema.

### 2️⃣ No Celular (Android 7.0+)
1. Baixe e instale **`ZeroDesk.apk`** pela aba **[Releases](../../releases)** (habilitando *"Instalar apps desconhecidos"* se solicitado).
2. Abra o **ZeroDesk** e toque em **Escanear QR Code** apontando para a tela do notebook — ou toque no notebook exibido automaticamente em **Encontrados no Wi-Fi Local**.
3. O notebook ficará salvo em **Meus Computadores** para reconexão em 1 toque de qualquer lugar.

### ⚡ Bônus: Modo Cabo USB (~8–15 ms)
Com a Depuração USB ativada no Android e o cabo conectado ao notebook:
```powershell
adb reverse tcp:59000 tcp:59000
```
No app Android, adicione/conecte usando IP `127.0.0.1` e o seu PIN.

---

## 🎮 Guia de Gestos e Controles

### Modo Trackpad *(Padrão)*
| Gesto | Ação no Windows |
| :--- | :--- |
| **Arrastar 1 dedo** | Move o cursor com curva de aceleração suave |
| **Toque rápido (1 dedo)** | Clique esquerdo |
| **Toque duplo + segurar e arrastar** | Arrasta janelas / seleciona texto |
| **Toque com 2 dedos** | Clique direito |
| **Arrastar com 2 dedos** | Scroll vertical e horizontal |
| **Pinça (2 dedos)** | Zoom na tela (`1.0x` até `3.5x`) |

### Modo Toque Direto *(Alternável na barra superior)*
| Gesto | Ação no Windows |
| :--- | :--- |
| **Toque em qualquer ponto** | Clique esquerdo exato naquela posição |
| **Segurar pressionado** | Clique direito no ponto tocado |
| **Arrastar** | Arrastar e soltar direto |
| **Pinça / 2 dedos** | Zoom e navegação pela área ampliada |

### Barra Flutuante (HUD)
- Toque em **⚡** para recolher/expandir o HUD e deixar 100% da tela livre.
- Exibe telemetria ao vivo: modo de transporte (`Wi-Fi Local`, `P2P Direto`, `Túnel`), **FPS real** e **RTT (ms)**.
- Botões rápidos para alternar **Trackpad/Toque**, **Teclado**, **Atalhos**, **Som ON/Mudo**, **Qualidade (`60 FPS` / `720p` / `4G 30`)** e **Reset Zoom (`1:1`)**.

---

## 🔐 Arquitetura de Segurança

- **Autenticação por PIN sem exposição:** desafio-resposta mútuo com nonces aleatórios de 128 bits + **HMAC-SHA256** (`ZD_AUTH_V1`).
- **Sinalização cifrada:** a descoberta de endpoints pela internet (`ntfy.sh`) usa tópico ofuscado por HMAC do `HostID` e payload **Encrypt-then-MAC (`AES-256-CBC` + `HMAC-SHA256`)** derivado de `(HostID + PIN)`.
- **Tráfego de mídia e entrada protegido:** pacotes P2P UDP (vídeo, áudio e teclado/mouse) são cifrados por pacote com **ChaCha20** (RFC 7539) com chave de sessão efêmera; o túnel fallback trafega sobre **TLS (`wss://`)**.

---

## 📁 Estrutura do Projeto

```text
ZeroDesk/
├── docs/
│   └── banner.svg               # Banner vetorial do projeto
├── windows-host/                # Host nativo Windows em C# (.NET Framework 4.x)
│   ├── Program.cs               # Bootstrap, instância única e DPI awareness
│   ├── Config.cs                # Persistência de ID, PIN e preferências
│   ├── ScreenCapture.cs         # DXGI Desktop Duplication + cursor + fallback GDI
│   ├── H264Encoder.cs           # Media Foundation H.264 MFT (Intel QSV Async + Sync)
│   ├── AudioCapture.cs          # WASAPI Loopback + codificador IMA-ADPCM 10ms
│   ├── InputInjector.cs         # Win32 SendInput (mouse, VK, combos, Unicode PT-BR)
│   ├── NatTraversal.cs          # STUN RFC 5389, UPnP IGD, sinalização AES e cloudflared
│   ├── NetworkServer.cs         # TCP Raw + WebSocket RFC 6455 + UDP P2P + descoberta LAN
│   ├── Crypto.cs                # HMAC-SHA256, AES-256-CBC/HMAC e ChaCha20
│   ├── Protocol.cs              # Protocolo binário compartilhado
│   ├── QrGenerator.cs           # Gerador ISO 18004 QR Code em C# puro
│   ├── TrayUI.cs                # Painel escuro WinForms + ícone na bandeja
│   └── build.ps1                # Script de compilação usando csc.exe nativo do Windows
└── android-app/                 # Cliente nativo Android em Kotlin
    └── app/src/main/java/com/zerodesk/app/
        ├── MainActivity.kt      # Meus Computadores, descoberta LAN e leitor QR
        ├── RemoteActivity.kt    # Sessão em tela cheia, HUD, teclado e barra de atalhos
        ├── VideoDecoder.kt      # MediaCodec H.264 hardware em baixa latência
        ├── AudioPlayer.kt       # Decodificador IMA-ADPCM + AudioTrack low-latency
        ├── ZeroDeskClient.kt    # Motor inteligente de conexão em 3 camadas
        ├── LanDiscovery.kt      # Descoberta UDP broadcast no Wi-Fi local
        ├── NatClient.kt         # Cliente STUN + sinalização cifrada
        ├── TouchController.kt   # Gestos Trackpad, Toque Direto e zoom por pinça
        ├── Crypto.kt            # Espelho byte-a-byte da criptografia do Host
        ├── Protocol.kt          # Espelho byte-a-byte do protocolo binário
        ├── HostStore.kt         # Persistência dos notebooks pareados
        └── AppUpdater.kt        # Auto-update nativo vinculado ao GitHub Releases
```

---

## 🔄 Como Publicar Novas Versões (Compilação na Nuvem + Auto-Update)

Você **não precisa compilar nada no notebook** nas próximas versões! O workflow [`.github/workflows/release.yml`](.github/workflows/release.yml) usa os servidores do **GitHub Actions** para compilar automaticamente tanto o **`ZeroDesk.apk`** (assinado com a mesma chave salva nos *GitHub Secrets*) quanto o **`ZeroDeskHost.exe`**:

- **Opção 1 — Pelo navegador (1 clique):** abra a aba **Actions → Build & Release ZeroDesk → Run workflow**, informe a nova tag (ex: `v1.0.1`) e execute.
- **Opção 2 — Via Git tag:**
  ```bash
  git tag v1.0.1
  git push origin v1.0.1
  ```

Em poucos minutos o GitHub publica a nova Release com `ZeroDesk.apk` e `ZeroDeskHost.exe` prontos — e na próxima vez que você abrir o app no celular (ou tocar em `v1.0.0 ↻`), o **ZeroDesk** baixa e instala a atualização automaticamente!

---

## 🛠️ Como Compilar do Código-Fonte

### Windows Host (`ZeroDeskHost.exe`)
Não precisa de Visual Studio nem SDK extra — usa o compilador `csc.exe` nativo do Windows:
```powershell
powershell -ExecutionPolicy Bypass -File windows-host\build.ps1
```
O executável é gerado em `dist\ZeroDeskHost.exe`.

### Android APK (`ZeroDesk.apk`)
Requisitos: **JDK 17** e **Android SDK (API 34)**.

1. Crie sua chave de assinatura local (mantida fora do Git via `.gitignore`):
   ```powershell
   keytool -genkeypair -keystore android-app\app\zerodesk-release.jks -alias zerodesk -keyalg RSA -keysize 2048 -validity 10000 -dname "CN=ZeroDesk, O=ZeroDesk, C=BR"
   ```
2. Configure `android-app/local.properties` (não versionado):
   ```properties
   sdk.dir=C:\\Users\\SEU_USUARIO\\AppData\\Local\\Android\\Sdk
   zerodesk.storePass=SUA_SENHA
   zerodesk.keyAlias=zerodesk
   zerodesk.keyPass=SUA_SENHA
   ```
3. Compile o APK de release:
   ```powershell
   cd android-app
   gradle assembleRelease
   ```
   O APK assinado será gerado em `android-app\app\build\outputs\apk\release\app-release.apk`.

---

## 📄 Licença

Distribuído sob a licença **MIT**. Veja [LICENSE](LICENSE) para mais detalhes.

<p align="center">
  Feito para controle remoto sem engasgos ⚡
</p>
