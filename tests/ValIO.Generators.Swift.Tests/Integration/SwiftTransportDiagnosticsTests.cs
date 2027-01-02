using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Plugins;
using ValIO.Core.Services;
using ValIO.Generators.Swift.Ast.Builders;
using ValIO.Generators.Swift.Ast.Nodes;
using ValIO.Generators.Swift.Ast.Renderers;
using ValIO.Generators.Swift.Options;
using ValIO.Generators.Swift.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.Swift.Tests.Integration;

/// <summary>Exercises the optional URLSession observer from configuration through generated Swift code.</summary>
[TestFixture]
public sealed class SwiftTransportDiagnosticsTests
{
    /// <summary>Checks that the option accepts only explicit booleans and leaves default clients unchanged.</summary>
    /// <returns>The asynchronous pipeline comparison.</returns>
    [Test]
    public async Task DiagnosticsRequireAnExplicitBoolean()
    {
        var descriptor = new SwiftOptionsDescriptor();
        var description = descriptor.GetOptionDescriptions().Single(option => option.Name == "transportDiagnostics");
        description.Kind.Should().Be(OptionKind.Bool);
        description.DefaultValue.Should().Be("false");
        var invalid = descriptor.ParseOptions(new() { ["transportDiagnostics"] = JsonSerializer.SerializeToElement("true") },
            out var errors);
        errors.Should().ContainSingle().Which.Should().Contain("transportDiagnostics");
        invalid.Should().BeOfType<SwiftGenerationOptions>().Which.TransportDiagnostics.Should().BeFalse();
        foreach (var enabled in new[] { false, true })
        {
            var options = descriptor.ParseOptions(new() { ["transportDiagnostics"] = JsonSerializer.SerializeToElement(enabled) },
                out var optionErrors);
            optionErrors.Should().BeEmpty();
            options.Should().BeOfType<SwiftGenerationOptions>().Which.TransportDiagnostics.Should().Be(enabled);
        }

        using var harness = new SwiftPipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("NativeClients/requests-3.1.json");
        var original = await harness.RunAsync(document);
        var disabled = await harness.RunAsync(document, new SwiftGenerationOptions { TransportDiagnostics = false });
        disabled.GeneratedFiles.Should().BeEquivalentTo(original.GeneratedFiles);
        disabled.GeneratedFiles.Should().NotContain(file => file.Content.Contains("Valio", StringComparison.Ordinal));
    }

    /// <summary>Checks typed AST hooks around encoding and sending, including the original operation name and template.</summary>
    [Test]
    public void ObserveRequestEncodingAndRethrowNativeErrors()
    {
        var file = WriteClient();
        var client = file.Declarations.OfType<SwiftClassDeclarationNode>().Single();
        var method = client.Members.OfType<SwiftFunctionDeclarationNode>().Single(node => !node.IsInitializer);
        var guarded = method.Body.Statements.OfType<TryCatchStatementNode>().Single();
        guarded.CatchClauses.Single().Body.Statements[^1].Should().BeOfType<ThrowStatementNode>();
        var calls = guarded.TryBlock.Statements.OfType<ExpressionStatementNode>()
            .Select(statement => statement.Expression).OfType<CallExpressionNode>()
            .Select(call => call.Target).OfType<MemberAccessExpressionNode>()
            .Where(target => target.Object is IdentifierExpressionNode { Identifier.Name: "_valioCall" })
            .Select(target => target.Member.Name);
        calls.Should().Equal("serializing", "sending", "receiving", "received");
        var source = new SwiftAstRenderer().Render(file);
        AssertInOrder(source,
            "ValioURLSessionCall(operationId: \"write\", method: \"POST\", path: \"/entries\", observer: self.onValioDiagnostic)",
            "_valioCall.serializing()", "try encoder.encode(body)", "_valioCall.sending(request, session: session)",
            "try await session.data(for: request)", "_valioCall.receiving()",
            "_valioCall.received(httpResponse, jsonBody: nil)", "catch let error {", "_valioCall.failed(error)", "throw error");
    }

