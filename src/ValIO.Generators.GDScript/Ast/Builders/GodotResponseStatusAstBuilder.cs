using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.IR;
using static ValIO.Generators.GDScript.Ast.Nodes.Gd;

namespace ValIO.Generators.GDScript.Ast.Builders;

/// <summary>Exposes the matched OpenAPI response independently of the actual HTTP status code.</summary>
internal static class GodotResponseStatusAstBuilder
{
    /// <summary>Builds a named enum for exact status codes and the operation's declared fallback cases.</summary>
    /// <param name="responses">Only reachable declarations, including those without a body.</param>
    /// <returns>A public enum suitable for matching on the response's status_case.</returns>
    public static EnumDeclarationNode Declaration(IReadOnlyList<IrResponse> responses)
    {
        var constants = new List<DeclarationNode>
        {
            new EnumMemberDeclarationNode(new("UNDECLARED"), Num(0),
                new CommentNode("No matching declaration or no HTTP response."))
        };
        foreach (var response in responses)
        {
            var code = response.StatusCode;
            var value = int.TryParse(code, out var exact) ? exact : IsDefault(response) ? -6 : -Group(response);
            var description = $"HTTP {code} {response.Description}".TrimEnd();
            constants.Add(new EnumMemberDeclarationNode(new(Name(response)), Num(value), new CommentNode(description)));
        }
        return new EnumDeclarationNode(new("Status"), members: constants, documentation:
            new CommentNode("Matched OpenAPI case. Read status for the actual HTTP code."));
    }

    /// <summary>Finds an exact match before examining ranges or the default declaration.</summary>
    /// <param name="responses">The declarations used by the status enum.</param>
    /// <returns>A single resolver shared by the constructor and all payload readers.</returns>
    public static MethodDeclarationNode Selector(IReadOnlyList<IrResponse> responses)
    {
        var code = Id("code");
        var statements = new List<StatementNode>();
        foreach (var response in responses)
        {
            if (int.TryParse(response.StatusCode, out var exact))
                statements.Add(new IfStatementNode(new BinaryExpressionNode(code, BinaryOperator.Equal, Num(exact)),
                    new BlockNode([new ReturnStatementNode(Case(response))])));
        }

        foreach (var response in responses)
        {
            if (IsDefault(response) || int.TryParse(response.StatusCode, out _))
                continue;
            var first = Group(response) * 100;
            var upper = new IfStatementNode(new BinaryExpressionNode(code, BinaryOperator.LessThan, Num(first + 100)),
                new BlockNode([new ReturnStatementNode(Case(response))]));
            statements.Add(new IfStatementNode(new BinaryExpressionNode(code, BinaryOperator.GreaterThanOrEqual, Num(first)),
                new BlockNode([upper])));
        }

        if (responses.Any(IsDefault))
        {
            statements.Add(new IfStatementNode(new BinaryExpressionNode(code, BinaryOperator.LessThan, Num(100)),
                new BlockNode([new ReturnStatementNode(Case(null))])));
            statements.Add(new IfStatementNode(new BinaryExpressionNode(code, BinaryOperator.GreaterThan, Num(599)),
                new BlockNode([new ReturnStatementNode(Case(null))])));
        }
        statements.Add(new ReturnStatementNode(Case(responses.FirstOrDefault(IsDefault))));
        return new MethodDeclarationNode(new("_select_status"), TypeOf("Status"),
            [new(new("code"), TypeOf("int"))], new BlockNode(statements), isStatic: true);
    }

    /// <summary>References an enum member without embedding source text in an identifier.</summary>
    /// <param name="response">The matched declaration, or null when no declaration applies.</param>
    /// <returns>The qualified enum member.</returns>
    public static MemberAccessExpressionNode Case(IrResponse? response) =>
        Member(Id("Status"), response is null ? "UNDECLARED" : Name(response));

    /// <summary>Names an individual declaration in Godot constant style.</summary>
    /// <param name="response">A validated exact status, range or default.</param>
    /// <returns>The local name within the enum.</returns>
    private static string Name(IrResponse response) =>
        IsDefault(response) ? "DEFAULT" : "HTTP_" + response.StatusCode.ToUpperInvariant();

    /// <summary>Recognizes the catch-all OpenAPI status declaration.</summary>
    /// <param name="response">A reachable declaration.</param>
    /// <returns>True when no exact code or range is required.</returns>
    private static bool IsDefault(IrResponse response) =>
        response.StatusCode.Equals("default", StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads the hundreds digit of a validated wildcard declaration.</summary>
    /// <param name="response">A declaration of the form 1XX through 5XX.</param>
    /// <returns>The matching HTTP status class.</returns>
    private static int Group(IrResponse response) => response.StatusCode[0] - '0';
}
