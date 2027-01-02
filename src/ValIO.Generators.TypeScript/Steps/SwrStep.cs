using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Core.Models;
using ValIO.Core.Plugins;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Renderers;
using ValIO.Generators.TypeScript.Options;
using ValIO.Generators.TypeScript.Swr.Ast.Builders;

namespace ValIO.Generators.TypeScript.Steps;

/// <summary>Emits one SWR 2 React adapter beside each selected TypeScript client operation.</summary>
/// <param name="namingConverter">The naming rules used by the transport steps.</param>
/// <param name="nodeRenderers">Additional renderers registered by the TypeScript plugin.</param>
public sealed class SwrStep(INamingConverter namingConverter, IEnumerable<ITypeScriptNodeRenderer>? nodeRenderers = null)
    : TypeScriptClientStepBase(namingConverter, nodeRenderers)
{
    /// <inheritdoc />
    public override string Name => "typescript-swr";

    /// <inheritdoc />
    public override int Order => 55;

    /// <inheritdoc />
    protected override string TransportId => TypeScriptOptionIds.QueryWrapper.Swr;

    /// <inheritdoc />
    protected override string FileSuffix => ".swr.ts";

    /// <inheritdoc />
    public override bool ShouldExecute(GenerationContext context) => context.Configuration.GenerateClients
        && context.PluginOptions is TypeScriptGenerationOptions options
        && string.Equals(options.QueryWrapper, TransportId, StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    protected override SourceFileNode BuildOperationSourceFile(
        IrDocumentContext documentContext, IrOperation operation, FileOrganization fileOrg, TypeScriptGenerationOptions? options)
    {
        var client = TypeScriptClientTransport.ResolveHookClientSuffix(options).ToLowerInvariant();
        var callOptions = client == TypeScriptOptionIds.Transport.Ky && options?.UsesTransportDiagnostics(client) == true;
        var builder = new SwrHookAstBuilder(NamingConverter, client, callOptions);
        return builder.BuildHookSourceFile(operation, TypeScriptQueryPolicy.IsMutation(operation, options));
    }
}
