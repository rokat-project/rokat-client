# Исходники медиакомпонентов Pion

[English](PION-SOURCES.md) · **Русский**

Portable ZIP содержит мост Rokat Pion, нативные медиабиблиотеки, уведомления
о лицензиях и `SOURCES.txt`. Архивов исходников сторонних компонентов в нём нет.
В `SOURCES.txt` указаны URL, версии или ревизии и хеши SHA-256 каждого источника.
После скачивания архива исходников сверьте хеш перед сборкой.

Динамические библиотеки FFmpeg собираются из FFmpeg 9.1 с закреплёнными
заголовками NVIDIA Video Codec SDK (12.1.14.0) и AMD AMF (1.5.3).
Исходники нативной обёртки находятся в `src/Rokat.Media/Pion/video`. Сборка OpenH264 2.7.0
использует x86 SIMD с выбором во время работы. FFmpeg, OpenH264 и обёртка
собираются с базовым набором инструкций x86-64-v2; AVX и AVX2 выбираются
во время работы на совместимых процессорах. Точные ревизии, URL исходников
и хеши архивов всех компонентов указаны в `SOURCES.txt`.

Медиаобёртка динамически связывается с avcodec, avutil и swscale из FFmpeg,
а также libaom, dav1d и OpenH264. Для программного кодирования libaom и OpenH264
используются напрямую. FFmpeg обеспечивает преобразование цвета, декодирование AV1
через dav1d и декодирование H.264. Аппаратные кодировщики: `av1_nvenc`,
`av1_amf`, `av1_mf`, `h264_nvenc`, `h264_amf` и `h264_mf`.
NVENC и AMF динамически загружают библиотеки производителя. Portable-комплект
не включает библиотеки драйверов; без совместимого оборудования клиент
использует программное кодирование.

## Повторная сборка и перелинковка

Используйте точную ревизию Rokat и версии исходников из `SOURCES.txt`.
Чтобы воспроизвести параметры сборки указанных версий FFmpeg и OpenH264, скопируйте
[`build-pion-ffmpeg.sh`](https://github.com/rokat-project/rokat-client/blob/f203708239cce767061db4d7cc58b49a3d83e28f/scripts/release/build-pion-ffmpeg.sh),
[`build-pion-openh264.sh`](https://github.com/rokat-project/rokat-client/blob/f203708239cce767061db4d7cc58b49a3d83e28f/scripts/release/build-pion-openh264.sh)
и [`prepare-pion-runtime.ps1`](https://github.com/rokat-project/rokat-client/blob/f203708239cce767061db4d7cc58b49a3d83e28f/scripts/release/prepare-pion-runtime.ps1)
в `scripts/release` своей копии исходников Rokat.
Архивный скрипт ищет инструкцию рядом с собой. Скопируйте туда же
файл `licenses/PION-SOURCES.md` из исходников клиента.
На Windows с PowerShell 7.4+, Git for Windows, MSVC x64 и Windows SDK
выполните из корня этих исходников `./scripts/release/prepare-pion-runtime.ps1 -PrepareRuntime`.
Скрипт проверит архивы исходников и пересоберёт библиотеки с Zig 0.15.2 и
NASM 2.16.03. Мост Pion использует Go 1.27.3.

Для замены LGPL-библиотек FFmpeg пересоберите динамические библиотеки по тем же
правилам и разместите совместимые DLL рядом с `rokat_video.dll` в `libs/pion/`.
Для замены OpenH264 пересоберите DLL из закреплённых исходников с теми же
настройками SIMD. Библиотеки MSYS2 поставляются как бинарники UCRT64;
URL пакетов исходников и их хеши указаны в `SOURCES.txt`, если доступны.
При замене любой библиотеки сохраняйте уведомления из `licenses/`.
