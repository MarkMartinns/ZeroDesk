<p align="center">
  <img src="docs/banner.svg" alt="ZeroDesk — Controle Remoto Bidirecional Ultra-Rápido" width="100%" />
</p>

<p align="center">
  <img src="https://img.shields.io/badge/Windows-Host_%2B_Viewer_(~162_KB)-0078D4?style=for-the-badge&logo=windows&logoColor=white" alt="Windows" />
  <img src="https://img.shields.io/badge/Android-Cliente_%2B_Host_(API_24%2B)-3DDC84?style=for-the-badge&logo=android&logoColor=071318" alt="Android" />
  <img src="https://img.shields.io/badge/Lat%C3%AAncia-Hardware_H.264_(~3.3ms)-00E5A0?style=for-the-badge" alt="Hardware H.264" />
  <img src="https://img.shields.io/badge/Auto_Update-GitHub_Releases-A855F7?style=for-the-badge&logo=github&logoColor=white" alt="Auto-Update" />
  <img src="https://img.shields.io/badge/License-MIT-F59E0B?style=for-the-badge" alt="MIT License" />
</p>

<p align="center">
  <a href="https://github.com/MarkMartinns/ZeroDesk/releases/latest/download/ZeroDesk.apk">
    <img src="https://img.shields.io/badge/%E2%AC%87%EF%B8%8F_Baixar_APK-Android-00E5A0?style=for-the-badge&logo=android&logoColor=071318" height="38" alt="Baixar ZeroDesk.apk" />
  </a>
  &nbsp;
  <a href="https://github.com/MarkMartinns/ZeroDesk/releases/latest/download/ZeroDeskSetup.exe">
    <img src="https://img.shields.io/badge/%E2%AC%87%EF%B8%8F_Baixar_EXE-Windows-0078D4?style=for-the-badge&logo=windows&logoColor=white" height="38" alt="Baixar ZeroDeskSetup.exe (instalador)" />
  </a>
  &nbsp;
  <a href="https://github.com/MarkMartinns">
    <img src="https://img.shields.io/badge/GitHub-%40MarkMartinns-181717?style=for-the-badge&logo=github&logoColor=white" height="38" alt="GitHub @MarkMartinns" />
  </a>
</p>

<p align="center">
  <strong>Controle remoto ultraleve, bidirecional e de latência quase zero entre Windows e Android.</strong><br/>
  Controle seu PC pelo celular, controle seu Android pelo PC ou controle um Android por outro — com vídeo por hardware, áudio em tempo real, auto-update automático e zero VPN.
</p>

---

## ✨ Principais Recursos

| Recurso | Como funciona no ZeroDesk |
| :--- | :--- |
| 🔄 **Controle Bidirecional Completo** | **Android → Windows**, **Windows → Android** e **Android → Android** (sem root! Usa `MediaProjection` + `MediaCodec` + `AccessibilityService` no Android e decodificador nativo Media Foundation H.264 no Windows). |
| ⚡ **Vídeo em Latência Quase Zero** | Captura **DXGI Desktop Duplication** + codificação **Intel Quick Sync Video H.264** (`AVLowLatencyMode`, **0 B-frames**, ~3,3 ms/quadro) e decodificação direta em GPU no Android (`MediaCodec` → `SurfaceView`, `KEY_LOW_LATENCY`, zero jitter buffer). |
| 🌐 **Conexão Automática Sem VPN** | Cascata em **3 camadas**: Wi-Fi Local direto → Internet P2P UDP Hole Punching (STUN + UPnP) → Túnel Fallback (`wss://` via Cloudflare Quick Tunnel) para redes 4G/5G com CGNAT restrito. |
| 🔊 **Áudio em Tempo Real** | Captura **WASAPI Loopback** em blocos de 10 ms com compressão **IMA-ADPCM** (0 ms de atraso algorítmico) reproduzida via `AudioTrack` (`PERFORMANCE_MODE_LOW_LATENCY`) e `waveOut`. |
| 🖱️ **Trackpad Calibrado + Zoom Inteligente** | Modo **Trackpad** suave com sensibilidade ajustável, modo **Toque Direto**, rotação **Em pé ↔ Deitado** sem desconectar e **zoom que acompanha automaticamente o cursor do mouse**! |
| ⌨️ **Teclado PT-BR + Atalhos + Navegação Android** | Teclado Android completo com acentos em português (`ç`, `á`, `ã`, `é`, `ó`), barra de atalhos (`Ctrl`, `Alt`, `Shift`, `Win`, `Alt+Tab`, `F1–F12`) e botões Android (`◀ Voltar`, `● Início`, `▢ Recentes`). |
| 🚀 **Auto-Update Automático** | No **Windows**, baixa, substitui e reinicia sozinho silenciosamente. No **Android**, detecta novas Releases do GitHub automaticamente e instala com 1 toque. |
| 🔒 **Segurança Ponta a Ponta** | PIN autenticado por desafio-resposta **HMAC-SHA256**, sinalização cifrada com **AES-256-CBC + HMAC-SHA256**, P2P UDP cifrado com **ChaCha20** e túnel protegido por **TLS (`wss://`)**. |