    /// <summary>Checks the emitted module and guards for typed, bodyless, and binary operations.</summary>
    /// <returns>The generation and metadata checks.</returns>
    [Test]
    public async Task DiagnosticsFollowTheActualURLSessionAndDecoderBoundaries()
    {
        var context = await GenerateClient();
        var source = context.GeneratedFiles.Single(file => file.RelativePath == "Generated/Api/EntriesApi.swift").Content;
        var runtime = context.GeneratedFiles.Single(file => file.RelativePath == "Generated/Api/ValioTransportDiagnostics.swift").Content;
        AssertInOrder(source,
            "onValioDiagnostic: ValioDiagnosticObserver? = nil",
            "ValioURLSessionCall(operationId: \"getEntry\", method: \"GET\", path: \"/entries/{entry-id}\"",
            "guard entryId.unicodeScalars.count >= 3", "_valioCall.serializing()",
            "_valioCall.sending(request, session: session)", "try await session.data(for: request)",
            "_valioCall.receiving()", "guard let httpResponse = response as? HTTPURLResponse",
            "_valioCall.received(httpResponse, jsonBody: data)", "guard httpResponse.statusCode >= 200",
            "guard httpResponse.statusCode < 300", "_valioCall.decoding()", "guard !data.isEmpty",
            "return try decoder.decode(Entry.self, from: data)", "_valioCall.failed(error)", "throw error");
        source.Should().Contain("_valioCall.received(httpResponse, jsonBody: nil)");
        runtime.Should().Contain("try? observer?(").And.Contain("public struct ValioCallDiagnostic: Sendable");
        runtime.Should().NotContain("localizedDescription").And.NotContain("absoluteString").And.NotContain("httpBody");
        foreach (var code in new[] { "request_validation_failed", "request_serialization_failed", "request_sent",
                     "transport_failed", "cancelled", "timeout", "response_received", "response_receive_failed",
                     "http_error", "invalid_json", "response_validation_failed", "response_processing_failed" })
            runtime.Should().Contain($"\"{code}\"");

        using var harness = new SwiftPipelineTestHarness();
        var binary = await harness.RunAsync(await OpenApiFixture.LoadAsync("Validators/binary-response.json"),
            new SwiftGenerationOptions { TransportDiagnostics = true });
        var binarySource = binary.GeneratedFiles.Single(file => file.Content.Contains("try await session.data", StringComparison.Ordinal)).Content;
        binarySource.Should().Contain("_valioCall.received(httpResponse, jsonBody: nil)").And.Contain("return data")
            .And.NotContain("_valioCall.decoding()");
    }

    /// <summary>Rejects nested path arrays before a native collection description could be sent on the wire.</summary>
    /// <returns>The generation failure assertion for an unsupported collection shape.</returns>
    [Test]
    public async Task RejectsNestedPathArrays()
    {
        using var harness = new SwiftPipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("NativeClients/requests-3.1.json");
        var parameters = document.Paths!["/entries/{entry-id}"].Operations![HttpMethod.Get].Parameters!;
        var schema = (OpenApiSchema)parameters.Single(parameter => parameter.Name == "entry-id").Schema!;
        schema.Type = JsonSchemaType.Array;
        schema.Items = new OpenApiSchema { Type = JsonSchemaType.Array, Items = new OpenApiSchema { Type = JsonSchemaType.String } };
        Func<Task> generate = () => harness.RunAsync(document);
        await generate.Should().ThrowAsync<NotSupportedException>().WithMessage("*path array 'entry-id'*");
    }

