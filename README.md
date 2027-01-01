# ![Rokat Client](.github/readme/cover.svg)

<p align="center">
  <strong>A free messaging app for your own server</strong><br>
  No registration, no data collection, no ads, no age verification. Decentralized.
</p>

<p align="center"><strong>🇬🇧 English</strong> · <a href="README.ru.md">🇷🇺 Русский</a></p>

<p align="center">
  <a href="https://github.com/rokat-project/rokat-client/releases/latest"><img src=".github/readme/download-windows.en.svg" alt="Download for Windows" height="34"></a>&nbsp;
  <a href="https://app.lava.top/xralex?tabId=donate"><img src=".github/readme/support.en.svg" alt="Support Rokat" height="34"></a>
  <br><sub><a href="https://github.com/rokat-project/rokat-client/releases/latest"><b>Download</b></a> · <a href="#reporting-a-bug">Report a bug</a></sub>
  <br><sub>Rokat is funded entirely by donations. Thank you for your support!</sub>
</p>


<p align="center">
  <a href=".github/readme/showcase/chat-nox.png"><img src=".github/readme/showcase/chat-nox.png" alt="Rokat chat: channels, voice rooms, members, and reactions" width="80%"></a>
  <br><sub>Rokat interface. Nox theme</sub>
</p>

## Features

- **Voice** High-quality audio processing with AI-powered features for clear, comfortable conversations
- **Streaming** High-quality screen sharing and camera streaming with hardware acceleration and minimal impact on your PC's performance
- **Chat** Text channels, topics, formatting, emoji, reactions, polls, and attachments
- **Calls and messages** End-to-end encryption for messages and calls. Direct file transfers between PCs
- **Shared files** Store community files on the server or transfer them directly between users in private messages
- **Community** Roles, channel permissions, moderation, spam protection, bots, and webhooks
- **Privacy** Modern encryption protects all your traffic from ISPs and attackers
- **Customization** Light and dark themes, keyboard shortcuts, and a layout that adapts to any screen resolution

<table>
  <tr>
    <td width="50%" align="center"><a href=".github/readme/showcase/forum-nox.png"><img src=".github/readme/showcase/forum-nox.png" alt="Rokat forum in the Nox theme" width="100%"></a><br><b>Forums</b></td>
    <td width="50%" align="center"><a href=".github/readme/showcase/themes.png"><img src=".github/readme/showcase/themes.png" alt="Rokat light and dark themes" width="100%"></a><br><b>Themes</b></td>
  </tr>
  <tr>
    <td align="center"><a href=".github/readme/showcase/voice.png"><img src=".github/readme/showcase/voice.png" alt="Microphone processing settings, including AI noise suppression" width="100%"></a><br><b>Voice processing</b></td>
    <td align="center"><a href=".github/readme/showcase/stream.png"><img src=".github/readme/showcase/stream.png" alt="Rokat stream quality and codec settings" width="75%"></a><br><b>Stream quality</b></td>
  </tr>
</table>

## Getting started