---

## 🏗️ Arquitetura Bidirecional

```mermaid
flowchart LR
    subgraph WIN["💻 Windows (ZeroDeskHost.exe)"]
        WHOST["Host: DXGI + Intel QSV H.264\nWASAPI Audio + SendInput Admin"]
        WVIEW["Viewer: Media Foundation H.264\nWaveOut Audio + Barra Android"]
    end

    subgraph NET["🌐 Transporte Automático Sem VPN"]
        T1["1º Wi-Fi Local / USB\nRaw TCP_NODELAY (~10-25ms)"]
        T2["2º Internet P2P Direto\nUDP STUN/UPnP + ChaCha20 (~25-55ms)"]
        T3["3º Túnel 4G/CGNAT\nCloudflare WSS TLS (~45-90ms)"]
    end

    subgraph AND["📱 Android (ZeroDesk.apk)"]
        ACLIENT["Cliente: MediaCodec Surface\nTrackpad / Toque / Zoom Segue Mouse"]
        AHOST["Host: MediaProjection + MediaCodec\nAccessibilityService (Sem Root)"]
    end

    WHOST <--> NET
    WVIEW <--> NET
    NET <--> ACLIENT
    NET <--> AHOST
```

---

## 📊 Especificações Técnicas

| Componente | Detalhe |
| :--- | :--- |
| **Vídeo Windows (Host & Viewer)** | Intel Quick Sync H.264 MFT (`~3,3 ms/quadro`) + Decodificador nativo Media Foundation H.264 (`~4,8 ms/quadro`) |
| **Vídeo Android (Cliente & Host)** | `MediaCodec` H.264 por hardware (`KEY_LOW_LATENCY`, `COLOR_FormatSurface`, 0 B-frames, zero jitter buffer) |
| **Áudio em Tempo Real** | WASAPI Loopback (10 ms) → Stereo IMA-ADPCM → `AudioTrack` / `waveOut` |
| **Latência Típica** | **~8 – 15 ms** (Cabo USB) • **~10 – 25 ms** (Wi-Fi Local) • **~25 – 55 ms** (Internet P2P UDP) |
| **Executável Windows** | Arquivo único **~162 KB** com ícone próprio, bandeja do sistema e **0% CPU / 0% GPU** em standby |

---

## 🚀 Como Usar

