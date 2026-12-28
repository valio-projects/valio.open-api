using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Generators.Cpp.Ast.Nodes;

namespace ValIO.Generators.Cpp.Ast.Builders;

/// <summary>Exposes Unreal guard results to the debugger immediately before each branch.</summary>
internal static class UEConditionLocals
{
    /// <summary>Stores each recognized predicate once, preserving negation and short-circuit evaluation.</summary>
    /// <param name="body">The complete generated function body.</param>
    /// <returns>The body with named predicates in their original control-flow scopes.</returns>
    internal static BlockNode Rewrite(BlockNode body)
    {
        var reserved = new HashSet<string>(StringComparer.Ordinal);
        ReserveLocals(body, reserved);
        return Rewrite(body, reserved, new HashSet<string>(StringComparer.Ordinal));
    }

    /// <summary>Reserves existing declarations before introducing any outer local that a nested block could shadow.</summary>
    /// <param name="body">The function or nested block containing the original declarations.</param>
    /// <param name="reserved">The names owned by the original AST throughout the function.</param>
    private static void ReserveLocals(BlockNode body, HashSet<string> reserved)
    {
        foreach (var statement in body.Statements)
        {
            switch (statement)
            {
                case VariableDeclarationStatementNode local:
                    reserved.Add(local.Name.Name);
                    break;
                case ForEachStatementNode loop:
                    reserved.Add(loop.Variable.Name);
                    ReserveLocals(loop.Body, reserved);
                    break;
                case IfStatementNode branch:
                    ReserveLocals(branch.ThenBlock, reserved);
                    if (branch.ElseBlock is not null)
                        ReserveLocals(branch.ElseBlock, reserved);
                    break;
            }
        }
    }

    /// <summary>Rewrites nested branches and loops without shadowing locals visible from outer scopes.</summary>
    /// <param name="body">The current lexical block.</param>
    /// <param name="reserved">Original declarations shared by all blocks in the function.</param>
    /// <param name="outer">Generated names already in scope. Sibling branches may reuse them independently.</param>
    /// <returns>The block with declarations inserted next to their guards.</returns>
    private static BlockNode Rewrite(BlockNode body, HashSet<string> reserved, HashSet<string> outer)
    {
        if (!body.Statements.Any(statement => statement is IfStatementNode or ForEachStatementNode))
            return body;

        var names = new HashSet<string>(outer, StringComparer.Ordinal);
        var statements = new List<StatementNode>();
        (CallExpressionNode Source, IdentifierExpressionNode Local)? previousSize = null;
        foreach (var statement in body.Statements)
        {
            var adjacent = previousSize;
            previousSize = null;
            if (statement is ForEachStatementNode loop)
            {
                statements.Add(new ForEachStatementNode(loop.Variable, loop.Collection, Rewrite(loop.Body, reserved, names),
                    loop.Documentation, loop.Metadata));
                continue;
            }
            if (statement is not IfStatementNode branch)
            {
                statements.Add(statement);
                continue;
            }

            var condition = branch.Condition;
            var operand = condition is UnaryExpressionNode { Operator: UnaryOperator.LogicalNot } negated
                ? negated.Operand : condition;
            // Only reuse a measurement across adjacent early returns on the exact same AST operand.
            // Never evaluate the right-hand side of a short-circuited condition early.
            if (condition is BinaryExpressionNode
                {
                    Left: CallExpressionNode { Target: MemberAccessExpressionNode member } call,
                    Operator: BinaryOperator.LessThan or BinaryOperator.GreaterThan or BinaryOperator.NotEqual
                } comparison && member.Member.Name is "CountCodePoints" or "Num")
            {
                IdentifierExpressionNode size;
                if (adjacent is { } cached && ReferenceEquals(cached.Source, call))
                    size = cached.Local;
                else
                {
                    var text = member.Member.Name == "CountCodePoints";
                    var subject = Subject(text ? call.Arguments[0] : member.Object);
                    size = Declare(subject + (text ? "CodePoints" : "Count"), "int32", call);
                }
                if (branch.ElseBlock is null && branch.ThenBlock.Statements.LastOrDefault() is ReturnStatementNode)
                    previousSize = (call, size);
                condition = new BinaryExpressionNode(size, comparison.Operator, comparison.Right, comparison.Type, metadata: comparison.Metadata);
            }
            else if (PredicateName(operand) is { } stem)
            {
                var local = Declare(stem, "bool", operand);
                condition = condition is UnaryExpressionNode unary
                    ? new UnaryExpressionNode(unary.Operator, local, unary.Type, unary.Metadata) : local;
            }
            statements.Add(new IfStatementNode(condition, Rewrite(branch.ThenBlock, reserved, names),
                branch.ElseBlock is null ? null : Rewrite(branch.ElseBlock, reserved, names), branch.Documentation, branch.Metadata));
        }
        return new BlockNode(statements, body.Metadata);

        IdentifierExpressionNode Declare(string nameStem, string type, ExpressionNode expression)
        {
            var name = nameStem;
            for (var suffix = 2; reserved.Contains(name) || !names.Add(name); suffix++)
                name = nameStem + suffix;
            var local = new IdentifierExpressionNode(new(name));
            statements.Add(new VariableDeclarationStatementNode(local.Identifier,
                new CppQualifiedTypeNode(new SimpleTypeNode(new(type), isPrimitive: true), isConst: true), expression));
            return local;
        }
    }

