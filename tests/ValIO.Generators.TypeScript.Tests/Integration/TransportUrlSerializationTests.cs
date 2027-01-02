using System.Text;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Generators.TypeScript.Ast.Builders;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using ValIO.Generators.TypeScript.Ast.Renderers;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Protects the wire representation of routes, optional HTTP fields and URI values in generated clients.</summary>
[TestFixture]
public sealed class TransportUrlSerializationTests
{
    /// <summary>Separates native scalar options from queries requiring explicit form expansion.</summary>
    private const string Contract = """
        {
          "openapi":"3.1.0", "info":{"title":"Wire","version":"1"},
          "paths":{
            "/wire/{project-id}/{slot}":{"get":{
              "operationId":"inspectWire","tags":["Wire"],
              "parameters":[
                {"name":"project-id","in":"path","required":true,"schema":{"type":"string"}},
                {"name":"slot","in":"path","required":true,"schema":{"type":"integer"}},
                {"name":"Paging.Offset","in":"query","schema":{"type":"integer"}},
                {"name":"Filter.By","in":"query","schema":{"type":"string","format":"uri"}},
                {"name":"enabled","in":"query","schema":{"type":"boolean"}},
                {"name":"X-Count","in":"header","schema":{"type":"integer"}},
                {"name":"X-Active","in":"header","schema":{"type":"boolean"}},
                {"name":"X-Comment","in":"header","schema":{"type":"string"}}
              ],
              "responses":{"204":{"description":"Done"}}
            }},
            "/lists":{"get":{
              "operationId":"listWire","tags":["Wire"],
              "parameters":[
                {"name":"Filter.Tags","in":"query","schema":{"type":"array","items":{"type":"string"}}},
                {"name":"ids","in":"query","explode":false,"schema":{"type":"array","items":{"type":"integer"}}},
                {"name":"filter","in":"query","style":"deepObject","explode":true,
                 "schema":{"type":"object","properties":{"offset":{"type":"integer"}}}}
              ],
              "responses":{"204":{"description":"Done"}}
            }}
          }
        }
        """;

