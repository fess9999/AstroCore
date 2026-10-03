# AstroCore

Shared code for the Astro DIY devices — **AutoPolarAlign** and **CloudSensor** — included in
each as a git submodule at `external/AstroCore`.

| Path | What |
|---|---|
| `src/AstroCore/Serial/LineSerialPort.cs` | USB serial link: port probe/IDENTIFY, boot-banner wait, reply queue, unsolicited-line routing |
| `src/AstroCore/Serial/SerialConnection.cs` | Plugin-level link state: auto-connect at NINA start, watch the configured port and reconnect on re-plug (back-off on failure), Connect / Disconnect / Scan commands; `ISerialLink` makes it testable |
| `src/AstroCore/Persistence/JsonFile.cs` | Atomic JSON settings files under `%LocalAppData%\NINA\<app>` with `.tmp` recovery; a denied rename is retried, then written in place |
| `src/AstroCore/Wpf/RelayCommands.cs` | `RelayCommand` / `AsyncRelayCommand` |
| `build/AstroCore.props` | Compiles the shared C# **source** into the importing plugin |
| `build/NinaPlugin.props` / `.targets` | NINA SDK references + local and IMAGINGPC deploy targets |
| `firmware/AstroCore/` | Arduino library: `LineReader`, `Tokens` |

## Why source, not a DLL

NINA loads all plugins into one process. Two plugins each shipping their own `AstroCore.dll`
would share whichever version loaded first. Compiling the source into each plugin assembly
avoids that.

## Using it from a plugin

```xml
<PropertyGroup>
  <NINAPluginFolder>MyPlugin</NINAPluginFolder>
  <AstroCoreRoot>$(MSBuildThisFileDirectory)..\..\..\external\AstroCore\</AstroCoreRoot>
</PropertyGroup>
<Import Project="$(AstroCoreRoot)build\NinaPlugin.props" />
<Import Project="$(AstroCoreRoot)build\AstroCore.props" />
...
<Import Project="$(AstroCoreRoot)build\NinaPlugin.targets" />
```

## Firmware library

Arduino IDE only finds libraries in the sketchbook, so link it once:

```powershell
New-Item -ItemType Junction -Path "$HOME\Documents\Arduino\libraries\AstroCore" -Target "<your AstroCore clone>\firmware\AstroCore"
```

With arduino-cli, pass `--library <repo>\external\AstroCore\firmware\AstroCore` instead, which
builds against the submodule's pinned version.

## Protocol conventions

115200 8N1, CRLF lines; `<TAG>:READY` on boot; `IDENTIFY` → `<TAG>:<version>`;
`ERROR:<reason>` on failure; unsolicited telemetry carries its own prefix.
