using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.FSharp.Options;
using ValIO.Generators.FSharp.Tests.TestHelpers;
using ValIO.Tests.Fixtures;

namespace ValIO.Generators.FSharp.Tests.Integration;

/// <summary>Exercises the optional RestSharp diagnostics from configuration through the generated client.</summary>
[TestFixture]
public sealed class FSharpTransportDiagnosticsTests
{
    /// <summary>Checks option discovery, its compatibility default, and validation of configuration values.</summary>
    [Test]
    public void Option_IsAnOptInBoolean()
    {
        var descriptor = new FSharpOptionsDescriptor();
        var fallback = (FSharpGenerationOptions)descriptor.ParseOptions([], out var errors)!;
        errors.Should().BeEmpty();
        fallback.TransportDiagnostics.Should().BeFalse();
        using var valid = JsonDocument.Parse("true");
        var enabled = (FSharpGenerationOptions)descriptor.ParseOptions(new() { ["transportDiagnostics"] = valid.RootElement }, out errors)!;
        errors.Should().BeEmpty();
        enabled.TransportDiagnostics.Should().BeTrue();
        using var invalid = JsonDocument.Parse("\"true\"");
        descriptor.ParseOptions(new() { ["transportDiagnostics"] = invalid.RootElement }, out errors);
        errors.Should().ContainSingle().Which.Should().Contain("must be a boolean");
        var option = descriptor.GetOptionDescriptions().Single(item => item.Name == "transportDiagnostics");
        option.DefaultValue.Should().Be("false");
        option.Kind.Should().Be(OptionKind.Bool);
    }

    /// <summary>Checks generation order and the actual instrumentation surrounding RestSharp calls.</summary>
    /// <returns>The asynchronous pipeline assertion.</returns>
    [Test]
    public async Task Generation_EmitsDiagnosticsOnlyForEnabledClients()
    {
        var document = await OpenApiFixture.LoadAsync("NativeClients/requests-3.1.json");
        using var harness = new FSharpPipelineTestHarness();
        var disabled = await harness.RunAsync(document);
        disabled.GeneratedFiles.Should().NotContain(file => file.RelativePath == "api/ValioDiagnostics.fs");
        disabled.GeneratedFiles.Single(file => file.RelativePath == "api/EntriesClient.fs").Content
            .Should().Contain("client.ExecuteAsync<Entry>(req, cancellationToken)").And.NotContain("WithDiagnostics")
            .And.NotContain(", response.ErrorException");

        var enabled = await harness.RunAsync(document, new() { Namespace = "Example", TransportDiagnostics = true });
        enabled.GeneratedFiles.Where(file => file.RelativePath.StartsWith("api/", StringComparison.Ordinal))
            .Select(file => file.RelativePath).Should().Equal("api/ValioDiagnostics.fs", "api/EntriesClient.fs");
        var runtime = enabled.GeneratedFiles.Single(file => file.RelativePath == "api/ValioDiagnostics.fs").Content;
        runtime.Should().StartWith("module Example.Api.ValioDiagnostics");
        var source = enabled.GeneratedFiles.Single(file => file.RelativePath == "api/EntriesClient.fs").Content;
        source.Should().Contain("let getEntryWithDiagnostics (__valioOptions: Example.Api.ValioDiagnostics.ValioCallOptions)")
            .And.Contain("let getEntry (client: RestClient)")
            .And.Contain("RestSharpCall(\"getEntry\", \"GET\", \"/entries/{entry-id}\"")
            .And.Contain("__valioCall.Run(task {")
            .And.Contain("__valioCall.Serializing()")
            .And.Contain("__valioCall.Attach(req)")
            .And.Contain("client.ExecuteAsync<Entry>(req, cancellationToken)")
            .And.Contain("client.ExecuteAsync(req, cancellationToken)")
            .And.Contain("__valioCall.Completed(response)")
            .And.Contain("__valioCall.ValidatingResponse()")
            .And.Contain("timed out.\", response.ErrorException, __valioCall.StatusCode)")
            .And.Contain("failed before receiving an HTTP status.\", response.ErrorException)")
            .And.Contain("could not deserialize the response body.\", response.ErrorException, Nullable(response.StatusCode))");
    }

