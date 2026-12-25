<p align="center">
  <img src="Raven/Assets/Raven.ico" alt="Raven Logo" width="128" height="128">
</p>

<h1 align="center">Raven</h1>

<p align="center">
  <b>A free, open-source alternative Microsoft Store client for Windows</b>
</p>

<p align="center">
  <b>English</b> | <a href="README.tr.md">Türkçe</a>
</p>

<p align="center">
  <a href="https://github.com/mjishnu/Raven/releases"><img src="https://img.shields.io/github/v/release/mjishnu/Raven?style=flat-square&color=blue" alt="GitHub Release"></a>
  <a href="https://github.com/mjishnu/Raven/blob/main/LICENSE"><img src="https://img.shields.io/github/license/mjishnu/Raven?style=flat-square&color=green" alt="License"></a>
  <a href="https://github.com/mjishnu/Raven/stargazers"><img src="https://img.shields.io/github/stars/mjishnu/Raven?style=flat-square" alt="Stars"></a>
  <a href="https://github.com/mjishnu/Raven/issues"><img src="https://img.shields.io/github/issues/mjishnu/Raven?style=flat-square" alt="Issues"></a>
  <a href="https://discord.gg/9eeN2Wve4T"><img src="https://img.shields.io/badge/dynamic/json?url=https%3A%2F%2Fdiscord.com%2Fapi%2Fv10%2Finvites%2F9eeN2Wve4T%3Fwith_counts%3Dtrue&query=%24.approximate_member_count&label=Discord&logo=discord&logoColor=white&color=5865F2&style=flat-square&suffix=%20members&cacheSeconds=3600" alt="Discord"></a>
</p>

---

Raven is a modern, native Windows application that serves as a fully-featured alternative to the Microsoft Store. It can do everything the official store does — **search, download, install, and update apps** — while also adding powerful capabilities like **sideloading external UWP/MSIX packages**, **exporting Store apps for offline use**, and **bandwidth-saving delta downloads**.

Built with **WinUI 3** and **.NET 11**, Raven delivers a clean, fluent UI that feels right at home on Windows 10 and 11.

<img width="996" height="543" alt="raven" src="https://github.com/user-attachments/assets/40229b36-df5e-419d-aea7-ca374f6e2108" />

## ✨ Features

### 🔍 Search & Browse
- **Store Search** — search the Microsoft Store catalog directly from the title bar with real-time auto-suggest (including app icons and titles).
- **Advanced Search** — filter and query apps with more granular control over results.
- **App Details** — full app detail pages with descriptions, screenshots, version info, and dependency listings.
- **Market & Language Selection** — browse the Store as it appears in any region/language combination.

### ⬇️ Downloads & Export
- **Download Store Apps** — download any app package directly from Microsoft's CDN for offline installation or archival.
- **Delta Downloads** — save bandwidth with intelligent block-level delta downloads. Only changed blocks are fetched using BlockMap diffing, drastically reducing download sizes for updates.
- **Export Packages** — download `.appx`, `.msix`, `.appxbundle`, and `.msixbundle` files for external use, backup, or redistribution to other machines.
- **Download Manager** — a full download queue with progress tracking, cancellation/retry, and status animations.

### 📦 Install & Sideload
- **Install Store Apps** — install downloaded packages directly, just like the Microsoft Store.
- **Sideload External Packages** — install `.appx`, `.msix`, `.appxbundle`, or `.msixbundle` files from anywhere — not just the Store. Drag-and-drop or browse to select.
- **Dependency Resolution** — automatic detection and installation of required framework dependencies.
- **Force Install** — option to forcibly reinstall or downgrade packages when a newer version is already present.

### 🔄 Updates
- **Update Checking** — scans all installed Store-signed packaged apps and compares them against the latest available versions.
- **Delta Updates** — applies block-level differential updates to minimize download sizes.
- **Batch & Individual Updates** — update all apps at once or pick and choose which ones to update.
- **Version Comparison** — intelligently determines the latest available version per architecture and OS build.