    /// <summary>Checks raw, validated and hook-dispatched requests at each HTTP implementation's native boundary.</summary>
    /// <param name="validation">The optional validator rebinding raw route and query objects.</param>
    /// <returns>The strict TypeScript compilation and runtime assertions.</returns>
    [TestCase(null)]
    [TestCase("zod4")]
    [Category("NodeIntegration")]
    public async Task ClientsAndHooksEncodeSegmentsOnceAndPreserveWireNames(string? validation)
    {
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Contract));
        var parsed = await OpenApiDocument.LoadAsync(stream, "json");
        parsed.Diagnostic?.Errors.Should().BeEmpty();
        using var harness = new PipelineTestHarness();
        var context = await harness.RunAsync(parsed.Document!, new TypeScriptGenerationOptions
        {
            Transports = ["fetch", "axios", "solid", "nextjs", "ky", "got", "ofetch", "undici", "angular-promise", "angular-rxjs"],
            ValidationLibrary = validation,
            QueryWrapper = "tanstack-react",
            QueryTransport = "fetch",
            NextJs = new TypeScriptNextJsOptions { GenerateRevalidateHelpers = false }
        });
        await GeneratedTypeScriptCompiler.Compile(context.GeneratedFiles, "Transport URI serialization", noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const { firstValueFrom, of } = require('rxjs');
            const axios = require('axios');
            const load = nativeModuleLoader._load;
            let request;
            class Fields extends URLSearchParams {
              set(key, value) { super.set(key, value); return this; }
            }
            function capture(url, options = {}) {
              const uri = new URL(url, 'https://example.test');
              const query = options.params ?? options.searchParams ?? options.query;
              if (query) {
                for (const [key, value] of new URLSearchParams(query)) uri.searchParams.append(key, value);
              }
              request = { uri, headers: new Headers(options.headers) };
              return new Response(null, { status: 204 });
            }
            nativeModuleLoader._load = function (name, ...args) {
              if (name === 'ky') return { default: { get: capture } };
              if (name === 'got') return { default: capture };
              if (name === 'ofetch') return { $fetch: { raw: capture } };
              if (name === 'undici') return { request: capture };
              if (name === '@angular/core') return { Injectable: () => value => value };
              if (name === '@angular/common/http') return { HttpParams: Fields, HttpHeaders: class extends Headers {
                set(key, value) { super.set(key, value); return this; }
              } };
              return load.call(this, name, ...args);
            };
            globalThis.fetch = capture;
            const api = path.join(root, 'api');
            const { WireService } = require(path.join(api, 'wireService.service.js'));
            const { WirePromiseService } = require(path.join(api, 'wirePromiseService.service.js'));
            const http = { get(url, options) { capture(url, options); return of(null); } };
            const client = axios.create({ adapter: async config => {
              capture(axios.getUri(config), { headers: config.headers.toJSON() });
              return { config, status: 204, data: undefined, headers: {} };
            } });
            async function invoke(transport, name, params) {
              request = undefined;
              if (transport === 'angular-rxjs') return firstValueFrom(new WireService(http)[name](params));
              if (transport === 'angular-promise') return new WirePromiseService(http)[name](params);
              const fn = require(path.join(api, name, name + '.' + transport + '.js'))[name];
              return transport === 'axios' ? fn(params, undefined, undefined, client) : fn(params);
            }
            const route = { project_id: 'a/b +#?%', slot: 0 };
            const uri = 'https://host.test/a%2Fb?x=space%20+plus#fragment';
            const params = { route, query: { Paging_Offset: 0, Filter_By: uri, enabled: false },
              headers: { X_Count: 0, X_Active: false } };
            function assertRequest(transport) {
              assert.equal(request.uri.pathname, '/wire/a%2Fb%20%2B%23%3F%25/0', transport);
              assert.equal(request.uri.hash, '', transport);
              assert.deepEqual(Object.fromEntries(request.uri.searchParams), {
                'Paging.Offset': '0', 'Filter.By': uri, enabled: 'false'
              }, transport);
              assert.equal(request.headers.get('X-Count'), '0', transport);
              assert.equal(request.headers.get('X-Active'), 'false', transport);
              assert.equal(request.headers.has('X-Comment'), false, transport);
              assert.equal(request.headers.has('X_Count'), false, transport);
            }
            (async () => {
              for (const transport of ['fetch','axios','nextjs','solid','ky','got','ofetch','undici','angular-promise','angular-rxjs']) {
                await invoke(transport, 'inspectWire', params);
                assertRequest(transport);
                await invoke(transport, 'inspectWire', { route: { ...route, project_id: uri } });
                assert.equal(request.uri.pathname, '/wire/' + encodeURIComponent(uri) + '/0', transport);
                assert.equal(request.uri.search, '', transport);
                assert.equal(request.headers.has('X-Count'), false, transport);
                await invoke(transport, 'listWire', { Filter_Tags: ['a,b', 'space + π'], ids: [0, 3], filter: { offset: 0 } });
                assert.deepEqual(request.uri.searchParams.getAll('Filter.Tags'), ['a,b', 'space + π'], transport);
                assert.deepEqual(request.uri.searchParams.getAll('ids'), ['0,3'], transport);
                assert.equal(request.uri.searchParams.get('filter[offset]'), '0', transport);
                await invoke(transport, 'listWire', { Filter_Tags: [], ids: [] });
                assert.equal(request.uri.search, '', transport);
              }
              const { getInspectWireQueryOptions } = require(path.join(api, 'inspectWire/inspectWire.query.js'));
              const options = getInspectWireQueryOptions(params);
              assert.ok(options.queryKey.includes(route.project_id));
              assert.ok(options.queryKey.includes(0));
              await options.queryFn({ signal: new AbortController().signal });
              assertRequest('TanStack Query');
              console.log('transport URI serialization passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "axios", "rxjs", "@tanstack/react-query");
        output.Should().Contain("transport URI serialization passed");
    }

    /// <summary>Preserves the static URI's query and fragment around a generated optional query tail.</summary>
    /// <param name="path">An existing URI prefix with a route placeholder.</param>
    /// <param name="separator">The separator required before the new query string.</param>
    /// <param name="fragment">Whether the generated query must be inserted before a fragment.</param>
    [TestCase("/files/{id}", "?", false)]
    [TestCase("/files/{id}?", "", false)]
    [TestCase("/files/{id}?fixed=0&", "", false)]
    [TestCase("/files/{id}?fixed=0#details", "&", true)]
    [TestCase("/files/{id}#details?tab", "?", true)]
    public void QueryTailPreservesExistingUriComponents(string path, string separator, bool fragment)
    {
        var type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String };
        var operation = new IrOperation
        {
            MethodName = "read", HttpMethod = "GET", Path = path,
            PathParameters = [new IrParameter { Name = "id", OriginalName = "id", IsRequired = true, Type = type }],
            QueryParameters = [new IrParameter { Name = "term", OriginalName = "term", IsRequired = false, Type = type }],
            HeaderParameters = [], Responses = []
        };
        var statements = new List<StatementNode>();
        var expression = TypeScriptQueryString.AppendQueryToUrl(operation,
            TypeScriptRequestPath.BuildUrl(operation, TypeScriptParameterModel.Create(operation)),
            new IdentifierExpressionNode(new IdentifierNode("params")), false, statements);
        var source = expression.Accept(new TypeScriptAstRenderer());
        source.Should().Contain("`" + separator + "${query}`");
        source.Contains(".replace(", StringComparison.Ordinal).Should().Be(fragment);
    }

    /// <summary>Ensures schema text containing template punctuation stays literal next to a real interpolation.</summary>
    [Test]
    public void LiteralUriPartsCannotIntroduceExtraExpressions()
    {
        var template = new TemplateLiteralExpressionNode([
            new TemplateLiteralPart("/a`/\\/${literal}/"),
            new TemplateLiteralPart(new IdentifierExpressionNode(new IdentifierNode("id")))
        ]);
        new TypeScriptAstRenderer().VisitTemplateLiteralExpression(template).Should().Be("""`/a\`/\\/\${literal}/${id}`""");
    }
}
