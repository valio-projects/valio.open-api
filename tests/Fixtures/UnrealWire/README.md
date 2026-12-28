# WireProof

This editor-only plugin compiles generated ValIO endpoints with Unreal Header Tool and runs their native `Build` and `Parse` methods against in-memory HTTP messages. It needs a C++ Unreal project with the matching ValIO runtime plugin. The tests run against local responses and mock transports without network calls.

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

The native tests cover argument and trace metadata, lossless JSON round trips, schema diagnostics, multipart uploads with query parameters, URL-encoded fields, text, and Blueprint rule getters. The export operation sends JSON and returns bytes, a JSON receipt or text under HTTP 200. Its error cases exercise shared response headers, exact status overrides, range and default decoders, and interrupted transfers.

The six `ValIO.Http.Generated.Async` cases invoke the reflected factory through `ProcessEvent`, activate the typed proxy, and check its multicast callback, state and retained result. The cases cover binary, JSON, text, unsupported media, invalid input and cancellation before queued delivery. Use the complete `ValIO.Http.Generated` group to catch stale or missing proxy code.

## Generated builders and schema validation

The `ValIO.Http.Generated.Schema` group covers three paths through the same HTTP client.

- `TypedSend` rejects an invalid query limit and a malformed header through `SendWithRequestId` and `Send`. It checks the exact field path, request identity and the order in which the cancellation handle is cleared and the observer receives the terminal state.
- `HybridRejection` calls C++ `Build` and the Blueprint `BuildRequestBuilder` thunk with duplicate body samples. Replacing the URL and JSON body must preserve the original diagnostic through Blueprint preflight, client rejection and manual `Parse`. Both rejection tests check operation labels in OpenTelemetry and verify zero middleware calls and zero transport attempts.
- `HybridSend` adds a query value and header to a valid generated builder. The mock checks the escaped route, repeated query values, explicit default and both headers before returning a response for the generated parser.
