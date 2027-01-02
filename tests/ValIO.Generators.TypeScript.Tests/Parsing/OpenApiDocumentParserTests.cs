using ValIO.Tests.Fixtures;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Generators.TypeScript.Tests.TestHelpers;

namespace ValIO.Generators.TypeScript.Tests.Parsing;

/// <summary>
/// Tests for OpenAPI document loading. Uses the PipelineTestHarness
/// embedded-resource loader, which exercises the Microsoft.OpenApi
/// parser used everywhere in ValIO.
/// </summary>
[TestFixture]
public class OpenApiDocumentParserTests
{
    [Test]
    public async Task SimpleSchema_LoadsRootInfo()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        doc.Should().NotBeNull();
        doc.Info.Should().NotBeNull();
        doc.Info.Title.Should().NotBeNullOrEmpty();
    }

    [Test]
    public async Task SimpleSchema_ResolvesSchemaReferences()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        doc.Components!.Schemas.Should().ContainKey("User");
        doc.Components.Schemas.Should().ContainKey("UserRole");
    }

    [Test]
    public async Task PetstoreSchema_LoadsAllPaths()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/petstore.json");
        doc.Paths.Should().NotBeEmpty();
        doc.Paths!.Should().ContainKey("/pet");
    }

    /// <summary>Confirms the Dog definition retains its allOf composition.</summary>
    /// <returns>Completion after the fixture is parsed and its schema checked.</returns>
    [Test]
    public async Task ComplexSchema_PreservesAllOfComposition()
    {
        var doc = await OpenApiFixture.LoadAsync("TypeScript/complex-schema.json");
        var dog = doc.RequireSchema("Dog");
        // dog uses allOf; verify the parser preserved that composition (.AllOf is non-null).
        dog.AllOf.Should().NotBeNullOrEmpty();
    }

    /// <summary>Confirms the Animal alternatives remain a oneOf composition.</summary>
    /// <returns>Completion after the fixture is parsed and its schema checked.</returns>
    [Test]
    public async Task ComplexSchema_PreservesOneOfComposition()
    {
        var doc = await OpenApiFixture.LoadAsync("TypeScript/complex-schema.json");
        var animal = doc.RequireSchema("Animal");
        animal.OneOf.Should().NotBeNullOrEmpty();
    }

    /// <summary>Checks that the recursive node still exposes its children property.</summary>
    /// <returns>Completion after the fixture is parsed and its schema checked.</returns>
    [Test]
    public async Task ComplexSchema_RecursiveTreeNodeReferenceLoads()
    {
        var doc = await OpenApiFixture.LoadAsync("TypeScript/complex-schema.json");
        var tree = doc.RequireSchema("TreeNode");
        tree.Properties.Should().ContainKey("children");
    }
}
