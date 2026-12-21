using ValIO.Core.Ast.Visitors;
using ValIO.Generators.Dart.Ast.Nodes;

namespace ValIO.Generators.Dart.Ast.Visitors;

/// <summary>
/// Visitor for Dart-specific AST nodes.
/// </summary>
public interface IDartAstVisitor<TResult> : IAstVisitor<TResult>
{
    TResult VisitDartFile(DartFileNode node);
    TResult VisitDartImport(DartImportNode node);
    TResult VisitDartClass(DartClassDeclarationNode node);
    TResult VisitDartEnum(DartEnumDeclarationNode node);
    TResult VisitDartEnumMember(DartEnumMemberNode node);
    TResult VisitDartField(DartFieldNode node);
    TResult VisitDartMethod(DartMethodNode node);
    TResult VisitDartParameter(DartParameterNode node);

    /// <summary>Visits a DartMapLiteralNode expression.</summary>
    /// <param name="node">The expression to visit.</param>
    /// <returns>The visitor-specific result.</returns>
    TResult VisitDartMapLiteral(DartMapLiteralNode node) => DefaultVisit(node);

    /// <summary>Visits a DartNamedArgumentNode expression.</summary>
    /// <param name="node">The expression to visit.</param>
    /// <returns>The visitor-specific result.</returns>
    TResult VisitDartNamedArgument(DartNamedArgumentNode node) => DefaultVisit(node);

    /// <summary>Visits a Dart type used as an expression.</summary>
    /// <param name="node">The type reference.</param>
    /// <returns>The visitor-specific result.</returns>
    TResult VisitDartTypeExpression(DartTypeExpressionNode node) => DefaultVisit(node);
}
