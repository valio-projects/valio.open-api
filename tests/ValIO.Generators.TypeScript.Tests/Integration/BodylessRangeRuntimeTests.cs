using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Exercises successful range fallback and no-content overrides at every generated HTTP client boundary.</summary>
[TestFixture]
[Category("NodeIntegration")]
[NonParallelizable]
public sealed class BodylessRangeRuntimeTests
{
    /// <summary>The native transports and framework clients that return status-discriminated responses.</summary>
    private static readonly string[] Transports =
        ["fetch", "solid", "nextjs", "axios", "ky", "got", "undici", "ofetch", "angular-promise", "angular-rxjs"];

    /// <summary>Checks exact status precedence, declaration order, HEAD and protocol-level no-content rules.</summary>
    /// <param name="diagnostics">Whether to observe every exchange through the optional call diagnostics.</param>
    /// <returns>The strict TypeScript compilation and the executable transport assertions.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task SuccessRangesPreserveExactAndProtocolOverrides(bool diagnostics)
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("Transport/bodyless-range-3.1.json");
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = [.. Transports], ValidationLibrary = "zod4",
            DetailedValidation = true, TransportDiagnostics = diagnostics
        });
        var sources = context.GeneratedFiles.ToList();
        sources.Add(new GeneratedFile("consumer.ts", """
            import type { ReadMixedResults, InspectMixedResults, ReadRangeResults } from './index';
            declare const mixed: ReadMixedResults, head: InspectMixedResults, range: ReadRangeResults;
            if (mixed.isSuccessful && mixed.status === 200) { const body: string = mixed.body; }
            if (mixed.isSuccessful && mixed.status !== 200) { const body: undefined = mixed.body; }
            if (head.isSuccessful) { const body: undefined = head.body; }
            if (range.isSuccessful && range.status === 200) { const body: string = range.body; }
            if (range.isSuccessful && range.status === 201) { const body: number = range.body; }
            if (range.isSuccessful && (range.status === 202 || range.status === 204 || range.status === 205)) {
              const body: undefined = range.body;
            }
            """));
        await GeneratedTypeScriptCompiler.Compile(sources, "Bodyless success range", noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, $$$"""
            const transports = {{{JsonSerializer.Serialize(Transports)}}};
            const diagnostics = {{{JsonSerializer.Serialize(diagnostics)}}};
            const { firstValueFrom, of } = require('rxjs');
            const axios = require('axios');
            const load = nativeModuleLoader._load;
            nativeModuleLoader._load = function (name, ...args) {
              if (['ky', 'got', 'undici', 'ofetch', 'next/cache'].includes(name)) return {};
              if (name === '@angular/core') return { Injectable: () => value => value };
              if (name === '@angular/common/http') return { HttpHeaders: Headers };
              return load.call(this, name, ...args);
            };
            const api = path.join(root, 'api');
            const { RepliesService } = require(path.join(api, 'repliesService.service.js'));
            const { RepliesPromiseService } = require(path.join(api, 'repliesPromiseService.service.js'));
            async function exercise(transport) {
              const events = [];
              const options = diagnostics ? { onValioDiagnostic(event) { events.push(event); } } : undefined;
              async function invoke(name, status, data) {
                events.length = 0;
                const headers = new Headers({ 'Content-Type': 'application/json' });
                const buffered = data === undefined ? 'unexpected-body' : data;
                const json = async () => {
                  assert.notEqual(data, undefined, transport + ' tried to decode an absent body');
                  return data;
                };
                const native = async () => {
                  if (transport === 'ky') return { status, headers, json };
                  if (transport === 'ofetch') return { status, headers, _data: buffered };
                  if (transport === 'got' || transport === 'undici')
                    return { statusCode: status, headers: Object.fromEntries(headers),
                      body: transport === 'got' ? buffered : { json } };
                  const response = new Response(data === undefined ? null : JSON.stringify(data), { status, headers });
                  if (data === undefined)
                    response.text = response.json = async () => assert.fail(transport + ' consumed an absent body');
                  return response;
                };
                const reply = () => of({ status, headers, body: buffered });
                const http = { get: reply, head: reply };
                if (transport === 'angular-rxjs') return firstValueFrom(new RepliesService(http)[name](options));
                if (transport === 'angular-promise') return new RepliesPromiseService(http)[name](undefined, options);
                const fn = require(path.join(api, name, name + '.' + transport + '.js'))[name];
                if (transport === 'axios') {
                  const client = axios.create({ adapter: async config => ({
                    config, status, headers: Object.fromEntries(headers),
                    data: data === undefined ? 'invalid-json' : JSON.stringify(data)
                  }) });
                  return fn(options, undefined, client);
                }
                if (transport === 'ky') return fn({}, undefined, { get: native, head: native }, options);
                if (transport === 'got' || transport === 'undici') return fn(undefined, native, options);
                if (transport === 'ofetch') return fn(undefined, { raw: native }, options);
                return fn(options, undefined, native);
              }
              async function check(name, status, data, success = status < 300) {
                const result = await invoke(name, status, data);
                const label = transport + ' ' + name + ' ' + status;
                assert.deepEqual(result, { status, body: data, isSuccessful: success, isFailed: !success }, label);
                assert.equal(events.filter(event => event.code === 'response_received' && event.status === status).length,
                  diagnostics ? 1 : 0, label);
              }
              await check('readMixed', 200, 'exact');
              for (const status of [201, 202, 204, 205, 299, 304]) await check('readMixed', status);
              await check('readMixed', 404, 'missing');
              for (const status of [200, 201, 204, 205, 404, 503]) await check('inspectMixed', status);
              for (const status of [200, 201, 204, 205]) await check('readFallback', status);
              await check('readRange', 200, 'exact');
              await check('readRange', 201, 42);
              for (const status of [202, 204, 205]) await check('readRange', status);
              await check('readExact', 200, 'exact');
              for (const status of [204, 205, 304]) await check('readExact', status);
              await check('readExact', 201, 'undocumented', false);
              await assert.rejects(invoke('readMixed', 200, 42), transport + ' skipped exact validation');
              await assert.rejects(invoke('readRange', 201, 'wrong'), transport + ' skipped range validation');
            }
            (async () => {
              for (const transport of transports) await exercise(transport);
              console.log('bodyless response ranges passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "zod4", "rxjs", "axios");
        output.Should().Contain("bodyless response ranges passed");
    }
}