    /// <summary>Names known boolean predicates while keeping the ICU availability check short-circuited.</summary>
    /// <param name="operand">The entire condition or its single negated operand.</param>
    /// <returns>An Unreal boolean identifier, or null for unsupported expressions and pointer guards.</returns>
    private static string? PredicateName(ExpressionNode operand)
    {
        if (operand is BinaryExpressionNode { Operator: BinaryOperator.LogicalOr } guard &&
            guard.Left is UnaryExpressionNode { Operator: UnaryOperator.LogicalNot,
                Operand: IdentifierExpressionNode { Identifier.Name: "UE_ENABLE_ICU" } } &&
            guard.Right is UnaryExpressionNode { Operator: UnaryOperator.LogicalNot,
                Operand: CallExpressionNode { Arguments.Count: 0 } availability } &&
            availability.Target is MemberAccessExpressionNode { UseScopeOperator: true, Member.Name: "IsAvailable",
                Object: IdentifierExpressionNode { Identifier.Name: "FInternationalization" } })
            return "bPatternSupportUnavailable";
        if (operand is not CallExpressionNode call || call.Type is not (null or SimpleTypeNode { Name.Name: "bool" }))
            return null;
        if (call.Target is IdentifierExpressionNode)
            return call.Type is null ? null : $"b{Subject(call.Arguments.Count == 0 ? null : call.Arguments[0])}MatchesSchema";
        if (call.Target is not MemberAccessExpressionNode member)
            return null;

        var argument = call.Arguments.Count == 0 ? null : call.Arguments[0];
        var subject = Subject(member.UseScopeOperator ? argument : member.Object);
        var method = member.Member.Name;
        return method switch
        {
            "IsValid" when member is { UseScopeOperator: true, Object: IdentifierExpressionNode { Identifier.Name: "FValIOTemporal" } }
                => $"bIs{subject}FormatValid",
            "IsValid" or "IsNull" or "IsEmpty" or "IsSet" or "IsSuccess" or "IsFinite" or "IsBase64" or "IsMultipleOf"
                => $"bIs{subject}{method[2..]}",
            "JsonObjectToStruct" or "JsonValueToProperty" => $"b{subject}Converted",
            "TryGetInt32" or "TryGetInt64" or "TryGetUInt64" or "TryGetDouble" => $"b{subject}ReadAs{method[6..]}",
            "TryParse" or "ParseExact" => $"b{subject}Parsed",
            "Split" => $"b{subject}Split",
            "HasAnyStatus" => $"b{subject}StatusMatches",
            "MatchesContentType" => $"b{subject}MediaTypeMatches",
            "Equals" => $"b{subject}Matches",
            "HasField" => $"b{subject}HasField",
            "HasUniqueItems" => $"b{subject}HasUniqueItems",
            "FindNext" => $"b{subject}MatchesPattern",
            "Contains" when argument is CallExpressionNode { Arguments: [LiteralExpressionNode { Value: "\r" }] }
                => $"b{subject}ContainsCarriageReturn",
            "Contains" when argument is CallExpressionNode { Arguments: [LiteralExpressionNode { Value: "\n" }] }
                => $"b{subject}ContainsLineFeed",
            "Contains" => $"b{subject}ContainsValue",
            _ => null
        };
    }

    /// <summary>Recovers the checked value's identifier through accessors and nested member paths.</summary>
    /// <param name="value">The receiver or first static argument.</param>
    /// <returns>The identifier components suitable for a local name.</returns>
    private static string Subject(ExpressionNode? value) => value switch
    {
        IdentifierExpressionNode id => id.Identifier.Name,
        MemberAccessExpressionNode member => Subject(member.Object) + member.Member.Name,
        IndexAccessExpressionNode index => Subject(index.Object),
        CallExpressionNode { Target: MemberAccessExpressionNode member } => Subject(member.Object),
        CallExpressionNode call => Subject(call.Arguments.Count == 0 ? null : call.Arguments[^1]),
        _ => "Value"
    };
}
