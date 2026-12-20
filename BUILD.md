# Build FORTRESS from source

Clone this repository or extract [FORTRESS_0.1.2_Source.zip](https://github.com/ADF01X/FORTRESS-Nuclear-Option-Mod/releases/tag/v0.1.2) into a working directory. The source tree includes the C# plugin project, model and wreckage inputs, rack and livery data, instrument imagery and takeoff recording. Build against a local Windows installation of Nuclear Option 0.35 with BepInEx 5. Game and BepInEx binaries are resolved from that installation.

Use the .NET SDK to build from this repository's root. Replace the example game directory with the folder that contains your `NuclearOption.exe`.

```powershell
dotnet build src/Fortress/Fortress.csproj -c Release -o build/release "-p:GameDir=C:/SteamLibrary/steamapps/common/Nuclear Option"
```

The build writes `build/release/DFB.Fortress.dll`. For local testing, copy it to your game's `BepInEx/plugins` folder, keeping one copy of the FORTRESS plugin in that folder. Both binary Release options contain the packaged assembly named `FORTRESS_0.1.2.dll`.

The aircraft and its automatic systems are built for local single-player sessions. See [source terms](SOURCE_TERMS.md) and [asset credits](ASSET_CREDITS.md).
