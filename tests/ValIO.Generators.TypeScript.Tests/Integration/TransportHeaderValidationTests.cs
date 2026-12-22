using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Checks header validation at each additional transport's dispatch boundary.</summary>
[TestFixture]
public sealed class TransportHeaderValidationTests
{
    /// <summary>Includes transports that use the shared schema for request headers.</summary>
    private static readonly string[] Transports = ["got", "ky", "ofetch", "undici", "nextjs", "solid", "angular-promise"];

    /// <summary>Ensures opting out leaves clients free of validation imports and calls.</summary>
    /// <returns>The asynchronous generation check.</returns>
    [Test]
    public async Task DisabledValidationOmitsHeaderValidators()
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("TypeScript/uuid-only-header.json");
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = [.. Transports],
        });

        context.GeneratedFiles.Should().NotContain(file => file.RelativePath.EndsWith(".params.schema.ts", StringComparison.Ordinal));
        context.GeneratedFiles.Should().NotContain(file => file.Content.Contains("validateGetHeaderOnlyHeaders", StringComparison.Ordinal));
    }

    /// <summary>Checks flat and grouped parameters before serialization, including omitted optional groups.</summary>
    /// <returns>The asynchronous compiler and runtime checks against local request doubles.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task EnabledValidationRejectsInvalidHeadersBeforeDispatch()
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("TypeScript/uuid-only-header.json");
        var grouped = await OpenApiFixture.LoadAsync("Transport/wire-headers-3.0.json");
        var (path, pathItem) = grouped.Paths!.Single();
        document.Paths!.Add(path, pathItem);
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = [.. Transports],
            ValidationLibrary = "zod4",
            UuidFormat = "regex",
        });

        await GeneratedTypeScriptCompiler.Compile(context.GeneratedFiles, "Header validation", noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, $$"""
            let calls = 0;
            async function send() { ++calls; return { ok: true, status: 204, statusCode: 204 }; }
            globalThis.fetch = send;
            const Module = require('node:module');
            const load = Module._load;
            Module._load = function(name, parent, isMain) {
              if (name === 'ky' || name === 'got') return { default: Object.assign(send, { get: send }) };
              if (name === 'ofetch') return { $fetch: { raw: send } };
              if (name === 'undici') return { request: send };
              if (name === '@angular/core') return { Injectable: () => value => value };
              if (name === '@angular/common/http') return { HttpHeaders: class { set() { return this; } } };
              return load.call(this, name, parent, isMain);
            };
            const api = path.join(root, 'api');
            const { ApiClientPromiseService } = require(path.join(api, 'apiClientPromiseService.service.js'));
            const service = new ApiClientPromiseService({ get: () => { ++calls; return require('rxjs').of(null); } });
            function endpoint(transport, name, method = name) {
              if (transport === 'angular-promise') return service[method].bind(service);
              return require(path.join(api, name, name + '.' + transport + '.js'))[method];
            }
            (async () => {
              for (const transport of {{JsonSerializer.Serialize(Transports)}}) {
                const flat = endpoint(transport, 'getHeaderOnly');
                const grouped = endpoint(transport, 'getItem', 'GetItem');
                const route = { id: 1 };
                calls = 0;
                await assert.rejects(async () => flat({}),
                  { issues: [{ path: 'traceId', code: 'REQUIRED' }] }, transport);
                await assert.rejects(async () => flat({ traceId: 'private-value' }),
                  { issues: [{ path: 'traceId', code: 'INVALID_HEADER' }] }, transport);
                await assert.rejects(async () => grouped({ route, headers: { X_Request_ID: 1 } }),
                  { issues: [{ path: 'X-Request-ID', code: 'INVALID_HEADER' }] }, transport);
                assert.equal(calls, 0, transport);
                await flat({ traceId: '78d459e0-1269-40cf-b520-d31c21b13178' });
                await grouped({ route });
                assert.equal(calls, 2, transport);
              }
              console.log('header validation passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """);

        output.Should().Contain("header validation passed");
    }
}
