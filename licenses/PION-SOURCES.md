# Pion media runtime sources

**English** · [Русский](https://github.com/rokat-project/rokat-client/blob/master/licenses/PION-SOURCES.ru.md)

The portable ZIP contains the Rokat Pion bridge and its media runtime binaries,
license notices, and `SOURCES.txt`. It does not contain upstream source archives.
That file records each source URL, version or commit, and SHA-256 digest. Verify
the digest after downloading a source archive before building from it.

The FFmpeg shared libraries are built from FFmpeg 9.1 with the pinned NVIDIA
Video Codec SDK headers (12.1.14.0) and AMD AMF headers (1.5.3).
The native wrapper is under `src/Rokat.Media/Pion/video`. The OpenH264 2.7.0 build
enables runtime-dispatched x86 SIMD. The FFmpeg, OpenH264, and wrapper builds
use the x86-64-v2 baseline; AVX and AVX2 routines are selected at runtime on
compatible CPUs. Exact commits, source URLs and source archive hashes for all
runtime inputs are listed in `SOURCES.txt`.

The media wrapper dynamically links FFmpeg's avcodec, avutil and swscale,
libaom, dav1d and OpenH264. It uses libaom and OpenH264 directly for software
encoding; FFmpeg provides color conversion, AV1 decoding through dav1d and
H.264 decoding. Hardware encoders include `av1_nvenc`, `av1_amf`, `av1_mf`,
`h264_nvenc`, `h264_amf` and `h264_mf`. NVENC and AMF load their vendor runtime
dynamically. The portable package does not include vendor driver runtimes;
without compatible hardware, the client uses software encoding.

## Rebuild and relink

Use the Rokat revision and source versions recorded in `SOURCES.txt`.
To reproduce the FFmpeg and OpenH264 settings for the versions above, copy
[`build-pion-ffmpeg.sh`](https://github.com/rokat-project/rokat-client/blob/f203708239cce767061db4d7cc58b49a3d83e28f/scripts/release/build-pion-ffmpeg.sh),
[`build-pion-openh264.sh`](https://github.com/rokat-project/rokat-client/blob/f203708239cce767061db4d7cc58b49a3d83e28f/scripts/release/build-pion-openh264.sh)
and [`prepare-pion-runtime.ps1`](https://github.com/rokat-project/rokat-client/blob/f203708239cce767061db4d7cc58b49a3d83e28f/scripts/release/prepare-pion-runtime.ps1)
into `scripts/release` in your copy of the matching Rokat sources.
The archived script reads its instructions from the same directory. Copy
`licenses/PION-SOURCES.md` there alongside the three scripts.
With PowerShell 7.4+, Git for Windows, MSVC x64 and the Windows SDK installed,
run `./scripts/release/prepare-pion-runtime.ps1 -PrepareRuntime` there to verify
the source archives and rebuild the libraries with Zig 0.15.2 and NASM 2.16.03.
The Pion bridge uses Go 1.27.3.

To replace the LGPL FFmpeg libraries, rebuild the shared libraries with the
same recipe and place compatible DLLs beside `rokat_video.dll` under
`libs/pion/`.
To replace OpenH264, rebuild its shared DLL from the pinned source with the
same SIMD settings. The MSYS2 libraries are supplied as UCRT64 binaries; their
source package URLs and hashes are included in `SOURCES.txt`, where available.
Preserve the license notices under `licenses/` when replacing any library.
