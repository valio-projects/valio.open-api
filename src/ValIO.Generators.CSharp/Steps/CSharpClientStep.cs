using System.Text;
using ValIO.Core.Interfaces;
using ValIO.Core.Models;
using ValIO.Core.Plugins;
using ValIO.Generators.CSharp.Ast.Builders;
using ValIO.Generators.CSharp.Ast.Renderers;
using ValIO.Generators.CSharp.Options;
using ValIO.Generators.CSharp.Models;
using ValIO.Generators.CSharp.Services;

namespace ValIO.Generators.CSharp.Steps;

/// <summary>
/// Generates typed C# HTTP clients and their shared runtime support files from the normalized IR.
/// </summary>
/// <param name="namingConverter">The converter used for generated identifiers.</param>
/// <param name="renderer">The renderer used for C# source output.</param>
public sealed class CSharpClientStep(INamingConverter namingConverter, ICSharpAstRenderer renderer) : ICodeGenerationStep
{


    /// <inheritdoc/>
    public string Name => "csharp-client";
    /// <inheritdoc/>
    public int Order => 40;

    /// <inheritdoc/>
    public bool ShouldExecute(GenerationContext context)
        => context.Configuration.GenerateClients && context.IrDocument.Clients.Count > 0;

    /// <inheritdoc/>
    public Task ExecuteAsync(GenerationContext context, CancellationToken ct = default)
    {
        var opts = context.PluginOptions as CSharpGenerationOptions;
        var ns = opts?.Namespace ?? context.Configuration.Namespace ?? "Generated";
        var document = CSharpObjectIntersections.GetDocument(context, namingConverter);
        var builder = new CSharpAstBuilder(namingConverter, document, opts)
        {
            UsePascalCaseProperties = context.Configuration.NamingConvention.Properties == NamingConvention.PascalCase,
            InspectGeneratedProperties = context.Configuration.GenerateModels
        };

        if (opts?.TransportDiagnostics == true)
        {
            var names = document.Document.Models.Select(model => model.Name)
                .Concat(document.Document.Enums.Select(item => item.Name))
                .Concat(document.Document.Clients.Select(builder.ResolveClientName));
            if (names.Any(name => name is "ValioCall" or "ValioCallDiagnostic" or "ValioCallPhase"
                or "ValioCallException" or "ValioCallCanceledException") ||
                document.Document.Clients.Any(client => builder.ResolveClientName(client) == "OnValioDiagnostic"))
                throw new InvalidOperationException("A C# schema or client name conflicts with the generated transport diagnostics.");

            context.GeneratedFiles.Add(new GeneratedFile("Api/ValioCall.cs", CSharpRuntimeSource.Render("ValioCall.cs", ns)));
        }

        if (opts?.DetailedValidation == true)
        {
            var names = document.Document.Models.Select(model => model.Name)
                .Concat(document.Document.Enums.Select(item => item.Name))
                .Concat(document.Document.Clients.Select(client => client.Name));
            if (names.Any(name => name is "ApiValidation" or "ApiValidationRule" or "ApiValidationRuleAttribute"
                or "ApiValidationIssue" or "ApiValidationException" or "ApiValidationOptions") ||
                document.Document.Clients.Any(client => client.Name == "ValidationOptions"))
                throw new InvalidOperationException("A C# schema or client name conflicts with the generated validation types.");

            context.GeneratedFiles.Add(new GeneratedFile("Api/ApiValidation.cs", CSharpRuntimeSource.Render("ApiValidation.cs", ns)));
        }

        if (opts?.GenerateMetrics == true && context.IrDocument.Clients.Count > 0)
        {
            context.GeneratedFiles.Add(new GeneratedFile("Api/IHttpClientMetrics.cs",
                renderer.Render(builder.BuildCompilationUnitForIHttpClientMetrics(ns))));
            context.GeneratedFiles.Add(new GeneratedFile("Api/HttpClientMetrics.cs",
                renderer.Render(builder.BuildCompilationUnitForHttpClientMetrics(ns))));
        }

        if (opts?.GenerateResponseMetadata == true)
        {
            var names = document.Document.Models.Select(model => model.Name)
                .Concat(context.IrDocument.Enums.Select(model => model.Name))
                .Concat(context.IrDocument.Clients.Select(client => client.Name));
            if (names.Any(name => name is "ApiResponseContract" or "ApiResponseReader" or "ApiResponseBodyException"))
                throw new InvalidOperationException("A C# schema or client name conflicts with the generated response metadata support types.");

            if (opts.ResponseMetadataOperations is { } selection)
            {
                var ids = context.IrDocument.Clients.SelectMany(client => client.Operations)
                    .Select(operation => operation.OriginalMethodName).ToHashSet(StringComparer.Ordinal);
                var unknown = selection.Keys.Where(name => !ids.Contains(name)).ToArray();
                if (unknown.Length > 0)
                    throw new InvalidOperationException($"Unknown C# response metadata operations: {string.Join(", ", unknown)}.");
            }

            context.GeneratedFiles.Add(new GeneratedFile("Api/ApiResponse.cs", CSharpRuntimeSource.Render("ApiResponse.cs", ns)));
        }

        foreach (var client in document.Document.Clients)
        {
            var compilationUnit = builder.BuildCompilationUnit(client, ns);
            var content = renderer.Render(compilationUnit);
            var fileStem = string.IsNullOrWhiteSpace(client.Name) ? "ApiClient" : client.Name;
            var relativePath = $"Api/{fileStem}Client.cs";
            context.GeneratedFiles.Add(new GeneratedFile(relativePath, content));

            var clientName = builder.ResolveClientName(client);
            if (opts?.GenerateInterfaces == true && opts.InterfaceFileStrategy == InterfaceFileStrategy.SeparateFile)
                context.GeneratedFiles.Add(new GeneratedFile($"Api/I{clientName}.cs",
                    renderer.Render(builder.BuildCompilationUnitForInterface(client, ns))));
            if (opts?.GenerateTraces == true || opts?.GenerateMetrics == true)
                context.GeneratedFiles.Add(new GeneratedFile($"Api/{clientName}OpenTelemetryDecorator.cs",
                    renderer.Render(builder.BuildCompilationUnitForDecorator(client, ns))));
        }

        if (builder.UsesJsonPrimitive)
            CSharpModelsStep.AddJsonPrimitive(context, ns);

        if (opts?.DetailedValidation == true || opts?.GenerateResponseMetadata == true ||
            context.IrDocument.Clients.SelectMany(client => client.Operations).Any(operation =>
            operation.PathParameters.Count > 0 || operation.QueryParameters.Count > 0 ||
            operation.HeaderParameters.Count > 0 || operation.RequestBody != null ||
            operation.Responses.Any(response => response.ContentTypes.Concat(response.MediaTypes.Select(media => media.Name))
                .Any(media => media.Split(';', 2)[0].Trim().Equals("text/plain", StringComparison.OrdinalIgnoreCase)))))
        {
            context.GeneratedFiles.Add(new GeneratedFile("Api/HttpWireValueFormatter.cs", CSharpRuntimeSource.Render("HttpWireValueFormatter.cs", ns)));
        }

        // Generated clients share one ApiException declaration per output project.
        if (context.IrDocument.Clients.Count > 0)
        {
            var apiExceptionUnit = builder.BuildCompilationUnitApiException(ns);
            var apiExceptionContent = renderer.Render(apiExceptionUnit);
            context.GeneratedFiles.Add(new GeneratedFile("Api/ApiException.cs", apiExceptionContent));
        }

        if (HasMultipartOperations(context))
        {
            AddMultipartFileType(context, ns);
            context.GeneratedFiles.Add(new GeneratedFile(
                "Api/MultipartFormDataContentFactory.cs",
                CSharpRuntimeSource.Render("MultipartFormDataContentFactory.cs", ns)));
        }

        if (opts?.GenerateDependencyInjection == true && context.IrDocument.Clients.Count > 0)
        {
            context.GeneratedFiles.Add(new GeneratedFile(
                "Api/DependencyInjection.cs",
                BuildDependencyInjection(document.Document.Clients.Select(builder.ResolveClientName), ns, opts.DependencyInjectionName!)));
        }

        return Task.CompletedTask;
    }

