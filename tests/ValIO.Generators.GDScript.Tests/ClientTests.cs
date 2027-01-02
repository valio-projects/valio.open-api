using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.Plugins;
using ValIO.Core.Services;
using ValIO.Generators.GDScript.Ast.Nodes;
using ValIO.Generators.GDScript.Ast.Renderers;
using ValIO.Generators.GDScript.Options;
using ValIO.Generators.GDScript.Steps;

namespace ValIO.Generators.GDScript.Tests;

/// <summary>Checks operation lowering independently of the parser and the optional Godot executable.</summary>
[TestFixture]
public sealed class ClientTests
{
    /// <summary>Represents a JSON string or HTTP text parameter.</summary>
    private static readonly IrPrimitiveType Text = new() { PrimitiveKind = IrPrimitiveKind.String };

    /// <summary>References the object declared by the generation fixture.</summary>
    private static readonly IrModelReference Entry = new() { ModelName = "Entry" };

    /// <summary>Checks that model-only requests and empty API documents never require the HTTP runtime.</summary>
    [Test]
    public void ClientStepRequiresBothEnabledOutputAndOperations()
    {
        var step = new GodotClientStep(new NamingConverter(), new GDScriptAstRenderer(), new GDScriptIrTypeMapper());
        var context = Context(Operation());
        step.ShouldExecute(context).Should().BeTrue();
        context.Configuration.GenerateClients = false;
        step.ShouldExecute(context).Should().BeFalse();
        step.ShouldExecute(Context()).Should().BeFalse();
    }

    /// <summary>Checks that signal arguments participate in ordinary AST traversal and deep cloning.</summary>
    [Test]
    public void SignalDeclarationRetainsItsTypedArgumentsAndDocumentation()
    {
        var node = new GDScriptSignalNode(new("rejected"), [
            new ParameterDeclarationNode(new("status"), Gd.TypeOf("int"))
        ], new CommentNode("Validation failure."));
        var clone = (GDScriptSignalNode)node.Clone();
        clone.Children.Should().Contain(clone.Parameters[0]);
        clone.Parameters[0].Should().NotBeSameAs(node.Parameters[0]);
        new GDScriptAstRenderer().Render(clone).Should().Be("## Validation failure.\nsignal rejected(status: int)");
    }

    /// <summary>Checks one detached event source shared by all entry points, including a colliding operation name.</summary>
    /// <returns>A task completing after the client has been generated and inspected.</returns>
    [Test]
    public async Task ValidationSignalUsesOperationMetadataAndCopiesOnlyIssues()
    {
        var operation = new IrOperation(Operation())
        {
            MethodName = "validationFailed",
            OriginalMethodName = "saveEntry"
        };
        var code = await GenerateAsync(Context(operation));
        code.Should().Contain("signal validation_failed(operation: String, error: String, status: int, issues: Array[Validation.Issue])", Exactly.Once())
            .And.Contain("func validation_failed_2(body: ModelEntry)")
            .And.Contain("var _operation: Transport.OperationCall = _start(\"saveEntry\")", Exactly.Times(2))
            .And.Contain("snapshot.merge(response.validation)")
            .And.Contain("validation_failed.emit(operation, response.error, response.metric_status(), snapshot.issues)")
            .And.Contain("validation_failed.emit(", Exactly.Once());
    }

    /// <summary>Checks that all operations share a lazy snapshot emitter and reserve its signal name.</summary>
    /// <returns>A task that completes after rendering both client entry points.</returns>
    [Test]
    public async Task DiagnosticSignalIsAllocatedOnceAndCannotBeShadowed()
    {
        var operation = new IrOperation(Operation())
        {
            MethodName = "operationDiagnosed",
            RequestBody = null,
            QueryParameters = [
                new() { Name = "operationDiagnosed", OriginalName = "flag", Type = Text, IsRequired = true }
            ]
        };
        var code = await GenerateAsync(Context(operation, Operation()));
        code.Should().Contain("signal operation_diagnosed(diagnostic: Transport.OperationDiagnostic)", Exactly.Once())
            .And.Contain("func operation_diagnosed_2(operation_diagnosed_2: String)")
            .And.Contain("operation_completed.emit(", Exactly.Once())
            .And.Contain("if operation_diagnosed.has_connections():\n\t\toperation_diagnosed.emit(Transport.OperationDiagnostic.new(operation, response))")
            .And.Contain("Transport.OperationDiagnostic.new(", Exactly.Once());
    }

