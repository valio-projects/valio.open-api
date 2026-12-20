using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Core.Models;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using ValIO.Generators.TypeScript.Validation;
using static ValIO.Generators.TypeScript.Validation.ValidationAst;

namespace ValIO.Generators.TypeScript.Ast.Builders;

/// <summary>Shares request validation and diagnostic context across generated HTTP clients.</summary>
internal static class TypeScriptClientValidation
{
    /// <summary>Output location of the shared diagnostic contracts.</summary>
    internal const string ModulePath = "runtime/validation";

    /// <summary>Imports the runtime from the configured client directory.</summary>
    /// <param name="layout">The output file layout.</param>
    /// <param name="names">The runtime bindings used by this module.</param>
    /// <param name="service">Whether the module is directly under the client directory.</param>
    /// <returns>The relative named import.</returns>
    internal static ImportNode Import(FileOrganization? layout, string[] names, bool service = false)
    {
        var path = layout?.ClientsPath ?? "api";
        var module = Path.GetRelativePath(service ? path : Path.Combine(path, "operation"), ModulePath).Replace('\\', '/');
        return new ImportNode(names.Select(name => new IdentifierNode(name)).ToArray(),
            module.StartsWith('.') ? module : $"./{module}", ImportKind.Named);
    }

    /// <summary>Imports only the helpers used by this operation.</summary>
    /// <param name="validation">The selected schema strategy.</param>
    /// <param name="layout">The configured client directory.</param>
    /// <param name="operation">The operation to validate.</param>
    /// <param name="parsePolicy">Whether JSON decoding uses the shared parse policy.</param>
    /// <returns>Runtime imports, empty in the default configuration.</returns>
    internal static IEnumerable<ImportNode> Imports(IClientValidationStrategy validation, FileOrganization? layout,
        IrOperation operation, bool parsePolicy = false)
    {
        if (!validation.DetailedValidation)
            yield break;
        var names = new List<string>();
        if (operation.PathParameters.Count + operation.QueryParameters.Count > 0 ||
            operation.RequestBody is { } body && ValidationTypes.IsValidatable(body.Type) ||
            ClientResponseSchemas.ValidatedResponses(operation, true).Any())
            names.Add("validateValio");
        if (parsePolicy)
            names.Add("valioResponseFailure");
        if (names.Count > 0)
            yield return Import(layout, names.ToArray());
    }

    /// <summary>Validates each group before transport serialization and rebinds its source to the parsed value.</summary>
    /// <param name="validation">The selected validator.</param>
    /// <param name="operation">The request contract.</param>
    /// <param name="name">The PascalCase operation name used by schema declarations.</param>
    /// <param name="sources">The mutable request source expressions.</param>
    /// <param name="statements">The generated client function's leading statements.</param>
    /// <param name="appendBlankLine">Whether to separate parsing from the remaining statements.</param>
    internal static void AddRequest(IClientValidationStrategy validation, IrOperation operation, string name,
        TypeScriptParameterSources sources, List<StatementNode> statements, bool appendBlankLine = true)
    {
        if (sources.RouteSource is { } route)
        {
            statements.Add(new VariableDeclarationStatementNode(new("parsedRoute"), initializer:
                Parse(validation, operation, "request.path", route, input => validation.ValidateNamed($"{name}RouteParamsSchema", input),
                    parameters: operation.PathParameters)));
            sources.RouteSource = Id("parsedRoute");
        }
        if (sources.QuerySource is { } query)
        {
            if (sources.QuerySourceMayBeUndefined)
                query = new BinaryExpressionNode(query, BinaryOperator.NullishCoalescing, new ObjectLiteralExpressionNode([]));
            statements.Add(new VariableDeclarationStatementNode(new("parsedQuery"), initializer:
                Parse(validation, operation, "request.query", query, input => validation.ValidateNamed($"{name}QueryParamsSchema", input),
                    parameters: operation.QueryParameters)));
            sources.QuerySource = Id("parsedQuery");
            sources.QuerySourceMayBeUndefined = false;
        }
        if (sources.HeadersSource is { } headers)
            statements.Add(TypeScriptParamsSchemasAstBuilder.ValidateHeaders(name, headers));
        if (sources.BodySource is { } body && operation.RequestBody is { } request && ValidationTypes.IsValidatable(request.Type))
        {
            var parse = Parse(validation, operation, "request.body", body, input => validation.Validate(request.Type, input));
            if (sources.BodySourceMayBeUndefined)
                parse = new ConditionalExpressionNode(new BinaryExpressionNode(body, BinaryOperator.NotEqual, Id("undefined")), parse, Id("undefined"));
            statements.Add(new VariableDeclarationStatementNode(new("parsedBody"), initializer: parse));
            sources.BodySource = Id("parsedBody");
        }
        if (appendBlankLine && statements.Count > 0)
            statements.Add(new BlankLineStatementNode());
    }

