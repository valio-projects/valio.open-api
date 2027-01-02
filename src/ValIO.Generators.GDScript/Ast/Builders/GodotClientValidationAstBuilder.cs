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

    /// <summary>Reserves the public entry notification across positional and typed calls.</summary>
    internal const string StartedSignalName = "operation_started";

    /// <summary>Reserves the optional signal for per-call execution stages.</summary>
    internal const string PhaseSignalName = "operation_phase";

    /// <summary>Reserves the completion hook for observations after status-specific validation.</summary>
    internal const string CompletedSignalName = "operation_completed";

    /// <summary>Reserves the name of the optional per-operation diagnostic signal.</summary>
    internal const string DiagnosedSignalName = "operation_diagnosed";

    /// <summary>Reserves the opt-in transport signal for clients that publish exchange metadata.</summary>
    internal const string TransportSignalName = "transport_diagnostic";

    /// <summary>Declares the optional signal for immutable transport events.</summary>
    /// <returns>A signal carrying scalar metadata for a single call or attempt.</returns>
    public static GDScriptSignalNode TransportDiagnostic() => new(new(TransportSignalName), [
        new(new("diagnostic"), TypeOf("Dictionary"))
    ], new CommentNode("Emits read-only call diagnostics without request values or response bodies."));

    /// <summary>Announces the static operation identifier before any preflight checks.</summary>
    /// <returns>The typed entry signal paired with the completion signal.</returns>
    public static GDScriptSignalNode Started() => new(new(StartedSignalName), [
        new(new("operation"), TypeOf("String"))
    ], new CommentNode("Emitted once before validation, including calls that never reach the transport."));

    /// <summary>Exposes detached stage events from the client and the selected transport.</summary>
    /// <returns>The typed signal receiving only bounded categories and elapsed time.</returns>
    public static GDScriptSignalNode Phase() => new(new(PhaseSignalName), [
        new(new("event"), TypeOf("Transport.OperationEvent"))
    ], new CommentNode("Emitted at operation boundaries, without request or response content."));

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

    /// <summary>Creates one local observation context for each public entry point.</summary>
    /// <param name="operation">The normalized operation before generator-specific naming.</param>
    /// <param name="transportDiagnostics">Whether to attach the static contract metadata before checking arguments.</param>
    /// <returns>A local declaration shared by the method's early returns.</returns>
    public static VariableDeclarationStatementNode Operation(IrOperation operation, bool transportDiagnostics)
    {
        var start = Call("_start", Str(operation.OriginalMethodName));
        if (transportDiagnostics)
        {
            var path = operation.Path.Split('?', '#')[0];
            start = Invoke(start, "observe_transport", Str(operation.HttpMethod.ToUpperInvariant()), Str(path), Id(TransportSignalName));
        }
        return new(new("_operation"), TypeOf("Transport.OperationCall"), start);
    }

    /// <summary>Pairs both public entry points with one start before validation.</summary>
    /// <returns>A method initializing the operation-local clock and phase signal.</returns>
    public static MethodDeclarationNode Starter() =>
        new(new("_start"), TypeOf("Transport.OperationCall"), [
            new(new("operation"), TypeOf("String"))
        ], new BlockNode([
            new VariableDeclarationStatementNode(new("_operation"), TypeOf("Transport.OperationCall"),
                Invoke(Member(Id("Transport"), "OperationCall"), "new", Id("operation"), Id(PhaseSignalName))),
            Expr(Invoke(Id(StartedSignalName), "emit", Member(Id("_operation"), "operation"))),
            Enter("VALIDATION"),
            new ReturnStatementNode(Id("_operation"))
        ]), documentation: new CommentNode("Starts one call before either request entry point can reject it."));

    /// <summary>Marks a fixed boundary on the current invocation without embedding wire values.</summary>
    /// <param name="phase">The member of the runtime operation phase enumeration.</param>
    /// <param name="response">Whether the transport has supplied a response to classify.</param>
    /// <returns>A call to the runtime's typed phase emitter.</returns>
    public static ExpressionStatementNode Enter(string phase, bool response = false)
    {
        var stage = Member(Member(Id("Transport"), "OperationPhase"), phase);
        return Expr(response ? Invoke(Id("_operation"), "enter", stage, Id("response"))
            : Invoke(Id("_operation"), "enter", stage));
    }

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
            new(new("_operation"), TypeOf("Transport.OperationCall")),
            new(new("response"), TypeOf("Transport.Response"))
        ], new BlockNode([
            new VariableDeclarationStatementNode(new("operation"), TypeOf("String"), Member(Id("_operation"), "operation")),
            Expr(Invoke(Id("_operation"), "finish", response)),
            Expr(Invoke(Id(CompletedSignalName), "emit", Id("operation"), Invoke(response, "metric_status"),
                Invoke(response, "metric_error"), Call("maxi", Num(0), Member(response, "duration_ms")),
                Call("mini", Member(Id("Validation"), "MAX_ISSUES"), Invoke(Member(Member(response, "validation"), "issues"), "size")))),
            new IfStatementNode(Invoke(Id(DiagnosedSignalName), "has_connections"), new BlockNode([
                Expr(Invoke(Id(DiagnosedSignalName), "emit",
                    Invoke(Member(Id("Transport"), "OperationDiagnostic"), "new", Id("operation"), response)))
            ])),
            new IfStatementNode(Member(response, "ok"), new BlockNode([finish])),
            new IfStatementNode(new UnaryExpressionNode(UnaryOperator.LogicalNot, Invoke(codes, "has", error)),
                new BlockNode([finish])),
            new VariableDeclarationStatementNode(snapshot.Identifier, TypeOf("Validation"), Invoke(Id("Validation"), "new")),
            Expr(Invoke(snapshot, "merge", Member(response, "validation"))),
            Expr(Invoke(Id(SignalName), "emit", Id("operation"), error, Invoke(response, "metric_status"), Member(snapshot, "issues"))),
            finish
        ]), documentation: new CommentNode("Notifies observers without sharing mutable state with the caller."));
    }

    /// <summary>Centralizes the response returned by failed request validation.</summary>
    /// <returns>The private helper used by both request entry points.</returns>
    public static MethodDeclarationNode InvalidRequest() =>
        new(new("_invalid_request"), TypeOf("Transport.Response"), [
            new(new("_operation"), TypeOf("Transport.OperationCall")),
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
