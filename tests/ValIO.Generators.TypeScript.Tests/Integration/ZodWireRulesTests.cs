using System.Text;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Exercises the generated rules, defaults and client behavior as one OpenAPI contract.</summary>
[TestFixture]
public sealed class ZodWireRulesTests
{
    /// <summary>Shared contract for presence, numeric precision, requiredness and deep equality.</summary>
    private const string Contract = """
        {
          "openapi":"3.1.0", "info":{"title":"Wire rules","version":"1"},
          "paths":{
            "/rows/{code}":{"get":{
              "operationId":"listRows",
              "parameters":[
                {"in":"path","name":"code","required":true,"schema":{"type":"string","minLength":1,"maxLength":1,"pattern":"^.$","default":"x"}},
                {"in":"query","name":"offset","schema":{"type":"integer","format":"uint8","minimum":0,"default":0}},
                {"in":"query","name":"enabled","schema":{"type":"boolean","default":false}},
                {"in":"query","name":"term","schema":{"type":"string","default":""}},
                {"in":"header","name":"limit","schema":{"type":"integer","minimum":0,"maximum":2,"default":0}}
              ],
              "responses":{"200":{"description":"ok","headers":{"X-Count":{"schema":{"type":"integer","minimum":0,"default":0}}},
                "content":{"application/json":{"schema":{"type":"array","minItems":1,"maxItems":2,"uniqueItems":true,
                  "items":{"type":"string","minLength":1,"maxLength":1}}}}}}
            }},
            "/amounts":{"post":{
              "operationId":"saveAmounts",
              "parameters":[{"in":"header","name":"revision","schema":{"type":"integer","format":"int64","default":9007199254740993}}],
              "requestBody":{"required":true,"content":{"application/json":{"schema":{
                "type":"array","minItems":1,"maxItems":3,"uniqueItems":true,"default":[0.300000000000000003],
                "items":{"type":"number","format":"decimal","exclusiveMinimum":0,"maximum":1,"multipleOf":0.000000000000000003}}}}},
              "responses":{"200":{"description":"ok","content":{"application/json":{"schema":{
                "type":"integer","format":"uint64","default":18446744073709551615}}}}}
            }}
          },
          "components":{"schemas":{
            "Ledgers":{"type":"array","items":{"$ref":"#/components/schemas/Ledger"},"minItems":1,"uniqueItems":true},
            "Accounts":{"type":"object","additionalProperties":{"$ref":"#/components/schemas/Ledgers"}},
            "Ledger":{"type":"object","minProperties":1,"maxProperties":5,"properties":{
              "items":{"type":"array","uniqueItems":true,"items":{"type":"object","additionalProperties":{"type":"integer"}}},
              "account":{"type":"integer","format":"uint64","default":18446744073709551615},
              "prices":{"type":"object","additionalProperties":{"type":"number","format":"decimal"},"default":{"x":0.100000000000000001}},
              "amount":{"type":"number","format":"decimal","minimum":0.10000000000000001,"exclusiveMaximum":1,"multipleOf":0.1},
              "discount":{"type":"number","format":"decimal","multipleOf":0.1},
              "label":{"type":"string","format":"StockCode","maxLength":1},
              "mail":{"type":"string","format":"email"}
            }}
          }}
        }
        """;

    /// <summary>Checks projection of operation headers, body rules and nested value formats without Node.</summary>
    /// <returns>The generation and metadata assertions.</returns>
    [Test]
    public async Task ExportsRulesAndExactDefaultsUsingOneRuntime()
    {
        using var harness = new PipelineTestHarness();
        var context = await harness.RunAsync(await LoadDocument(), Options("zod4", exact: true));
        var index = context.GeneratedFiles.Single(file => file.RelativePath == "index.ts").Content;
        index.Should().Contain("./api/listRows/listRows.params").And.Contain("./api/saveAmounts/saveAmounts.results")
            .And.NotContain("runtime/constraints");
        var symbols = string.Join("\n", context.GeneratedFiles.Select(file => file.Content));
        symbols.Should().Contain("export const ListRowsRouteParamsDefaultValues").And.Contain("ListRowsQueryParamsDefaultValues")
            .And.Contain("ListRowsHeaderParamsConstraints").And.Contain("ListRowsHeaderParamsDefaultValues")
            .And.Contain("ListRowsResult200Constraints").And.Contain("ListRowsResult200HeadersConstraints")
            .And.Contain("SaveAmountsBodyParamsConstraints").And.Contain("SaveAmountsBodyParamsDefaultValues")
            .And.Contain("LedgerRootConstraints").And.Contain("SaveAmountsResult200DefaultValues");
        var model = context.GeneratedFiles.Single(file => file.RelativePath.EndsWith("/ledger.ts", StringComparison.Ordinal)).Content;
        model.Should().Contain("format: \"StockCode\"").And.Contain("minExact: \"0.10000000000000001\"")
            .And.Contain("new valioLosslessJson.LosslessNumber(\"18446744073709551615\")");
        context.GeneratedFiles.Count(file => file.RelativePath == "runtime/constraints.ts").Should().Be(1);
    }

