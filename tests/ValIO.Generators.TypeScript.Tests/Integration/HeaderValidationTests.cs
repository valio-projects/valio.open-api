using FluentAssertions;
using NUnit.Framework;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Exercises generated request header diagnostics before Fetch or Axios can serialize any values.</summary>
[TestFixture]
public sealed class HeaderValidationTests
{
    /// <summary>Checks that two invalid headers produce independent issues without retaining their input values.</summary>
    /// <param name="library">The installed validator used by both generated clients.</param>
    /// <returns>A task completed after strict compilation and execution against local transport doubles.</returns>
    [TestCase("zod3")]
    [TestCase("zod4")]
    [TestCase("valibot")]
    [TestCase("typebox")]
    [Category("NodeIntegration")]
    public async Task HeadersReportAllFailuresBeforeSending(string library)
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("Transport/wire-parameter-names.json");
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions
        {
            Transports = ["fetch", "axios"],
            ValidationLibrary = library,
        });
        await GeneratedTypeScriptCompiler.Compile(context.GeneratedFiles, $"{library} request headers", noUncheckedIndexedAccess: true);
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            (async () => {
              for (const transport of ['fetch', 'axios']) {
                const { getWidget } = require(path.join(root, 'api', 'getWidget', 'getWidget.' + transport + '.js'));
                const sent = [];
                const native = transport === 'axios'
                  ? require('axios').create({ adapter: async config => {
                      sent.push(new Headers(config.headers.toJSON()));
                      return { status: 200, data: 'ok', headers: {}, config };
                    } })
                  : async (_, init) => {
                      sent.push(new Headers(init.headers));
                      return Response.json('ok');
                    };
                const read = headers => getWidget({
                  route: { item_id: 'a/b' },
                  query: { Paging_Offset: 0, UserId: '4a14704e-edac-44f7-86f3-fda661dda31b' },
                  headers
                }, undefined, undefined, native);
                const secret = 'fixture-private-header';
                await assert.rejects(read({ X_Trace_ID: { value: secret } }), error => {
                  assert.ok(error instanceof TypeError);
                  assert.match(error.message, /getWidget/);
                  assert.deepEqual(error.issues, [
                    { path: 'X-Request-ID', code: 'REQUIRED' },
                    { path: 'X-Trace-ID', code: 'INVALID_HEADER' }
                  ]);
                  assert.equal(error.cause, undefined);
                  assert.ok(!JSON.stringify(error).includes(secret));
                  return true;
                });
                await assert.rejects(read(undefined), error => {
                  assert.deepEqual(error.issues, [{ path: 'X-Request-ID', code: 'REQUIRED' }]);
                  return true;
                });
                assert.equal(sent.length, 0);
                await read({ X_Request_ID: 'valid-id' });
                assert.equal(sent.length, 1);
                assert.equal(sent[0].get('X-Request-ID'), 'valid-id');
                assert.equal(sent[0].get('X-Trace-ID'), null);
              }
              console.log('header validation passed');
            })().catch(error => { console.error(error); process.exitCode = 1; });
            """, "axios");
        output.Should().Contain("header validation passed");
    }

    /// <summary>Preserves the default client output when no schema library was selected.</summary>
    /// <returns>A task completed after checking the generated modules and Axios implementation.</returns>
    [Test]
    public async Task UnvalidatedClientsDoNotImportHeaderChecks()
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("Transport/wire-parameter-names.json");
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions { Transports = ["axios"] });
        context.GeneratedFiles.Should().NotContain(file => file.RelativePath.EndsWith(".params.schema.ts", StringComparison.Ordinal));
        context.GeneratedFiles.Single(file => file.RelativePath.EndsWith("getWidget.axios.ts", StringComparison.Ordinal))
            .Content.Should().NotContain("validateGetWidgetHeaders");
    }
}
