using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Plugins;
using ValIO.Core.Services;
using ValIO.Generators.GDScript.Ast.Renderers;
using ValIO.Generators.GDScript.Options;
using ValIO.Generators.GDScript.Steps;

namespace ValIO.Generators.GDScript.Tests;

/// <summary>Checks how the HTTP client preserves form media types and parameter serialization from the IR.</summary>
[TestFixture]
public sealed class FormsTests
{
    /// <summary>A text array shared by path, query and header parameter examples.</summary>
    private static readonly IrArrayType Tags = new() { ElementType = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.String } };

    /// <summary>Verifies that the runtime, which chooses the boundary, also owns the content type.</summary>
    /// <param name="media">The selected request representation.</param>
    /// <param name="models">Whether the caller supplies a typed model.</param>
    /// <param name="expected">The expression producing the transport payload.</param>
    /// <returns>A task completing after the client step has rendered the operation.</returns>
    [TestCase("multipart/form-data", true, "Transport.Form.new(payload, true)")]
    [TestCase("application/x-www-form-urlencoded", true, "Transport.Form.new(payload, false)")]
    [TestCase("Multipart/Form-Data", false, "Transport.Form.new(payload, true)")]
    [TestCase("application/x-www-form-urlencoded; charset=UTF-8", false, "Transport.Form.new(payload, false)")]
    public async Task OptionalFormsFollowBodyPresence(string media, bool models, string expected)
    {
        var operation = new IrOperation(Submit())
        {
            RequestBody = new() { ContentType = media, Type = new IrModelReference { ModelName = "Fields" }, IsRequired = false }
        };
        var context = await GenerateAsync(operation, models);
        context.Warnings.Should().BeEmpty();
        context.GeneratedFiles.Single().Content.Should().Contain("if body != null:")
            .And.Contain(models ? "payload = body.to_dict(validation, \"request.body\")" : "payload = body")
            .And.Contain(expected)
            .And.Contain("if not form.validate(validation, \"request.body\"):")
            .And.Contain("return _invalid_request(_operation, validation)")
            .And.Contain("payload = form")
            .And.NotContain("\"Content-Type\":");
    }

    /// <summary>Keeps file cardinality and presence checks when generated models are disabled.</summary>
    /// <returns>A task completing after the multipart operation is rendered.</returns>
    [Test]
    public async Task MultipartPreservesFileRequirementsAndWireNames()
    {
        var operation = new IrOperation(Submit())
        {
            RequestBody = new() { ContentType = "multipart/form-data", Type = new IrModelReference { ModelName = "Files" }, IsRequired = true }
        };
        var context = await GenerateAsync(operation, models: false);
        context.Warnings.Should().BeEmpty();
        context.GeneratedFiles.Single().Content.Should().Contain("Transport.Form.new(payload, true, {")
            .And.Contain("\"file-name\": Transport.Form.FileField.new(true, false)")
            .And.Contain("\"extra\": Transport.Form.FileField.new(false, true)");
    }

    /// <summary>Tests the positional binding and item delimiters of the supported array styles.</summary>
    /// <returns>A task completing after rendering the parameter dictionaries.</returns>
    [Test]
    public async Task ParameterArraysPreserveTheirDeclaredStyle()
    {
        var operation = new IrOperation(Submit())
        {
            Path = "/submit/{id}",
            PathParameters = [new() { Name = "id", Type = Tags, IsRequired = true }],
            QueryParameters = [
                new() { Name = "id", Type = Tags, IsRequired = true },
                new() { Name = "csv", Type = Tags, IsRequired = false, Explode = false },
                new() { Name = "words", Type = Tags, IsRequired = false, Style = IrParameterStyle.SpaceDelimited },
                new() { Name = "pipes", Type = Tags, IsRequired = false, Style = IrParameterStyle.PipeDelimited }
            ],
            HeaderParameters = [new() { Name = "tags", OriginalName = "X-Tags", Type = Tags, IsRequired = true }]
        };
        var context = await GenerateAsync(operation);
        context.Warnings.Should().BeEmpty();
        context.GeneratedFiles.Single(file => file.RelativePath == "request_validator.gd").Content.Should()
            .Contain("validation.add(path, \"TYPE_MISMATCH\", \"Array\")")
            .And.Contain("Validation.index(path");
        context.GeneratedFiles.Single(file => file.RelativePath == "api_client.gd").Content.Should()
            .Contain("Transport.encode_path_segment(id)")
            .And.Contain("id, validation, \"request.path.id\"")
            .And.Contain("csv, validation, \"request.query.csv\"")
            .And.Contain("tags, validation, \"request.headers.x_tags\"")
            .And.Contain("\"id\": id_2")
            .And.Contain("\"csv\": Transport.QueryList.new(csv, \",\")")
            .And.Contain("\"words\": Transport.QueryList.new(words, \"%20\")")
            .And.Contain("\"pipes\": Transport.QueryList.new(pipes, \"%7C\")")
            .And.Contain("\"X-Tags\": tags");
    }

    /// <summary>Checks that repeated placeholders reuse the same argument, style and unmodified matrix key.</summary>
    /// <param name="style">The path serialization style declared by the operation.</param>
    /// <param name="explode">The explicit explode option, or null to exercise its path default.</param>
    /// <param name="expected">The encoder call that must appear at both positions in the template.</param>
    /// <returns>A task completing after the positional client has been rendered.</returns>
    [TestCase(IrParameterStyle.Simple, true, "Transport.encode_path_segment(tags)")]
    [TestCase(IrParameterStyle.Label, null, "Transport.encode_path_segment(tags, Transport.PathStyle.LABEL, false)")]
    [TestCase(IrParameterStyle.Label, true, "Transport.encode_path_segment(tags, Transport.PathStyle.LABEL, true)")]
    [TestCase(IrParameterStyle.Matrix, null, "Transport.encode_path_segment(tags, Transport.PathStyle.MATRIX, false, \"tag-keys\")")]
    [TestCase(IrParameterStyle.Matrix, true, "Transport.encode_path_segment(tags, Transport.PathStyle.MATRIX, true, \"tag-keys\")")]
    public async Task RepeatedPathArraysUseDeclaredStyle(IrParameterStyle style, bool? explode, string expected)
    {
        var operation = new IrOperation(Submit())
        {
            Path = "/submit/{tag-keys}/copy-{tag-keys}",
            PathParameters = [new()
            {
                Name = "tags", OriginalName = "tag-keys", Type = Tags, Style = style, Explode = explode, IsRequired = true
            }]
        };
        var context = await GenerateAsync(operation);
        context.Warnings.Should().BeEmpty();
        context.GeneratedFiles.Single(file => file.RelativePath == "api_client.gd").Content.Should()
            .Contain($"{expected} + \"/copy-\" + {expected}");
    }

    /// <summary>Ensures a rejected operation produces a diagnostic naming the affected parameter.</summary>
    /// <param name="location">The location that owns the parameter.</param>
    /// <param name="style">The unsupported serialization style for this location and shape.</param>
    /// <returns>A task completing after the generator reports the skipped operation.</returns>
    [TestCase("path", IrParameterStyle.Form)]
    [TestCase("path", IrParameterStyle.DeepObject)]
    [TestCase("header", IrParameterStyle.Form)]
    [TestCase("query", IrParameterStyle.DeepObject)]
    [TestCase("query", IrParameterStyle.PipeDelimited)]
    public async Task UnsupportedStylesAreDiagnosed(string location, IrParameterStyle style)
    {
        var parameter = new IrParameter { Name = "tags", Type = Tags, Style = style, Explode = true, IsRequired = true };
        var operation = new IrOperation(Submit())
        {
            Path = location == "path" ? "/submit/{tags}" : "/submit",
            PathParameters = location == "path" ? [parameter] : [],
            QueryParameters = location == "query" ? [parameter] : [],
            HeaderParameters = location == "header" ? [parameter] : []
        };
        var context = await GenerateAsync(operation);
        context.Warnings.Should().ContainSingle().Which.Should().Contain(location + " parameter 'tags'").And.Contain(style.ToString());
        context.GeneratedFiles.Single().Content.Should().NotContain("func submit(");
    }

    /// <summary>Supplies a minimal operation whose representations are selected by each test.</summary>
    /// <returns>A POST endpoint without parameters or a response body.</returns>
    private static IrOperation Submit() => new()
    {
        MethodName = "submit", Path = "/submit", HttpMethod = "POST",
        PathParameters = [], QueryParameters = [], HeaderParameters = [], Responses = []
    };

    /// <summary>Runs the public client step on a single operation and its form model.</summary>
    /// <param name="operation">The operation to lower to GDScript.</param>
    /// <param name="models">The model generation switch.</param>
    /// <returns>The generated files and diagnostics.</returns>
    private static async Task<GenerationContext> GenerateAsync(IrOperation operation, bool models = true)
    {
        var file = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.File };
        var context = new GenerationContext
        {
            Configuration = new() { GenerateModels = models },
            PluginOptions = new GDScriptGenerationOptions { GenerateContracts = false },
            IrDocument = new()
            {
                Metadata = new(),
                Models = [
                    new() { Name = "Fields", Properties = [
                        new() { Name = "tags", OriginalName = "tags", Type = Tags, IsRequired = true }
                    ] },
                    new() { Name = "Files", Properties = [
                        new() { Name = "fileName", OriginalName = "file-name", Type = file, IsRequired = true },
                        new() { Name = "extra", OriginalName = "extra", Type = new IrArrayType { ElementType = file }, IsRequired = false }
                    ] }
                ],
                Enums = [],
                Clients = [new() { Name = "Example", Operations = [operation] }],
                TypeDependencies = new() { Dependencies = new Dictionary<string, IReadOnlyList<string>>(), TopologicalOrder = [] }
            }
        };
        var step = new GodotClientStep(new NamingConverter(), new GDScriptAstRenderer(), new GDScriptIrTypeMapper());
        await step.ExecuteAsync(context);
        return context;
    }
}
