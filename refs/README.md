# OpenSimulator Reference Assemblies (`refs/`)

To build **RedisAssetCache** from source, either point `OPENSIM_LIB_DIR` directly at an existing OpenSimulator 0.9.3+ `bin/` directory:

```bash
OPENSIM_LIB_DIR=/path/to/opensim/bin ./build.sh
```

**Or** copy the following 8 assemblies from your OpenSimulator 0.9.3+ `bin/` folder into this `refs/` directory (ignored by git):

- `OpenSim.Framework.dll`
- `OpenSim.Region.Framework.dll`
- `OpenSim.Services.Interfaces.dll`
- `OpenMetaverse.dll`
- `OpenMetaverseTypes.dll`
- `Mono.Addins.dll`
- `Nini.dll`
- `log4net.dll`

Then run `./build.sh` (Linux/macOS) or `.\build.ps1` (Windows).
