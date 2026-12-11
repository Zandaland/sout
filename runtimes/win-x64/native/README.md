# Bundled Native Speech Runtime (win-x64)

Place `transcribe.dll` and its companion `ggml*.dll` binaries here to bundle the GGUF speech runtime directly inside Sout's build and installer output (`runtimes/win-x64/native/`).

`Sout.App.csproj` automatically copies any `*.dll` files in this folder into the build and publish output, and `TranscribeCppEngine.FindRuntimeDll()` prioritizes app-local DLLs before external fallback paths.
