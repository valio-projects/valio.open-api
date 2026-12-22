# WireProof

This editor-only plugin compiles generated ValIO endpoints with Unreal Header Tool and runs their native `Build` and `Parse` methods against in-memory HTTP messages. It needs a C++ Unreal project with the matching ValIO runtime plugin. The tests make no network calls.

From the generator repository root, copy the fixture to a fresh plugin folder. Generate **inside the copy** with a CLI built from this checkout.

```powershell
$project = 'C:/Projects/Probe/Probe.uproject'
$plugin = Join-Path (Split-Path $project) 'Plugins/WireProof'
if (Test-Path -LiteralPath $plugin) { throw 'Use a fresh WireProof directory.' }
Copy-Item -LiteralPath ./tests/Fixtures/UnrealWire -Destination $plugin -Recurse
Push-Location $plugin
try { valio generate -c ./valio.config.json -p WireProof }
finally { Pop-Location }
```

Build the project's Development Editor target after generation. Run `ValIO.Http.Generated` in the Automation panel or with the editor command line.

```powershell
& "$env:UE_ROOT/Engine/Binaries/Win64/UnrealEditor-Cmd.exe" $project -Unattended -NullRHI -NoSound `
    '-ExecCmds=Automation RunTests ValIO.Http.Generated' '-TestExit=Automation Test Queue Empty'
```

The five tests cover request arguments and trace labels, lossless JSON round trips, schema and error handling, binary multipart uploads, and generated constants exposed through Blueprint reflection.
