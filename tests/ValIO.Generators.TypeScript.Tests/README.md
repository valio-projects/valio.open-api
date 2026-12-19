# ValIO.Generators.TypeScript.Tests

Test suite for the [`ValIO.Generators.TypeScript`](../../src/ValIO.Generators.TypeScript) plugin — the
largest suite. NUnit 4 + FluentAssertions.

## Structure

- `Builders/` — builder/renderer **unit** tests (construct a builder, feed small IR, assert AST/output).
- `Steps/`, `Integration/` — **integration** tests via `PipelineTestHarness` (run the plugin against a
  fixture, assert on `GeneratedFile`s).
- `Snapshots/` + `__snapshots__/` — golden-file tests. Regenerate with `UPDATE_SNAPSHOTS=1`.
- [Shared test fixtures](../Fixtures/) include OpenAPI inputs, configuration cases, and runtime scripts.

```bash
dotnet test tests/ValIO.Generators.TypeScript.Tests
UPDATE_SNAPSHOTS=1 dotnet test tests/ValIO.Generators.TypeScript.Tests --filter "FullyQualifiedName~StepSnapshotTests"
```

See the [Developer Guide](../../docs/DEVELOPER_GUIDE.md) §9 for the full testing playbook.

`Integration/MutuallyRecursiveZodTests.cs` covers generated cross-module recursion
through nullable, array and dictionary edges. Its `NodeIntegration` case imports
the generated modules and accepts/rejects nested values using real Zod 4. Set
`VALIO_VALIDATOR_NODE_MODULES` to an external dependency directory containing
TypeScript (with `lib/typescript.js`) and Zod 4 to execute that case; a missing
variable skips the runtime gate rather than claiming it passed.

`Integration/PathSegmentEncodingTests.cs` checks the shared path builder across
the HTTP transports and runs the generated Axios operation against a local HTTP
server. The wire assertion keeps a reserved-character repository ID inside one
path component, retains an independent branch query and verifies literal-percent
handling without editing generated client code.

`Integration/TanStackQueryPolicyRuntimeTests.cs` strictly compiles generated
Axios/Zod/TanStack React output, then exercises a real local HTTP server and
QueryClient. It covers read-only POST cache/refetch/polling, route/body identity,
flat and grouped opaque cursors, caller overrides, cursor cycles, safe errors
and cancellation. Its external dependency directory additionally needs Axios,
React, `@tanstack/react-query`, `@types/react` and `@types/node`. The helper runs
the emitted SDK unchanged; missing dependencies do not establish a runtime pass.

`Configuration/TypeScriptQueryPolicyTests.cs` verifies fail-closed operation,
body, cursor-field and message configuration. `Builders/TanStackQueryErrorPolicyBuilderTests.cs`
also executes safe error boundaries independently with real Node.
