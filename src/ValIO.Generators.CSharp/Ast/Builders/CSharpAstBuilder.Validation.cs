using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;

namespace ValIO.Generators.CSharp.Ast.Builders;

/// <summary>Builds separate checks for wire inputs and typed success responses.</summary>
public partial class CSharpAstBuilder
{
    /// <summary>Gets whether the client owns the model declarations.</summary>
    /// <value>False for contracts supplied by the consumer.</value>
    internal bool InspectGeneratedProperties { get; init; } = true;

    /// <summary>Finds properties with known CLR names, including generated base classes.</summary>
    /// <param name="type">The body type, possibly absent or nullable.</param>
    /// <returns>Members whose declaration is controlled by this generator.</returns>
    private List<IrProperty> GetInspectableProperties(IrType? type)
    {
        if (!InspectGeneratedProperties || type is null ||
            UnwrapNullableOrOptional(type) is not IrModelReference reference ||
            _options.ExternalTypes.ContainsKey(reference.ModelName) ||
            !ModelsByName.TryGetValue(reference.ModelName, out var model))
            return [];

        var properties = new List<IrProperty>();
        while (true)
        {
            var plan = IrInheritancePlan.Resolve(model, ModelsByName);
            properties.AddRange(plan.EffectiveProperties);
            if (plan.BaseModelName is not { } parent || _options.ExternalTypes.ContainsKey(parent) ||
                !ModelsByName.TryGetValue(parent, out model))
                return properties;
        }
    }

