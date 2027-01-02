using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Generators.GDScript.Options;

namespace ValIO.Generators.GDScript.Tests;

/// <summary>Checks the public configuration contract shared by all GDScript generation hosts.</summary>
[TestFixture]
public sealed class OptionsTests
{
    /// <summary>Preserves case-sensitive resource paths while accepting case-insensitive adapter identifiers.</summary>
    [Test]
    public void ParseOptionsNormalizesIdentifiersAndPreservesResourceCase()
    {
        var descriptor = new GDScriptGeneratorPlugin().OptionsDescriptor;
        var options = descriptor.ParseOptions(new()
        {
            ["stack"] = JsonSerializer.SerializeToElement("Godot"),
            ["transport"] = JsonSerializer.SerializeToElement("HTTPRequest"),
            ["transportPath"] = JsonSerializer.SerializeToElement("res://Network/Adapter.gd"),
            ["validationPath"] = JsonSerializer.SerializeToElement("res://Network/Validation.gd"),
            ["generateContracts"] = JsonSerializer.SerializeToElement(false),
            ["TransportDiagnostics"] = JsonSerializer.SerializeToElement(true),
        }, out var errors);

        errors.Should().BeEmpty();
        var parsed = options.Should().BeOfType<GDScriptGenerationOptions>().Subject;
        descriptor.ValidateOptions(parsed).Should().BeEmpty();
        parsed.TransportPath.Should().Be("res://Network/Adapter.gd");
        parsed.ValidationPath.Should().Be("res://Network/Validation.gd");
        parsed.GenerateContracts.Should().BeFalse();
        parsed.TransportDiagnostics.Should().BeTrue();
        new GDScriptGenerationOptions().GenerateContracts.Should().BeTrue();
        new GDScriptGenerationOptions().TransportDiagnostics.Should().BeFalse();
    }

    /// <summary>Rejects ambiguous option names and malformed JSON values instead of silently choosing defaults.</summary>
    [Test]
    public void ParseOptionsReportsDuplicateUnknownAndNonStringSettings()
    {
        var descriptor = new GDScriptGeneratorPlugin().OptionsDescriptor;
        descriptor.ParseOptions(new()
        {
            ["stack"] = JsonSerializer.SerializeToElement("godot"),
            ["Stack"] = JsonSerializer.SerializeToElement("godot"),
            ["transport"] = JsonSerializer.SerializeToElement(false),
            ["unexpected"] = JsonSerializer.SerializeToElement("value"),
            ["generateContracts"] = JsonSerializer.SerializeToElement("false"),
            ["transportDiagnostics"] = JsonSerializer.SerializeToElement(true),
            ["TransportDiagnostics"] = JsonSerializer.SerializeToElement(false),
            ["TRANSPORTDIAGNOSTICS"] = JsonSerializer.SerializeToElement("true"),
        }, out var errors);

        errors.Should().HaveCount(6);
    }

    /// <summary>Rejects preloads that do not refer to a script inside the Godot project.</summary>
    /// <param name="path">An invalid resource path supplied through project configuration.</param>
    [TestCase("user://adapter.gd")]
    [TestCase("res://../adapter.gd")]
    [TestCase("res://addons//adapter.gd")]
    [TestCase("res://addons/adapter.tscn")]
    public void ValidateOptionsRequiresProjectLocalScript(string path)
    {
        var descriptor = new GDScriptGeneratorPlugin().OptionsDescriptor;
        var errors = descriptor.ValidateOptions(new GDScriptGenerationOptions { TransportPath = path });
        errors.Should().ContainSingle().Which.Should().Contain("transportPath");
        descriptor.ValidateOptions(new GDScriptGenerationOptions { ValidationPath = path })
            .Should().ContainSingle().Which.Should().Contain("validationPath");
    }
}