    /// <summary>Exposes the same checks as a synchronous preflight without transport state or serialization.</summary>
    /// <param name="validation">The validator used by generated clients.</param>
    /// <param name="operation">The operation to check.</param>
    /// <param name="name">The PascalCase operation name used by schema declarations.</param>
    /// <returns>A public function that discards parsed values and throws structural diagnostics on failure.</returns>
    internal static FunctionDeclarationNode Preflight(IClientValidationStrategy validation, IrOperation operation, string name)
    {
        var statements = new List<StatementNode>();
        AddRequest(validation, operation, name, TypeScriptParameterSources.Create(operation), statements, appendBlankLine: false);
        var checks = statements.Select(statement => statement is VariableDeclarationStatementNode { Initializer: { } parse }
            ? new ExpressionStatementNode(parse)
            : statement);
        return new FunctionDeclarationNode(new($"validate{name}Request"), new SimpleTypeNode(new("void")),
            [new(new("params"), new SimpleTypeNode(new($"{name}Params")), isRequired: true)],
            new BlockNode(checks.ToArray()), isExported: true,
            documentation: new CommentNode("Checks request parameters without sending a request. Throws ValioValidationError on failure.",
                CommentKind.JSDoc));
    }

    /// <summary>Validates a status-specific response using the actual received HTTP status.</summary>
    /// <param name="validation">The selected validator.</param>
    /// <param name="operation">The current operation contract.</param>
    /// <param name="schema">The name of the selected response schema.</param>
    /// <param name="data">The decoded response.</param>
    /// <param name="status">The received status expression.</param>
    /// <returns>The typed schema parse expression.</returns>
    internal static ExpressionNode Response(IClientValidationStrategy validation, IrOperation operation, string schema,
        ExpressionNode data, ExpressionNode status) =>
        Parse(validation, operation, "response.body", data, input => validation.ValidateNamed(schema, input), status);

    /// <summary>Evaluates the input once and preserves the validator's inferred output type.</summary>
    /// <param name="validation">The selected validator.</param>
    /// <param name="operation">The current operation contract.</param>
    /// <param name="root">The absolute diagnostic path prefix.</param>
    /// <param name="source">The value being checked.</param>
    /// <param name="parse">The validator invocation factory.</param>
    /// <param name="status">The response status or null before dispatch.</param>
    /// <param name="parameters">The parameter names as declared on the wire.</param>
    /// <returns>The native call or a diagnostic wrapper around it.</returns>
    private static ExpressionNode Parse(IClientValidationStrategy validation, IrOperation operation, string root,
        ExpressionNode source, Func<ExpressionNode, ExpressionNode> parse, ExpressionNode? status = null,
        IReadOnlyList<IrParameter>? parameters = null)
    {
        if (!validation.DetailedValidation)
            return parse(source);
        var arguments = new List<ExpressionNode> { Text(operation.OriginalMethodName), Text(root), source,
            new ArrowFunctionExpressionNode([new(new("value"), type: null)], parse(Id("value"))) };
        if (status != null)
            arguments.Add(status);
        if (parameters != null)
        {
            arguments.Add(new LiteralExpressionNode(0, LiteralKind.Number));
            arguments.Add(new ArrayLiteralExpressionNode(parameters.Select(parameter =>
                (ExpressionNode)new ArrayLiteralExpressionNode([Text(parameter.Name), Text(parameter.OriginalName)])).ToArray()));
        }
        return Call(Id("validateValio"), arguments.ToArray());
    }

    /// <summary>Creates a renderer-escaped string literal.</summary>
    /// <param name="value">The schema-owned text.</param>
    /// <returns>The string literal.</returns>
    private static LiteralExpressionNode Text(string value) => new(value, LiteralKind.String);
}
