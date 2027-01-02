using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Options;

namespace ValIO.Generators.TypeScript.Tests.Configuration;

/// <summary>Checks option discovery and validation at the public profile boundary before AST creation.</summary>
[TestFixture]
public sealed class TypeScriptObservabilityOptionsTests
{
    /// <summary>Keeping the profile empty must not require telemetry or a frontend framework.</summary>
    [Test]
    public void EmptyProfileLeavesAllInstrumentationAndProjectionsDisabled()
    {
        // Arrange
        var descriptor = new TypeScriptOptionsDescriptor();

        // Act
        var options = (TypeScriptGenerationOptions)descriptor.ParseOptions([], out var errors)!;

        // Assert
        errors.Should().BeEmpty();
        descriptor.ValidateOptions(options).Should().BeEmpty();
        options.SignalRDiagnostics.Should().BeFalse();
        options.SignalRValidation.Should().BeFalse();
        options.SignalROpenTelemetry.Should().BeFalse();
        options.SignalRFrameworks.Should().BeEmpty();
        options.TransportDiagnostics.Should().BeFalse();
        options.TransportOpenTelemetry.Should().BeFalse();
        options.AxiosDiagnostics.Should().BeFalse();
        options.CalendarAdapter.Should().Be("none");
        options.DurationAdapter.Should().Be("none");
        options.ValidationLibrary.Should().BeNull();
    }

    /// <summary>Type mismatches must not silently enable instrumentation or abort later option validation.</summary>
    /// <param name="key">Opt-in switch being described and parsed.</param>
    [TestCase("transportDiagnostics")]
    [TestCase("transportOpenTelemetry")]
    [TestCase("signalRDiagnostics")]
    [TestCase("signalRValidation")]
    [TestCase("signalROpenTelemetry")]
    [TestCase("axiosDiagnostics")]
    public void BooleanOptionsRejectStrings(string key)
    {
        // Arrange
        var descriptor = new TypeScriptOptionsDescriptor();
        var input = new Dictionary<string, JsonElement> { [key] = JsonSerializer.SerializeToElement("true") };

        // Act
        descriptor.ParseOptions(input, out var errors);
        var option = descriptor.GetOptionDescriptions().Single(item => item.Name == key);

        // Assert
        option.Kind.Should().Be(OptionKind.Bool);
        option.IsRequired.Should().BeFalse();
        option.DefaultValue.Should().Be("false");
        errors.Should().Equal($"Option '{key}' must be a boolean");
    }

    /// <summary>Each array element has its own diagnostic. Valid aliases keep their original selection order.</summary>
    [Test]
    public void MalformedArrayMembersAreDiagnosedByPositionWithoutDroppingOtherValues()
    {
        // Arrange
        var descriptor = new TypeScriptOptionsDescriptor();
        var input = new Dictionary<string, JsonElement>
        {
            ["signalRFrameworks"] = JsonSerializer.SerializeToElement<object?[]>(["Vue", " react ", false, "react", "missing", null]),
            ["transports"] = JsonSerializer.SerializeToElement<object?[]>(["angular", "ANGULAR-RXJS", 3, "axios", null, "ky"]),
            ["signalROpenTelemetry"] = JsonSerializer.SerializeToElement(true),
            ["transportOpenTelemetry"] = JsonSerializer.SerializeToElement(true),
        };

        // Act
        var options = (TypeScriptGenerationOptions)descriptor.ParseOptions(input, out var errors)!;

        // Assert
        options.Transports.Should().Equal("angular-rxjs", "axios", "ky");
        options.SignalRFrameworks.Should().Equal("vue", "react");
        options.SignalROpenTelemetry.Should().BeTrue();
        options.TransportOpenTelemetry.Should().BeTrue();
        errors.Should().HaveCount(5);
        foreach (var index in new[] { 2, 4, 5 })
            errors.Should().ContainSingle(message => message.Contains($"'signalRFrameworks' at index {index}"));
        errors.Should().ContainSingle(message => message.Contains("'transports' at index 2"));
        errors.Should().ContainSingle(message => message.Contains("'transports' at index 4"));
    }