### 💻 1. Controlar o Windows pelo Android
1. Baixe e execute o instalador [**`ZeroDeskSetup.exe`**](https://github.com/MarkMartinns/ZeroDesk/releases/latest/download/ZeroDeskSetup.exe) no Windows. Ele já instala tudo pronto: túnel 4G/CGNAT embutido, serviço com suporte a UAC/tela de bloqueio, regras de firewall e início automático — sem configurar nada. (Versão portátil: `ZeroDeskHost.exe`, que baixa o túnel sozinho na primeira execução.)
2. Baixe e instale [**`ZeroDesk.apk`**](https://github.com/MarkMartinns/ZeroDesk/releases/latest/download/ZeroDesk.apk) no Android.
3. No app Android, toque em **Escanear QR Code** (ou toque no notebook encontrado automaticamente no Wi-Fi) para parear e salvar em **Meus Computadores**.

### 📱 2. Controlar um Android pelo Windows (ou por outro Android)
1. No celular Android que será controlado, toque em **📱 Compartilhar esta Tela**.
2. Ative o serviço **ZeroDesk Controle Remoto** em *Acessibilidade* (apenas uma vez, sem root) para liberar toques, gestos e digitação remota.
3. Toque em **Iniciar Compartilhamento de Tela** — o celular exibirá seu **ID**, **PIN** e **QR Code** e aparecerá automaticamente no Wi-Fi!
4. Para controlar pelo **Windows**: clique em **📱 Controlar Android ou Outro PC** no painel do `ZeroDeskHost.exe`, escolha o aparelho (ou digite ID + PIN) e conecte!
5. Para controlar por **outro Android**: escaneie o QR Code ou conecte pelo ID + PIN normalmente no app **ZeroDesk**!

### ⚡ Dica: Modo Cabo USB (~8–15 ms)
Com a Depuração USB ativada no Android:
```powershell
adb reverse tcp:59000 tcp:59000
```
No app Android, conecte usando o IP `127.0.0.1` e o seu PIN.

---

## 🎮 Gestos, Rotação e Configurações

| Gesto (Modo Trackpad) | Ação |
| :--- | :--- |
| **Arrastar 1 dedo** | Move o cursor com precisão (sensibilidade configurável em `⚙`) |
| **Toque rápido (1 dedo)** | Clique esquerdo |
| **Toque duplo + segurar e arrastar** | Arrastar janelas / selecionar texto |
| **Toque com 2 dedos** | Clique direito |
| **Arrastar com 2 dedos** | Scroll vertical e horizontal |
| **Pinça (2 dedos)** | Zoom (`1.0x` até `3.5x`) — **acompanha o cursor automaticamente!** |

- **Botão `Girar` no HUD:** alterna entre tela **Deitada** e **Em pé** sem desconectar (no modo Em pé, a metade inferior vira um trackpad amplo abaixo da imagem).
- **Botão `⚙` (Configurações):** ajuste a sensibilidade do trackpad e do scroll, ative/desative o zoom que acompanha o mouse, defina a qualidade padrão, acesse a licença, informações e apoio ao desenvolvedor.

---

## ❤️ Apoie o Desenvolvimento

O **ZeroDesk** é gratuito, open-source e sem anúncios. Se ele facilitar o seu dia a dia, você pode apoiar o projeto diretamente pelas chaves abaixo:

| Rede / Moeda | Endereço |
| :--- | :--- |
| **USDT (ERC-20)** | `0x657d8ad06ef005e590d865deb250c132d6b41881` |
| **Bitcoin (BTC)** | `14jUUczHn9KrGJNCuFCR6GaEXgsUniri46` |

Muito obrigado pelo seu apoio! ❤️

---

## 👨‍💻 Créditos & Licença

- **Criado e desenvolvido por:** **Mark Martins** ([@MarkMartinns](https://github.com/MarkMartinns))
- **GitHub:** [![Acessar GitHub @MarkMartinns](https://img.shields.io/badge/Acessar_GitHub-%40MarkMartinns-00E5A0?style=flat-square&logo=github&logoColor=071318)](https://github.com/MarkMartinns)
- **Licença:** Distribuído sob a licença **MIT** — consulte [LICENSE](LICENSE).

<p align="center">
  Feito por <strong>Mark Martins (@MarkMartinns)</strong> ⚡
</p>
