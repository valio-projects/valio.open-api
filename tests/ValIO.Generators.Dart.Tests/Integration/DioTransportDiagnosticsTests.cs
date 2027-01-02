using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.Dart.Options;
using ValIO.Generators.Dart.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.Dart.Tests.Integration;

/// <summary>Verifies the opt-in Dart runtime and integration with the original Dio pipeline.</summary>
[TestFixture]
public sealed class DioTransportDiagnosticsTests
{
    /// <summary>Checks strict boolean parsing and output compatibility with diagnostics disabled.</summary>
    /// <returns>A task that completes after comparing both default outputs.</returns>
    [Test]
    public async Task DisabledByDefaultAndOnlyAcceptsABoolean()
    {
        var descriptor = new DartOptionsDescriptor();
        var defaults = (DartGenerationOptions)descriptor.ParseOptions([], out var errors)!;
        errors.Should().BeEmpty();
        defaults.TransportDiagnostics.Should().BeFalse();
        var disabled = (DartGenerationOptions)descriptor.ParseOptions(
            new() { ["transportDiagnostics"] = JsonSerializer.SerializeToElement(false) }, out errors)!;
        errors.Should().BeEmpty();
        var enabled = (DartGenerationOptions)descriptor.ParseOptions(
            new() { ["transportDiagnostics"] = JsonSerializer.SerializeToElement(true) }, out errors)!;
        errors.Should().BeEmpty();
        enabled.TransportDiagnostics.Should().BeTrue();
        descriptor.ParseOptions(new() { ["transportDiagnostics"] = JsonSerializer.SerializeToElement("true") }, out errors);
        errors.Should().ContainSingle().Which.Should().Contain("transportDiagnostics");
        var option = descriptor.GetOptionDescriptions().Single(item => item.Name == "transportDiagnostics");
        option.DefaultValue.Should().Be("false");
        option.Kind.Should().Be(OptionKind.Bool);

        using var harness = new DartPipelineTestHarness();
        var document = await LoadContract();
        var original = await harness.RunAsync(document);
        var explicitlyDisabled = await harness.RunAsync(document, disabled);
        explicitlyDisabled.GeneratedFiles.Should().BeEquivalentTo(original.GeneratedFiles);
        original.GeneratedFiles.Should().NotContain(file => file.RelativePath == "runtime/dio_diagnostics.dart");
        var source = original.GeneratedFiles.Single(file => file.RelativePath == "api/entries_service.dart").Content;
        source.Should().Contain("EntriesService(this._dio);").And.NotContain("onValioDiagnostic");
        source.Should().Contain("_dio.request<dynamic>('/options', options: Options(method: 'OPTIONS'))");
    }

    /// <summary>Checks stage placement around generated client code, including operations without a payload.</summary>
    /// <returns>A task that completes after inspecting the rendered service and its runtime.</returns>
    [Test]
    public async Task EmitsOneRuntimeAndUsesContractMetadataAtCallBoundaries()
    {
        using var harness = new DartPipelineTestHarness();
        var context = await harness.RunAsync(await LoadContract(), new DartGenerationOptions { TransportDiagnostics = true });
        context.GeneratedFiles.Should().ContainSingle(file => file.RelativePath == "runtime/dio_diagnostics.dart");
        var source = context.GeneratedFiles.Single(file => file.RelativePath == "api/entries_service.dart").Content;
        source.Should().Contain("import '../runtime/dio_diagnostics.dart' as _valioDiagnostics;");
        source.Should().Contain("_valioDiagnostics.ValioDioCall('getEntry', 'GET', '/entries/{entry-id}', _onValioDiagnostic)");
        source.Should().Contain("_valioDiagnostics.ValioDioCall('ping', 'POST', '/ping', _onValioDiagnostic)");
        source.Should().Contain("_dio.request<dynamic>('/options', options: _valioCall.options(_dio, Options(method: 'OPTIONS')))");
        source.Should().Contain("_valioCall.failure(_valioCause);").And.Contain("rethrow;").And.Contain("_valioCall.finish();");
    }

