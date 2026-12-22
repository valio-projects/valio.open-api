using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;
using ValIO.Core.IR.Utilities;
using ValIO.Generators.GDScript.Ast.Nodes;
using static ValIO.Generators.GDScript.Ast.Nodes.Gd;

namespace ValIO.Generators.GDScript.Ast.Builders;

/// <summary>Shares a single parameter validator across operations that use the same schema.</summary>
/// <param name="naming">The identifier policy used by the generated client.</param>
/// <param name="document">The indexed scalar aliases and enums available to the schema reader.</param>
internal sealed class GodotParameterValidationAstBuilder(INamingConverter naming, IrDocumentContext document)
{
    /// <summary>Retains the first method emitted for each schema in client declaration order.</summary>
    private readonly List<(IrType Schema, MethodDeclarationNode Method)> _checks = [];

    /// <summary>Prevents method collisions between distinct constraints or similarly named enums.</summary>
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);

    /// <summary>Validates only supported scalar and array parameters, which need no model script imports.</summary>
    private readonly GDScriptJsonAstBuilder _json = new(document, static model =>
        throw new InvalidOperationException($"Object schema '{model.Name}' cannot be used as an HTTP parameter."));

    /// <summary>Emits one early return per supplied argument and leaves its original wire value untouched.</summary>
    /// <param name="arguments">Bound path, query and header arguments, possibly including a separate request body.</param>
    /// <param name="statements">The operation body before its transport call.</param>
    /// <exception cref="InvalidOperationException">An unsupported object parameter reached the scalar reader.</exception>
    public void Validate(IReadOnlyList<GodotArgument> arguments, List<StatementNode> statements)
    {
        foreach (var argument in arguments)
        {
            if (argument.Parameter is not { } parameter)
                continue;

            var schema = argument.Type.Constraints is null && parameter.Constraints is not null
                ? argument.Type.WithConstraints(parameter.Constraints) : argument.Type;
            if (Register(schema, argument.Field) is not { } method)
                continue;

            var value = Id(argument.Name);
            var valid = Invoke(Id("RequestValidator"), method, value, Id("validation"), Str(argument.Path));
            var reject = new IfStatementNode(new UnaryExpressionNode(UnaryOperator.LogicalNot, valid),
                new BlockNode([GodotRequestAstBuilder.Reject()]));
            statements.Add(argument.Required ? reject : new IfStatementNode(
                new BinaryExpressionNode(value, BinaryOperator.NotEqual, Null()), new BlockNode([reject])));
        }
    }

    /// <summary>Builds the validator resource after all supported operations have registered their schemas.</summary>
    /// <param name="transportPath">The transport resource that supplies the shared validation type.</param>
    /// <returns>The validator script, or null when no operation needs parameter checks.</returns>
    public GDScriptFileNode? BuildFile(string transportPath) => _checks.Count == 0 ? null : new GDScriptFileNode([
        Preload("Transport", transportPath),
        new GDScriptConstantNode(new("Validation"), Member(Id("Transport"), "Validation")),
        .. _checks.Select(check => check.Method)
    ], documentation: new CommentNode("Checks request parameters without replacing the values sent to the server."));

    /// <summary>Reuses the JSON reader on a local slot so conversions never replace a caller's argument.</summary>
    /// <param name="schema">The complete schema, including presence wrappers and parameter constraints.</param>
    /// <param name="field">A readable discriminator for different schemas with the same base type.</param>
    /// <returns>The shared method identifier, or null for a value that needs no checks.</returns>
    /// <exception cref="InvalidOperationException">A model script was requested for an unsupported object argument.</exception>
    private string? Register(IrType schema, string field)
    {
        foreach (var check in _checks)
            if (IrTypeComparer.AreSemanticallyEqual(schema, check.Schema, ignorePresence: false))
                return check.Method.Name.Name;

        var slot = Id("checked_value");
        var read = _json.DecodeInPlace(schema, slot, [new ReturnStatementNode(Bool(false))], Id("path"));
        if (read is null)
            return null;

        var kind = SchemaName(schema);
        var stem = "check_" + kind;
        var name = GDScriptNames.Unique(_names.Contains(stem) ? $"{stem}_for_{field}" : stem, _names);
        var method = new MethodDeclarationNode(new(name), TypeOf("bool"), [
            new(new("value"), TypeOf("Variant")),
            new(new("validation"), TypeOf("Validation")),
            new(new("path"), TypeOf("String"))
        ], new BlockNode([
            new VariableDeclarationStatementNode(slot.Identifier, TypeOf("Variant"), Id("value")),
            .. read.Statements,
            new ReturnStatementNode(Bool(true))
        ]), isStatic: true, documentation: new CommentNode(
            $"Checks the {kind.Replace('_', ' ')} schema and reports the first failure at the supplied request path."));
        _checks.Add((schema, method));
        return name;
    }

    /// <summary>Names a validator by its wire type, preserving meaningful wrappers and declared formats.</summary>
    /// <param name="schema">The parameter or array element schema.</param>
    /// <returns>An identifier fragment suitable for a static check method.</returns>
    private string SchemaName(IrType schema) => schema switch
    {
        IrOptionalType optional => "optional_" + SchemaName(optional.InnerType),
        IrNullableType nullable => "nullable_" + SchemaName(nullable.InnerType),
        IrArrayType array => "array_of_" + SchemaName(array.ElementType),
        IrModelReference reference => naming.SanitizeIdentifier(naming.ToSnakeCase(reference.ModelName)),
        IrPrimitiveType { Format: { Length: > 0 } format } => naming.SanitizeIdentifier(naming.ToSnakeCase(format)),
        IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Integer } => "int",
        IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Long } => "int64",
        IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Number } => "float",
        IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Boolean } => "bool",
        IrPrimitiveType primitive => naming.ToSnakeCase(primitive.PrimitiveKind.ToString()),
        _ => "value"
    };
}
