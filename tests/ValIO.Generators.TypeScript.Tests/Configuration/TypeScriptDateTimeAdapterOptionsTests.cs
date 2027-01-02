using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Options;

namespace ValIO.Generators.TypeScript.Tests.Configuration;

/// <summary>Verifies the date-time adapter option across configuration and typed entry points.</summary>
[TestFixture]
public sealed class TypeScriptDateTimeAdapterOptionsTests
{
    /// <summary>Checks that omitted and explicitly disabled adapters retain the regular validation defaults.</summary>
    /// <param name="json">The configuration containing an omitted or disabled adapter.</param>
    [TestCase("{}")]
    [TestCase("{\"dateTimeAdapter\":\"none\"}")]
    public void ParseOptions_NoAdapterKeepsValidationUnspecified(string json)
    {
        var descriptor = new TypeScriptOptionsDescriptor();
        var rawOptions = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
        var options = (TypeScriptGenerationOptions)descriptor.ParseOptions(rawOptions, out var errors)!;

        errors.Should().BeEmpty();
        options.DateTimeAdapter.Should().Be(TypeScriptOptionIds.DateTimeAdapter.None);
        options.ValidationLibrary.Should().BeNull();
    }

    /// <summary>Checks each adapter with default and explicitly selected Zod 4 validation.</summary>
    /// <param name="adapter">The adapter name supplied in configuration.</param>
    /// <param name="validation">The validator name or null to leave it unspecified.</param>
    /// <param name="expectedAdapter">The canonical adapter identifier.</param>
    [TestCase("dayjs", null, TypeScriptOptionIds.DateTimeAdapter.Dayjs)]
    [TestCase("dayjs", "zod4", TypeScriptOptionIds.DateTimeAdapter.Dayjs)]
    [TestCase("date", null, TypeScriptOptionIds.DateTimeAdapter.Date)]
    [TestCase(" Luxon ", "zod4", TypeScriptOptionIds.DateTimeAdapter.Luxon)]
    [TestCase("temporal", null, TypeScriptOptionIds.DateTimeAdapter.Temporal)]
    [TestCase(" Date ", "Zod4", TypeScriptOptionIds.DateTimeAdapter.Date)]
    public void ParseOptions_EnabledAdapterUsesZod4(string adapter, string? validation, string expectedAdapter)
    {
        var descriptor = new TypeScriptOptionsDescriptor();
        var rawOptions = new Dictionary<string, JsonElement> { ["dateTimeAdapter"] = JsonSerializer.SerializeToElement(adapter) };
        if (validation is not null)
            rawOptions["validation"] = JsonSerializer.SerializeToElement(validation);

        var options = (TypeScriptGenerationOptions)descriptor.ParseOptions(rawOptions, out var errors)!;

        errors.Should().BeEmpty();
        options.DateTimeAdapter.Should().Be(expectedAdapter);
        options.ValidationLibrary.Should().Be(TypeScriptOptionIds.Validation.Zod4);
    }

    /// <summary>Checks that the option reports invalid values rather than falling back to string contracts.</summary>
    /// <param name="json">The JSON value supplied for the adapter.</param>
    /// <param name="message">The expected diagnostic fragment.</param>
    [TestCase("\"daysjs\"", "Must be one of: none, dayjs, date")]
    [TestCase("\"\"", "Must be one of: none, dayjs, date")]
    [TestCase("null", "must be a string")]
    [TestCase("true", "must be a string")]
    public void ParseOptions_RejectsInvalidAdapter(string json, string message)
    {
        var rawOptions = new Dictionary<string, JsonElement> { ["dateTimeAdapter"] = JsonSerializer.Deserialize<JsonElement>(json) };

        new TypeScriptOptionsDescriptor().ParseOptions(rawOptions, out var errors);

        errors.Should().ContainSingle().Which.Should().Contain("dateTimeAdapter").And.Contain(message);
    }

    /// <summary>Checks that an explicit incompatible or malformed validator cannot select the Zod 4 fallback.</summary>
    /// <param name="adapter">The enabled adapter name.</param>
    /// <param name="json">The incompatible JSON value supplied for validation.</param>
    [TestCase("dayjs", "\"zod3\"")]
    [TestCase("date", "\"zod\"")]
    [TestCase("date", "\"typebox\"")]
    [TestCase("dayjs", "\"valibot\"")]
    [TestCase("dayjs", "\"none\"")]
    [TestCase("date", "\"\"")]
    [TestCase("date", "null")]
    [TestCase("date", "42")]
    public void ParseOptions_RejectsExplicitIncompatibleValidation(string adapter, string json)
    {
        var rawOptions = new Dictionary<string, JsonElement>
        {
            ["dateTimeAdapter"] = JsonSerializer.SerializeToElement(adapter),
            ["validation"] = JsonSerializer.Deserialize<JsonElement>(json),
        };

        new TypeScriptOptionsDescriptor().ParseOptions(rawOptions, out var errors);

        errors.Should().ContainSingle().Which.Should().Contain("dateTimeAdapter").And.Contain("Zod 4.1");
    }

    /// <summary>Verifies that direct options receive the same default and reject unsupported choices.</summary>
    [Test]
    public void ValidateOptions_RequiresSupportedAdapterAndValidationLibrary()
    {
        var descriptor = new TypeScriptOptionsDescriptor();
        var options = new TypeScriptGenerationOptions { DateTimeAdapter = TypeScriptOptionIds.DateTimeAdapter.Date };

        options.ValidationLibrary.Should().Be(TypeScriptOptionIds.Validation.Zod4);
        descriptor.ValidateOptions(options).Should().BeEmpty();

        options.ValidationLibrary = TypeScriptOptionIds.Validation.Zod3;
        descriptor.ValidateOptions(options).Should().ContainSingle().Which.Should().Contain("Zod 4.1");

        options.DateTimeAdapter = "dates";
        descriptor.ValidateOptions(options).Should().ContainSingle().Which.Should().Contain("dates");

        options.DateTimeAdapter = TypeScriptOptionIds.DateTimeAdapter.None;
        descriptor.ValidateOptions(options).Should().BeEmpty();
        options.ValidationLibrary.Should().Be(TypeScriptOptionIds.Validation.Zod3);
    }

    /// <summary>Verifies the supported values and default exposed to CLI and graphical configuration tools.</summary>
    [Test]
    public void GetOptionDescriptions_ListsSupportedAdapters()
    {
        var description = new TypeScriptOptionsDescriptor().GetOptionDescriptions().Single(option => option.Name == "dateTimeAdapter");

        description.IsRequired.Should().BeFalse();
        description.Kind.Should().Be(OptionKind.EnumSingle);
        description.DefaultValue.Should().Be(TypeScriptOptionIds.DateTimeAdapter.None);
        description.Choices!.Select(choice => choice.Id).Should().Equal(
            TypeScriptOptionIds.DateTimeAdapter.None, TypeScriptOptionIds.DateTimeAdapter.Dayjs, TypeScriptOptionIds.DateTimeAdapter.Date,
            TypeScriptOptionIds.DateTimeAdapter.Luxon, TypeScriptOptionIds.DateTimeAdapter.Temporal);
    }
}