    /// <summary>Reserves observation hooks and routes both public entry points through one shared dispatch.</summary>
    /// <returns>A task that completes after rendering operations that collide with the new signals.</returns>
    [Test]
    public async Task BothEntryPointsStartBeforeGuardsAndShareOneExecution()
    {
        var operation = new IrOperation(Operation())
        {
            MethodName = "operationStarted",
            OriginalMethodName = "saveEntry",
            QueryParameters = [
                new() { Name = "operationPhase", OriginalName = "flag", Type = Text, IsRequired = true }
            ]
        };
        var code = await GenerateAsync(Context(operation));
        code.Should().Contain("signal operation_started(operation: String)", Exactly.Once())
            .And.Contain("signal operation_phase(event: Transport.OperationEvent)", Exactly.Once())
            .And.Contain("func operation_started_2(body: ModelEntry, operation_phase_2: String)")
            .And.Contain("operation_started.emit(_operation.operation)", Exactly.Once())
            .And.Contain("var _operation: Transport.OperationCall = _start(\"saveEntry\")", Exactly.Times(2))
            .And.Contain("await self._execute_operation_started_2(_operation,", Exactly.Times(2))
            .And.Contain("_transport.request_operation(_operation,", Exactly.Once())
            .And.Contain("_operation.finish(response)", Exactly.Once());
    }

    /// <summary>Exercises argument collisions, original wire names and a nullable typed request body.</summary>
    /// <returns>A task that completes after rendering the client.</returns>
    [Test]
    public async Task OptionalBodyFollowsRequiredHeadersAndPreservesWireNames()
    {
        var operation = new IrOperation(Operation())
        {
            Path = "/items/{item-id}/parts/{item-id}",
            PathParameters = [new() { Name = "item_id", OriginalName = "item-id", Type = Text, IsRequired = true }],
            RequestBody = new() { Type = Entry, IsRequired = false, ContentType = "application/merge-patch+json" },
            QueryParameters = [new() { Name = "body", Type = Text, IsRequired = false }],
            HeaderParameters = [new() { Name = "response", OriginalName = "X-Request-ID", Type = Text, IsRequired = true }]
        };

        var code = await GenerateAsync(Context(operation));
        code.Should().Contain("func update_entry(item_id: String, response_2: String, body: ModelEntry = null, body_2: Variant = null) -> Transport.Response")
            .And.Contain("Transport.encode_path_segment(item_id) + \"/parts/\" + Transport.encode_path_segment(item_id)")
            .And.Contain("\"body\": body_2")
            .And.Contain("\"X-Request-ID\": response_2")
            .And.Contain("if body != null:")
            .And.Contain("_headers[\"Content-Type\"] = \"application/merge-patch+json\"")
            .And.Contain("payload = body.to_dict(validation, \"request.body\")");
    }

    /// <summary>Distinguishes a required JSON null literal from an omitted optional request body.</summary>
    /// <returns>A task that completes after rendering the nullable signature and wire representation.</returns>
    [Test]
    public async Task RequiredNullableBodySendsExplicitJsonNull()
    {
        var operation = new IrOperation(Operation())
        {
            RequestBody = new() { Type = new IrNullableType { InnerType = Entry }, IsRequired = true }
        };
        var code = await GenerateAsync(Context(operation));
        code.Should().Contain("func update_entry(body: ModelEntry)")
            .And.Contain("\"Content-Type\": \"application/json\"")
            .And.Contain("if body != null:")
            .And.Contain("payload = body.to_dict(validation, \"request.body\")")
            .And.Contain("payload = \"null\".to_utf8_buffer()")
            .And.NotContain("if body == null");
    }

