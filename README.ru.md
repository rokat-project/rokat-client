# ![Rokat Client](.github/readme/cover.svg)

<p align="center">
  <strong>Бесплатный мессенджер для общения на собственном сервере</strong><br>
  Без регистрации, без сбора данных, без рекламы, без проверки возраста, децентрализовано
</p>

<p align="center"><a href="README.md">🇬🇧 English</a> · <strong>🇷🇺 Русский</strong></p>

<p align="center">
  <a href="https://github.com/rokat-project/rokat-client/releases/latest"><img src=".github/readme/download-windows.ru.svg" alt="Скачать для Windows" height="34"></a>&nbsp;
  <a href="https://app.lava.top/xralex?tabId=donate"><img src=".github/readme/support.ru.svg" alt="Поддержать Rokat" height="34"></a>
  <br><sub><a href="https://github.com/rokat-project/rokat-client/releases/latest"><b>Скачать</b></a> · <a href="#если-вы-нашли-ошибку">Сообщить об ошибке</a></sub>
  <br><sub>Rokat живёт только благодаря вашим пожертвованиям. Спасибо!</sub>
</p>


<p align="center">
  <a href=".github/readme/showcase/chat-nox.png"><img src=".github/readme/showcase/chat-nox.png" alt="Чат Rokat: каналы, голосовые комнаты, участники и реакции" width="80%"></a>
  <br><sub>Интерфейс Rokat. Тема Nox</sub>
</p>

## Возможности

- **Голос** Качественная обработка звука для приятного общения с ИИ функциями
- **Трансляции** Демонстрация экрана или камеры в высоком качестве с минимальным использовнием ресурсов вашего ПК с аппаратным ускорением
- **Чат** Текстовые каналы, темы, форматирование, эмодзи, реакции, опросы, вложения
- **Звонки и сообщения** Сквозное шифрование переписки и звонков. Прямая передача файлов между ПК
- **Общие файлы** Храните файлы сообщества на сервере или передавайте их напрямую между участниками в личных сообщениях
- **Сообщество** Роли, права на каналы, модерация, защита от спама, боты и вебхуки
- **Приватность** Весь ваш трафик скрыт от провайдера и злоумышленников благодаря современным методам шифрования всего трафика
- **Костомизация** Светлые и тёмные темы, горячие клавиши, адативно под любое разрешение

<table>
  <tr>
    <td width="50%" align="center"><a href=".github/readme/showcase/forum-nox.png"><img src=".github/readme/showcase/forum-nox.png" alt="Форум Rokat в теме Nox" width="100%"></a><br><b>Форумы</b></td>
    <td width="50%" align="center"><a href=".github/readme/showcase/themes.png"><img src=".github/readme/showcase/themes.png" alt="Каталог светлых и тёмных тем Rokat" width="100%"></a><br><b>Темы оформления</b></td>
  </tr>
  <tr>
    <td align="center"><a href=".github/readme/showcase/voice.png"><img src=".github/readme/showcase/voice.png" alt="Настройки обработки микрофона, включая ИИ-шумоподавление" width="100%"></a><br><b>Обработка голоса</b></td>
    <td align="center"><a href=".github/readme/showcase/stream.png"><img src=".github/readme/showcase/stream.png" alt="Выбор качества и кодека трансляции Rokat" width="75%"></a><br><b>Качество трансляции</b></td>
  </tr>
</table>

## Начало работы