    /// <summary>Distinguishes strict references from value types and nullable schemas.</summary>
    /// <param name="type">The original IR type before nullable annotations are emitted.</param>
    /// <returns>True when a null reference violates the declared type.</returns>
    private bool RequiresReference(IrType type) => type switch
    {
        IrOptionalType optional => RequiresReference(optional.InnerType),
        IrArrayType or IrDictionaryType => true,
        IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String or IrPrimitiveKind.File
            or IrPrimitiveKind.Binary or IrPrimitiveKind.ByteArray } => true,
        IrModelReference reference => InspectGeneratedProperties && ModelsByName.ContainsKey(reference.ModelName)
            && !_options.ExternalTypes.ContainsKey(reference.ModelName),
        _ => false
    };

    /// <summary>Emits one independent statement for each argument and direct request property.</summary>
    /// <param name="operation">The method after parameter collision resolution.</param>
    /// <returns>Guards executed before URL construction, serialization or network I/O.</returns>
    private IEnumerable<StatementNode> BuildInputChecks(IrOperation operation)
    {
        foreach (var parameter in operation.PathParameters.Concat(operation.QueryParameters).Concat(operation.HeaderParameters))
        {
            var argument = new IdentifierExpressionNode(new IdentifierNode(parameter.Name));
            if (BuildInputCheck(argument, parameter.Name, parameter.Type, parameter.IsRequired) is { } check)
                yield return check;
        }

        if (operation.RequestBody is not { } body)
            yield break;

        var request = new IdentifierExpressionNode(new IdentifierNode("request"));
        if (BuildInputCheck(request, "request", body.Type, body.IsRequired) is { } bodyCheck)
            yield return bodyCheck;

        var checks = new List<StatementNode>();
        foreach (var property in GetInspectableProperties(body.Type))
        {
            var name = UsePascalCaseProperties ? GetPascalCasePropertyName(property) : property.Name;
            var member = new MemberAccessExpressionNode(request, new IdentifierNode(name));
            if (BuildInputCheck(member, $"request.{name}", property.Type, property.IsRequired) is { } check)
                checks.Add(check);
        }
        if (checks.Count == 0)
            yield break;
        if (!body.IsRequired || !RequiresReference(body.Type))
            yield return BuildNotNullGuard("request", checks.ToArray());
        else
            foreach (var check in checks)
                yield return check;
    }

    /// <summary>Selects a check whose diagnostics expose only the generated identifier.</summary>
    /// <param name="value">The value to inspect before formatting.</param>
    /// <param name="name">The argument name or member path.</param>
    /// <param name="type">The declared schema type.</param>
    /// <param name="required">Whether omission is forbidden.</param>
    /// <returns>A single check, or null when the type needs no runtime guard.</returns>
    private ExpressionStatementNode? BuildInputCheck(ExpressionNode value, string name, IrType type, bool required)
    {
        var (owner, method) = UnwrapNullableOrOptional(type) switch
        {
            IrModelReference item when IsEnumReference(type) && !_options.ExternalTypes.ContainsKey(item.ModelName)
                => ("HttpWireValueFormatter", "CheckEnum"),
            IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Number, Format: not "decimal" }
                => ("HttpWireValueFormatter", "CheckFinite"),
            _ when required && RequiresReference(type) => ("ArgumentNullException", "ThrowIfNull"),
            _ => default
        };
        if (owner is null)
            return null;
        return new ExpressionStatementNode(new CallExpressionNode(
            new MemberAccessExpressionNode(new IdentifierExpressionNode(new IdentifierNode(owner)),
                new IdentifierNode(method)), [value, new LiteralExpressionNode(name, LiteralKind.String)]));
    }

    /// <summary>Rejects missing or null required reference values after JSON deserialization.</summary>
    /// <param name="properties">The generated body members.</param>
    /// <param name="type">The declared response schema.</param>
    /// <param name="local">The method's collision-safe name resolver.</param>
    /// <returns>Independent branches that preserve the response status and identify the wire property.</returns>
    private List<StatementNode> BuildResponseChecks(
        IReadOnlyList<IrProperty> properties, IrType? type, Func<string, string> local)
    {
        var checks = new List<StatementNode>();
        var response = new IdentifierExpressionNode(new IdentifierNode(local("response")));
        foreach (var property in properties)
        {
            if (!property.IsRequired || !RequiresReference(property.Type))
                continue;
            var name = UsePascalCaseProperties ? GetPascalCasePropertyName(property) : property.Name;
            var member = new MemberAccessExpressionNode(response, new IdentifierNode(name));
            checks.Add(new IfStatementNode(
                new BinaryExpressionNode(member, BinaryOperator.Equal, new LiteralExpressionNode(null, LiteralKind.Null)),
                new BlockNode([BuildInvalidSuccessBodyThrow(local,
                    $"Required response property '{property.OriginalName}' is missing or null")])));
        }
        if (checks.Count > 0 && type is IrNullableType)
            return [BuildNotNullGuard(local("response"), checks.ToArray())];
        return checks;
    }

    /// <summary>Matches parser paths against trusted schema names without exposing arbitrary JSON keys or values.</summary>
    /// <param name="properties">The statically known top-level properties.</param>
    /// <param name="local">The method's collision-safe name resolver.</param>
    /// <returns>A JSON exception handler with a fallback for malformed documents and unrecognized paths.</returns>
    private CatchClauseNode BuildInvalidJsonCatch(List<IrProperty> properties, Func<string, string> local)
    {
        var statements = new List<StatementNode>();
        var error = properties.Count == 0 && !_options.TransportDiagnostics ? null : new IdentifierNode(local("jsonError"));
        var cause = _options.TransportDiagnostics ? new IdentifierExpressionNode(error!) : null;
        if (_options.TransportDiagnostics)
            statements.Add(new ExpressionStatementNode(DiagnosticCall(local, "RejectedJson",
                new IdentifierExpressionNode(new IdentifierNode(local("responseContent"))))));
        if (error is not null)
        {
            var path = new MemberAccessExpressionNode(new IdentifierExpressionNode(error), new IdentifierNode("Path"));
            foreach (var property in properties)
            {
                statements.Add(new IfStatementNode(
                    new BinaryExpressionNode(path, BinaryOperator.Equal,
                        new LiteralExpressionNode($"$.{property.OriginalName}", LiteralKind.String)),
                    new BlockNode([BuildInvalidSuccessBodyThrow(local,
                        $"Invalid JSON for response property '{property.OriginalName}'", cause)])));
            }
        }
        statements.Add(BuildInvalidSuccessBodyThrow(local, "Successful response body is invalid JSON", cause));
        return new CatchClauseNode(new BlockNode(statements), BuildSimpleType("JsonException"), error);
    }
}