1. Download the Windows ZIP from the [latest stable release](https://github.com/rokat-project/rokat-client/releases/latest)
2. Extract the entire archive and run `Rokat.exe`
3. Create a local profile and enter a `rokat://connect?…` invite link or the server address. Rokat will ask for a server password if required

**System requirements:**

Windows 10 version 2004 (build 19041) or later, x64

A processor with x86-64-v2 support, such as an Intel Core i7-920 or AMD FX-4100 or newer

[Client updates and rollback](UPDATES.md) · [Server installation guide](https://github.com/rokat-project/rokat-server/blob/master/README.md#installation) · [Client documentation](https://rokat.net/wiki.html?lang=en)

## Reporting a bug

Check [GitHub Issues](https://github.com/rokat-project/rokat-client/issues). Add to an existing report or [open a new issue](https://github.com/rokat-project/rokat-client/issues/new).

<details>
<summary>What to include in a bug report</summary>

1. A brief description of the problem
2. Client, server (if known), and Windows versions
3. Steps to reproduce the problem and how often it occurs
4. Expected and actual results, including the exact error message
5. Diagnostic data: **Settings → About → Diagnostics → Export**

</details>

## Acknowledgements

Thank you to everyone who builds and maintains the open source libraries behind Rokat!

<details>
<summary><strong>Client libraries</strong></summary>

<p align="center">
  <img src=".github/readme/open-source.svg" width="100%" alt="Rokat ♥ Open Source">
</p>

<table>
  <tr><th colspan="6">Interface and Windows</th></tr>
  <tr>
    <td colspan="2" width="320" align="center"><a href="https://avaloniaui.net/"><img src="https://raw.githubusercontent.com/AvaloniaUI/Avalonia/HEAD/build/Assets/Icon.png" alt="" height="40"><br><strong>Avalonia</strong></a><br><sub>Desktop interface</sub></td>
    <td colspan="2" width="320" align="center"><a href="https://github.com/CommunityToolkit/dotnet"><img src="https://raw.githubusercontent.com/CommunityToolkit/dotnet/HEAD/build/nuget.png" alt="" height="40"><br><strong>MVVM Toolkit</strong></a><br><sub>View models and commands</sub></td>
    <td colspan="2" width="320" align="center"><a title="Lucide.Avalonia" href="https://github.com/dme-compunet/Lucide.Avalonia"><img src="https://raw.githubusercontent.com/dme-compunet/Lucide.Avalonia/HEAD/res/logo/lucide-logo-nuget.png" alt="" height="40"><br><strong>Lucide</strong></a><br><sub>Avalonia icons</sub></td>
  </tr>
  <tr>
    <td colspan="2" width="320" align="center"><a href="https://github.com/dotnet/SkiaSharp"><img src="https://raw.githubusercontent.com/dotnet/SkiaSharp/HEAD/images/nuget.png" alt="" height="40"><br><strong>SkiaSharp</strong></a><br><sub>2D rendering</sub></td>
    <td colspan="2" width="320" align="center"><a href="https://github.com/wieslawsoltes/Svg.Skia"><img src="https://raw.githubusercontent.com/wieslawsoltes/Svg.Skia/HEAD/icon/SvgToPng.png" alt="" height="40"><br><strong>Svg.Skia</strong></a><br><sub>SVG images</sub></td>
    <td colspan="2" width="320" align="center"><a href="https://github.com/Live-Charts/LiveCharts2"><img src="https://raw.githubusercontent.com/Live-Charts/LiveCharts2/HEAD/icon.png" alt="" height="40"><br><strong>LiveCharts</strong></a><br><sub>Metric charts</sub></td>
  </tr>
  <tr>
    <td colspan="3" width="480" align="center"><a href="https://github.com/xoofx/markdig"><img src="https://raw.githubusercontent.com/xoofx/markdig/HEAD/img/markdig.png" alt="" height="40"><br><strong>Markdig</strong></a><br><sub>Markdown in messages</sub></td>
    <td colspan="3" width="480" align="center"><a href="https://github.com/danipen/TextMateSharp"><strong>TextMateSharp</strong></a><br><sub>Syntax highlighting</sub></td>
  </tr>
  <tr>
    <td colspan="3" width="480" align="center"><a href="https://github.com/microsoft/CsWin32"><strong>CsWin32</strong></a><br><sub>Windows API bindings</sub></td>
    <td colspan="3" width="480" align="center"><a title="Vortice.Direct3D11" href="https://github.com/amerkoleci/Vortice.Windows"><strong>Vortice</strong></a><br><sub>Screen capture with Direct3D 11</sub></td>
  </tr>
  <tr><th colspan="6">Voice and video</th></tr>
  <tr>
    <td colspan="2" width="320" align="center"><a href="https://miniaud.io/"><img src="https://miniaud.io/img/favicon.png" alt="" height="40"><br><strong>miniaudio</strong></a><br><sub>Audio capture and playback</sub></td>
    <td colspan="2" width="320" align="center"><a href="https://github.com/naudio/NAudio"><img src="https://raw.githubusercontent.com/naudio/NAudio/HEAD/naudio-icon.png" alt="" height="40"><br><strong>NAudio</strong></a><br><sub>System audio capture</sub></td>
    <td colspan="2" width="320" align="center"><a href="https://opus-codec.org/"><img src="https://opus-codec.org/assets/img/opus-logo.svg" alt="" height="40"><br><strong>Opus</strong></a><br><sub>Voice codec</sub></td>
  </tr>
  <tr>
    <td colspan="3" width="480" align="center"><a href="https://github.com/Sqhh99/webrtc-audio-processing"><img src="https://github.com/webrtc.png?size=64" alt="" height="40"><br><strong>WebRTC Audio Processing</strong></a><br><sub>Echo cancellation</sub></td>
    <td colspan="3" width="480" align="center"><a href="https://onnxruntime.ai/"><img src="https://raw.githubusercontent.com/microsoft/onnxruntime/HEAD/ORT_icon_for_light_bg.png" alt="" height="40"><br><strong>ONNX Runtime</strong></a><br><sub>Speech detection and denoising</sub></td>
  </tr>
  <tr>
    <td colspan="3" width="480" align="center"><a href="https://github.com/kekyo/FlashCap"><img src="https://raw.githubusercontent.com/kekyo/FlashCap/HEAD/Images/FlashCap.100.png" alt="" height="40"><br><strong>FlashCap</strong></a><br><sub>Camera capture</sub></td>
    <td colspan="3" width="480" align="center"><a href="https://github.com/pion/webrtc"><img src="https://github.com/pion.png?size=64" alt="" height="40"><br><strong>Pion WebRTC</strong></a><br><sub>Calls and screen sharing</sub></td>
  </tr>
  <tr>
    <td colspan="2" width="320" align="center"><a href="https://ffmpeg.org/"><img src="https://github.com/FFmpeg.png?size=64" alt="" height="40"><br><strong>FFmpeg</strong></a><br><sub>Video processing</sub></td>
    <td colspan="2" width="320" align="center"><a href="https://aomedia.googlesource.com/aom/"><img src="https://aomedia.org/apple-touch-icon.png" alt="" height="40"><br><strong>libaom</strong></a><br><sub>AV1 encoding</sub></td>
    <td colspan="2" width="320" align="center"><a href="https://github.com/cisco/openh264"><img src="https://www.openh264.org/images/logo.png" alt="" width="150"><br><strong>OpenH264</strong></a><br><sub>H.264 encoding</sub></td>
  </tr>
  <tr>
    <td colspan="3" width="480" align="center"><a href="https://www.videolan.org/vlc/libvlc.html"><img src="https://images.videolan.org/images/favicon-192.png" alt="" height="40"><br><strong>LibVLC</strong></a><br><sub>Media playback</sub></td>
    <td colspan="3" width="480" align="center"><a href="https://github.com/videolan/libvlcsharp"><img src="https://raw.githubusercontent.com/videolan/libvlcsharp/HEAD/src/assets/icon.png" alt="" height="40"><br><strong>LibVLCSharp</strong></a><br><sub>LibVLC bindings for .NET</sub></td>
  </tr>
  <tr><th colspan="6">Communication and data</th></tr>
  <tr>
    <td colspan="3" width="480" align="center"><a href="https://www.nuget.org/packages/Microsoft.AspNetCore.SignalR.Client"><img src="https://raw.githubusercontent.com/dotnet/brand/HEAD/logo/dotnet-logo.png" alt="" height="40"><br><strong>SignalR Client</strong></a><br><sub>Real-time events</sub></td>
    <td colspan="3" width="480" align="center"><a href="https://github.com/gorilla/websocket"><img src="https://github.com/gorilla.png?size=64" alt="" height="40"><br><strong>Gorilla WebSocket</strong></a><br><sub>WebSocket connections</sub></td>
  </tr>
  <tr>
    <td colspan="3" width="480" align="center"><a href="https://www.nuget.org/packages/Microsoft.Extensions.Http.Resilience"><img src="https://raw.githubusercontent.com/dotnet/brand/HEAD/logo/dotnet-logo.png" alt="" height="40"><br><strong>HTTP Resilience</strong></a><br><sub>HTTP retries</sub></td>
    <td colspan="3" width="480" align="center"><a href="https://www.nuget.org/packages/System.Threading.RateLimiting"><img src="https://raw.githubusercontent.com/dotnet/brand/HEAD/logo/dotnet-logo.png" alt="" height="40"><br><strong>Rate Limiting</strong></a><br><sub>Rate limits for game messages</sub></td>
  </tr>
  <tr>
    <td colspan="3" width="480" align="center"><a href="https://github.com/matrix-org/vodozemac"><img src="https://raw.githubusercontent.com/matrix-org/vodozemac/5abed59d92e8a8255cb7c7464ba75d021dbe12f7/contrib/zemi.png" alt="" height="40"><br><strong>vodozemac</strong></a><br><sub>Direct message encryption</sub></td>
    <td colspan="3" width="480" align="center"><a href="https://serde.rs/"><img src="https://github.com/serde-rs.png?size=64" alt="" height="40"><br><strong>Serde</strong></a> · <a href="https://github.com/serde-rs/json"><strong>serde_json</strong></a><br><sub>JSON serialization</sub></td>
  </tr>
  <tr>
    <td colspan="3" width="480" align="center"><a href="https://github.com/marshallpierce/rust-base64"><strong>base64</strong></a><br><sub>Binary data encoding</sub></td>
    <td colspan="3" width="480" align="center"><a href="https://serilog.net/"><img src="https://raw.githubusercontent.com/serilog/serilog/HEAD/assets/icon.png" alt="" height="40"><br><strong>Serilog</strong></a><br><sub>Diagnostic logs</sub></td>
  </tr>
</table>

<p align="center"><sub><a href="THIRD-PARTY-NOTICES.txt">Third-party licenses and notices</a></sub></p>

</details>

---

<p align="center">
  <a href="https://github.com/rokat-project/rokat-server/blob/master/README.md"><img src=".github/readme/showcase/server.en.svg" alt="Host a server" height="34"></a>
  <a href="https://rokat.net/wiki.html?lang=en"><img src=".github/readme/showcase/wiki.en.svg" alt="Documentation" height="34"></a>
  <a href="https://rokat.net/?lang=en"><img src=".github/readme/showcase/site.en.svg" alt="Rokat website" height="34"></a>
</p>
<p align="center"><a href="LICENSE">Rokat License</a>
</p>