    /// <summary>Executes the generated client against Dio's request and response pipelines with a deterministic adapter.</summary>
    /// <returns>A task that completes after the native Dart assertions pass.</returns>
    [Test]
    [Category("DartIntegration")]
    public async Task ObservesNativeDioWithoutChangingResultsOrErrors()
    {
        using var harness = new DartPipelineTestHarness();
        var context = await harness.RunAsync(await LoadContract(), new DartGenerationOptions { TransportDiagnostics = true });
        await CheckNativePackage(context, "dio_diagnostics_test.dart");
    }

    /// <summary>Rejects nested path arrays before a native collection description could be sent on the wire.</summary>
    /// <returns>The generation failure assertion for an unsupported collection shape.</returns>
    [Test]
    public async Task RejectsNestedPathArrays()
    {
        using var harness = new DartPipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("NativeClients/requests-3.1.json");
        var parameters = document.Paths!["/entries/{entry-id}"].Operations![HttpMethod.Get].Parameters!;
        var schema = (OpenApiSchema)parameters.Single(parameter => parameter.Name == "entry-id").Schema!;
        schema.Type = JsonSchemaType.Array;
        schema.Items = new OpenApiSchema { Type = JsonSchemaType.Array, Items = new OpenApiSchema { Type = JsonSchemaType.String } };
        Func<Task> generate = () => harness.RunAsync(document);
        await generate.Should().ThrowAsync<NotSupportedException>().WithMessage("*path array 'entry-id'*");
    }

    /// <summary>Verifies the generated types and options for raw media and documented bodyless statuses.</summary>
    /// <param name="diagnostics">Whether the client decorates native Dio options with transport diagnostics.</param>
    /// <returns>A task that completes after checking the generated service declaration.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task EmitsDioWireOptionsAndNullableMixedSuccess(bool diagnostics)
    {
        using var harness = new DartPipelineTestHarness();
        var context = await harness.RunAsync(await LoadWireContract(), new DartGenerationOptions { TransportDiagnostics = diagnostics });
        var source = context.GeneratedFiles.Single(file => file.RelativePath == "api/review_service.dart").Content;
        source.Should().Contain("import 'dart:typed_data';");
        source.Should().Contain("Future<Uint8List> raw()").And.Contain("Future<Uint8List> rawString()");
        source.Should().Contain("ResponseType.bytes").And.Contain("ResponseType.plain");
        source.Should().Contain("Future<void> writeData({required Uint8List body})")
            .And.Contain("contentType: 'application/octet-stream'")
            .And.Contain("contentType: 'text/plain; charset=utf-8'");
        source.Should().Contain("Future<int?> maybe()").And.Contain("statusCode == 202")
            .And.Contain("statusCode == 204").And.Contain("statusCode == 205");
        source.Should().Contain("Uri.encodeComponent(_valioItem.toString())")
            .And.Contain("_valioItem.toString().contains('.')")
            .And.Contain("'body': headerBody")
            .And.Contain("join(',')").And.Contain("join('.')").And.Contain("join(';codes=')");
        source.Should().Contain("Future<int?> range()").And.Contain("Future<int?> typedRange()")
            .And.Contain("_valioStatus != 200").And.Contain("_valioStatus != 201");
        source.Should().Contain("'X-Request-ID': xRequestId").And.Contain("if (xOptional != null) 'X-Optional': xOptional")
            .And.Contain("if (q != null) 'q': q");
        source.Should().Contain("/parameter/${Uri.encodeComponent(key.toString())}");
    }

    /// <summary>Runs raw media, bodyless replies and parameter omission through the configured Dio adapter.</summary>
    /// <param name="diagnostics">Whether the generated source includes the observer runtime.</param>
    /// <returns>A task completing when the Dart transport assertions pass.</returns>
    [TestCase(false)]
    [TestCase(true)]
    [Category("DartIntegration")]
    public async Task PreservesNativeDioWireContracts(bool diagnostics)
    {
        using var harness = new DartPipelineTestHarness();
        var context = await harness.RunAsync(await LoadWireContract(), new DartGenerationOptions { TransportDiagnostics = diagnostics });
        await CheckNativePackage(context, "dio_wire_test.dart", diagnostics ? ["diagnostics"] : []);
    }

