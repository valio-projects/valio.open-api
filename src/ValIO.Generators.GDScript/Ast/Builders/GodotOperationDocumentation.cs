using ValIO.Core.Ast.Nodes;
using ValIO.Core.IR;

namespace ValIO.Generators.GDScript.Ast.Builders;

/// <summary>Projects source documentation into Godot editor help shared across the client and operation scripts.</summary>
internal static class GodotOperationDocumentation
{
    /// <summary>Retains the API title and description in the generated client resource.</summary>
    /// <param name="metadata">The OpenAPI information block supplied by the IR.</param>
    /// <returns>Project-level editor help followed by a short calling convention.</returns>
    public static CommentNode Client(IrDocumentMetadata metadata) =>
        new(string.Join('\n', new[] { metadata.Title, metadata.Description,
            "Generated HTTP client. Await each operation to receive its transport response." }
            .Where(text => !string.IsNullOrWhiteSpace(text))));

    /// <summary>Preserves the route, summary and extended description.</summary>
    /// <param name="operation">The source operation.</param>
    /// <returns>Nonempty lines ready for a documentation node.</returns>
    public static string Describe(IrOperation operation) =>
        string.Join('\n', new[] { operation.Summary, operation.Description, $"{operation.HttpMethod} {operation.Path}" }
            .Where(text => !string.IsNullOrWhiteSpace(text)).Distinct(StringComparer.Ordinal));

    /// <summary>Preserves response status, content types and documented headers, including errors.</summary>
    /// <param name="operation">The source operation.</param>
    /// <returns>The response descriptions in declaration order.</returns>
    public static string Responses(IrOperation operation)
    {
        var lines = new List<string>();
        foreach (var response in operation.Responses)
        {
            var types = response.ContentTypes.Count > 0 ? response.ContentTypes : response.MediaTypes.Select(item => item.Name).ToArray();
            var media = types.Count == 0 ? "" : $" ({string.Join(", ", types)})";
            lines.Add($"HTTP {response.StatusCode}{media} {response.Description}".TrimEnd());
            foreach (var header in response.Headers)
                lines.Add($"Header {header.Name} {header.Description}".TrimEnd());
        }
        return string.Join('\n', lines);
    }

    /// <summary>Describes a field using its exact wire name and presence requirements.</summary>
    /// <param name="operation">The declaring operation.</param>
    /// <param name="argument">The request field being documented.</param>
    /// <returns>The field's HTTP location, wire name and source description.</returns>
    public static string Argument(IrOperation operation, GodotArgument argument)
    {
        var presence = argument.Required ? "required" : "optional";
        if (argument.Parameter is { } parameter)
            return $"{argument.Group} {parameter.OriginalName} ({presence}). {parameter.Description}".TrimEnd();

        var body = operation.RequestBody!;
        return $"Body ({presence}, {body.ContentType ?? "application/json"}). {body.Description}".TrimEnd();
    }

    /// <summary>Documents a method using either its positional names or its request object members.</summary>
    /// <param name="operation">The source operation.</param>
    /// <param name="arguments">The bound positional arguments.</param>
    /// <param name="grouped">Whether to reference the fields on the typed request.</param>
    /// <returns>The complete method comment.</returns>
    public static CommentNode Method(IrOperation operation, IReadOnlyList<GodotArgument> arguments, bool grouped)
    {
        var lines = new List<string> { Describe(operation) };
        foreach (var argument in arguments)
        {
            var name = grouped ? argument.Parameter is null ? "request.body" : $"request.{argument.Group}.{argument.Field}" : argument.Name;
            lines.Add($"{name} — {Argument(operation, argument)}");
        }
        if (operation.Responses.Count > 0)
            lines.Add(Responses(operation));
        return new CommentNode(string.Join('\n', lines));
    }
}
