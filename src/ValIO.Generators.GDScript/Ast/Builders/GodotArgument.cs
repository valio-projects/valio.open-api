using ValIO.Core.Ast.Nodes;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Core.IR.Types;

namespace ValIO.Generators.GDScript.Ast.Builders;

/// <summary>Binds a single positional argument to its corresponding field on a request object.</summary>
/// <param name="Name">The unique flat method argument.</param>
/// <param name="Group">The containing request property, or an empty string for the body.</param>
/// <param name="Field">The field name local to the group.</param>
/// <param name="Type">The underlying OpenAPI schema.</param>
/// <param name="Required">Whether the caller must supply the argument.</param>
/// <param name="Parameter">The original HTTP parameter, or null for the request body.</param>
/// <param name="DefaultValue">The schema default shared by the signature and its request field.</param>
internal sealed record GodotArgument(
    string Name, string Group, string Field, IrType Type, bool Required, IrParameter? Parameter,
    ExpressionNode? DefaultValue = null)
{
    /// <summary>Gets the request location as exposed by the generated contract.</summary>
    /// <value>The static field path shared by positional and object diagnostics.</value>
    public string Path => Parameter is null ? "request.body" : $"request.{Group}.{Field}";

    /// <summary>Allocates names independently for each request group and for the flat method signature.</summary>
    /// <param name="operation">The source operation.</param>
    /// <param name="naming">The identifier conversion policy.</param>
    /// <param name="document">The declarations used to interpret defaults for enum and scalar aliases.</param>
    /// <param name="transportDiagnostics">Whether the optional transport signal name is in scope.</param>
    /// <returns>The stable method order with all required arguments before defaults.</returns>
    public static IReadOnlyList<GodotArgument> Bind(IrOperation operation, INamingConverter naming, IrDocumentContext document,
        bool transportDiagnostics)
    {
        var names = new HashSet<string>(StringComparer.Ordinal)
        {
            "response", "payload", "validation", "form", "_operation", GodotClientValidationAstBuilder.SignalName,
            GodotClientValidationAstBuilder.StartedSignalName, GodotClientValidationAstBuilder.PhaseSignalName,
            GodotClientValidationAstBuilder.CompletedSignalName, GodotClientValidationAstBuilder.DiagnosedSignalName
        };
        if (transportDiagnostics)
            names.Add(GodotClientValidationAstBuilder.TransportSignalName);
        if (operation.RequestBody is not null)
            names.Add("body");
        var result = new List<GodotArgument>();
        foreach (var (group, parameters) in new[]
        {
            ("path", operation.PathParameters), ("query", operation.QueryParameters), ("headers", operation.HeaderParameters)
        })
        {
            var fields = new HashSet<string>(StringComparer.Ordinal) { "has_value" };
            foreach (var parameter in parameters)
            {
                var name = GDScriptNames.Unique(GDScriptNames.Identifier(naming, parameter.Name), names);
                var field = GDScriptNames.Unique(GDScriptNames.Identifier(naming, parameter.OriginalName), fields);
                var initial = GDScriptDefaultValue.Build(parameter.Type, parameter.DefaultValue, document);
                result.Add(new GodotArgument(name, group, field, parameter.Type, group == "path" || parameter.IsRequired, parameter, initial));
            }
            if (group == "path" && operation.RequestBody is { } body)
                result.Add(new GodotArgument("body", "", "body", body.Type, body.IsRequired, null));
        }
        return result.OrderByDescending(argument => argument.Required).ToArray();
    }
}