### ⚙️ General
- **Unpackaged Deployment** — runs as a standalone `.exe` without requiring MSIX packaging or Windows App Installer.
- **Theme Support** — light, dark, and system-default themes with seamless switching.
- **Structured Logging** — separate log files for runtime events, installations, and crashes via Serilog.
- **Localization-Ready** — UI strings use a resource-based localization system (`x:Uid`).
- **Self-Update Check** — checks GitHub for newer releases of Raven itself.

##  🛑 System requirements

- **Windows 10** Version 2004, Build 19041+
- [**Windows App SDK Runtime**](https://learn.microsoft.com/en-us/windows/apps/windows-app-sdk/downloads#windows-app-sdk) (Not needed for self-contained)

## 🌐 How to Run
#### 1. Releases
- Satisfy all [system requirements](#-system-requirements) (excluding the runtime if running the self-contained version)
- Download the latest version of Raven from [releases](https://github.com/mjishnu/Raven/releases) according to your system architecture.
- Extract the contents of the zip and run `raven.exe`.
- If you encounter a false antivirus positive, download `raven_cert.zip` from [releases](https://github.com/mjishnu/Raven/releases), extract the contents and install `raven.cer` or run `install_raven_cert.bat`.

#### 2. Winget
- Install [winget](https://learn.microsoft.com/en-us/windows/package-manager/winget/) and run
```ps1
winget install mjishnu.raven
```
- If you encounter a false antivirus positive, download `raven_cert.zip` from [releases](https://github.com/mjishnu/Raven/releases), extract the contents and install `raven.cer` or run `install_raven_cert.bat`.
- Search for the `raven` in startmenu and run

### ▶️ Video Guide
[<img width="996" height="543" alt="IMM-WZsVCt5_E" src="https://github.com/user-attachments/assets/80fd984c-8587-49a0-ae13-07bee72d9a9d" />
](https://www.youtube.com/watch?v=ZX__BaD6kr0)


## 🏗️ Architecture

Raven follows the **MVVM pattern** and uses dependency injection via `Microsoft.Extensions.Hosting`.

```
Raven.slnx
├── Raven/                    # WinUI app: views, view models and UI adapters
│   ├── Hosting/              # RavenHost, logging and crash handling
│   ├── Contracts/Services/   # Dialog, dispatcher, navigation, updater contracts
│   ├── Services/             # UI state, dialogs, navigation and process launch
│   ├── Helpers/              # Pickers, resource lookup and visual helpers
│   ├── Models/               # AppInfo, DownloadItem, UpdateItem, UpdateSection
│   ├── Views/                # Pages, shared controls and dialogs
│   ├── ViewModels/           # Page state and commands
│   └── Strings/              # English, Hungarian, Korean and Turkish resources
├── Raven.Core/               # Catalog, downloads, deployment, jobs, persistence,
│                             # platform, typed settings and update discovery
├── Raven.Tests/              # Core tests and explicitly linked UI-free adapters
├── Raven.Updater/            # NativeAOT WinExe; asInvoker, copy-only elevation
└── StoreListings/            # Store API client submodule; referenced by Core
```

### Key Dependencies

| Package | Purpose |
|---|---|
| Windows App SDK component packages | WinUI 2.7.0, Foundation 2.7.0; Runtime 2.7.0 in framework mode |
| [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) | MVVM source generators & helpers |
| [WinUIEx](https://github.com/dotMorten/WinUIEx) | Window management extensions |
| Microsoft.Extensions.Hosting | Validated DI composition in RavenHost |
| [Serilog](https://serilog.net/) | Structured logging; direct reference retains the trimming switch |
| [StoreListings](https://github.com/mjishnu/StoreListings) | Microsoft Store API wrapper (submodule) |

Core owns the former download, block-map, version and installation helpers. One `PackageJobRunner` serves product and batch jobs; the app supplies UI/platform adapters. `Downloader` and XAML Behaviors were removed. Settings currently uses stock controls; there is no SettingsControls dependency. Package versions are centralized in [Directory.Packages.props](Directory.Packages.props).
## 📋 Build Prerequisites

- **.NET 11 SDK**
- **Visual Studio 2026** with the following workloads:
  - .NET Desktop Development
  - Windows App SDK / WinUI Development
  - Windows 10 SDK (26100)
  - Desktop development with C++ (the MSVC linker is needed to publish, since Raven publishes as NativeAOT)

## 🚀 Getting Started

### 1. Clone the Repository

```bash
git clone --recurse-submodules https://github.com/mjishnu/Raven.git
cd Raven
```

> If you've already cloned without `--recurse-submodules`, initialize the submodule manually:
> ```bash
> git submodule update --init --recursive
> ```

### 2. Build & Run

**From Visual Studio:**
1. Open `Raven.slnx`
2. Set `Raven` as the startup project
3. Select your target platform (`x64`, `x86`, or `arm64`)
4. Press **F5** to build and run

**From the command line:**
```bash
dotnet build Raven.slnx -c Debug -p:Platform=x64
dotnet run --project Raven -c Debug
```

### Supported Platforms

| Architecture | Status |
|---|---|
| x64 | ✅ Supported |
| x86 | ✅ Supported |
| ARM64 | ✅ Supported |

## 🤝 Contributing

Contributions are welcome! Here's how you can help:

1. **Fork** the repository
2. **Create a branch** for your feature or fix (`git checkout -b feature/my-feature`)
3. **Commit** your changes (`git commit -m "Add my feature"`)
4. **Push** to your branch (`git push origin feature/my-feature`)
5. **Open a Pull Request**

### 🌍 Translating Raven

All of Raven's text lives in one file per language, `Raven/Strings/<language>/Resources.resw`. You don't need to write any code to translate it.

**Improve an existing language:** edit its `Resources.resw`, then follow steps 4 and 5 below.

**Add a new language:**

1. **Copy** the `Raven/Strings/en-us` folder and rename the copy to your [language tag](https://learn.microsoft.com/en-us/windows/apps/publish/publish-your-app/msix/app-package-requirements#supported-languages), such as `de-DE` or `pt-BR`.
2. **Translate** the text inside each `<value>` in your copy of `Resources.resw`. Any text editor works, and so does the resource editor in Visual Studio.
   ```xml
   <data name="BackgroundWork_BackToRaven" xml:space="preserve">
     <value>Zurück zu Raven</value>
   </data>
   ```
   - Don't change, add or remove any `name`.
   - Keep placeholders such as `{0}` and `{1}`. You can move them to where they fit in your sentence.
   - Keep line breaks, and write `&` as `&amp;` and `<` as `&lt;`.
3. **Add your folder name** to the language list in [ResourceTests.cs](Raven.Tests/Localization/ResourceTests.cs), keeping the list in alphabetical order.
4. **Check it.** This test reports any missing or extra strings:
   ```bash
   dotnet test --project Raven.Tests/Raven.Tests.csproj -p:CI=true -- --filter-class "*ResourceTests"
   ```
   To see your translation in the app, [build and run Raven](#-getting-started), choose your language in **Settings → Language** and restart Raven.
5. **Open a pull request** and select the `translation` label.

You can also translate this README: copy it to `README.<language>.md` (for example `README.de.md`) and add a link to it at the top of `README.md`.

### Code Style

- Use `x:Uid`-based localized strings in XAML — no hardcoded text
- Follow existing MVVM patterns and DI conventions

## ⭐ Acknowledgements

- [StoreListings](https://github.com/dongle-the-gadget/StoreListings) for the Microsoft Store API wrapper.
- [Alt App Installer](https://github.com/mjishnu/alt-app-installer) the predecessor to this project.

## 📜 License

This project is licensed under the **Apache License 2.0** — see the [LICENSE](LICENSE) file for details.