    /// <summary>Typed callers cannot bypass the resource allowlist by skipping the JSON parser.</summary>
    [Test]
    public void TypedProfilesRejectUnknownBindingsBeforeLoadingRuntimeFiles()
    {
        // Arrange
        var profile = new TypeScriptGenerationOptions { SignalRFrameworks = ["angular", "unsupported"] };

        // Act
        var errors = new TypeScriptOptionsDescriptor().ValidateOptions(profile);

        // Assert
        errors.Should().ContainSingle().Which.Should().Contain("signalRFrameworks").And.Contain("unsupported");
    }

    /// <summary>Calendar and duration providers can opt into Zod independently from the instant provider.</summary>
    /// <param name="key">Provider for a non-instant string format.</param>
    [TestCase("calendarAdapter")]
    [TestCase("durationAdapter")]
    public void TemporalProvidersChooseZodOnlyWhenTheUserHasNotChosenAValidator(string key)
    {
        // Arrange
        var descriptor = new TypeScriptOptionsDescriptor();
        var profile = new Dictionary<string, JsonElement> { [key] = JsonSerializer.SerializeToElement(" Temporal ") };

        // Act
        var options = (TypeScriptGenerationOptions)descriptor.ParseOptions(profile, out var accepted)!;
        profile["validation"] = JsonSerializer.SerializeToElement("zod3");
        descriptor.ParseOptions(profile, out var incompatible);
        profile.Remove("validation");
        profile[key] = JsonSerializer.SerializeToElement("other");
        descriptor.ParseOptions(profile, out var unknown);
        profile[key] = JsonSerializer.SerializeToElement(false);
        descriptor.ParseOptions(profile, out var malformed);

        // Assert
        accepted.Should().BeEmpty();
        options.DateTimeAdapter.Should().Be("none");
        options.CalendarAdapter.Should().Be(key == "calendarAdapter" ? "temporal" : "none");
        options.DurationAdapter.Should().Be(key == "durationAdapter" ? "temporal" : "none");
        options.ValidationLibrary.Should().Be(TypeScriptOptionIds.Validation.Zod4);
        incompatible.Should().ContainSingle().Which.Should().Contain(key).And.Contain("Zod 4.1");
        unknown.Should().ContainSingle().Which.Should().Contain(key).And.Contain("none, temporal");
        malformed.Should().Equal($"Option '{key}' must be a string");
    }

    /// <summary>Adopts Zod when unspecified, preserving an explicit compatible validator and rejecting invalid profiles.</summary>
    [Test]
    public void SignalRChecksRejectInvalidValidatorsAtBothConfigurationBoundaries()
    {
        // Arrange
        var descriptor = new TypeScriptOptionsDescriptor();
        var profile = new Dictionary<string, JsonElement> { ["signalRValidation"] = JsonSerializer.SerializeToElement(true) };

        // Act
        var defaults = (TypeScriptGenerationOptions)descriptor.ParseOptions(profile, out var omitted)!;
        profile["validation"] = JsonSerializer.SerializeToElement("Zod3");
        var legacy = (TypeScriptGenerationOptions)descriptor.ParseOptions(profile, out var accepted)!;
        profile["validation"] = JsonSerializer.SerializeToElement("valibot");
        var incompatible = (TypeScriptGenerationOptions)descriptor.ParseOptions(profile, out var invalid)!;
        var typedErrors = descriptor.ValidateOptions(incompatible);

        // Assert
        defaults.SignalRValidation.Should().BeTrue();
        defaults.ValidationLibrary.Should().Be("zod4");
        omitted.Should().BeEmpty();
        accepted.Should().BeEmpty();
        legacy.ValidationLibrary.Should().Be("zod3");
        invalid.Should().Equal("Option 'signalRValidation' requires Zod 3 or Zod 4.");
        typedErrors.Should().Equal(invalid);
    }
}