1. Скачайте ZIP для Windows из [последнего стабильного выпуска](https://github.com/rokat-project/rokat-client/releases/latest).
2. Распакуйте архив целиком и запустите `Rokat.exe`
3. Создайте локальный профиль и введите ссылку-приглашение `rokat://connect?…` или адрес сервера. Если нужен пароль сервера, приложение его запросит

**Системные требования:** 

Windows 10 версии 2004 (сборка 19041) или новее, x64

Процессор с поддержкой x86-64-v2 начиная с процессоров Intel Core i7-920 или AMD FX-4100

[Обновление и откат клиента](UPDATES.ru.md) · [Руководство по установке сервера](https://github.com/rokat-project/rokat-server/blob/master/README.ru.md#установка) · [Справка по клиенту](https://rokat.net/wiki.html?lang=ru)

## Если вы нашли ошибку

Проверьте [GitHub Issues](https://github.com/rokat-project/rokat-client/issues) Дополните существующий отчёт или [создайте новую задачу](https://github.com/rokat-project/rokat-client/issues/new)

<details>
<summary>Что указать в отчёте об ошибке</summary>

1. Краткое описание проблемы
2. Версии клиента, сервера (если известна) и Windows
3. Шаги воспроизведения, частота возникновения
4. Ожидаемый и фактический результат, точный текст ошибки
5. Диагностические данные: **Настройки → О приложении → Диагностика → Экспорт**. Перед отправкой проверьте ZIP

</details>

## Благодарности

Спасибо всем, кто создаёт и поддерживает библиотеки с открытым исходным кодом, на которых построен Rokat!

<details>
<summary><strong>Библиотеки клиента</strong></summary>

<p align="center">
  <img src=".github/readme/open-source.svg" width="100%" alt="Rokat ♥ Open Source">
</p>

<table>
  <tr><th colspan="6">Интерфейс и Windows</th></tr>
  <tr>
    <td colspan="2" width="320" align="center"><a href="https://avaloniaui.net/"><img src="https://raw.githubusercontent.com/AvaloniaUI/Avalonia/HEAD/build/Assets/Icon.png" alt="" height="40"><br><strong>Avalonia</strong></a><br><sub>Интерфейс клиента</sub></td>
    <td colspan="2" width="320" align="center"><a href="https://github.com/CommunityToolkit/dotnet"><img src="https://raw.githubusercontent.com/CommunityToolkit/dotnet/HEAD/build/nuget.png" alt="" height="40"><br><strong>MVVM Toolkit</strong></a><br><sub>Данные и команды</sub></td>
    <td colspan="2" width="320" align="center"><a title="Lucide.Avalonia" href="https://github.com/dme-compunet/Lucide.Avalonia"><img src="https://raw.githubusercontent.com/dme-compunet/Lucide.Avalonia/HEAD/res/logo/lucide-logo-nuget.png" alt="" height="40"><br><strong>Lucide</strong></a><br><sub>Иконки для Avalonia</sub></td>
  </tr>
  <tr>
    <td colspan="2" width="320" align="center"><a href="https://github.com/dotnet/SkiaSharp"><img src="https://raw.githubusercontent.com/dotnet/SkiaSharp/HEAD/images/nuget.png" alt="" height="40"><br><strong>SkiaSharp</strong></a><br><sub>2D-графика</sub></td>
    <td colspan="2" width="320" align="center"><a href="https://github.com/wieslawsoltes/Svg.Skia"><img src="https://raw.githubusercontent.com/wieslawsoltes/Svg.Skia/HEAD/icon/SvgToPng.png" alt="" height="40"><br><strong>Svg.Skia</strong></a><br><sub>Отрисовка SVG</sub></td>
    <td colspan="2" width="320" align="center"><a href="https://github.com/Live-Charts/LiveCharts2"><img src="https://raw.githubusercontent.com/Live-Charts/LiveCharts2/HEAD/icon.png" alt="" height="40"><br><strong>LiveCharts</strong></a><br><sub>Графики и метрики</sub></td>
  </tr>
  <tr>
    <td colspan="3" width="480" align="center"><a href="https://github.com/xoofx/markdig"><img src="https://raw.githubusercontent.com/xoofx/markdig/HEAD/img/markdig.png" alt="" height="40"><br><strong>Markdig</strong></a><br><sub>Markdown в сообщениях</sub></td>
    <td colspan="3" width="480" align="center"><a href="https://github.com/danipen/TextMateSharp"><strong>TextMateSharp</strong></a><br><sub>Подсветка кода</sub></td>
  </tr>
  <tr>
    <td colspan="3" width="480" align="center"><a href="https://github.com/microsoft/CsWin32"><strong>CsWin32</strong></a><br><sub>Доступ к Windows API</sub></td>
    <td colspan="3" width="480" align="center"><a title="Vortice.Direct3D11" href="https://github.com/amerkoleci/Vortice.Windows"><strong>Vortice</strong></a><br><sub>Захват экрана через Direct3D 11</sub></td>
  </tr>
  <tr><th colspan="6">Голос и видео</th></tr>
  <tr>
    <td colspan="2" width="320" align="center"><a href="https://miniaud.io/"><img src="https://miniaud.io/img/favicon.png" alt="" height="40"><br><strong>miniaudio</strong></a><br><sub>Запись и вывод звука</sub></td>
    <td colspan="2" width="320" align="center"><a href="https://github.com/naudio/NAudio"><img src="https://raw.githubusercontent.com/naudio/NAudio/HEAD/naudio-icon.png" alt="" height="40"><br><strong>NAudio</strong></a><br><sub>Захват системного звука</sub></td>
    <td colspan="2" width="320" align="center"><a href="https://opus-codec.org/"><img src="https://opus-codec.org/assets/img/opus-logo.svg" alt="" height="40"><br><strong>Opus</strong></a><br><sub>Кодек для передачи голоса</sub></td>
  </tr>
  <tr>
    <td colspan="3" width="480" align="center"><a href="https://github.com/Sqhh99/webrtc-audio-processing"><img src="https://github.com/webrtc.png?size=64" alt="" height="40"><br><strong>WebRTC Audio Processing</strong></a><br><sub>Подавление эха</sub></td>
    <td colspan="3" width="480" align="center"><a href="https://onnxruntime.ai/"><img src="https://raw.githubusercontent.com/microsoft/onnxruntime/HEAD/ORT_icon_for_light_bg.png" alt="" height="40"><br><strong>ONNX Runtime</strong></a><br><sub>Обнаружение речи и подавление шума</sub></td>
  </tr>
  <tr>
    <td colspan="3" width="480" align="center"><a href="https://github.com/kekyo/FlashCap"><img src="https://raw.githubusercontent.com/kekyo/FlashCap/HEAD/Images/FlashCap.100.png" alt="" height="40"><br><strong>FlashCap</strong></a><br><sub>Захват видео с камеры</sub></td>
    <td colspan="3" width="480" align="center"><a href="https://github.com/pion/webrtc"><img src="https://github.com/pion.png?size=64" alt="" height="40"><br><strong>Pion WebRTC</strong></a><br><sub>Звонки и трансляции</sub></td>
  </tr>
  <tr>
    <td colspan="2" width="320" align="center"><a href="https://ffmpeg.org/"><img src="https://github.com/FFmpeg.png?size=64" alt="" height="40"><br><strong>FFmpeg</strong></a><br><sub>Обработка видео</sub></td>
    <td colspan="2" width="320" align="center"><a href="https://aomedia.googlesource.com/aom/"><img src="https://aomedia.org/apple-touch-icon.png" alt="" height="40"><br><strong>libaom</strong></a><br><sub>Кодек AV1</sub></td>
    <td colspan="2" width="320" align="center"><a href="https://github.com/cisco/openh264"><img src="https://www.openh264.org/images/logo.png" alt="" width="150"><br><strong>OpenH264</strong></a><br><sub>Кодек H.264</sub></td>
  </tr>
  <tr>
    <td colspan="3" width="480" align="center"><a href="https://www.videolan.org/vlc/libvlc.html"><img src="https://images.videolan.org/images/favicon-192.png" alt="" height="40"><br><strong>LibVLC</strong></a><br><sub>Медиаплеер</sub></td>
    <td colspan="3" width="480" align="center"><a href="https://github.com/videolan/libvlcsharp"><img src="https://raw.githubusercontent.com/videolan/libvlcsharp/HEAD/src/assets/icon.png" alt="" height="40"><br><strong>LibVLCSharp</strong></a><br><sub>Интеграция LibVLC с .NET</sub></td>
  </tr>
  <tr><th colspan="6">Связь и данные</th></tr>
  <tr>
    <td colspan="3" width="480" align="center"><a href="https://www.nuget.org/packages/Microsoft.AspNetCore.SignalR.Client"><img src="https://raw.githubusercontent.com/dotnet/brand/HEAD/logo/dotnet-logo.png" alt="" height="40"><br><strong>SignalR Client</strong></a><br><sub>События в реальном времени</sub></td>
    <td colspan="3" width="480" align="center"><a href="https://github.com/gorilla/websocket"><img src="https://github.com/gorilla.png?size=64" alt="" height="40"><br><strong>Gorilla WebSocket</strong></a><br><sub>Соединения WebSocket</sub></td>
  </tr>
  <tr>
    <td colspan="3" width="480" align="center"><a href="https://www.nuget.org/packages/Microsoft.Extensions.Http.Resilience"><img src="https://raw.githubusercontent.com/dotnet/brand/HEAD/logo/dotnet-logo.png" alt="" height="40"><br><strong>HTTP Resilience</strong></a><br><sub>Повторные HTTP-запросы</sub></td>
    <td colspan="3" width="480" align="center"><a href="https://www.nuget.org/packages/System.Threading.RateLimiting"><img src="https://raw.githubusercontent.com/dotnet/brand/HEAD/logo/dotnet-logo.png" alt="" height="40"><br><strong>Rate Limiting</strong></a><br><sub>Лимиты запросов от игр</sub></td>
  </tr>
  <tr>
    <td colspan="3" width="480" align="center"><a href="https://github.com/matrix-org/vodozemac"><img src="https://raw.githubusercontent.com/matrix-org/vodozemac/5abed59d92e8a8255cb7c7464ba75d021dbe12f7/contrib/zemi.png" alt="" height="40"><br><strong>vodozemac</strong></a><br><sub>Шифрование личных сообщений</sub></td>
    <td colspan="3" width="480" align="center"><a href="https://serde.rs/"><img src="https://github.com/serde-rs.png?size=64" alt="" height="40"><br><strong>Serde</strong></a> · <a href="https://github.com/serde-rs/json"><strong>serde_json</strong></a><br><sub>Работа с JSON</sub></td>
  </tr>
  <tr>
    <td colspan="3" width="480" align="center"><a href="https://github.com/marshallpierce/rust-base64"><strong>base64</strong></a><br><sub>Кодирование двоичных данных</sub></td>
    <td colspan="3" width="480" align="center"><a href="https://serilog.net/"><img src="https://raw.githubusercontent.com/serilog/serilog/HEAD/assets/icon.png" alt="" height="40"><br><strong>Serilog</strong></a><br><sub>Журналы диагностики</sub></td>
  </tr>
</table>

<p align="center"><sub><a href="THIRD-PARTY-NOTICES.txt">Лицензии и уведомления сторонних проектов</a></sub></p>

</details>

---

<p align="center">
  <a href="https://github.com/rokat-project/rokat-server/blob/master/README.ru.md"><img src=".github/readme/showcase/server.ru.svg" alt="Развернуть сервер" height="34"></a>
  <a href="https://rokat.net/wiki.html?lang=ru"><img src=".github/readme/showcase/wiki.ru.svg" alt="Документация" height="34"></a>
  <a href="https://rokat.net/?lang=ru"><img src=".github/readme/showcase/site.ru.svg" alt="Rokat.net" height="34"></a>
<p align="center"><a href="LICENSE">Лицензия Rokat</a>
</p>
