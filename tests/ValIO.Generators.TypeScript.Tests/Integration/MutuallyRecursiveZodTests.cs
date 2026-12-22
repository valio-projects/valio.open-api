using ValIO.Tests.Fixtures;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Tests.TestHelpers;

namespace ValIO.Generators.TypeScript.Tests.Integration;

/// <summary>Prevents eager JavaScript schema imports from breaking mutually recursive model graphs.</summary>
[TestFixture]
public sealed class MutuallyRecursiveZodTests
{
    /// <summary>The independent three-model fixture exercises arrays, dictionaries, and nullable edges.</summary>
    private const string Schema = "TypeScript/mutually-recursive-zod.json";

    /// <summary>Ensures every model import is deferred while existing transport validation remains generated.</summary>
    /// <param name="validation">The Zod API version used to render schemas.</param>
    /// <returns>The asynchronous generation and structural assertion.</returns>
    [TestCase("zod3")]
    [TestCase("zod4")]
    public async Task MutualModelImports_AreDeferredAcrossContainerEdges(string validation)
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync(Schema);
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions { Transports = ["axios"], ValidationLibrary = validation, QueryWrapper = "tanstack-react" });
        var root = context.GeneratedFiles.Single(file => file.RelativePath.EndsWith("models/root/root.schema.ts", StringComparison.Ordinal)).Content;
        var branch = context.GeneratedFiles.Single(file => file.RelativePath.EndsWith("models/branch/branch.schema.ts", StringComparison.Ordinal)).Content;
        var leaf = context.GeneratedFiles.Single(file => file.RelativePath.EndsWith("models/leaf/leaf.schema.ts", StringComparison.Ordinal)).Content;

        root.Should().Contain("z.lazy(() => BranchSchema)");
        branch.Should().Contain("z.array(z.lazy(() => LeafSchema))");
        leaf.Should().Contain("z.lazy(() => RootSchema)");
        context.GeneratedFiles.Single(file => file.RelativePath.EndsWith("getRoot.axios.ts", StringComparison.Ordinal)).Content.Should().Contain("RootSchema.parse");
        context.GeneratedFiles.Should().Contain(file => file.RelativePath.EndsWith("getRoot.query.ts", StringComparison.Ordinal));
    }

    /// <summary>Loads all entry modules and validates finite nested values against the real Zod runtime.</summary>
    /// <returns>The asynchronous generated-code runtime assertion.</returns>
    [Test]
    [Category("NodeIntegration")]
    public async Task GeneratedMutualSchemas_LoadAndRejectInvalidNestedValues()
    {
        using var harness = new PipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync(Schema);
        var context = await harness.RunAsync(document, new TypeScriptGenerationOptions { Transports = ["axios"], ValidationLibrary = "zod4" });
        var output = await GeneratedTypeScriptRuntime.Run(context, """
            const load = name => require(path.join(root, 'models', name, name + '.schema.js'));
            const rootSchema = load('root').RootSchema;
            const branchSchema = load('branch').BranchSchema;
            const leafSchema = load('leaf').LeafSchema;
            const valid = { name: 'root', branch: { leaves: [{ ancestors: { first: { name: 'ancestor', branch: null } } }] } };
            assert.equal(rootSchema.safeParse(valid).success, true);
            assert.equal(branchSchema.safeParse(valid.branch).success, true);
            assert.equal(leafSchema.safeParse(valid.branch.leaves[0]).success, true);
            assert.equal(rootSchema.safeParse({ name: 'root', branch: { leaves: [{ ancestors: { first: { name: 42 } } }] } }).success, false);
            assert.equal(rootSchema.safeParse({ branch: null }).success, false);
            console.log('mutually recursive Zod schemas passed');
            """);
        output.Should().Contain("mutually recursive Zod schemas passed");
    }
}
