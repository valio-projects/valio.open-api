using ValIO.Tests.Fixtures;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.Services;
using ValIO.Generators.TypeScript.Tests.TestHelpers;

namespace ValIO.Generators.TypeScript.Tests.Core;

/// <summary>
/// Unit tests for <see cref="SchemaResolver"/> and
/// <see cref="CachingSchemaResolver"/> — every IrBuilder pass depends on these.
/// </summary>
[TestFixture]
public class SchemaResolverTests
{
    /// <summary>Ensures resolving an inline identifier does not allocate a replacement schema.</summary>
    /// <returns>Completion after the fixture is parsed and its schema checked.</returns>
    [Test]
    public async Task SchemaResolver_ResolvesInlineSchema_Unchanged()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var resolver = new SchemaResolver(doc);
        // User.properties.id is inline (no $ref) — ResolveSchema should return it as-is.
        var idSchema = doc.RequireSchema("User").RequireProperty("id");
        var resolved = resolver.ResolveSchema(idSchema);
        resolved.Should().BeSameAs(idSchema);
    }

    /// <summary>Checks that resolving the User component retains its identifier property.</summary>
    /// <returns>Completion after the fixture is parsed and its schema checked.</returns>
    [Test]
    public async Task SchemaResolver_ResolvesUserModel_FromComponents()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var resolver = new SchemaResolver(doc);
        var userSchema = doc.RequireSchema("User");
        var resolved = resolver.ResolveSchema(userSchema);
        resolved.Should().NotBeNull();
        resolved.Properties.Should().ContainKey("id");
    }

    /// <summary>Checks that repeated resolutions return the same cached schema instance.</summary>
    /// <returns>Completion after the fixture is parsed and its schema checked.</returns>
    [Test]
    public async Task CachingSchemaResolver_DelegatesAndCaches()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var inner = new SchemaResolver(doc);
        var caching = new CachingSchemaResolver(inner);

        var userSchema = doc.RequireSchema("User");
        var first = caching.ResolveSchema(userSchema);
        var second = caching.ResolveSchema(userSchema);

        first.Should().BeSameAs(second, "cached lookup returns the identical instance");
    }

    /// <summary>Confirms that a model and an enum cannot share an entry in the resolution cache.</summary>
    /// <returns>Completion after the fixture is parsed and its schema checked.</returns>
    [Test]
    public async Task CachingSchemaResolver_DifferentSchemas_AreIndependent()
    {
        var doc = await OpenApiFixture.LoadAsync("Examples/simple-schema.json");
        var inner = new SchemaResolver(doc);
        var caching = new CachingSchemaResolver(inner);

        var userResolved = caching.ResolveSchema(doc.RequireSchema("User"));
        var roleResolved = caching.ResolveSchema(doc.RequireSchema("UserRole"));

        userResolved.Should().NotBeSameAs(roleResolved);
    }
}
