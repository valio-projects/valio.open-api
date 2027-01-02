using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Ast.Nodes.Expressions;
using ValIO.Core.Ast.Nodes.Statements;
using ValIO.Core.IR;
using ValIO.Core.IR.Enums;
using ValIO.Core.IR.Types;

namespace ValIO.Generators.FSharp.Ast.Builders;

/// <summary>Builds HTTP parameter expressions using the declared style and original wire names.</summary>
public sealed partial class RestSharpClientAstBuilder
{
    /// <summary>Expands placeholders before handing the resource to RestSharp, escaping each scalar exactly once.</summary>
    /// <param name="operation">The operation with its original path and parameter declarations.</param>
    /// <param name="bindings">The source identifier allocated for every wire parameter.</param>
    /// <returns>Literal path fragments and formatted parameters in template order.</returns>
    /// <exception cref="InvalidOperationException">The template and its parameter declarations disagree.</exception>
    /// <exception cref="NotSupportedException">The path style is not defined for path parameters.</exception>
    private ExpressionNode BuildPath(IrOperation operation, IReadOnlyDictionary<IrParameter, string> bindings)
    {
        var path = operation.Path.TrimStart('/');
        var used = new HashSet<string>(StringComparer.Ordinal);
        var parts = new List<ExpressionNode>();
        for (var start = 0; start < path.Length;)
        {
            var open = path.IndexOfAny(['{', '}'], start);
            if (open < 0)
            {
                parts.Add(Text(path[start..]));
                break;
            }
            if (open > start)
                parts.Add(Text(path[start..open]));
            var close = path.IndexOfAny(['{', '}'], open + 1);
            if (path[open] != '{' || close <= open + 1 || path[close] != '}')
                throw new InvalidOperationException($"F# operation '{operation.MethodName}' has a malformed path template.");

            var name = path[(open + 1)..close];
            var parameter = operation.PathParameters.FirstOrDefault(item => item.OriginalName == name)
                ?? throw new InvalidOperationException($"F# operation '{operation.MethodName}' has no path parameter for '{{{name}}}'.");
            used.Add(name);
            var prefix = parameter.Style switch
            {
                null or IrParameterStyle.Simple => "",
                IrParameterStyle.Label => ".",
                IrParameterStyle.Matrix => $";{Uri.EscapeDataString(name)}=",
                _ => throw new NotSupportedException($"F# path parameter '{name}' requires simple, label or matrix style.")
            };
            if (prefix.Length != 0)
                parts.Add(Text(prefix));
            var delimiter = parameter.Explode == true && prefix.Length != 0 ? prefix : ",";
            var argument = Ref(bindings[parameter]);
            parts.Add(UnwrapOption(parameter.Type) is IrArrayType array
                ? JoinValues(Collection(argument, parameter.Type), array, delimiter, escape: true)
                : Scalar(argument, parameter.Type, escape: true));
            start = close + 1;
        }
        foreach (var parameter in operation.PathParameters)
            if (!used.Contains(parameter.OriginalName))
                throw new InvalidOperationException($"F# operation '{operation.MethodName}' has no placeholder for path parameter '{parameter.OriginalName}'.");
        return parts.Count == 0 ? Text("") : parts.Aggregate((left, right) => new BinaryExpressionNode(left, BinaryOperator.Add, right));
    }

    /// <summary>Emits one query or header entry, or a loop for repeated form-style values.</summary>
    /// <param name="parameter">The parameter whose name and style remain independent of the source identifier.</param>
    /// <param name="argument">The required argument or the Some payload.</param>
    /// <param name="type">The argument type after removing the optional presence wrapper.</param>
    /// <param name="query">Whether names and values need percent encoding.</param>
    /// <returns>The executable RestSharp mutation.</returns>
    /// <exception cref="NotSupportedException">The parameter has an incompatible serialization style.</exception>
    private StatementNode WriteParameter(IrParameter parameter, ExpressionNode argument, IrType type, bool query)
    {
        var name = parameter.OriginalName;
        var key = Text(query ? Uri.EscapeDataString(name) : name);
        var add = Member(Ref("req"), query ? "AddQueryParameter" : "AddHeader");
        // Query names, elements and separators are already encoded. RestSharp must not escape them a second time.
        ExpressionStatementNode Write(ExpressionNode value) => Ignore(query
            ? Call(add, key, value, new LiteralExpressionNode(false, LiteralKind.Boolean))
            : Call(add, key, value));

        if (!query && parameter.Style is not (null or IrParameterStyle.Simple))
            throw new NotSupportedException($"F# header '{name}' requires simple style.");
        if (UnwrapOption(type) is not IrArrayType array)
            return Write(Scalar(argument, type, query));

        var values = Collection(argument, type);
        var delimiter = !query ? "," : (parameter.Style ?? IrParameterStyle.Form, parameter.Explode) switch
        {
            (IrParameterStyle.Form, false) => ",",
            (IrParameterStyle.Form, _) => null,
            (IrParameterStyle.SpaceDelimited, not true) => "%20",
            (IrParameterStyle.PipeDelimited, not true) => "%7C",
            _ => throw new NotSupportedException($"F# query array '{name}' uses an unsupported style or explode value.")
        };
        if (delimiter is not null)
            return Write(JoinValues(values, array, delimiter, query));

        var item = new IdentifierNode("__valioItem");
        return new ForEachStatementNode(item, values,
            new BlockNode([Write(Scalar(new IdentifierExpressionNode(item), array.ElementType, escape: true))]));
    }

