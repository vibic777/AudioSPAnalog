# Third-party components

- NAudio 2.2.1: MIT License. Source: https://github.com/naudio/NAudio
- Microsoft.Extensions.Hosting.WindowsServices 10.0.0: MIT License. Source: https://github.com/dotnet/runtime
- FFmpeg 9.0.2 essentials Windows x64 build from Gyan Doshi is bundled in the GUI executable as an embedded resource. This static build includes `libmp3lame` and is licensed under GNU GPL v3. The complete license and build README are embedded in the GUI executable; copies are kept in `gui/ffmpeg/`. Build page: https://www.gyan.dev/ffmpeg/builds/ . FFmpeg source commit: https://github.com/FFmpeg/FFmpeg/commit/946fcce07b . Archive SHA-256: `60f467265b1e312373dbcd92200c2618a74850f98d3d078e94296bb3fa2047ba`. The bundled build uses additional libraries; see its embedded README for the build configuration and respective library licenses. Corresponding source and build materials are available from the linked FFmpeg/Gyan sources.
- Analogue projects and their licenses are listed in [docs/ANALOGUES.md](docs/ANALOGUES.md). No third-party executable is bundled here.
