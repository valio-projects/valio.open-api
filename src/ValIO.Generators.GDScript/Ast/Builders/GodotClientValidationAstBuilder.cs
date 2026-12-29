using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.Ast.Nodes.Types;
using ValIO.Core.IR;
using ValIO.Generators.GDScript.Ast.Nodes;
using static ValIO.Generators.GDScript.Ast.Nodes.Gd;

namespace ValIO.Generators.GDScript.Ast.Builders;

/// <summary>Builds client validation results and a single observation point for rejected calls.</summary>
internal static class GodotClientValidationAstBuilder
{
    /// <summary>Reserves the public signal name when allocating method and argument identifiers.</summary>
    internal const string SignalName = "validation_failed";

    /// <summary>Reserves the completion hook for observations after status-specific validation.</summary>
    internal const string CompletedSignalName = "operation_completed";

    /// <summary>Reserves the name of the optional per-operation diagnostic signal.</summary>
    internal const string DiagnosedSignalName = "operation_diagnosed";

    /// <summary>Describes the detached snapshot emitted after local validation or response decoding.</summary>
    /// <returns>The typed signal shared by both client entry points.</returns>
    public static GDScriptSignalNode Diagnosed() => new(new(DiagnosedSignalName), [
        new(new("diagnostic"), TypeOf("Transport.OperationDiagnostic"))
    ], new CommentNode("Emitted once per call with a diagnostic snapshot, without request or response payloads."));

    /// <summary>Exposes a bounded diagnostic surface with no user inputs, tokens or response payloads.</summary>
    /// <returns>The client completion signal shared by all transports and entry points.</returns>
    public static GDScriptSignalNode Completed() => new(new(CompletedSignalName), [
        new(new("operation"), TypeOf("String")),
        new(new("status"), TypeOf("int")),
        new(new("error"), TypeOf("String")),
        new(new("duration_ms"), TypeOf("int")),
        new(new("issue_count"), TypeOf("int"))
    ], new CommentNode("Emitted once after decoding, including local rejections. Duration measures the transport in milliseconds."));

    /// <summary>Declares a typed editor-visible event without exposing a request or transport response.</summary>
    /// <returns>The signal shared by the positional and contract entry points.</returns>
    public static GDScriptSignalNode Signal() => new(new(SignalName), [
        new(new("operation"), TypeOf("String")),
        new(new("error"), TypeOf("String")),
        new(new("status"), TypeOf("int")),
        new(new("issues"), new ArrayTypeNode(TypeOf("Validation.Issue")))
    ], new CommentNode(
        "Emitted once for INVALID_REQUEST or INVALID_RESPONSE with the operation identifier, HTTP status "
        + "(zero before dispatch) and a detached copy of the issues."));

    /// <summary>Captures the operation identifier locally so concurrent requests cannot overwrite one another.</summary>
    /// <param name="operation">The normalized operation before generator-specific naming.</param>
    /// <returns>A local declaration shared by the method's early returns.</returns>
    public static VariableDeclarationStatementNode Operation(IrOperation operation) =>
        new(new("_operation"), TypeOf("String"), Str(operation.OriginalMethodName));

    /// <summary>Routes a final result through the signal emitter without changing the response object.</summary>
    /// <param name="response">The completed local or transport response.</param>
    /// <returns>The return statement for the current method.</returns>
    public static ReturnStatementNode Report(ExpressionNode response) =>
        new(Call("_complete", Id("_operation"), response));

    /// <summary>Copies only structural issues and restricts the signal to the two client validation error codes.</summary>
    /// <returns>The sole signal emitter, shared by local guards and transport failures.</returns>
    public static MethodDeclarationNode Reporter()
    {
        var response = Id("response");
        var error = Member(response, "error");
        var codes = new GDScriptArrayExpressionNode([Str("INVALID_REQUEST"), Str("INVALID_RESPONSE")]);
        var finish = new ReturnStatementNode(response);
        var snapshot = Id("snapshot");
        return new MethodDeclarationNode(new("_complete"), TypeOf("Transport.Response"), [
            new(new("operation"), TypeOf("String")),
            new(new("response"), TypeOf("Transport.Response"))
        ], new BlockNode([
            Expr(Invoke(Id(CompletedSignalName), "emit", Id("operation"), Member(response, "status"),
                Invoke(response, "metric_error"), Member(response, "duration_ms"),
                Invoke(Member(Member(response, "validation"), "issues"), "size"))),
            new IfStatementNode(Invoke(Id(DiagnosedSignalName), "has_connections"), new BlockNode([
                Expr(Invoke(Id(DiagnosedSignalName), "emit",
                    Invoke(Member(Id("Transport"), "OperationDiagnostic"), "new", Id("operation"), response)))
            ])),
            new IfStatementNode(Member(response, "ok"), new BlockNode([finish])),
            new IfStatementNode(new UnaryExpressionNode(UnaryOperator.LogicalNot, Invoke(codes, "has", error)),
                new BlockNode([finish])),
            new VariableDeclarationStatementNode(snapshot.Identifier, TypeOf("Validation"), Invoke(Id("Validation"), "new")),
            Expr(Invoke(snapshot, "merge", Member(response, "validation"))),
            Expr(Invoke(Id(SignalName), "emit", Id("operation"), error, Member(response, "status"), Member(snapshot, "issues"))),
            finish
        ]), documentation: new CommentNode("Notifies observers without sharing mutable state with the caller."));
    }

    /// <summary>Centralizes the response returned by failed request validation.</summary>
    /// <returns>The private helper used by both request entry points.</returns>
    public static MethodDeclarationNode InvalidRequest() =>
        new(new("_invalid_request"), TypeOf("Transport.Response"), [
            new(new("_operation"), TypeOf("String")),
            new(new("validation"), TypeOf("Validation"))
        ], new BlockNode([
            new VariableDeclarationStatementNode(new("response"), TypeOf("Transport.Response"),
                Invoke(Member(Id("Transport"), "Response"), "new")),
            Assign(Member(Id("response"), "error"), Str("INVALID_REQUEST")),
            Assign(Member(Id("response"), "validation"), Id("validation")),
            Report(Id("response"))
        ]), documentation: new CommentNode("Rejects an invalid request before sending any bytes."));

    /// <summary>Marks a rejected payload without replacing the original data or HTTP status.</summary>
    /// <returns>The static rejection helper in the standalone response decoder.</returns>
    public static MethodDeclarationNode InvalidResponse() =>
        new(new("_invalid_response"), TypeOf("Transport.Response"), [
            new(new("response"), TypeOf("Transport.Response"))
        ], new BlockNode([
            Assign(Member(Id("response"), "ok"), Bool(false)),
            Assign(Member(Id("response"), "error"), Str("INVALID_RESPONSE")),
            new ReturnStatementNode(Id("response"))
        ]), isStatic: true, documentation: new CommentNode("Preserves the original payload and its diagnostics."));
}