    /// <summary>Checks the same wire contract with and without the diagnostic observer.</summary>
    /// <param name="enabled">Whether to emit transport diagnostic calls.</param>
    /// <returns>The asynchronous generation and source checks.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task HonorsNativeRepresentationsAndDeclaredEmptyStatuses(bool enabled)
    {
        var context = await GenerateClient(enabled);
        var source = context.GeneratedFiles.Single(file => file.RelativePath == "Generated/Api/EntriesApi.swift").Content;
        AssertInOrder(source, "let _basePath = components?.percentEncodedPath",
            "\"\\(entryId)\".addingPercentEncoding(withAllowedCharacters: CharacterSet(charactersIn:",
            "components?.percentEncodedPath = \"\\(_pathPrefix)entries/\\(_path1)\"",
            "guard let url = components?.url");
        source.Should().Contain("xRequestId: String? = nil")
            .And.Contain("if let xRequestId = xRequestId")
            .And.Contain("request.setValue(\"\\(xRequestId)\", forHTTPHeaderField: \"X-Request-ID\")");
        AssertInOrder(source, "func upload(body: Data, xUploadId: String)",
            "request.setValue(\"\\(xUploadId)\", forHTTPHeaderField: \"X-Upload-ID\")",
            "request.setValue(\"application/octet-stream\", forHTTPHeaderField: \"Content-Type\")",
            "request.httpBody = body", "try await session.data(for: request)");
        AssertInOrder(source, "func plain(body: String? = nil)", "if let body = body",
            "request.httpBody = body.data(using: .utf8)",
            "guard let _text = String(data: data, encoding: .utf8)", "return _text");
        AssertInOrder(source, "func maybe(", "async throws -> Int?", "if httpResponse.statusCode == 204",
            "return nil", "guard !data.isEmpty", "return try decoder.decode(Int.self, from: data)");
        source.Should().Contain("for _item in items").And.Contain("joined(separator: \",\")")
            .And.Contain("joined(separator: \".\")").And.Contain("joined(separator: \";codes=\")");
        source.Should().Contain("![200, 201].contains(httpResponse.statusCode)")
            .And.Contain("[202, 204, 205].contains(httpResponse.statusCode)");
        AssertInOrder(source, "func encodedData(components: String)", "var _urlComponents = URLComponents(",
            "\"\\(components)\".addingPercentEncoding", "decoder.decode(Data?.self, from: data)");
    }

