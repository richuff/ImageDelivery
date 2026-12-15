# Third-party components

- SkiaSharp 3.119.1 and SkiaSharp.NativeAssets.Win32 3.119.1: MIT; native components include additional third-party licenses.
- Microsoft .NET 10 runtime: MIT and included third-party notices.

The publishing script copies the actual license and notice files from the restored packages into the release `licenses/` directory. These notices form part of the distributed product and must accompany the EXE. NuGet restores other platform metadata transitively; only Windows x64 native/runtime assets are published.