    /// <summary>Preserves the public method while distinguishing explicit JSON null on a grouped request.</summary>
    /// <returns>A task completed after checking the shared implementation and both entry points.</returns>
    [Test]
    public async Task OptionalNullableBodyUsesItsAssignmentFlagForGroupedCalls()
    {
        var operation = new IrOperation(Operation())
        {
            RequestBody = new() { Type = new IrNullableType { InnerType = Entry }, IsRequired = false }
        };
        var code = await GenerateAsync(Context(operation));
        code.Should().Contain("func update_entry(body: ModelEntry = null)")
            .And.Contain("self._execute_update_entry(_operation, body != null, body)")
            .And.Contain("self._execute_update_entry(_operation, request.has_value(\"body\"), _arg_body)")
            .And.Contain("_body_present: bool")
            .And.Contain("if _body_present:")
            .And.Contain("payload = \"null\".to_utf8_buffer()")
            .And.Contain("if payload != null:");
    }

    /// <summary>Checks mandatory headers for an exact match and skips protocol bodyless cases before fallback decoding.</summary>
    /// <returns>A task completing once the generated guards have been inspected.</returns>
    [Test]
    public async Task HeaderChecksAndBodylessStatusesPrecedeFallbackReaders()
    {
        var operation = new IrOperation(Operation())
        {
            Responses = [
                new() { StatusCode = "201", Headers = [new() { Name = "X-Receipt", IsRequired = true }] },
                new() { StatusCode = "default", Type = Entry }
            ]
        };
        var code = await GenerateAsync(Context(operation));
        code.Should().Contain("if not response.require_header(\"X-Receipt\"):")
            .And.Contain("if response.status == 204:").And.Contain("if response.status == 205:")
            .And.Contain("if response.status == 304:");
        var head = new IrOperation(operation) { HttpMethod = "HEAD", RequestBody = null };
        var headers = await GenerateAsync(Context(head));
        headers.Should().Contain("response.require_header(\"X-Receipt\")").And.NotContain("ResponseDecoder.");
    }

    /// <summary>Ensures request validation is shared even when only the direct API is requested.</summary>
    /// <returns>A task that completes once the outgoing payload has been checked in the generated script.</returns>
    [Test]
    public async Task OutgoingJsonUsesTheModelReaderBeforeDispatch()
    {
        var operation = new IrOperation(Operation()) { Responses = [new() { StatusCode = "204" }] };
        var context = new GenerationContext
        {
            Configuration = new(),
            IrDocument = Context(operation).IrDocument,
            PluginOptions = new GDScriptGenerationOptions { GenerateContracts = false }
        };
        var code = await GenerateAsync(context);
        code.Should().Contain("const Validation = Transport.Validation")
            .And.Contain("body.to_dict(validation, \"request.body\")", Exactly.Once())
            .And.Contain("if not validation.ok:")
            .And.Contain("ModelEntry.from_dict(payload, validation, \"request.body\")", Exactly.Once())
            .And.Contain("return _invalid_request(_operation, validation)").And.Contain("response.error = \"INVALID_REQUEST\"")
            .And.Contain("response.validation = validation");
        code.IndexOf("if not validation.ok:", StringComparison.Ordinal)
            .Should().BeLessThan(code.IndexOf("ModelEntry.from_dict(payload,", StringComparison.Ordinal));
        code.IndexOf("ModelEntry.from_dict(payload,", StringComparison.Ordinal)
            .Should().BeLessThan(code.IndexOf("_transport.request_operation(", StringComparison.Ordinal));
        context.GeneratedFiles.Should().ContainSingle();
    }

