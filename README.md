# NXModel

NXModel is a Windows asset browser for Identity V and other games that use compatible NetEase NeoX archives. Browse local game files, preview and export assets, and compare what changed between game updates. Game archives are opened read-only.

## Features

- **Archive browsing.** Open `.idx`, `.wpk`, `.npk`, and `.expk` archives. Browse folders across loaded packages, search by name, path, or hash, and keep multiple asset previews open. NXModel recovers filenames where possible and caches indexes for later sessions.
- **Textures, meshes, and animation.** Preview textures and 3D meshes. Supported Identity V meshes can display textures from the same archive or switch to wireframe. Supported animation clips offer playback, scrubbing, orbit controls, and a choice of compatible models and textures.
- **Audio playback.** Play WAV, MP3, Ogg Vorbis, and supported Wwise WEM files with seek and volume controls. Identity V audio can use event-derived names when the sound bank and local Wwise metadata identify the clip.
- **Python inspection.** Read highlighted Python source, decompile supported bytecode, and open a separate bytecode view. NXModel includes opcode profiles for tested Identity V builds and a tested Onmyoji `script3.idx` build. Decompiled source can be incomplete, and unknown opcodes can limit the output to bytecode.
- **Other formats.** Inspect highlighted HLSL, XML, and JSON, asset metadata, and raw bytes in the hex viewer. The Pseudocode tab can translate supported Direct3D shader instructions and list the contents of ICU data packages.
- **Export.** Export individual files or whole folders. Supported conversions include textures to PNG, meshes to OBJ, Wwise audio to Ogg Vorbis, and available Python source to `.py`.
- **Update tracking.** Take snapshots of an installation before and after updates. Filter added, removed, and modified assets by archive or search term. Open historical previews side by side or compare text and exact stored bytes when both versions are available.

## Open and browse archives

1. On first launch, click **Choose Install…** in the welcome window and select your game folder. Add more folders with **Directory > Choose Install…** and switch between them with **Directory > Switch Game**. To open an individual `.idx`, `.wpk`, `.npk`, or `.expk` file, use **Directory > Open Archive…**.
2. Double-click an archive in **Archives**, or choose **Packages > Load all**. Use **Folders** to navigate the archive tree and **Packages** to see assets directly in the selected folder.
3. Double-click an asset to open it in a tab. Use **Packages > Go to Path…** to jump to a known path. The mouse Back button returns to the previous folder. Press **Esc** to cancel a load or **Ctrl+F** to search asset names, paths, and hashes.
4. Right-click a Python asset for **View Bytecode**, or right-click a folder for **Export All**.

## Compare game updates

Open **Directory > Tracker…** and capture a baseline before updating the game. Capture another snapshot afterward, select the two snapshots, and open **View Diff** on an asset to inspect the change.

## Inspirations

- The archive and folder navigation, compact asset lists, and tabbed previews take inspiration from [FModel](https://github.com/4sval/FModel/wiki/Getting-Started).
- The dark interface palette and Python syntax colors take inspiration from Visual Studio Code's Dark 2026 theme. [VS Code theme design](https://code.visualstudio.com/blogs/2026/10/15/modern-ui)

## Libraries and credits

| Component | Role in NXModel |
| --- | --- |
| [AvalonEdit](https://github.com/icsharpcode/AvalonEdit) | WPF text editor for highlighted source, bytecode, and text diffs. |
| [NAudio](https://github.com/naudio/NAudio) and [NAudio.Vorbis](https://github.com/naudio/Vorbis) | Desktop audio playback and Ogg Vorbis decoding. |
| [NeoXtractor](https://github.com/NeoXtractor/NeoXtractor) | Archive readers, asset decoding, mesh and image conversion, and the Wwise conversion code used by the bundled worker. |
| [xdis](https://github.com/rocky/python-xdis) | Reads Python code objects and disassembles bytecode across Python versions. |
| [pycdc-rs](https://github.com/ejfkdev/pycdc/releases/tag/v0.8.4) | Reconstructs Python source from supported bytecode. The script header credits the Decompile++ project. [Original Decompile++](https://github.com/zrax/pycdc) |
| [ww2ogg](https://github.com/hcs64/ww2ogg) | Upstream project for NeoXtractor's Wwise Vorbis conversion port and bundled codebooks. |
| [PyInstaller](https://pyinstaller.org/en/stable/) | Packages the Python worker and dependencies as `NeoXCodec.exe`. |

The codec also uses NumPy, Pillow, `texture2ddecoder`, and `pymeshio` for asset processing. Its Python environment includes `lz4`, `zstandard`, `arc4`, `cryptography`, `pycryptodome`, `bitstring`, `flatbuffers`, `xxhash`, and `PySide6-Essentials` for NeoXtractor and its dependencies. See the [pinned Python requirements](Codec/requirements.txt) and the bundled [NeoXtractor license](Codec/bin/NeoXtractor-LICENSE.txt) and [ww2ogg notice](Codec/bin/ww2ogg-LICENSE.md).

## Cache

NXModel saves archive indexes and recovered paths in `cache\<game name>\`, next to `NXModel.exe`. A first load scans for filenames. Later opens reuse the saved index while the source files match. Assets without a recoverable name retain their hash.

`settings.json` next to `NXModel.exe` stores your saved game folders and the last selected installation.
Open **Settings** to remove a saved installation, set the initial export folder, or change source line numbers and the default Pseudocode tab behavior. NXModel saves these preferences as you change them.

In **Settings > Cache**, choose **Clear Cache…** to delete saved indexes for all games. NXModel asks for confirmation before deleting them.

## Build on Windows

Use the **.NET 10 SDK** and Visual Studio with the **.NET desktop development** workload. Open [`NXModel.sln`](NXModel.sln) and press **F5**, or run these commands from PowerShell in the project directory.

```powershell
dotnet build .\NXModel.sln
dotnet run --project .\NXModel\NXModel.csproj
```

Publish a framework-dependent Windows x64 build.

```powershell
dotnet publish .\NXModel\NXModel.csproj -c Release -r win-x64 --self-contained false -o .\artifacts\win-x64
```

Keep the published folder together, including its `codec` directory. Run `artifacts\win-x64\NXModel.exe` on a Windows machine with the **.NET 10 Desktop Runtime** (x64). [.NET 10 downloads](https://dotnet.microsoft.com/en-us/download/dotnet/10.0)

## Project layout

| Path | Purpose |
| --- | --- |
| [`NXModel/Core/`](NXModel/Core/) | Archive navigation, codec integration, asset export, and binary inspection |
| [`NXModel/UI/`](NXModel/UI/) | WPF windows and preview controls |
| [`NXModel/Resources/`](NXModel/Resources/) | Theme and syntax definitions |
| [`Codec/src/`](Codec/src/) | Archive reader adapter, cache code, Python decompilation, and opcode map |
| [`Codec/Build-Codec.ps1`](Codec/Build-Codec.ps1) | Prepares codec dependencies and rebuilds the executable |
| [`AGENT.md`](AGENT.md) | Development notes and remaining work |

Normal app builds use the bundled `Codec\bin\NeoXCodec.exe` and require no Python installation.

## Rebuild the codec

Install Git and either `uv` or Python 3 with the `py` launcher. On the first rebuild, the setup script downloads the pinned NeoXtractor revision, Python 3.12 environment, and verified Decompile++ binary under `Codec\.deps\`. All codec application source lives in this project.

```powershell
.\Codec\Build-Codec.ps1
```
