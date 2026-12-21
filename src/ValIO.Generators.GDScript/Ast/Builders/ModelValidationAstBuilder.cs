using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Generators.GDScript.Ast.Nodes;
using static ValIO.Generators.GDScript.Ast.Nodes.Gd;

namespace ValIO.Generators.GDScript.Ast.Builders;

/// <summary>Applies the same diagnostic contract to objects, scalars and composed models.</summary>
internal static class ModelValidationAstBuilder
{
    /// <summary>Places checked, depth-limited gateways in front of the wire conversion methods.</summary>
    /// <param name="file">The complete model AST before rendering.</param>
    /// <param name="validationPath">The shared runtime resource used by the HTTP client.</param>
    /// <returns>A script exposing parse and serialize alongside compatible conversion methods.</returns>
    public static GDScriptFileNode Wrap(GDScriptFileNode file, string validationPath)
    {
        var declarations = new List<DeclarationNode> { Preload("Validation", validationPath) };
        foreach (var member in file.Members)
        {
            if (member is not MethodDeclarationNode method || method.Name.Name is not ("to_dict" or "from_dict"))
            {
                declarations.Add(member);
                continue;
            }

            var reading = method.Name.Name == "from_dict";
            var inner = reading ? "_decode_value" : "_encode_value";
            declarations.Add(new MethodDeclarationNode(new(inner), method.ReturnType,
                [.. method.Parameters, new(new("validation"), TypeOf("Validation")), new(new("path"), TypeOf("String"))],
                method.Body, isStatic: reading));
            declarations.Add(Gateway(method, inner, reading));
        }
        declarations.Add(Parse());
        declarations.Add(Serialize());
        return new GDScriptFileNode(declarations, file.ClassName, file.BaseType, file.Documentation, isTool: true);
    }

    /// <summary>Creates a per-call context and balances depth even if a field decoder returns early.</summary>
    /// <param name="method">The pre-existing wire conversion method.</param>
    /// <param name="inner">The method performing the actual conversion.</param>
    /// <param name="reading">Whether the input comes from untrusted JSON.</param>
    /// <returns>The public method with optional diagnostics and a root path.</returns>
    private static MethodDeclarationNode Gateway(MethodDeclarationNode method, string inner, bool reading)
    {
        var parameters = new List<ParameterDeclarationNode>();
        var arguments = new List<ExpressionNode>();
        var context = Id("validation");
        var path = Id("path");
        var output = Id("_converted_value");
        var statements = new List<StatementNode>
        {
            new IfStatementNode(new BinaryExpressionNode(context, BinaryOperator.Equal, Null()),
                new BlockNode([Assign(context, Invoke(Id("Validation"), "new"))])),
            new VariableDeclarationStatementNode(output.Identifier, method.ReturnType!)
        };
        if (reading)
        {
            parameters.Add(new(new("data"), TypeOf("Variant")));
            arguments.Add(Id("data"));
            if (method.Parameters[0].Type is SimpleTypeNode { Name.Name: "Dictionary" })
                statements.Add(new IfStatementNode(Not(Is(Id("data"), "Dictionary")), new BlockNode([
                    Expr(Invoke(context, "add", path, Str("TYPE_MISMATCH"), Str("Dictionary"))),
                    new ReturnStatementNode(Null())
                ])));
        }
        parameters.Add(new(new("validation"), TypeOf("Validation"), defaultValue: Null()));
        parameters.Add(PathParameter());
        statements.Add(new IfStatementNode(Not(Invoke(context, "enter", path)),
            new BlockNode([new ReturnStatementNode(output)])));
        statements.Add(Assign(output, Call(inner, [.. arguments, context, path])));
        statements.Add(Expr(Invoke(context, "leave")));
        statements.Add(new ReturnStatementNode(output));
        return new MethodDeclarationNode(method.Name, method.ReturnType, parameters, new BlockNode(statements),
            isStatic: reading, documentation: method.Documentation);
    }

    /// <summary>Builds a parse result that never publishes a partially initialized object.</summary>
    /// <returns>A static model factory accepting any JSON root shape.</returns>
    private static MethodDeclarationNode Parse()
    {
        var context = Id("validation");
        return new MethodDeclarationNode(new("parse"), TypeOf("Validation"),
            [new(new("data"), TypeOf("Variant")), PathParameter()], new BlockNode([
                CreateContext(),
                Assign(Member(context, "value"), Call("from_dict", Id("data"), context, Id("path"))),
                new ReturnStatementNode(context)
            ]), isStatic: true, documentation: new CommentNode(
                "Validates data at path. On success value contains the model. Otherwise inspect issues for field paths and codes."));
    }

    /// <summary>Validates an encoded payload with the same constraints as inbound JSON before exposing it.</summary>
    /// <returns>An instance method that distinguishes valid null payloads from failed serialization.</returns>
    private static MethodDeclarationNode Serialize()
    {
        var context = Id("validation");
        var path = Id("path");
        var payload = Id("_payload");
        return new MethodDeclarationNode(new("serialize"), TypeOf("Validation"), [PathParameter()], new BlockNode([
            CreateContext(),
            new VariableDeclarationStatementNode(payload.Identifier, TypeOf("Variant"), Call("to_dict", context, path)),
            new IfStatementNode(Not(Member(context, "ok")), new BlockNode([new ReturnStatementNode(context)])),
            new IfStatementNode(new BinaryExpressionNode(Call("from_dict", payload, context, path),
                BinaryOperator.Equal, Null()), new BlockNode([new ReturnStatementNode(context)])),
            Assign(Member(context, "payload"), payload),
            Assign(Member(context, "has_payload"), Bool(true)),
            new ReturnStatementNode(context)
        ]), documentation: new CommentNode(
            "Returns validated wire data in payload, including JSON null. On failure has_payload is false and issues describe each error."));
    }

    /// <summary>Creates the independent context used by a public diagnostic entry point.</summary>
    /// <returns>A local declaration with an isolated issue list.</returns>
    private static VariableDeclarationStatementNode CreateContext() =>
        new(new("validation"), TypeOf("Validation"), Invoke(Id("Validation"), "new"));

    /// <summary>Defines the initial path for a standalone conversion.</summary>
    /// <returns>An optional root parameter overridden for nested models and HTTP payloads.</returns>
    private static ParameterDeclarationNode PathParameter() => new(new("path"), TypeOf("String"), defaultValue: Str("$"));

    /// <summary>Builds a guard that returns on a failed prerequisite.</summary>
    /// <param name="expression">The prerequisite to test.</param>
    /// <returns>Its logical negation.</returns>
    private static UnaryExpressionNode Not(ExpressionNode expression) => new(UnaryOperator.LogicalNot, expression);
}
