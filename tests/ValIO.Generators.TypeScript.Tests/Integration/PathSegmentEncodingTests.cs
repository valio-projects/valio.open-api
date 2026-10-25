using FluentAssertions;
using NUnit.Framework;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Protects generated URL path structure from reserved characters in caller-supplied route values.</summary>
[TestFixture]
public sealed class PathSegmentEncodingTests
{
    /// <summary>Defines a route value and independent query parameter without using application-private data.</summary>
    private const string Schema = """
        {
          "openapi":"3.1.0",
          "info":{"title":"Encoded route values","version":"1"},
          "paths":{"/repositories/{id}/resolve":{"get":{
            "operationId":"resolveRepositoryRef",
            "parameters":[
              {"name":"id","in":"path","required":true,"schema":{"type":"string"}},
              {"name":"ref","in":"query","required":true,"schema":{"type":"string"}}
            ],
            "responses":{"200":{"description":"Resolved","content":{"application/json":{"schema":{"type":"object","required":["ok"],"properties":{"ok":{"type":"boolean"}}}}}}}
          }}}
        }
        """;

    /// <summary>Verifies shared path construction encodes route values for every supported client transport.</summary>
    /// <param name="transport">The client transport receiving the shared request path.</param>
    /// <returns>The generated source assertion.</returns>
    [TestCase("axios")]
    [TestCase("fetch")]
    [TestCase("solid")]
    [TestCase("nextjs")]
    [TestCase("ky")]
    [TestCase("got")]
    [TestCase("ofetch")]
    [TestCase("undici")]
    [TestCase("angular-promise")]
    [TestCase("angular-rxjs")]
    public async Task SharedRouteValues_UseComponentEncoding(string transport)
    {
        using var harness = new PipelineTestHarness();
        var document = await PipelineTestHarness.LoadDocumentFromJsonAsync(Schema);
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions { Transports = [transport], ValidationLibrary = "zod4" });
        var suffix = transport.StartsWith("angular-", StringComparison.Ordinal) ? ".service.ts" : $".{transport}.ts";
        var source = context.GeneratedFiles.Single(file => file.RelativePath.EndsWith(suffix, StringComparison.Ordinal)).Content;

        var routeAccess = transport == "angular-rxjs" ? "params.route.id" : "parsedRoute.id";
        source.Should().Contain($"encodeURIComponent(String({routeAccess}))");
        source.Should().NotContain("/repositories/${parsedRoute.id}/resolve");
    }

    /// <summary>Executes the generated Axios client against a real local HTTP server and verifies the wire URL.</summary>
    /// <returns>The asynchronous native HTTP request and response validation.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task AxiosRequest_EncodesReservedCharactersOnceAndKeepsQuerySeparate()
    {
        using var harness = new PipelineTestHarness();
        var document = await PipelineTestHarness.LoadDocumentFromJsonAsync(Schema);
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions { Transports = ["axios"], ValidationLibrary = "zod4" });
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const http = require('node:http');
            const axios = require('axios');
            const { resolveRepositoryRef } = require(path.join(root, 'api', 'resolveRepositoryRef', 'resolveRepositoryRef.axios.js'));
            async function main() {
              const observed = [];
              const server = http.createServer((request, response) => {
                observed.push(request.url);
                response.setHeader('content-type', 'application/json');
                response.end(JSON.stringify({ ok: true }));
              });
              await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
              try {
                const client = axios.create({ baseURL: 'http://127.0.0.1:' + server.address().port, proxy: false });
                const id = 'repository/one ?#%';
                const branch = 'feature/one ?#%';
                const first = await resolveRepositoryRef({ route: { id }, query: { ref: branch } }, undefined, undefined, client);
                assert.equal(first.status, 200);
                assert.equal(first.body.ok, true);
                const firstUrl = new URL(observed[0], client.defaults.baseURL);
                assert.equal(firstUrl.pathname, '/repositories/repository%2Fone%20%3F%23%25/resolve');
                assert.equal(firstUrl.searchParams.get('ref'), branch);
                assert.equal(firstUrl.hash, '');
                await resolveRepositoryRef({ route: { id: 'already%2Fencoded' }, query: { ref: 'main' } }, undefined, undefined, client);
                const secondUrl = new URL(observed[1], client.defaults.baseURL);
                assert.equal(secondUrl.pathname, '/repositories/already%252Fencoded/resolve');
                assert.equal(secondUrl.searchParams.get('ref'), 'main');
                console.log('generated Axios path encoding passed');
              } finally {
                await new Promise(resolve => server.close(resolve));
              }
            }
            main().catch(error => { console.error(error); process.exitCode = 1; });
            """);
        output.Should().Contain("generated Axios path encoding passed");
    }
}
