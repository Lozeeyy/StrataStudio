# Strata Studio

A native Windows desktop AI IDE & agentic coding workspace built with .NET 9 (WinForms + WebView2) and designed for local GGUF inference (`llama.cpp` & `RustingStrata`), MCP tool integrations, and long-context autonomous workflows.

## Key Features

- **Local GGUF Model Engine & Presets**: Supports hardware-aware inference presets with up to **1M (`1,048,576`) context window**, live sampling controls (`Temperature`, `Top P`, `Top K`, `Min P`, `Repeat Penalty`, `Presence Penalty`, `DRY Multiplier`, `Thinking Budget`), and instant model **Eject** & local model management inside **Settings → Models**.
- **Project-Scoped & Scratch Conversations**:
  - **Project Chats (`+ Project`)**: Saved directly inside each linked project folder at `<ProjectFolder>\.strata\chats\<id>.json` and automatically re-discovered when reopening or linking the project folder.
  - **Separate Scratch Chats (`+ Scratch`)**: Saved independently inside the default harness scratch workspace (`~\StrataWorkspace\.strata\chats\<id>.json`).
- **Agentic Harness & Tooling**:
  - Built-in **Filesystem**, **Shell**, **Patch/Edit**, **Skills**, **Workflows**, and **Model Context Protocol (MCP)** tool execution with diff previews and auto/manual approval controls.
  - Automatic context compaction & clean handover summaries for long coding sessions.
- **Model Explorer & Optimizer**: Search and download GGUF models from Hugging Face, inspect VRAM/RAM fit, and auto-optimize inference settings for your GPU/CPU.

## Requirements

- **Windows 10 / 11 (x64)**
- **.NET 9 SDK** (for building from source)
- **Microsoft Edge WebView2 Runtime** (pre-installed on Windows 11)
- A local inference server binary (`llama-server.exe` or `rustingstrata.exe`) and `.gguf` model files configured in **Settings** or downloaded via **Explore Models** (no proprietary binaries or model weights are bundled in this repo).

## Build & Run

```powershell
# Clone the repository
git clone https://github.com/Lozeeyy/StrataStudio.git
cd StrataStudio

# Restore and run in Debug mode
dotnet run

# Or publish a standalone Release build
dotnet publish -c Release -o .\publish
```

## Storage Layout

- **App Settings, Presets & Cache**: `%LOCALAPPDATA%\rusting_strata\studio\`
- **Project Conversations**: `<ProjectFolder>\.strata\chats\<chatId>.json`
- **Scratch Conversations**: `%USERPROFILE%\StrataWorkspace\.strata\chats\<chatId>.json`

## License

[MIT](LICENSE)