    /// <summary>Finds whether any operation requires multipart request support.</summary>
    /// <param name="context">The document and configuration for one generated project.</param>
    /// <returns>Whether the document includes a form-data operation.</returns>
    internal static bool HasMultipartOperations(GenerationContext context) => context.IrDocument.Clients
        .SelectMany(client => client.Operations)
        .Any(operation => operation.RequestBody?.IsMultipartFormData == true);

    /// <summary>Builds one registration extension for all generated typed HTTP clients.</summary>
    /// <param name="clientNames">The CLR client names after schema collision resolution.</param>
    /// <param name="ns">The namespace shared by clients and their registration extension.</param>
    /// <param name="name">The validated identifier used by the extension class and method.</param>
    /// <returns>The generated source requiring Microsoft.Extensions.Http in the client project.</returns>
    private static string BuildDependencyInjection(IEnumerable<string> clientNames, string ns, string name)
    {
        var registrations = new StringBuilder();
        foreach (var clientName in clientNames)
        {
            registrations.AppendLine($"        services.AddHttpClient<I{clientName}, {clientName}>(configureClient);");
        }

        return $$$"""
            using System;
            using System.Net.Http;
            using Microsoft.Extensions.DependencyInjection;

            namespace {{{ns}}};

            /// <summary>Registers the generated typed HTTP clients with caller-owned transport settings.</summary>
            public static class {{{name}}}ServiceCollectionExtensions
            {
                /// <summary>Registers every generated API interface using the supplied HttpClient configuration.</summary>
                /// <param name="services">The service collection receiving the typed clients.</param>
                /// <param name="configureClient">Configures the base address, timeout, and other HttpClient settings.</param>
                /// <returns>The same service collection for chained registrations.</returns>
                /// <exception cref="ArgumentNullException">A required argument is null.</exception>
                public static IServiceCollection Add{{{name}}}(
                    this IServiceCollection services,
                    Action<HttpClient> configureClient)
                {
                    ArgumentNullException.ThrowIfNull(services);
                    ArgumentNullException.ThrowIfNull(configureClient);
            {{{registrations.ToString().TrimEnd()}}}
                    return services;
                }
            }
            """;
    }

    /// <summary>Emits the borrowed file descriptor for model-only and client generation.</summary>
    /// <param name="context">The output collection and its schema declarations.</param>
    /// <param name="ns">The namespace of the request models.</param>
    /// <exception cref="InvalidOperationException">A schema declaration already uses the generated descriptor name.</exception>
    internal static void AddMultipartFileType(GenerationContext context, string ns)
    {
        const string path = "Models/MultipartFile.cs";
        if (context.IrDocument.Models.Any(model => model.Name == "MultipartFile") ||
            context.IrDocument.Enums.Any(model => model.Name == "MultipartFile"))
            throw new InvalidOperationException("Schema name 'MultipartFile' conflicts with the C# multipart file descriptor.");

        if (context.GeneratedFiles.Any(file => file.RelativePath == path))
            return;

        context.GeneratedFiles.Add(new GeneratedFile(path, CSharpRuntimeSource.Render("MultipartFile.cs", ns)));
    }
}
