using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Exercises generated path expressions through each transport and inspects the actual local HTTP request target.</summary>
[TestFixture]
[NonParallelizable]
public sealed class SimplePathArrayRuntimeTests
{
    /// <summary>All HTTP clients that share the same request path builder.</summary>
    private static readonly string[] Transports =
        ["fetch", "axios", "nextjs", "solid", "ky", "got", "undici", "ofetch", "angular-promise", "angular-rxjs"];

    /// <summary>Preserves array delimiters and raw percent signs and rejects complete dot segments before dispatch.</summary>
    /// <param name="diagnostics">Whether failures must also reach the request diagnostic boundary.</param>
    /// <returns>The strict TypeScript compilation and loopback HTTP assertions for each transport.</returns>
    [TestCase(false)]
    [TestCase(true)]
    [Category("NodeIntegration")]
    public async Task SimpleArraysAndCompositeSegmentsStayOnTheDeclaredRoute(bool diagnostics)
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("TypeScript/simple-path-arrays.json");
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = [.. Transports],
            TransportDiagnostics = diagnostics,
            NextJs = new TypeScriptNextJsOptions { GenerateRevalidateHelpers = false }
        });
        await GeneratedTypeScriptCompiler.Compile(context.GeneratedFiles, "Simple path arrays", noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, $$$"""
            const diagnostics = {{{JsonSerializer.Serialize(diagnostics)}}};
            const axios = require('axios');
            const ky = require('ky').default;
            const got = require('got').default;
            const { request } = require('undici');
            const { $fetch } = require('ofetch');
            require('@angular/compiler');
            const { HttpClient, HttpResponse } = require('@angular/common/http');
            const { firstValueFrom, from } = require('rxjs');
            const api = path.join(root, 'api');
            const { PartsService } = require(path.join(api, 'partsService.service.js'));
            const { PartsPromiseService } = require(path.join(api, 'partsPromiseService.service.js'));
            const observed = [];
            const server = require('node:http').createServer((req, res) => {
              observed.push(req.url);
              res.setHeader('content-type', 'application/json');
              res.end(JSON.stringify('done'));
            });
            async function main() {
              await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
              const origin = 'http://127.0.0.1:' + server.address().port;
              const client = axios.create({ baseURL: origin, proxy: false });
              const fetchLocal = (url, init) => fetch(origin + url, init);
              const angular = new HttpClient({ handle(req) {
                return from(fetchLocal(req.urlWithParams).then(async response =>
                  new HttpResponse({ status: response.status, body: await response.json() })));
              }});
              const params = {
                repo_id: 'a/b +#?%', parts_list: ['a/b', '?x#%', 'a,b', 'already%2F', '../', 'π +'],
                numbers: [0, 7], prefix: '.', suffix: 'hidden',
                letters: ['a.b', 'c'], codes: ['1;2', 'a=b', '%2E'], compact: [1.5, 2.5], tag: [1, 2], v: 'a/b'
              };
              const events = [];
              const options = diagnostics ? { onValioDiagnostic: event => events.push(event) } : undefined;
              async function invoke(transport, input) {
                events.length = 0;
                if (transport === 'angular-rxjs')
                  return firstValueFrom(new PartsService(angular).readParts(input, options));
                if (transport === 'angular-promise')
                  return new PartsPromiseService(angular).readParts(input, undefined, options);
                const { readParts } = require(path.join(api, 'readParts', 'readParts.' + transport + '.js'));
                if (transport === 'ky')
                  return readParts(input, undefined, undefined, { get: (url, init) => ky.get(origin + url, init) }, options);
                if (transport === 'got') return readParts(input, undefined, (url, init) => got(origin + url, init), options);
                if (transport === 'undici') return readParts(input, undefined, (url, init) => request(origin + url, init), options);
                if (transport === 'ofetch')
                  return readParts(input, undefined, { raw: (url, init) => $fetch.raw(origin + url, init) }, options);
                return readParts(input, options, undefined, transport === 'axios' ? client : fetchLocal);
              }
              for (const transport of {{{JsonSerializer.Serialize(Transports)}}}) {
                const route = 'a%2Fb%20%2B%23%3F%25';
                const styled = '/.a%2Eb.c/;codes=1%3B2;codes=a%3Db;codes=%252E/.1.5,2.5/;tag=1,2/;v=a%2Fb/.a%2Eb.c/end';
                const parts = 'a%2Fb,%3Fx%23%25,a%2Cb,already%252F,..%2F,%CF%80%20%2B';
                await invoke(transport, params);
                assert.deepEqual(observed.splice(0),
                  ['/repos/' + route + '/parts/' + parts + '/again/' + parts + '/numbers/0,7/ref/' + route + '/.hidden' + styled],
                  transport);
                assert.deepEqual(events.map(event => event.code), diagnostics ? ['request_sent', 'response_received'] : [], transport);
                await invoke(transport, { ...params, repo_id: '%2E', parts_list: ['.', '..'], prefix: '../', suffix: '%' });
                assert.deepEqual(observed.splice(0),
                  ['/repos/%252E/parts/.,../again/.,../numbers/0,7/ref/%252E/..%2F%25' + styled], transport);
                await invoke(transport, { ...params, letters: ['a', 'b', 'c'] });
                assert.deepEqual(observed.splice(0),
                  ['/repos/' + route + '/parts/' + parts + '/again/' + parts + '/numbers/0,7/ref/' + route +
                    '/.hidden' + styled.replaceAll('a%2Eb.c', 'a.b.c')], transport);
                for (const patch of [{ repo_id: '.' }, { repo_id: '..' }, { parts_list: ['..'] },
                                     { prefix: '.', suffix: '.' }, { prefix: '', suffix: '.' }]) {
                  await assert.rejects(invoke(transport, { ...params, ...patch }), error => {
                    if (diagnostics) {
                      assert.equal(error.name, 'ValioCallError', transport);
                      assert.equal(error.diagnostic.code, 'request_serialization_failed', transport);
                      assert.equal(error.diagnostic.attempt, 0, transport);
                      assert.deepEqual(events, [error.diagnostic], transport);
                    }
                    const cause = diagnostics ? error.cause : error;
                    assert.ok(cause instanceof TypeError, transport);
                    assert.equal(cause.message, 'Invalid path segment.', transport);
                    return true;
                  }, transport);
                  assert.deepEqual(observed, [], transport);
                }
              }
              console.log('simple arrays and composite segments passed');
            }
            main().catch(error => { console.error(error); process.exitCode = 1; })
              .finally(() => { server.close(); server.closeAllConnections(); });
            """, "axios", "ky", "got", "undici", "ofetch", "@angular/common", "@angular/compiler", "rxjs");
        output.Should().Contain("simple arrays and composite segments passed");
    }
}