    /// <summary>Ensures exact statuses win over ranges and errors are decoded outside the success slot.</summary>
    /// <returns>A task that completes after rendering the client.</returns>
    [Test]
    public async Task ResponseConversionGivesExplicitStatusPrecedenceOverRange()
    {
        var operation = new IrOperation(Operation())
        {
            Responses = [
                new() { StatusCode = "2XX", Type = new IrArrayType { ElementType = Entry } },
                new() { StatusCode = "201", Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer } },
                new() { StatusCode = "204" },
                new() { StatusCode = "400", Type = Entry }
            ]
        };

        var context = Context(operation);
        var code = await GenerateAsync(context);
        code.Should().Contain("if not response.can_decode():").And.Contain("if response.status == 204:")
            .And.Contain("response.status == 201").And.Contain("response.status == 400")
            .And.Contain("return _complete(_operation, ResponseDecoder.decode_entry(response))");
        var decoder = context.GeneratedFiles.Single(file => file.RelativePath == "response_decoder.gd").Content;
        decoder.Should().Contain("int(decoded)").And.Contain("ModelEntry.from_dict(")
            .And.Contain("response.error_data = decoded").And.Contain("response.has_error_data = true")
            .And.Contain("validation: Validation = response.validation")
            .And.Contain("return _invalid_response(response)")
            .And.Contain("response.error = \"INVALID_RESPONSE\"", Exactly.Once())
            .And.Contain("validation.add(\"response.body\", \"INVALID_INTEGER\", \"int\")");
        code.IndexOf("if response.status == 204:", StringComparison.Ordinal)
            .Should().BeLessThan(code.IndexOf("if response.status >= 200:", StringComparison.Ordinal));
        code.Split('\n').Where(line => line.Contains("response.status", StringComparison.Ordinal))
            .Should().OnlyContain(line => !line.Contains(" and ") && !line.Contains(" or "));
    }

    /// <summary>Ensures status dispatch selects the actual JSON representation and tracks empty errors.</summary>
    /// <returns>A task that completes after rendering both response readers.</returns>
    [Test]
    public async Task MultipleJsonSchemasUseContentTypeAndPreserveEmptyErrors()
    {
        var context = Context(new IrOperation(Operation())
        {
            Responses = [
                new() { StatusCode = "422", MediaTypes = [
                    new() { Name = "Application/JSON; charset=utf-8", Type = Text },
                    new() { Name = "application/problem+json", Type = Entry }
                ] },
                new() { StatusCode = "4XX", Type = new IrNullableType { InnerType = Text } }
            ]
        });
        var code = await GenerateAsync(context);
        code.Should().Contain("ResponseDecoder.decode_by_media_type(response)");
        var decoder = context.GeneratedFiles.Single(file => file.RelativePath == "response_decoder.gd").Content;
        decoder.Should().Contain("mime: String = response.media_type()")
            .And.Contain("mime == \"application/json\"").And.Contain("return decode_string(response)")
            .And.Contain("mime == \"application/problem+json\"").And.Contain("return decode_entry(response)")
            .And.Contain("UNSUPPORTED_MEDIA_TYPE").And.Contain("if not response.has_body():");
    }

    /// <summary>Rejects binary payloads for untyped JSON while allowing declared binary alternatives.</summary>
    /// <returns>A task completing after the generated decoders have been inspected.</returns>
    [Test]
    public async Task UntypedJsonRejectsBinaryWithoutBlockingBinaryAlternatives()
    {
        var context = Context(new IrOperation(Operation())
        {
            Responses = [
                new() { StatusCode = "400", ContentTypes = ["application/json"] },
                new() { StatusCode = "404", ContentTypes = ["application/json", "application/octet-stream"] }
            ]
        });
        await GenerateAsync(context);
        var decoder = context.GeneratedFiles.Single(file => file.RelativePath == "response_decoder.gd").Content;
        decoder.Should().Contain("if decoded is PackedByteArray:")
            .And.Contain("validation.add(\"response.body\", \"TYPE_MISMATCH\", \"JSON\")", Exactly.Once());
    }

    /// <summary>Validates parameter-local constraints and avoids collisions with client diagnostic locals.</summary>
    /// <returns>A task that completes after rendering checks for both HTTP parameter locations.</returns>
    [Test]
    public async Task ArgumentConstraintsUseContractPathsEvenWhenNamesCollide()
    {
        var operation = new IrOperation(Operation())
        {
            RequestBody = null,
            QueryParameters = [
                new() { Name = "validation", Type = Text, IsRequired = false, Constraints = new() { MinLength = 1 } }
            ],
            HeaderParameters = [
                new() { Name = "form", OriginalName = "X-Form", Type = Text, IsRequired = true, Constraints = new() { MaxLength = 64 } }
            ]
        };
        var context = Context(operation);
        var code = await GenerateAsync(context);
        code.Should().Contain("func update_entry(form_2: String, validation_2: Variant = null)")
            .And.Contain("validation_2, validation, \"request.query.validation\"")
            .And.Contain("form_2, validation, \"request.headers.x_form\"");
        context.GeneratedFiles.Single(file => file.RelativePath == "request_validator.gd").Content.Should()
            .Contain("validation.add(path, \"MIN_LENGTH\", \"String\")")
            .And.Contain("validation.add(path, \"MAX_LENGTH\", \"String\")");
    }

    /// <summary>Separates byte payload errors from JSON conversion and assigns exact error statuses before ranges.</summary>
    /// <returns>A task that completes after checking the direct client and typed response script.</returns>
    [Test]
    public async Task BinaryPayloadsAndErrorReadersHaveSeparateGuards()
    {
        var operation = new IrOperation(Operation())
        {
            RequestBody = new() { Type = Text, ContentType = "application/octet-stream", IsRequired = false },
            Responses = [
                new() { StatusCode = "200", ContentTypes = ["application/octet-stream"] },
                new() { StatusCode = "204" },
                new() { StatusCode = "2XX", Type = Entry },
                new() { StatusCode = "409", Type = Entry },
                new() { StatusCode = "4XX", Type = Entry },
                new() { StatusCode = "default", Type = Entry }
            ]
        };
        var context = Context(operation);
        var code = await GenerateAsync(context);
        code.Should().Contain("validation.add(\"request.body\", \"TYPE_MISMATCH\", \"PackedByteArray\")")
            .And.Contain("if response.status == 409:").And.Contain("if response.status >= 400:");
        context.GeneratedFiles.Single(file => file.RelativePath == "response_decoder.gd").Content.Should()
            .Contain("validation.add(\"response.body\", \"TYPE_MISMATCH\", \"PackedByteArray\")")
            .And.Contain("ModelEntry.from_dict(decoded, validation, \"response.body\")", Exactly.Once());
        var response = context.GeneratedFiles.Single(file => file.RelativePath == "operations/update_entry/response.gd").Content;
        response.Should().Contain("func as_http_409()").And.Contain("if code == 409:")
            .And.Contain("func as_http_4xx()").And.Contain("return Status.HTTP_4XX")
            .And.Contain("func as_http_default()").And.Contain("return Status.DEFAULT")
            .And.Contain("error_data = source.error_data").And.Contain("return error_data")
            .And.NotContain("from_dict(");
        response.Split('\n').Where(line => line.TrimStart().StartsWith("if ", StringComparison.Ordinal))
            .Should().OnlyContain(line => !line.Contains(" and ") && !line.Contains(" or "));
    }

    /// <summary>Ensures disabling models leaves no references to missing script files.</summary>
    /// <returns>A task that completes after rendering the client.</returns>
    [Test]
    public async Task ModelsDisabledUsesWireValuesAndInjectedResourcePath()
    {
        var context = Context(Operation());
        context.Configuration.GenerateModels = false;
        var code = await GenerateAsync(context);
        code.Should().Contain("const Transport = preload(\"res://custom/http.gd\")")
            .And.Contain("body: Dictionary").And.Contain("await _transport.request_operation(_operation, HTTPClient.METHOD_PATCH")
            .And.NotContain("models/").And.NotContain(".to_dict()").And.NotContain(".from_dict(");
        context.GeneratedFiles.Should().OnlyContain(file => !file.Content.Contains("models/", StringComparison.Ordinal));
        context.GeneratedFiles.Single(file => file.RelativePath == "operations/update_entry/request.gd")
            .Content.Should().Contain("var body: Dictionary");
        context.GeneratedFiles.Single(file => file.RelativePath == "operations/update_entry/response.gd")
            .Content.Should().Contain("const Transport = preload(\"res://custom/http.gd\")");
    }

    /// <summary>Checks binary uploads and unsupported representations across multiple tags in one script.</summary>
    /// <returns>A task that completes after checking the generated source and warnings.</returns>
    [Test]
    public async Task MultipleClientsUniquifyMethodsAndReportUnsupportedOperations()
    {
        var upload = new IrOperation(Operation())
        {
            MethodName = "update_entry",
            RequestBody = new() { Type = Text, ContentType = "application/octet-stream", IsRequired = true }
        };
        var form = new IrOperation(Operation())
        {
            MethodName = "submitForm",
            RequestBody = new() { Type = Entry, ContentType = "application/xml", IsRequired = true }
        };
        var query = new IrOperation(Operation())
        {
            MethodName = "filterEntries",
            QueryParameters = [new() { Name = "filter", IsRequired = false, Type = Entry, Style = IrParameterStyle.DeepObject }]
        };
        var context = Context(Operation(), upload, form, query);
        var code = await GenerateAsync(context);
        code.Should().Contain("func update_entry(body: ModelEntry)").And.Contain("func update_entry_2(body: PackedByteArray)")
            .And.Contain("\"Content-Type\": \"application/octet-stream\"")
            .And.NotContain("submit_form").And.NotContain("filter_entries")
            .And.Contain("const ModelEntry = preload(\"models/entry.gd\")", Exactly.Once());
        context.Warnings.Should().HaveCount(2);
        context.Warnings[0].Should().Contain("submitForm").And.Contain("application/xml");
        context.Warnings[1].Should().Contain("filterEntries").And.Contain("query parameter 'filter'");
    }

    /// <summary>Exercises the shared positional binding, typed defaults and operation-local script layout.</summary>
    /// <returns>A task that completes after all request and response scripts are checked.</returns>
    [Test]
    public async Task ContractsReuseDirectMethodsAndSeparateParameterScopes()
    {
        var operation = new IrOperation(Operation())
        {
            Path = "/items/{id}",
            PathParameters = [new() { Name = "id", Type = Text, IsRequired = true }],
            QueryParameters = [
                new() { Name = "id", Type = Text, IsRequired = true },
                new() { Name = "filter", Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Boolean }, IsRequired = false },
                new() { Name = "limit", Type = new IrPrimitiveType { PrimitiveKind = IrPrimitiveKind.Integer }, IsRequired = false, DefaultValue = 15 }
            ],
            HeaderParameters = [new() { Name = "revision", Type = Text, IsRequired = true }],
            Responses = [new() { StatusCode = "200", Type = new IrArrayType { ElementType = Entry } }]
        };
        var context = Context(operation);
        var code = await GenerateAsync(context);
        var scripts = context.GeneratedFiles.ToDictionary(file => file.RelativePath, file => file.Content);
        code.Should().Contain("func update_entry_request(request: UpdateEntryRequest) -> UpdateEntryResponse")
            .And.Contain("await self._execute_update_entry(_operation, request.path.id, request.body, request.query.id, request.headers.revision, ")
            .And.Contain("if request.query.has_value(\"filter\"):")
            .And.Contain("_arg_filter = request.query.filter")
            .And.Contain("validation.add(\"request.path.id\", \"REQUIRED\", \"assigned value\")")
            .And.Contain("validation.add(\"request.query.id\", \"REQUIRED\", \"assigned value\")")
            .And.Contain("validation.add(\"request.headers.revision\", \"REQUIRED\", \"assigned value\")")
            .And.Contain("RequestValidator.check_bool(filter, validation, \"request.query.filter\")")
            .And.Contain("_transport.request_operation(", Exactly.Once());
        scripts["request_validator.gd"].Should().Contain("validation.add(path, \"TYPE_MISMATCH\", \"bool\")");
        scripts["operations/update_entry/request.gd"].Should().Contain("var path: Path = Path.new()")
            .And.Contain("var query: Query = Query.new()").And.Contain("var headers: Headers = Headers.new()")
            .And.Contain("var body: ModelEntry").And.Contain("preload(\"../../models/entry.gd\")");
        scripts["operations/update_entry/query.gd"].Should().Contain("var filter: bool")
            .And.Contain("_present[\"filter\"] = true").And.Contain("var limit: int = 15");
        scripts["operations/update_entry/response.gd"].Should().Contain("var data: Array[ModelEntry]")
            .And.Contain("var response: Transport.Response").And.Contain("var has_data: bool")
            .And.Contain("var validation: Transport.Validation").And.Contain("validation = source.validation");
        foreach (var guard in new[] { "request == null", "request.path == null", "request.query == null", "request.headers == null",
            "not request.path.has_value(\"id\")", "not request.query.has_value(\"id\")", "not request.headers.has_value(\"revision\")" })
        {
            code.Should().Contain($"if {guard}:");
        }
        code.Should().Contain("return UpdateEntryResponse.new(_invalid_request(_operation, validation))", Exactly.Times(8));
    }

    /// <summary>Prevents an object method from stealing an existing positional operation's name.</summary>
    /// <returns>A task that completes after checking both original methods and the renamed wrapper.</returns>
    [Test]
    public async Task DirectNamesTakePrecedenceOverObjectOverloads()
    {
        var context = Context(Operation(), new IrOperation(Operation()) { MethodName = "updateEntryRequest" });
        var code = await GenerateAsync(context);
        code.Should().Contain("func update_entry_request(body: ModelEntry) -> Transport.Response")
            .And.Contain("func update_entry_request_2(request: UpdateEntryRequest) -> UpdateEntryResponse");
    }

    /// <summary>Supplies a typical typed JSON operation whose slots are varied per test.</summary>
    /// <returns>A patch endpoint with a model request and a model response.</returns>
    private static IrOperation Operation() => new()
    {
        MethodName = "updateEntry",
        Path = "/items",
        HttpMethod = "PATCH",
        PathParameters = [],
        QueryParameters = [],
        HeaderParameters = [],
        RequestBody = new() { Type = Entry, IsRequired = true, ContentType = "application/json" },
        Responses = [new() { StatusCode = "200", Type = Entry }]
    };

    /// <summary>Places each operation in a separate IR client to exercise cross-tag naming.</summary>
    /// <param name="operations">The endpoint contracts to lower together.</param>
    /// <returns>The generation request and document-local indexes.</returns>
    private static GenerationContext Context(params IrOperation[] operations) => new()
    {
        Configuration = new(),
        PluginOptions = new GDScriptGenerationOptions { TransportPath = "res://custom/http.gd" },
        IrDocument = new()
        {
            Metadata = new(),
            Models = [new() { Name = "Entry", Properties = [new() { Name = "id", OriginalName = "id", Type = Text, IsRequired = true }] }],
            Enums = [],
            Clients = operations.Select((op, index) => new IrClient { Name = $"Group{index}", Operations = [op] }).ToList(),
            TypeDependencies = new() { Dependencies = new Dictionary<string, IReadOnlyList<string>>(), TopologicalOrder = [] }
        }
    };

    /// <summary>Runs the client step and selects its public API script.</summary>
    /// <param name="context">The fixture containing the operation groups.</param>
    /// <returns>The rendered API source.</returns>
    private static async Task<string> GenerateAsync(GenerationContext context)
    {
        var step = new GodotClientStep(new NamingConverter(), new GDScriptAstRenderer(), new GDScriptIrTypeMapper());
        await step.ExecuteAsync(context);
        return context.GeneratedFiles.Single(file => file.RelativePath == "api_client.gd").Content;
    }
}
