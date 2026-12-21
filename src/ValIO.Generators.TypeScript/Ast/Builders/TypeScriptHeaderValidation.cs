using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Generators.TypeScript.Ast.Nodes;
using ValIO.Generators.TypeScript.Ast.Nodes.Expressions;
using ValIO.Generators.TypeScript.Validation;
using static ValIO.Generators.TypeScript.Validation.ValidationAst;

namespace ValIO.Generators.TypeScript.Ast.Builders;

/// <summary>Validates individual header fields without exposing their values or native validator errors.</summary>
internal static class TypeScriptHeaderValidation
{
    /// <summary>Emits one schema and one independent check per declared header, followed by a single failure boundary.</summary>
    /// <param name="operation">The operation declaring the original HTTP header names.</param>
    /// <param name="opName">The PascalCase operation name used by the client.</param>
    /// <param name="headerInterface">The flat or grouped parameter interface.</param>
    /// <param name="validation">The configured schema library.</param>
    /// <returns>Module-level schemas and the reusable preflight function.</returns>
    internal static IEnumerable<DeclarationNode> Build(IrOperation operation, string opName, string headerInterface,
        IClientValidationStrategy validation)
    {
        var issueType = new TypeLiteralNode([
            new TypeLiteralMember("path", new SimpleTypeNode(new("string"))),
            new TypeLiteralMember("code", new SimpleTypeNode(new("string")))
        ]);
        var checks = new List<StatementNode>
        {
            new VariableDeclarationStatementNode(new("issues"), new ArrayTypeNode(issueType), new ArrayLiteralExpressionNode([]))
        };
        var detailedChecks = new List<ExpressionNode>();
        foreach (var header in operation.HeaderParameters)
        {
            var schema = $"{opName}Header_{header.Name}Schema";
            yield return new VariableDeclarationNode(new(schema), VariableDeclarationKind.Const,
                initializer: validation.BuildParamsSchema([header], validation.UsesConstraintConstants ? $"{opName}HeaderParamsConstraints" : null));
            var value = TypeScriptRequestPath.BuildParameterAccess(Id("headers"), header.Name, mayBeUndefined: true);
            var input = new ObjectLiteralExpressionNode([new PropertyAssignmentNode(new(header.Name), value)]);
            if (validation.DetailedValidation)
            {
                detailedChecks.Add(new ObjectLiteralExpressionNode([
                    new(new("key"), Text(header.Name)),
                    new(new("name"), Text(header.OriginalName)),
                    new(new("required"), new LiteralExpressionNode(header.IsRequired, LiteralKind.Boolean)),
                    new(new("value"), value),
                    new(new("parse"), new ArrowFunctionExpressionNode([], validation.ValidateNamed(schema, input)))
                ]));
                continue;
            }
            var validate = new TryCatchStatementNode(
                new BlockNode([new ExpressionStatementNode(validation.ValidateNamed(schema, input))]),
                [new CatchClauseNode(new BlockNode([Issue(header, "INVALID_HEADER")]))]);
            if (header.IsRequired)
            {
                var missing = new BinaryExpressionNode(value, BinaryOperator.Equal, Id("undefined"));
                checks.Add(new IfStatementNode(missing, new BlockNode([Issue(header, "REQUIRED")])));
            }
            var supplied = new BinaryExpressionNode(value, BinaryOperator.NotEqual, Id("undefined"));
            checks.Add(new IfStatementNode(supplied, new BlockNode([validate])));
        }

        var error = new CallExpressionNode(Id("TypeError"), [Text($"Invalid request headers for {operation.OriginalMethodName}.")],
            isNewExpression: true);
        var details = new ObjectLiteralExpressionNode([new PropertyAssignmentNode(new("issues"), Id("issues"))]);
        var failed = new BinaryExpressionNode(Member(Id("issues"), "length"), BinaryOperator.GreaterThan,
            new LiteralExpressionNode(0, LiteralKind.Number));
        checks.Add(new IfStatementNode(failed, new BlockNode([
            new ThrowStatementNode(Call(Member(Id("Object"), "assign"), error, details))
        ])));
        if (validation.DetailedValidation)
            checks = [new ExpressionStatementNode(Call(Id("validateValioHeaders"), Text(operation.OriginalMethodName),
                new ArrayLiteralExpressionNode(detailedChecks)))];
        var inputType = new UnionTypeNode([new SimpleTypeNode(new(headerInterface)), new SimpleTypeNode(new("undefined"))]);
        yield return new FunctionDeclarationNode(new($"validate{opName}Headers"), new SimpleTypeNode(new("void")),
            [new ParameterDeclarationNode(new("headers"), inputType, isRequired: true)], new BlockNode(checks),
            documentation: new CommentNode("Throws a TypeError with one issue per invalid header, identified by wire name.", CommentKind.JSDoc),
            isExported: true);
    }

    /// <summary>Records only schema-owned identifiers, keeping request values out of the reported issue.</summary>
    /// <param name="header">The failing header declaration.</param>
    /// <param name="code">The reason the check failed.</param>
    /// <returns>An append statement for the operation's issue list.</returns>
    private static ExpressionStatementNode Issue(IrParameter header, string code) =>
        new ExpressionStatementNode(Call(Member(Id("issues"), "push"), new ObjectLiteralExpressionNode([
            new PropertyAssignmentNode(new("path"), Text(header.OriginalName)),
            new PropertyAssignmentNode(new("code"), Text(code))
        ])));

    /// <summary>Lets the TypeScript renderer escape schema text as a string literal.</summary>
    /// <param name="value">The original schema text or fixed diagnostic code.</param>
    /// <returns>The string literal.</returns>
    private static LiteralExpressionNode Text(string value) => new(value, LiteralKind.String);
}
