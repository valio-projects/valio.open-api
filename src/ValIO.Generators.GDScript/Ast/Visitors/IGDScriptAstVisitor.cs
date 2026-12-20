using ValIO.Core.Ast.Visitors;
using ValIO.Generators.GDScript.Ast.Nodes;

namespace ValIO.Generators.GDScript.Ast.Visitors;

/// <summary>Extends shared AST traversal with the syntax owned by the GDScript generator.</summary>
/// <typeparam name="TResult">The value produced for each visited node.</typeparam>
public interface IGDScriptAstVisitor<TResult> : IAstVisitor<TResult>
{
    /// <summary>Visits the script header and the declarations belonging to its class.</summary>
    /// <param name="node">The complete script.</param>
    /// <returns>The result for the file.</returns>
    TResult VisitFile(GDScriptFileNode node);

    /// <summary>Visits a constant binding, including preloaded resources.</summary>
    /// <param name="node">The constant declaration.</param>
    /// <returns>The result for the binding.</returns>
    TResult VisitConstant(GDScriptConstantNode node);

    /// <summary>Visits a signal and its parameter declarations.</summary>
    /// <param name="node">The signal declaration.</param>
    /// <returns>The result for this signal.</returns>
    TResult VisitSignal(GDScriptSignalNode node);

    /// <summary>Visits a property with a custom setter.</summary>
    /// <param name="node">The property and its assignment logic.</param>
    /// <returns>The result for the property.</returns>
    TResult VisitProperty(GDScriptPropertyNode node);

    /// <summary>Visits a sequence sharing its containing statement's indentation.</summary>
    /// <param name="node">The statements inserted in the current scope.</param>
    /// <returns>The result for the sequence.</returns>
    TResult VisitStatementBlock(GDScriptStatementBlockNode node);

    /// <summary>Visits an ordered array literal.</summary>
    /// <param name="node">The array expression.</param>
    /// <returns>The result for the array.</returns>
    TResult VisitArrayExpression(GDScriptArrayExpressionNode node);

    /// <summary>Visits a dictionary literal with expression keys and values.</summary>
    /// <param name="node">The dictionary expression.</param>
    /// <returns>The result for the dictionary.</returns>
    TResult VisitDictionaryExpression(GDScriptDictionaryExpressionNode node);
}
