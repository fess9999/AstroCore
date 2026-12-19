# AstroCore

Shared code for the author's DIY astronomy devices, such as
[AutoPolarAlign](https://github.com/fess9999/AutoPolarAlign), included in each as a git
submodule at `external/AstroCore`.

| Path | What |
|---|---|
| `src/AstroCore/Serial/LineSerialPort.cs` | USB serial link: port probe/IDENTIFY, boot-banner wait, reply queue, unsolicited-line routing, opt-in DTR reset on connect (`ResetOnConnect`) |
| `src/AstroCore/Serial/LineFields.cs` | Parses `KEY:value\|KEY:value` field lists by key; `nan` → `NaN` |
| `src/AstroCore/Serial/SerialConnection.cs` | Plugin-level link state: auto-connect at NINA start, watch the configured port and reconnect on re-plug (back-off on failure), Connect / Disconnect / Scan commands, opt-in reconnect after silence (`SilenceTimeout`); `ISerialLink` makes it testable |
| `src/AstroCore/Persistence/JsonFile.cs` | Atomic JSON settings files under `%LocalAppData%\NINA\<app>` with `.tmp` recovery; a denied rename is retried, then written in place |
| `src/AstroCore/Wpf/RelayCommands.cs` | `RelayCommand` / `AsyncRelayCommand` |
| `build/AstroCore.props` | Compiles the shared C# **source** into the importing plugin |
| `build/NinaPlugin.props` / `.targets` | NINA SDK references + local and opt-in remote deploy targets |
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

## Remote deploy

A build always copies the plugin DLL to the local `%LocalAppData%\NINA\Plugins\3.0.0\<folder>`
(`-p:SkipDeploy=true` turns that off). It can also copy to a separate imaging PC over SMB.
That is off unless you configure it in `%LocalAppData%\AstroCore\deploy.props`, which lives
outside the repo:

```xml
<Project>
  <PropertyGroup>
    <!-- Copies to \\<host>\Users\<user>\AppData\Local\NINA\Plugins\3.0.0\<folder> -->
    <NINARemoteHost>IMAGING-PC</NINARemoteHost>
    <NINARemoteUser>observer</NINARemoteUser>
    <!-- Optional extra copy to a staging share -->
    <NINARemoteStagingDir>\\IMAGING-PC\Share\NINA</NINARemoteStagingDir>
  </PropertyGroup>
</Project>
```

Each remote target is skipped when its share is unreachable. `-p:SkipRemoteDeploy=true`
skips both, which you need while NINA is running there and holds the DLL open.
`-p:NINADeployProps=<path>` points at a different file.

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

A line carrying several values writes them as `KEY:value` fields joined by `|`, keys in
`UPPER_SNAKE`, numbers in invariant culture, `nan` for a missing or failed reading:

```
IDLE|X:120|Y:-40|Z:0|AZ:80|ALT:0                     APA STATUS (leading bare word = state)
T MS:2025|NARROW_DIE:26.59|NARROW_SKY:26.37|…        CloudSensor telemetry ("T " prefix)
```

Hosts look fields up by key (`LineFields.Parse`), never by position, so firmware can add
fields without breaking an older plugin.

## Licence

MIT, see [LICENSE](LICENSE).
