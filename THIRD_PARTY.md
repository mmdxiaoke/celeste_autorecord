# Third-party software

The project source is MIT licensed. Celeste and Everest game binaries are referenced during compilation and are not included in the package.

The local full package contains an existing Windows FFmpeg build selected during packaging. FFmpeg and its codec libraries have their own licenses; they are separate executables, not part of the MIT grant. The selected build's license and configuration are included under `tools/FFmpeg-LICENSE.txt` and `tools/FFmpeg-build.txt`.

- FFmpeg: https://ffmpeg.org/ and https://github.com/FFmpeg/FFmpeg
- Windows build project: https://github.com/BtbN/FFmpeg-Builds
- x264: https://www.videolan.org/developers/x264.html
- Everest API: https://github.com/EverestAPI/Everest

The initial local package uses FFmpeg `N-127233-g452820cba6-20261007`, with GPL and version 3 enabled. Build without media using `scripts/Build.ps1 -WithoutMedia` to supply your own compatible FFmpeg installation instead.

Version 0.3.0 also bundles a private Windows x64 .NET 8 runtime for the independent worker and recovery CLI. Its MIT license and third-party notices are under `tools/runtime/LICENSE.txt` and `tools/runtime/ThirdPartyNotices.txt`. Source: https://github.com/dotnet/runtime. No .NET SDK or game runtime binaries are distributed.