    /// <summary>Checks that a named dictionary keeps its wire value shape without an empty record.</summary>
    /// <returns>The asynchronous pipeline assertion.</returns>
    [Test]
    public async Task Generation_PreservesNamedDictionaryValues()
    {
        var document = await OpenApiFixture.LoadAsync("CoreIR/scalar-dictionary.json");
        using var harness = new FSharpPipelineTestHarness();
        var context = await harness.RunAsync(document);
        context.GeneratedFiles.Single(file => file.RelativePath == "models/Counters.fs").Content
            .Should().Contain("type Counters = Map<string, int>");
    }

    /// <summary>Runs a generated typed and bodyless client through real RestSharp with diagnostics enabled.</summary>
    /// <returns>The F# compiler execution.</returns>
    [Test]
    [Category("NativeIntegration")]
    public async Task NativeClient_ReportsSafeFailuresWithoutReplacingRestSharp()
    {
        var compiler = Environment.GetEnvironmentVariable("VALIO_FSHARP_FSI");
        var restSharp = Environment.GetEnvironmentVariable("VALIO_RESTSHARP_ASSEMBLY");
        if (string.IsNullOrWhiteSpace(compiler) || string.IsNullOrWhiteSpace(restSharp))
        {
            Assert.Ignore("Set VALIO_FSHARP_FSI and VALIO_RESTSHARP_ASSEMBLY to run the F# diagnostics integration.");
            return;
        }

        File.Exists(compiler).Should().BeTrue("the configured F# compiler must exist");
        File.Exists(restSharp).Should().BeTrue("the configured real RestSharp assembly must exist");
        var contract = JsonNode.Parse(OpenApiFixture.Read("NativeClients/requests-3.1.json"))!;
        var paths = contract["paths"]!.AsObject();
        var entryPath = paths["/entries/{entry-id}"]!.DeepClone();
        entryPath["get"]!["parameters"]![0]!["name"] = "req";
        paths.Remove("/entries/{entry-id}");
        paths["/entries/{req}"] = entryPath;
        contract["components"]!["schemas"]!["DeliveryCode"] = JsonNode.Parse("""
            { "type": "integer", "format": "int64", "enum": [-7, 9007199254740993] }
            """);
        contract["components"]!["schemas"]!["DeliveryState"] = JsonNode.Parse("""
            { "type": "string", "enum": ["in-progress", "done"] }
            """);
        paths["/inspect/{key}/{parts-in-path}/{key}/{codes}/{labels}/again-{parts-in-path}"] = JsonNode.Parse("""
            {
              "get": {
                "operationId": "inspectWire", "tags": ["Entries"],
                "parameters": [
                  { "name": "key", "in": "path", "required": true, "schema": { "type": "string" } },
                  { "name": "parts-in-path", "in": "path", "style": "simple", "explode": false, "required": true,
                    "schema": { "type": "array", "items": { "type": "string" } } },
                  { "name": "codes", "in": "path", "style": "matrix", "explode": true, "required": true,
                    "schema": { "type": "array", "items": { "$ref": "#/components/schemas/DeliveryCode" } } },
                  { "name": "labels", "in": "path", "style": "label", "explode": true, "required": true,
                    "schema": { "type": "array", "items": { "type": "string" } } },
                  { "name": "a/b", "in": "query", "style": "form", "explode": true,
                    "schema": { "type": "array", "items": { "type": "string" } } },
                  { "name": "flag", "in": "query", "schema": { "type": "boolean" } },
                  { "name": "ratio", "in": "query", "schema": { "type": "number" } },
                  { "name": "state", "in": "query", "schema": { "$ref": "#/components/schemas/DeliveryState" } },
                  { "name": "parts", "in": "query", "style": "form", "explode": false,
                    "schema": { "type": "array", "items": { "type": "string" } } },
                  { "name": "X-Codes", "in": "header",
                    "schema": { "type": "array", "items": { "$ref": "#/components/schemas/DeliveryCode" } } }
                ],
                "responses": { "2XX": { "description": "Accepted" } }
              }
            }
            """);
        paths["/mixed/{key}"] = JsonNode.Parse("""
            {
              "parameters": [
                { "name": "key", "in": "path", "required": true, "schema": { "type": "string" } }
              ],
              "get": {
                "operationId": "readMixed", "tags": ["Entries"],
                "responses": {
                  "2XX": { "description": "Entry", "content": { "application/json": {
                    "schema": { "$ref": "#/components/schemas/Entry" }
                  } } },
                  "202": { "description": "Pending" }
                }
              },
              "post": {
                "operationId": "sendMixed", "tags": ["Entries"],
                "responses": {
                  "2XX": { "description": "Pending" },
                  "200": { "description": "Value", "content": { "application/json": {
                    "schema": { "type": "integer" }
                  } } }
                }
              },
              "head": {
                "operationId": "headMixed", "tags": ["Entries"],
                "responses": {
                  "200": { "description": "Metadata", "content": { "application/json": {
                    "schema": { "$ref": "#/components/schemas/Entry" }
                  } } }
                }
              },
              "patch": {
                "operationId": "patchMixed", "tags": ["Entries"],
                "responses": {
                  "204": { "description": "No payload" },
                  "200": { "description": "Nullable count", "content": { "application/json": {
                    "schema": { "type": ["integer", "null"] }
                  } } }
                }
              }
            }
            """);
        var entrySchema = contract["components"]!["schemas"]!["Entry"]!;
        contract["components"]!["schemas"]!["Counters"] = JsonNode.Parse("""
            { "type": "object", "additionalProperties": { "type": "integer" } }
            """);
        var properties = entrySchema["properties"]!.AsObject();
        properties["entry.label"] = properties["label"]!.DeepClone();
        properties.Remove("label");
        entrySchema["required"]![1] = "entry.label";
        paths["/ping"]!["post"]!["requestBody"] = JsonNode.Parse("""
            { "required": true, "content": { "application/json": { "schema": { "$ref": "#/components/schemas/Entry" } } } }
            """);
        await using var input = new MemoryStream(Encoding.UTF8.GetBytes(contract.ToJsonString()));
        var parsed = await OpenApiDocument.LoadAsync(input, "json");
        (parsed.Diagnostic?.Errors.Select(error => error.Message) ?? []).Should().BeEmpty();
        using var harness = new FSharpPipelineTestHarness();
        var context = await harness.RunAsync(parsed.Document!, new() { TransportDiagnostics = true });

        var workspace = Path.Combine(Path.GetTempPath(), $"valio-fsharp-diagnostics-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspace);
        var passed = false;
        try
        {
            var script = new StringBuilder();
            script.AppendLine($"#r @\"{Path.GetFullPath(restSharp).Replace("\"", "\"\"")}\"");
            foreach (var file in context.GeneratedFiles.Where(file => file.RelativePath.EndsWith(".fs", StringComparison.Ordinal)))
            {
                var path = Path.Combine(workspace, Path.GetFileName(file.RelativePath));
                await File.WriteAllTextAsync(path, file.Content, new UTF8Encoding(false));
                script.AppendLine($"#load @\"{path.Replace("\"", "\"\"")}\"");
            }
            script.AppendLine(Consumer);
            var scriptPath = Path.Combine(workspace, "consumer.fsx");
            await File.WriteAllTextAsync(scriptPath, script.ToString(), new UTF8Encoding(false));
            if (compiler.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                await GeneratedFSharpNativeTests.RunCompiler("dotnet", [compiler, "--define:NET8_0_OR_GREATER", "--exec", scriptPath], workspace);
            else
                await GeneratedFSharpNativeTests.RunCompiler(compiler, ["--define:NET8_0_OR_GREATER", "--exec", scriptPath], workspace);
            passed = true;
        }
        finally
        {
            if (passed) Directory.Delete(workspace, recursive: true);
            else TestContext.Out.WriteLine($"Generated F# diagnostics integration retained at: {workspace}");
        }
    }

    /// <summary>Defines the F# end-to-end consumer and an in-process HTTP handler for reproducible failure cases.</summary>
    private const string Consumer = """
        open System
        open System.Net
        open System.Net.Http
        open System.Text
        open System.Text.Json
        open System.Text.Json.Serialization
        open System.Threading
        open System.Threading.Tasks
        open RestSharp
        open RestSharp.Interceptors
        open RestSharp.Serializers.Json
        open Generated.Models.Counters
        open Generated.Models.DeliveryCode
        open Generated.Models.DeliveryState
        open Generated.Models.Entry
        open Generated.Api.EntriesClient
        open Generated.Api.ValioDiagnostics

        let check condition message = if not condition then failwith message
        let awaitResult (work: Task<'T>) = work.GetAwaiter().GetResult()
        let requestId = "e96a4a74-0183-45a9-a06b-086a4842403b"
        let responseId = "a34a977c-cd3a-41f3-8213-6eb1094a6f45"
        let traceId = "d35a74c7275ad43a6bad75aa0fa296c9"
        let valid = "{\"id\":7,\"entry.label\":\"private-value\",\"score\":1.5,\"active\":true,\"tags\":[]}"

        let run () =
            let counters: Counters = Map.ofList [("visits", 2)]
            check (JsonSerializer.Serialize(counters) = "{\"visits\":2}") "Named dictionary changed the wire shape."
            let mutable sent = 0
            let mutable activeCancelled = false
            let mutable wroteWireName = false
            let mutable sentOriginalPathValue = false
            let mutable wireUri = ""
            let mutable wireHeader = None
            let networkCause = HttpRequestException("private-network")
            use entered = new ManualResetEventSlim()
            use handler =
                { new HttpMessageHandler() with
                    override _.SendAsync(request, token) = task {
                        sent <- sent + 1
                        let route = request.RequestUri.AbsolutePath
                        wireUri <- request.RequestUri.PathAndQuery
                        wireHeader <-
                            match request.Headers.TryGetValues("X-Codes") with
                            | true, values -> Some (Seq.exactlyOne values)
                            | _ -> None
                        if route = "/entries/private-path" then sentOriginalPathValue <- true
                        if route = "/ping" then
                            let! payload = request.Content.ReadAsStringAsync(token)
                            use document = JsonDocument.Parse(payload)
                            wroteWireName <- document.RootElement.GetProperty("entry.label").GetString() = "private-body"
                        if route = "/slow" then
                            entered.Set()
                            try do! Task.Delay(Timeout.Infinite, token)
                            with :? OperationCanceledException as cause -> activeCancelled <- true; raise cause
                        if route = "/entries/network" then
                            raise networkCause
                        if route = "/entries/receive" then
                            raise (HttpRequestException(HttpRequestError.ResponseEnded, "private-receive"))
                        let status, content =
                            match route with
                            | "/entries/rate" -> HttpStatusCode.TooManyRequests, "private-body"
                            | "/entries/broken" -> HttpStatusCode.OK, "private-body"
                            | "/entries/shape" -> HttpStatusCode.OK, "{\"id\":\"private-value\"}"
                            | "/entries/empty" -> HttpStatusCode.OK, " "
                            | "/ping" -> HttpStatusCode.NoContent, ""
                            | value when value.StartsWith("/gateway/inspect/", StringComparison.Ordinal) -> HttpStatusCode.Accepted, ""
                            | "/mixed/accepted" -> HttpStatusCode.Accepted, ""
                            | "/mixed/no-content" -> HttpStatusCode.NoContent, ""
                            | "/mixed/reset" -> HttpStatusCode.ResetContent, ""
                            | "/mixed/zero" -> HttpStatusCode.OK, "0"
                            | "/mixed/null" -> HttpStatusCode.OK, "null"
                            | "/mixed/empty" -> HttpStatusCode.OK, ""
                            | "/mixed/broken" -> HttpStatusCode.OK, "private-invalid"
                            | _ -> HttpStatusCode.OK, valid
                        let response = new HttpResponseMessage(status)
                        response.RequestMessage <- request
                        response.Content <- new StringContent(content, Encoding.UTF8, "application/json")
                        response.Headers.TryAddWithoutValidation("X-Response-ID", responseId) |> ignore
                        response.Headers.TryAddWithoutValidation("X-Trace-ID", "private-trace") |> ignore
                        let parent =
                            match route with
                            | "/entries/invalid-version" -> "ff-" + traceId + "-0987654321432143-01"
                            | "/entries/empty-parent" -> "00-" + traceId + "-0000000000000000-01"
                            | "/entries/empty-trace" -> "00-" + String('0', 32) + "-0987654321432143-01"
                            | _ -> "00-" + traceId + "-0987654321432143-01"
                        response.Headers.TryAddWithoutValidation("TraceParent", parent) |> ignore
                        response.Headers.TryAddWithoutValidation("Retry-After", "7") |> ignore
                        return response } }
            use http = new HttpClient(handler)
            http.BaseAddress <- Uri("https://native.invalid/")
            use client = new RestClient(http, false)
            let events = ResizeArray<ValioCallDiagnostic>()
            let options = { OnValioDiagnostic = Some (fun event -> events.Add(event); failwith "private-observer") }
            let get route header = getEntryWithDiagnostics options client route (Some "private-query") header CancellationToken.None
            let result = get "private-path" (Some requestId) |> awaitResult
            check (result.Id = 7 && result.EntryLabel = "private-value") "The original JSON name was not decoded."
            check sentOriginalPathValue "The requested path value was shadowed by the generated request."
            check ((events |> Seq.map (fun event -> event.Code) |> Seq.toList) = ["request_sent"; "response_received"]) "Unexpected success events."
            check (events[0].RequestId = Some requestId && events[0].Status = None) "Request correlation was lost."
            let received = events[1]
            check (received.Status = Some 200 && received.ResponseId = Some responseId && received.TraceId = Some traceId) "Response correlation was lost."
            check (received.OperationId = "getEntry" && received.Method = "GET" && received.Path = "/entries/{req}") "Expected operation template metadata."
            check (not ((string received).Contains("private-"))) "Diagnostic includes request or response data."

            for route in ["invalid-version"; "empty-parent"; "empty-trace"] do
                events.Clear()
                get route None |> awaitResult |> ignore
                check (events.Count = 2 && events[1].TraceId.IsNone) "An invalid traceparent supplied a false correlation."

            use gatewayHttp = new HttpClient(handler, false)
            gatewayHttp.BaseAddress <- Uri("https://native.invalid/gateway/")
            use gateway = new RestClient(gatewayHttp, false)
            let codes = [DeliveryCode.Negative7; DeliveryCode.Value9007199254740993]
            let raw = "a/b+%#?%2F"
            let inspect = inspectWire gateway raw [raw; "x,y"; "{key}"] codes ["x,y"; "z"]
            let culture = System.Globalization.CultureInfo.CurrentCulture
            try
                System.Globalization.CultureInfo.CurrentCulture <- System.Globalization.CultureInfo.GetCultureInfo("fr-FR")
                inspect (Some ["+%#?"; "x y"]) (Some false) (Some 1.5) (Some DeliveryState.InProgress)
                    (Some ["a,b"; "c"]) (Some codes) CancellationToken.None |> awaitResult
            finally
                System.Globalization.CultureInfo.CurrentCulture <- culture
            let key = "a%2Fb%2B%25%23%3F%252F"
            let parts = key + ",x%2Cy,%7Bkey%7D"
            let path = "/gateway/inspect/" + key + "/" + parts + "/" + key + "/;codes=-7;codes=9007199254740993/.x%2Cy.z/again-" + parts
            let query = "?a%2Fb=%2B%25%23%3F&a%2Fb=x%20y&flag=false&ratio=1.5&state=in-progress&parts=a%2Cb,c"
            check (wireUri = path + query && wireHeader = Some "-7,9007199254740993") "HTTP parameters lost their declared wire values."
            inspect None None None None None None CancellationToken.None |> awaitResult
            check (wireUri = path && wireHeader.IsNone) "An absent HTTP parameter was serialized."

            let failure stage code status invoke =
                events.Clear()
                try
                    invoke ()
                    failwith "Expected a ValIO failure."
                with :? ValioCallException as error ->
                    let diagnostic = error.Diagnostic
                    check (diagnostic.Stage = stage && diagnostic.Code = code && diagnostic.Status = status) ("Incorrect diagnostic: " + string diagnostic)
                    check (events[events.Count - 1] = diagnostic) "The observer and exception reported different diagnostics."
                    check (not (error.ToString().Contains("private-")) && not ((string diagnostic).Contains("private-"))) "Diagnostic includes native error text."
                    error

            let beforeAmbiguous = sent
            for key, labels in [("raw", ["a.b"; "c"]); (".", ["a"]); ("..", ["a"])] do
                let refused = failure "request-serialization" "request_serialization_failed" None (fun () ->
                    inspectWireWithDiagnostics options gateway key ["item"] codes labels
                        None None None None None None CancellationToken.None |> awaitResult)
                check (refused.InnerException :? ArgumentException) "Expected a typed route error before calling RestSharp."
                check (events.Count = 1 && sent = beforeAmbiguous) "An ambiguous route reached the transport."
            inspectWire gateway "a.b" ["x.y"] codes ["%2E"; "z"]
                None None None None None None CancellationToken.None |> awaitResult
            check (wireUri.Contains("/a.b/x.y/a.b/") && wireUri.Contains("/.%252E.z/")) "A valid dotted parameter changed shape."

            let mixed key : Entry option = readMixedWithDiagnostics options client key CancellationToken.None |> awaitResult
            for path, code in ["accepted", 202; "no-content", 204; "reset", 205] do
                events.Clear()
                check (mixed path = None) "A bodyless status was decoded as a typed response."
                check (events.Count = 2 && events[1].Status = Some code) "The bodyless success produced a false failure."
            events.Clear()
            check ((mixed "found" |> Option.get).Id = 7 && events.Count = 2) "A typed family response was lost or dispatched twice."
            let submitted key : int option = sendMixed client key CancellationToken.None |> awaitResult
            check (submitted "zero" = Some 0 && submitted "accepted" = None) "An absent body was confused with a zero payload."
            let patched key : int option option = patchMixed client key CancellationToken.None |> awaitResult
            check (patched "zero" = Some (Some 0) && patched "null" = Some None && patched "no-content" = None)
                "A nullable payload lost the distinction between null and an absent representation."
            let () = headMixed client "empty" CancellationToken.None |> awaitResult
            failure "response-validation" "response_validation_failed" (Some 200) (fun () -> mixed "empty" |> ignore) |> ignore
            failure "response-json" "invalid_json" (Some 200) (fun () -> mixed "broken" |> ignore) |> ignore

            let beforeRequest = sent
            let invalid = failure "request-validation" "request_validation_failed" None (fun () -> get null None |> awaitResult |> ignore)
            check (invalid.InnerException :? ArgumentNullException && sent = beforeRequest) "The argument failure reached the HTTP handler."
            let httpError = failure "http" "http_error" (Some 429) (fun () -> get "rate" (Some "private-request") |> awaitResult |> ignore)
            check (httpError.Diagnostic.RequestId = None && httpError.Diagnostic.RetryAfterSeconds = Some 7L) "Unsafe request ID or missing Retry-After."
            check ((httpError.InnerException :?> HttpRequestException).StatusCode = Nullable(HttpStatusCode.TooManyRequests)) "The native HTTP status was lost."
            let invalidJson = failure "response-json" "invalid_json" (Some 200) (fun () -> get "broken" None |> awaitResult |> ignore)
            check (invalidJson.InnerException.InnerException :? JsonException) "The native parser error was lost."
            failure "response-validation" "response_validation_failed" (Some 200) (fun () -> get "shape" None |> awaitResult |> ignore) |> ignore
            failure "response-validation" "response_validation_failed" (Some 200) (fun () -> get "empty" None |> awaitResult |> ignore) |> ignore
            let network = failure "transport" "transport_failed" None (fun () -> get "network" None |> awaitResult |> ignore)
            check (Object.ReferenceEquals(network.InnerException.InnerException, networkCause)) "The native handler error was lost."
            check (network.GetBaseException().Message = "private-network") "The native handler error text was changed."
        #if NET8_0_OR_GREATER
            failure "response-receive" "response_receive_failed" None (fun () -> get "receive" None |> awaitResult |> ignore) |> ignore
        #endif

            let entry = { Id = 7; EntryLabel = "private-body"; Score = 1.0; Active = true; Tags = [] }
            ping client entry CancellationToken.None |> awaitResult
            check wroteWireName "Serialization did not use the original JSON name."
            let json = JsonSerializerOptions(JsonSerializerDefaults.Web)
            json.Converters.Add(
                { new JsonConverter<Entry>() with
                    override _.Read(_reader: byref<Utf8JsonReader>, _, _) = raise (NotSupportedException())
                    override _.Write(_, _, _) = raise (InvalidOperationException("private-serializer")) })
            use rejectingSerializer = new RestClient(http, false, configureSerialization = ConfigureSerialization(fun config -> config.UseSystemTextJson(json) |> ignore))
            let beforeSerialization = sent
            let serialization = failure "request-serialization" "request_serialization_failed" None (fun () ->
                pingWithDiagnostics options rejectingSerializer entry CancellationToken.None |> awaitResult)
            check (serialization.InnerException.Message = "private-serializer" && sent = beforeSerialization) "Request serialization outcome was altered."

            let processingInterceptor =
                { new Interceptor() with
                    override _.AfterRequest(_, _) = raise (InvalidOperationException("private-processing")) }
            let processingOptions = RestClientOptions()
            processingOptions.Interceptors <- ResizeArray([processingInterceptor])
            use rejectingResponse = new RestClient(http, processingOptions, false)
            failure "response-processing" "response_processing_failed" (Some 204) (fun () ->
                pingWithDiagnostics options rejectingResponse entry CancellationToken.None |> awaitResult) |> ignore

            let checkCancelled (work: Task<unit>) token =
                try
                    awaitResult work
                    failwith "Expected cancellation."
                with :? OperationCanceledException as cause ->
                    let diagnostic = events[events.Count - 1]
                    check (work.IsCanceled && cause.CancellationToken = token) "Cancellation did not preserve the task state and token."
                    check (diagnostic.Code = "cancelled" && diagnostic.Stage = "transport") "Cancellation did not produce transport metadata."
                    check (tryGetCallDiagnostic cause = Some diagnostic) "Cancellation exception lost the structured metadata."
            use preCancelled = new CancellationTokenSource()
            preCancelled.Cancel()
            let beforeCancellation = sent
            checkCancelled (slowWithDiagnostics options client preCancelled.Token) preCancelled.Token
            check (sent = beforeCancellation) "Pre-cancelled call reached the handler."
            use inFlight = new CancellationTokenSource()
            let work = slowWithDiagnostics options client inFlight.Token
            check (entered.Wait(TimeSpan.FromSeconds(5.0))) "The request did not reach the handler."
            inFlight.Cancel()
            checkCancelled work inFlight.Token
            check activeCancelled "The handler did not observe cancellation."

            let timeoutOptions = RestClientOptions()
            timeoutOptions.Timeout <- Nullable(TimeSpan.FromMilliseconds(50.0))
            use timeoutClient = new RestClient(http, timeoutOptions, false)
            let timeoutError = failure "transport" "timeout" None (fun () -> slowWithDiagnostics options timeoutClient CancellationToken.None |> awaitResult)
            check (not (timeoutError.InnerException :?> HttpRequestException).StatusCode.HasValue) "A timeout without a response acquired a status."

            let lateCause = TimeoutException("private-timeout")
            let lateTimeout =
                { new Interceptor() with
                    override _.AfterRequest(response, _) =
                        response.ResponseStatus <- ResponseStatus.TimedOut
                        response.ErrorException <- lateCause
                        ValueTask() }
            let lateOptions = RestClientOptions()
            lateOptions.Interceptors <- ResizeArray([lateTimeout])
            use lateClient = new RestClient(http, lateOptions, false)
            let late = failure "transport" "timeout" (Some 204) (fun () -> pingWithDiagnostics options lateClient entry CancellationToken.None |> awaitResult)
            check ((late.InnerException :?> HttpRequestException).StatusCode = Nullable(HttpStatusCode.NoContent)) "A late timeout lost the HTTP status."
            check (Object.ReferenceEquals(late.InnerException.InnerException, lateCause)) "A late timeout lost the native cause."

        run ()
        """;
}