    /// <summary>Formats and escapes items independently so that a delimiter in the data stays part of that item.</summary>
    /// <param name="values">The list of values, in source order.</param>
    /// <param name="array">The item type from the contract.</param>
    /// <param name="delimiter">The already formatted wire delimiter.</param>
    /// <param name="escape">Whether the destination is a URL.</param>
    /// <returns>A call to the string joiner over formatted scalar values.</returns>
    private ExpressionNode JoinValues(ExpressionNode values, IrArrayType array, string delimiter, bool escape)
    {
        var item = Ref("__valioItem");
        ExpressionNode element = Scalar(item, array.ElementType, escape);
        if (delimiter == ".")
        {
            // System.Uri canonicalizes %2E to a literal dot. A value containing this delimiter would
            // be indistinguishable from two elements after RestSharp constructs its request URI.
            var label = Ref("__valioLabel");
            var checkedLabel = new ConditionalExpressionNode(Call(Member(label, "Contains"), Text(".")),
                Apply("raise", Call(Ref("System.ArgumentException"),
                    Text("RestSharp cannot preserve a dot inside an exploded label array element."))), label);
            element = new BinaryExpressionNode(element, BinaryOperator.Pipe,
                new CallExpressionNode(label, isLambda: true, lambdaBody: checkedLabel));
        }
        var mapper = new CallExpressionNode(item, isLambda: true, lambdaBody: element);
        var formatted = new BinaryExpressionNode(values, BinaryOperator.Pipe, Apply("List.map", mapper));
        return Call(Ref("System.String.Join"), Text(delimiter), formatted);
    }

    /// <summary>Formats one scalar independently of the caller's current culture.</summary>
    /// <param name="value">The value or list item to format.</param>
    /// <param name="type">The original scalar type including nullability.</param>
    /// <param name="escape">Whether to percent encode the result as a single URL component.</param>
    /// <returns>The wire literal, with null represented by an empty value.</returns>
    private ExpressionNode Scalar(ExpressionNode value, IrType type, bool escape)
    {
        var invariant = Ref("System.Globalization.CultureInfo.InvariantCulture");
        ExpressionNode Format(string format) => Call(Member(value, "ToString"), Text(format), invariant);
        ExpressionNode text;
        if (type is IrNullableType or IrOptionalType)
        {
            var item = Ref("__valioValue");
            var mapper = new CallExpressionNode(item, isLambda: true, lambdaBody: Scalar(item, UnwrapOption(type), escape: false));
            var formatted = new BinaryExpressionNode(value, BinaryOperator.Pipe, Apply("Option.map", mapper));
            text = new BinaryExpressionNode(formatted, BinaryOperator.Pipe, Apply("Option.defaultValue", Text("")));
        }
        else
        {
            text = type switch
            {
                IrModelReference model when EnumNames.Contains(model.ModelName) => Call(Member(value, "ToWireValue")),
                IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.String or IrPrimitiveKind.Uuid } => value,
                IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Boolean } => Call(Member(Call(Member(value, "ToString")), "ToLowerInvariant")),
                IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Date } => Format("yyyy-MM-dd"),
                IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.DateTime } => Format("O"),
                IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Time } => Format("c"),
                IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Number } => Format("R"),
                IrPrimitiveType { PrimitiveKind: IrPrimitiveKind.Binary or IrPrimitiveKind.ByteArray or IrPrimitiveKind.File }
                    => Call(Ref("System.Convert.ToBase64String"), value),
                _ => Call(Ref("System.Convert.ToString"), value, invariant)
            };
        }
        return escape ? Call(Ref("System.Uri.EscapeDataString"), text) : text;
    }

    /// <summary>Removes one option layer represented by a Some branch.</summary>
    /// <param name="type">The supplied parameter type.</param>
    /// <returns>The unwrapped type, or the original type if it has no wrapper.</returns>
    private static IrType UnwrapOption(IrType type) => type switch
    {
        IrOptionalType optional => optional.InnerType,
        IrNullableType nullable => nullable.InnerType,
        _ => type
    };

    /// <summary>Uses the empty collection when a required nullable list has no supplied items.</summary>
    /// <param name="argument">The list or list option.</param>
    /// <param name="type">The type of the supplied expression.</param>
    /// <returns>A list suitable for iteration or formatting.</returns>
    private static ExpressionNode Collection(ExpressionNode argument, IrType type) =>
        type is IrNullableType or IrOptionalType
            ? new BinaryExpressionNode(argument, BinaryOperator.Pipe, Apply("Option.defaultValue", Ref("List.empty")))
            : argument;
}
