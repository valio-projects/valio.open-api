using ValIO.Tests.Fixtures;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Generators.TypeScript.Tests.TestHelpers;

namespace ValIO.Generators.TypeScript.Tests.Parsing;

/// <summary>
/// Edge cases for the OpenAPI document parser.
/// </summary>
[TestFixture]
public class ParserEdgeCasesTests
{
    [Test]
    public async Task Petstore_HasAtLeastOnePathWithMultipleOperations()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/petstore.json");
        // /pet path has POST, PUT in Petstore 3.0.
        doc.Paths!["/pet"].Operations.Should().HaveCountGreaterThanOrEqualTo(2);
    }

    /// <summary>Checks that both scalar and collection references survive the Pet definition.</summary>
    /// <returns>Completion after the fixture is parsed and its schema checked.</returns>
    [Test]
    public async Task Petstore_ResolvesNestedReferences()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/petstore.json");
        var pet = doc.RequireSchema("Pet");
        // Pet references Category and Tag.
        pet.Properties.Should().ContainKey("category");
        pet.Properties.Should().ContainKey("tags");
    }

    /// <summary>Verifies the discriminator key and all three wire mappings.</summary>
    /// <returns>Completion after the fixture is parsed and its schema checked.</returns>
    /// <exception cref="AssertionException">The parsed Animal declaration has no discriminator.</exception>
    [Test]
    public async Task ComplexSchema_AnimalOneOfHasDiscriminator()
    {
        var doc = await OpenApiFixture.LoadAsync("TypeScript/complex-schema.json");
        var animal = doc.RequireSchema("Animal");
        var discriminator = animal.Discriminator ?? throw new AssertionException("Animal requires a discriminator.");
        discriminator.PropertyName.Should().Be("kind");
        discriminator.Mapping.Should().ContainKeys("dog", "cat", "bird");
    }

    /// <summary>Checks that a recursive property remains an array with a schema for its items.</summary>
    /// <returns>Completion after the fixture is parsed and its schema checked.</returns>
    [Test]
    public async Task ComplexSchema_TreeNode_ChildrenIsArrayOfTreeNode()
    {
        var doc = await OpenApiFixture.LoadAsync("TypeScript/complex-schema.json");
        var tree = doc.RequireSchema("TreeNode");
        var children = tree.RequireProperty("children");
        children.Type.Should().Be(JsonSchemaType.Array);
        // Items should resolve to TreeNode (self-reference).
        children.Items.Should().NotBeNull();
    }

    /// <summary>Reads the users operation by method to ignore path dictionary ordering.</summary>
    /// <returns>Completion after the fixture is parsed and its schema checked.</returns>
    [Test]
    public async Task SimpleSchema_OperationIds_ArePresent()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var op = doc.RequireOperation("/users", HttpMethod.Get);
        op.OperationId.Should().Be("getUsers");
    }

    /// <summary>Preserves the nonempty set of tags declared on POST /pet.</summary>
    /// <returns>Completion after the fixture is parsed and its schema checked.</returns>
    [Test]
    public async Task Petstore_OperationsTagged()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/petstore.json");
        var addPet = doc.RequireOperation("/pet", HttpMethod.Post);
        addPet.Tags.Should().NotBeNullOrEmpty();
    }
}
