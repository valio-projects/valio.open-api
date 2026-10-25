using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using ValIO.Generators.TypeScript.Ast.Renderers;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.TanStackQuery.Ast.Builders;
using ValIO.Generators.TypeScript.Tests.TestHelpers;

namespace ValIO.Generators.TypeScript.Tests.Builders;

/// <summary>Verifies the generated safe query boundary independently of operation selection or hook wiring.</summary>
[TestFixture]
public sealed class TanStackQueryErrorPolicyBuilderTests
{
    /// <summary>Checks the AST keeps failures local and installs cancellation guards on both promise outcomes.</summary>
    [Test]
    public void Body_DiscardsUpstreamFailuresAndObservesBothCancellationOutcomes()
    {
        var source = RenderBoundary("Unable to load credentials.");

        source.Should().Contain("await clientCall().then(");
        source.Should().Contain("new Error(\"Unable to load credentials.\")");
        source.Should().Contain("status: response.status");
        source.Should().Contain("status: 0");
        source.Split("context.signal.aborted", StringSplitOptions.None).Should().HaveCount(3);
        source.Split("throw context.signal.reason", StringSplitOptions.None).Should().HaveCount(3);
        source.Should().NotContain("catch");
        source.Should().NotContain("cause");
        source.Should().NotContain("response.body");
        source.Should().NotContain("response.config");
        source.Should().NotContain("response.request");
    }

    /// <summary>Rejects unusable collaborator arguments before creating a query function body.</summary>
    [Test]
    public void Body_RequiresCallAndFixedNonblankMessage()
    {
        Action missingCall = () => TanStackQueryErrorPolicyBuilder.BuildBody(null!, "Unavailable.");
        missingCall.Should().Throw<ArgumentNullException>();
        foreach (var message in new[] { null, "", " " })
        {
            Action invalidMessage = () => TanStackQueryErrorPolicyBuilder.BuildBody(Call(), message!);
            invalidMessage.Should().Throw<ArgumentException>();
        }
    }

    /// <summary>Executes the emitted promise boundary against HTTP, validation, network, and cancellation failures.</summary>
    /// <returns>The asynchronous JavaScript runtime assertion.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task Body_RuntimeSanitizesFailuresPreservesSuccessAndCancellation()
    {
        using var harness = new PipelineTestHarness();
        var document = await PipelineTestHarness.LoadDocumentFromJsonAsync("""
            {"openapi":"3.1.0","info":{"title":"Safe query boundary","version":"1"},"paths":{}}
            """);
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions { Transports = ["axios"] });
        context.GeneratedFiles.Clear();
        context.GeneratedFiles.Add(new GeneratedFile("boundary.ts", "export const execute = " + RenderBoundary("Unable to load credentials.") + ";"));
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const { execute } = require(path.join(root, 'boundary.js'));
            const secret = 'upstream-private-payload-never-cache';
            const message = 'Unable to load credentials.';
            async function safeFailure(call, status) {
              const controller = new AbortController();
              await assert.rejects(() => execute({ signal: controller.signal }, call), error => {
                assert(error instanceof Error);
                assert.equal(error.message, message);
                assert.equal(error.status, status);
                assert.deepEqual(Object.keys(error), ['status']);
                assert.equal('body' in error, false);
                assert.equal('response' in error, false);
                assert.equal('request' in error, false);
                assert.equal('config' in error, false);
                assert.equal('cause' in error, false);
                assert.equal(JSON.stringify(error).includes(secret), false);
                assert.equal(String(error.stack).includes(secret), false);
                return true;
              });
            }
            async function main() {
              const success = { isSuccessful: true, isFailed: false, status: 200, body: { items: ['public'] } };
              assert.equal(await execute({ signal: new AbortController().signal }, async () => success), success);
              await safeFailure(async () => ({ isSuccessful: false, isFailed: true, status: 403, body: { message: secret } }), 403);
              await safeFailure(async () => { throw Object.assign(new Error(secret), { request: secret, config: { token: secret } }); }, 0);
              await safeFailure(async () => { throw { name: 'ZodError', issues: [{ input: secret }], message: secret }; }, 0);
              for (const result of [success, { isSuccessful: false, status: 401, body: secret }]) {
                const controller = new AbortController();
                const reason = new Error('caller-requested cancellation');
                controller.abort(reason);
                await assert.rejects(() => execute({ signal: controller.signal }, async () => result), error => error === reason);
              }
              const controller = new AbortController();
              const reason = new Error('caller-requested cancellation');
              controller.abort(reason);
              await assert.rejects(() => execute({ signal: controller.signal }, async () => { throw new Error(secret); }), error => error === reason);
              console.log('safe query error boundary passed');
            }
            main().catch(error => { console.error(error); process.exitCode = 1; });
            """);
        output.Should().Contain("safe query error boundary passed");
    }

    /// <summary>Creates the asynchronous transport invocation consumed by the production builder.</summary>
    /// <returns>The fixed local client call expression.</returns>
    private static CallExpressionNode Call() => new(new IdentifierExpressionNode(new IdentifierNode("clientCall")));

    /// <summary>Renders the generated boundary using ordinary TypeScript AST parameters and an asynchronous arrow.</summary>
    /// <param name="message">The fixed application-owned message.</param>
    /// <returns>The executable asynchronous arrow function source.</returns>
    private static string RenderBoundary(string message)
    {
        var arrow = new ArrowFunctionExpressionNode(
            [new ParameterDeclarationNode(new IdentifierNode("context"), type: null), new ParameterDeclarationNode(new IdentifierNode("clientCall"), type: null)],
            TanStackQueryErrorPolicyBuilder.BuildBody(Call(), message),
            isAsync: true);
        return new TypeScriptAstRenderer().VisitArrowFunctionExpression(arrow);
    }
}