    /// <summary>Loads the independent raw-media and mixed-status wire fixture through OpenAPI.NET.</summary>
    /// <returns>The input document consumed by the ordinary Dart generation pipeline.</returns>
    private static async Task<OpenApiDocument> LoadWireContract()
    {
        var contract = SourceResource.Read(typeof(DioTransportDiagnosticsTests).Assembly, "ValIO.Dart.Tests.dio_wire_contract.json");
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(contract));
        var parsed = await OpenApiDocument.LoadAsync(stream, "json");
        parsed.Diagnostic?.Errors.Should().BeEmpty();
        return parsed.Document!;
    }

    /// <summary>Writes generated sources and runs the selected Dart consumer in a temporary package.</summary>
    /// <param name="context">The unmodified output of the Dart generator.</param>
    /// <param name="scriptName">The embedded Dart consumer filename.</param>
    /// <param name="arguments">The consumer arguments describing the generated configuration.</param>
    /// <returns>A task that completes once the native consumer passes.</returns>
    private static async Task CheckNativePackage(GenerationContext context, string scriptName, params string[] arguments)
    {
        var executable = Environment.GetEnvironmentVariable("VALIO_DART_EXECUTABLE");
        if (string.IsNullOrWhiteSpace(executable))
            Assert.Ignore("Set VALIO_DART_EXECUTABLE to run the generated Dart client through Dio.");

        var directory = Directory.CreateTempSubdirectory("valio-dart-diagnostics-");
        try
        {
            foreach (var file in context.GeneratedFiles)
            {
                var target = Path.Combine(directory.FullName, file.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                await File.WriteAllTextAsync(target, file.Content);
            }
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "pubspec.yaml"), """
                name: valio_diagnostics_test
                environment:
                  sdk: '>=3.0.0 <4.0.0'
                dependencies:
                  dio: 5.9.0
                """);
            var script = SourceResource.Read(typeof(DioTransportDiagnosticsTests).Assembly, "ValIO.Dart.Tests." + scriptName);
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, scriptName), script);
            await RunDart(executable!, directory.FullName, "pub", "get");
            await RunDart(executable!, directory.FullName, ["run", scriptName, .. arguments]);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>Adds one generated request check, a configurable body, and a generic HTTP method to the shared contract.</summary>
    /// <returns>The contract used for rendering and execution.</returns>
    private static async Task<OpenApiDocument> LoadContract()
    {
        var document = await OpenApiFixture.LoadAsync("NativeClients/requests-3.1.json");
        var operations = document.Paths!["/entries/{entry-id}"].Operations!;
        var path = (OpenApiSchema)operations[HttpMethod.Get].Parameters!.Single(parameter => parameter.Name == "entry-id").Schema!;
        path.MinLength = 3;
        document.Paths["/ping"].Operations![HttpMethod.Post].RequestBody = new OpenApiRequestBody
        {
            Content = new Dictionary<string, IOpenApiMediaType>
            {
                ["application/json"] = new OpenApiMediaType { Schema = new OpenApiSchema { Type = JsonSchemaType.String } }
            }
        };
        document.Paths["/options"] = new OpenApiPathItem
        {
            Operations = new Dictionary<HttpMethod, OpenApiOperation>
            {
                [HttpMethod.Options] = new()
                {
                    OperationId = "requestOptions",
                    Tags = operations[HttpMethod.Get].Tags,
                    Responses = new OpenApiResponses { ["204"] = new OpenApiResponse { Description = "No content" } }
                }
            }
        };
        return document;
    }

    /// <summary>Runs a Dart command in the generated package and captures its diagnostics.</summary>
    /// <param name="executable">The configured Dart executable.</param>
    /// <param name="directory">The generated package directory.</param>
    /// <param name="arguments">The Dart CLI arguments.</param>
    /// <returns>A task that completes after successful process exit.</returns>
    private static async Task RunDart(string executable, string directory, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            Assert.Fail($"Dart {string.Join(' ', arguments)} exceeded two minutes.");
        }
        process.ExitCode.Should().Be(0, $"Dart {string.Join(' ', arguments)} returned\n{await output}\n{await errors}");
    }
}