    /// <summary>Runs the generated client against an in-process URLProtocol with real Codable and URLSession.</summary>
    /// <returns>The asynchronous native compiler and consumer checks.</returns>
    [Test, Category("NativeIntegration"), NonParallelizable]
    public async Task GeneratedClientPreservesNativeResultsAndProjectsOnlySafeMetadata()
    {
        var compiler = Environment.GetEnvironmentVariable("VALIO_SWIFTC");
        if (string.IsNullOrWhiteSpace(compiler))
        {
            Assert.Ignore("Set VALIO_SWIFTC to run the Swift URLSession integration.");
            return;
        }
        File.Exists(compiler).Should().BeTrue("VALIO_SWIFTC must point to a Swift compiler");
        var context = await GenerateClient();
        var directory = Directory.CreateTempSubdirectory("valio-swift-");
        try
        {
            foreach (var file in context.GeneratedFiles)
                await File.WriteAllTextAsync(Path.Combine(directory.FullName, Path.GetFileName(file.RelativePath)), file.Content);
            await File.WriteAllTextAsync(Path.Combine(directory.FullName, "WritesApi.swift"), new SwiftAstRenderer().Render(WriteClient()));
            var program = Path.Combine(directory.FullName, OperatingSystem.IsWindows() ? "probe.exe" : "probe");
            var probe = Path.Combine(TestContext.CurrentContext.TestDirectory, "Runtime", "DiagnosticContract.swift");
            await RunNative(compiler, directory.FullName, ["-parse-as-library", "-o", program, probe,
                .. Directory.GetFiles(directory.FullName, "*.swift")]);
            await RunNative(program, directory.FullName, []);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>Extends the shared fixture with a validation bound, raw media, and a bodyless alternative.</summary>
    /// <param name="enabled">Whether to generate the diagnostic runtime.</param>
    /// <returns>The generated SDK for the local HTTP fixture.</returns>
    private static async Task<GenerationContext> GenerateClient(bool enabled = true)
    {
        using var harness = new SwiftPipelineTestHarness();
        var document = await OpenApiFixture.LoadAsync("NativeClients/requests-3.1.json");
        var parameters = document.Paths!["/entries/{entry-id}"].Operations![HttpMethod.Get].Parameters!;
        ((OpenApiSchema)parameters.Single(parameter => parameter.Name == "entry-id").Schema!).MinLength = 3;
        var tags = document.Paths["/ping"].Operations![HttpMethod.Post].Tags;
        document.Paths["/nullable/{components}/encoded-data"] = new OpenApiPathItem
        {
            Operations = new Dictionary<HttpMethod, OpenApiOperation>
            {
                [HttpMethod.Get] = new()
                {
                    OperationId = "encodedData", Tags = tags,
                    Parameters = [new OpenApiParameter
                    {
                        Name = "components", In = ParameterLocation.Path, Required = true,
                        Schema = new OpenApiSchema { Type = JsonSchemaType.String }
                    }],
                    Responses = new OpenApiResponses
                    {
                        ["200"] = new OpenApiResponse
                        {
                            Description = "A nullable base64-encoded string",
                            Content = Media("application/json", new OpenApiSchema
                            {
                                Type = JsonSchemaType.String | JsonSchemaType.Null, Format = "byte"
                            })
                        }
                    }
                }
            }
        };
        document.Paths["/batch/{owner}/part-{items}/x{labels}/y{codes}/batch-end"] = new OpenApiPathItem
        {
            Operations = new Dictionary<HttpMethod, OpenApiOperation>
            {
                [HttpMethod.Get] = new()
                {
                    OperationId = "batch", Tags = tags,
                    Parameters = [
                        new OpenApiParameter
                        {
                            Name = "owner", In = ParameterLocation.Path, Required = true,
                            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
                        },
                        PathArray("items", ParameterStyle.Simple, JsonSchemaType.String),
                        PathArray("labels", ParameterStyle.Label, JsonSchemaType.String),
                        PathArray("codes", ParameterStyle.Matrix, JsonSchemaType.Integer),
                    ],
                    Responses = new OpenApiResponses { ["204"] = new OpenApiResponse { Description = "No content" } },
                },
            },
        };
        foreach (var typedRange in new[] { false, true })
        {
            var number = new OpenApiResponse
            {
                Description = "Number",
                Content = Media("application/json", new OpenApiSchema { Type = JsonSchemaType.Integer }),
            };
            var empty = new OpenApiResponse { Description = "No content" };
            document.Paths[typedRange ? "/typed-range" : "/range"] = new OpenApiPathItem
            {
                Operations = new Dictionary<HttpMethod, OpenApiOperation>
                {
                    [HttpMethod.Get] = new()
                    {
                        OperationId = typedRange ? "typedRange" : "range", Tags = tags,
                        Parameters = [new OpenApiParameter
                        {
                            Name = "code", In = ParameterLocation.Query, Required = true,
                            Schema = new OpenApiSchema { Type = JsonSchemaType.Integer },
                        }],
                        Responses = typedRange
                            ? new OpenApiResponses { ["2XX"] = number, ["202"] = empty }
                            : new OpenApiResponses { ["2XX"] = empty, ["200"] = number, ["201"] = number },
                    },
                },
            };
        }
        document.Paths["/upload"] = new OpenApiPathItem
        {
            Operations = new Dictionary<HttpMethod, OpenApiOperation>
            {
                [HttpMethod.Post] = new()
                {
                    OperationId = "upload", Tags = tags,
                    Parameters = [new OpenApiParameter
                    {
                        Name = "X-Upload-ID", In = ParameterLocation.Header, Required = true,
                        Schema = new OpenApiSchema { Type = JsonSchemaType.String },
                    }],
                    RequestBody = new OpenApiRequestBody { Required = true, Content = Media("application/octet-stream") },
                    Responses = new OpenApiResponses
                    {
                        ["200"] = new OpenApiResponse { Description = "Bytes", Content = Media("application/octet-stream") },
                    },
                },
            },
        };
        document.Paths["/plain"] = new OpenApiPathItem
        {
            Operations = new Dictionary<HttpMethod, OpenApiOperation>
            {
                [HttpMethod.Post] = new()
                {
                    OperationId = "plain", Tags = tags,
                    RequestBody = new OpenApiRequestBody { Content = Media("text/plain; charset=utf-8") },
                    Responses = new OpenApiResponses
                    {
                        ["200"] = new OpenApiResponse { Description = "Text", Content = Media("text/plain") },
                    },
                },
            },
        };
        document.Paths["/maybe"] = new OpenApiPathItem
        {
            Operations = new Dictionary<HttpMethod, OpenApiOperation>
            {
                [HttpMethod.Get] = new()
                {
                    OperationId = "maybe", Tags = tags,
                    Parameters = [new OpenApiParameter
                    {
                        Name = "mode", In = ParameterLocation.Query,
                        Schema = new OpenApiSchema { Type = JsonSchemaType.String },
                    }],
                    Responses = new OpenApiResponses
                    {
                        ["204"] = new OpenApiResponse { Description = "No content" },
                        ["200"] = new OpenApiResponse
                        {
                            Description = "Number",
                            Content = Media("application/json", new OpenApiSchema { Type = JsonSchemaType.Integer }),
                        },
                    },
                },
            },
        };
        return await harness.RunAsync(document, new SwiftGenerationOptions { TransportDiagnostics = enabled });
    }

    /// <summary>Declares a collection whose separators are determined by the OpenAPI path style.</summary>
    /// <param name="name">The placeholder and generated parameter name.</param>
    /// <param name="style">The path serialization style.</param>
    /// <param name="element">The primitive type of a single item.</param>
    /// <returns>The required collection declaration.</returns>
    private static OpenApiParameter PathArray(string name, ParameterStyle style, JsonSchemaType element) => new()
    {
        Name = name, In = ParameterLocation.Path, Required = true, Style = style, Explode = style != ParameterStyle.Simple,
        Schema = new OpenApiSchema { Type = JsonSchemaType.Array, Items = new OpenApiSchema { Type = element } },
    };

    /// <summary>Creates a media entry with an optional schema for the native transport fixtures.</summary>
    /// <param name="name">The original media type.</param>
    /// <param name="schema">The contract, or null to exercise media inference.</param>
    /// <returns>The content map used by OpenAPI requests and responses.</returns>
    private static Dictionary<string, IOpenApiMediaType> Media(string name, OpenApiSchema? schema = null) =>
        new() { [name] = new OpenApiMediaType { Schema = schema } };

    /// <summary>Creates a numeric request whose encoder can fail before URLSession is invoked.</summary>
    /// <returns>The annotated Swift client AST.</returns>
    private static SwiftFileNode WriteClient()
    {
        var builder = new URLSessionClientAstBuilder(new NamingConverter(), new SwiftIrTypeMapper()) { TransportDiagnostics = true };
        var operation = new IrOperation
        {
            MethodName = "writeAsync",
            OriginalMethodName = "write",
            HttpMethod = "post",
            Path = "/entries?secret=value#fragment",
            PathParameters = [],
            QueryParameters = [],
            HeaderParameters = [],
            RequestBody = new IrRequestBody
            {
                IsRequired = true,
                Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Number },
            },
            Responses = [new IrResponse { StatusCode = "204" }],
        };
        return builder.BuildFile(new IrClient { Name = "Writes", Operations = [operation] });
    }

    /// <summary>Asserts ordering without relying on whitespace between Swift statements.</summary>
    /// <param name="source">The generated client file.</param>
    /// <param name="fragments">The expected Swift expressions.</param>
    private static void AssertInOrder(string source, params string[] fragments)
    {
        var start = 0;
        foreach (var fragment in fragments)
        {
            var index = source.IndexOf(fragment, start, StringComparison.Ordinal);
            index.Should().BeGreaterThanOrEqualTo(start, "expected {0} in {1}", fragment, source);
            start = index + fragment.Length;
        }
    }

    /// <summary>Executes a bounded native compiler or probe process in the isolated test directory.</summary>
    /// <param name="executable">The absolute executable path.</param>
    /// <param name="directory">The test-owned working directory.</param>
    /// <param name="arguments">The unquoted process arguments.</param>
    /// <returns>The native exit code assertion.</returns>
    private static async Task RunNative(string executable, string directory, string[] arguments)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            Assert.Fail($"Swift integration timed out.\n{await output}\n{await error}");
        }
        process.ExitCode.Should().Be(0, "the native Swift probe must succeed\n{0}\n{1}", await output, await error);
    }
}
