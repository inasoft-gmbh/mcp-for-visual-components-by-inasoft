# Installing MCP by Inasoft

## With the setup (recommended)

Run `MCP_for_Visual_Components_by_Inasoft_Setup_<version>.exe` (built with `installer\build-installer.ps1`, see below) as administrator. The setup

- finds all Visual Components installations (registry entries and `C:\Program Files\Visual Components`) and lists them
  with their version. Supported are Visual Components 5 and newer; version 4 is not supported and not listed.
  "Add another folder" accepts the program folder of a version 5 installation (it contains `VisualComponents.Engine.exe`),
- installs .NET Framework 4.8 if it is missing (download from Microsoft, about 116 MB),
- asks to close Visual Components if it is running,
- copies the plugin, the bridge and the ribbon icons into every chosen installation,
- registers an uninstaller (Settings > Apps) that removes the files from all those installations again.
  The user settings in `%APPDATA%\VcMcp` stay.

Running the setup again updates the plugin in the installations chosen before (they are preselected).

Silent installation, e.g. for software distribution:

```
MCP_for_Visual_Components_by_Inasoft_Setup_1.5.0.exe /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /VCDIR="C:\Program Files\Visual Components\Visual Components Professional 5.1"
```

Several folders are separated by `;`. Without `/VCDIR` all detected installations of version 5 or newer are used. If Visual Components
is running, a silent setup stops with exit code 7. Silent uninstall: `unins000.exe /VERYSILENT` in
`C:\Program Files\Inasoft\Visual Components MCP Server`.

### Building the setup

Requirements: Visual Studio (MSBuild), Visual Components 5.1 (the build references its DLLs), Inno Setup 6.4 or newer.

```
installer\build-installer.ps1             # build plugin + setup and sign everything (the SafeNet token asks for its PIN)
installer\build-installer.ps1 -Unsigned   # local test build only (file name ends in _UNSIGNED), never hand it out
```

Output: `installer\output\MCP_for_Visual_Components_by_Inasoft_Setup_<version>.exe` and a `.sha256` file. The version has three parts (major.minor.patch,
as in SQL4automation) and comes from the file `VERSION`; the build script writes it into both `AssemblyInfo.cs` files.

## By hand

For a computer where you do not want to run the setup. If you build with MSBuild (see `README.md`),
the build copies everything for you and you can skip this section.

### Requirements

- Visual Components 5 or newer (e.g. Professional 5.1), installed and licensed.
- Administrator rights (the files go into `C:\Program Files`).
- .NET Framework 4.8 (already present on Windows 10 and 11).

### What to copy where

The target is the Visual Components program folder, by default:

```
C:\Program Files\Visual Components\Visual Components Professional 5.1\
```

| File (from `bin\Release` / the project) | Copy to | Needed for |
|---|---|---|
| `bin\Release\UX.VcMcp.dll` | the program folder itself | the plugin: MCP server, ribbon tab, panel |
| `bin\Release\VcMcpBridge.exe` | the program folder itself | Claude Desktop only (clients that start servers over stdio) |
| `src\VcMcp.Plugin\Icons\Mcp\*.svg` (10 files) | `Icons\Mcp\` inside the program folder (create the `Mcp` folder) | the ribbon icons |
| `bin\Release\UX.VcMcp.pdb` | the program folder itself | optional: line numbers in error messages |

Nothing else is required. The plugin uses libraries that ship with Visual Components (Newtonsoft.Json, Caliburn.Micro);
do not copy those.

### Steps

1. Close Visual Components. While it runs, the DLL is locked and cannot be replaced.
2. If the files came from a download or a ZIP archive: right-click each file > Properties > tick **Unblock** > OK.
   Windows otherwise refuses to load a downloaded DLL, and the plugin silently does not appear.
3. Copy the files as listed in the table above.
4. Start Visual Components. The ribbon shows a new tab **MCP**. The Output panel reports
   `MCP server started: http://127.0.0.1:8765/mcp`.
5. Connect Claude: on the **MCP** tab, **Windows > Connect** opens the panel with the command for Claude Code and the
   entry for Claude Desktop, each with a Copy button. Details are in `README.md` under "Connecting".

## Settings

Settings are stored per Windows user in `%APPDATA%\VcMcp\settings.json` (address, port, token, read-only mode,
automatic start). They are created on first start and survive an update of the plugin.

## Updating

Close Visual Components and overwrite the files from the table with the new versions.

## Removing

Close Visual Components and delete `UX.VcMcp.dll`, `UX.VcMcp.pdb`, `VcMcpBridge.exe` and the folder `Icons\Mcp`
from the program folder. To remove the settings as well, delete `%APPDATA%\VcMcp`.
In Claude Code remove the connection with `claude mcp remove visual-components`; in Claude Desktop delete the
`visual-components` entry from `claude_desktop_config.json`.

## If something does not work

| Symptom | Likely cause |
|---|---|
| No **MCP** tab after starting | The DLL is blocked (step 2), is in the wrong folder, or belongs to a different Visual Components version. |
| Tab is there, icons are missing | The SVG files are not in `Icons\Mcp`. |
| Claude cannot connect | The server is stopped (status on the **MCP** tab), or another program uses the port. The Output panel names the port actually used. |
| Claude Desktop shows no tools | `VcMcpBridge.exe` is missing, or the path in `claude_desktop_config.json` does not match the program folder. |