    /// <summary>Checks preflight validation and cache identity through React Query and a local Fetch double.</summary>
    /// <param name="library">The Zod major used by the generated client.</param>
    /// <returns>The strict compilation and runtime assertions.</returns>
    [TestCase("zod3")]
    [TestCase("zod4")]
    [Category("NodeIntegration")]
    public async Task PreservesRequestPresenceAndChecksUntrustedResponses(string library)
    {
        using var harness = new PipelineTestHarness();
        var context = await harness.RunAsync(await LoadDocument(), Options(library, exact: false));
        await GeneratedTypeScriptCompiler.Compile([.. context.GeneratedFiles], library + " wire rules", noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const load = (name, kind) => require(path.join(root, 'api', name, name + '.' + kind + '.js'));
            const { LedgerSchema } = require(path.join(root, 'models/ledger/ledger.schema.js'));
            const { AccountsSchema } = require(path.join(root, 'models/accounts/accounts.schema.js'));
            const { QueryClient } = require('@tanstack/react-query');
            const { getListRowsQueryOptions } = load('listRows', 'query');
            const { validateListRowsRequest } = load('listRows', 'params.schema');
            const { ListRowsQueryParamsDefaultValues: query, ListRowsHeaderParamsDefaultValues: headers } = load('listRows', 'params');
            const { ListRowsResult200HeadersDefaultValues: responseDefaults } = load('listRows', 'results');
            assert.deepEqual(query, {offset:0, enabled:false, term:''});
            assert.deepEqual(headers, {limit:0});
            assert.equal(responseDefaults['X-Count'], 0);
            const params = {route:{code:'😀'}};
            const provided = {...params, query, headers};
            validateListRowsRequest(params);
            for (const invalid of [{route:{}}, {route:{code:'😀x'}}, {...params,headers:{limit:3}},
                ...[null, '', ' ', false, [], -1, 256].map(offset => ({...params, query:{offset}}))])
              assert.throws(() => validateListRowsRequest(invalid));
            assert.throws(() => validateListRowsRequest({route:{code:'😀x'}}),
              error => error.issues[0].code === 'MAX_LENGTH' && error.issues[0].size === 2);
            LedgerSchema.parse({amount:0.3, label:'😀', mail:'valid@example.org'});
            AccountsSchema.parse({first:[{amount:0.3}]});
            const deep = value => Array.from({length:36}).reduce(child => ({child}), value);
            AccountsSchema.parse({first:[{extra:deep('left')}, {extra:deep('right')}]});
            assert.equal(AccountsSchema.safeParse({first:[{extra:deep('same')}, {extra:deep('same')}]}).success, false);
            assert.equal(AccountsSchema.safeParse({first:[]}).success, false);
            assert.equal(AccountsSchema.safeParse({first:[{amount:0.31}]}).success, false);
            for (const bad of [{}, {label:'😀x'}, {amount:0.1}, {amount:1}, {amount:0.31}, {discount:0.30000000000000004},
                {mail:'broken'}, {items:[{a:1,b:2},{b:2,a:1}]}, {a:1,b:1,c:1,d:1,e:1,f:1}])
              assert.equal(LedgerSchema.safeParse(bad).success, false, JSON.stringify(bad));
            const calls = [];
            let response = ['😀'];
            globalThis.fetch = async (url, init) => {
              calls.push([new URL(url, 'https://example.test/'), new Headers(init.headers)]);
              return new Response(JSON.stringify(response), {headers:{'Content-Type':'application/json'}});
            };
            (async () => {
              const cache = new QueryClient({defaultOptions:{queries:{retry:false,staleTime:Infinity}}});
              const omitted = getListRowsQueryOptions(params);
              const explicit = getListRowsQueryOptions(provided);
              assert.notDeepEqual(omitted.queryKey, explicit.queryKey);
              await cache.fetchQuery(omitted);
              await cache.fetchQuery(explicit);
              assert.equal(calls.length, 2);
              assert.equal(calls[0][0].search, '');
              assert.equal(calls[0][1].has('limit'), false);
              assert.deepEqual(Object.fromEntries(calls[1][0].searchParams), {offset:'0',enabled:'false',term:''});
              assert.equal(calls[1][1].get('limit'), '0');
              for (response of [[], ['x','x'], ['a','b','c'], ['😀x']]) {
                cache.clear();
                await assert.rejects(() => cache.fetchQuery(omitted), error => error.stage === 'response');
              }
              cache.clear();
              console.log('wire rules passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "@tanstack/react-query");
        output.Should().Contain("wire rules passed");
    }

    /// <summary>Checks exact export types and the original JSON tokens over a complete Fetch exchange.</summary>
    /// <returns>The generated SDK compilation and lossless boundary assertions.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task ExactDefaultsRemainLosslessAcrossContainersAndRequestBoundaries()
    {
        using var harness = new PipelineTestHarness();
        var context = await harness.RunAsync(await LoadDocument(), Options("zod4", exact: true));
        await GeneratedTypeScriptCompiler.Compile([.. context.GeneratedFiles], "exact defaults", noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const { LosslessNumber } = require('lossless-json');
            const { LedgerDefaultValues: defaults } = require(path.join(root, 'models/ledger/ledger.js'));
            const load = name => require(path.join(root, 'api/saveAmounts/saveAmounts.' + name + '.js'));
            const { SaveAmountsBodyParamsDefaultValues: payload, SaveAmountsHeaderParamsDefaultValues: headers } = load('params');
            const { SaveAmountsResult200DefaultValues: expected } = load('results');
            const { saveAmounts } = load('fetch');
            const amount = '0.300000000000000003';
            const id = '18446744073709551615';
            assert(defaults.account instanceof LosslessNumber);
            assert.equal(defaults.account.toString(), id);
            assert.equal(defaults.prices.x.toString(), '0.100000000000000001');
            assert.equal(expected.body.toString(), id);
            assert.equal(payload.body[0].toString(), amount);
            let calls = 0;
            globalThis.fetch = async (url, init) => {
              ++calls;
              assert.equal(init.body, '[' + amount + ']');
              assert.equal(new Headers(init.headers).get('revision'), '9007199254740993');
              return new Response(id, {headers:{'Content-Type':'application/json'}});
            };
            (async () => {
              for (const body of [undefined, [], [new LosslessNumber('0.300000000000000001')],
                  [new LosslessNumber(amount), new LosslessNumber(amount + '0')]])
                await assert.rejects(() => saveAmounts({headers, body}));
              assert.equal(calls, 0);
              const result = await saveAmounts({headers, ...payload});
              assert.equal(result.body.toString(), id);
              assert.equal(calls, 1);
              console.log('exact defaults passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "lossless-json");
        output.Should().Contain("exact defaults passed");
    }

    /// <summary>Builds the client with explicit exports and optional lossless JSON handling.</summary>
    /// <param name="library">The Zod major.</param>
    /// <param name="exact">Whether to emit lossless numeric tokens.</param>
    /// <returns>The shared generation settings.</returns>
    private static TypeScriptGenerationOptions Options(string library, bool exact) => new()
    {
        Transports = ["fetch"], ValidationLibrary = library, ExactJsonNumbers = exact,
        DetailedValidation = true, GenerateDefaultValues = true, QueryWrapper = "tanstack-react", QueryTransport = "fetch"
    };

    /// <summary>Parses the contract with numeric token text intact.</summary>
    /// <returns>The document passed to the native IR builder.</returns>
    private static async Task<OpenApiDocument> LoadDocument()
    {
        await using var source = new MemoryStream(Encoding.UTF8.GetBytes(Contract));
        var parsed = await OpenApiDocument.LoadAsync(source, "json");
        parsed.Diagnostic?.Errors.Should().BeEmpty();
        return parsed.Document!;
    }
}
