using System.Globalization;
using ValIO.Core.Ast.Enums;
using ValIO.Core.Ast.Nodes;
using ValIO.Core.Interfaces;
using ValIO.Core.IR;
using ValIO.Generators.FSharp.Ast.Nodes;

namespace ValIO.Generators.FSharp.Ast.Builders;

/// <summary>
/// Builds an F# discriminated union (no-payload cases) for one <see cref="IrEnum"/>.
/// </summary>
/// <param name="namingConverter">The naming service for case and type identifiers.</param>
public sealed class FSharpEnumAstBuilder(INamingConverter namingConverter)
{
    /// <summary>Retains each literal separately from the normalized, unique F# case name.</summary>
    /// <param name="irEnum">The enum and its declared wire literals.</param>
    /// <param name="moduleName">The qualified name of the output module.</param>
    /// <returns>The enum declaration and its scalar HTTP representation.</returns>
    public FSharpFileNode BuildFile(IrEnum irEnum, string moduleName)
    {
        var cases = new List<FSharpDuNode.Case>(irEnum.Values.Count);
        var names = new HashSet<string>(StringComparer.Ordinal) { "ToWireValue", "Tag", "Tags" };
        foreach (var v in irEnum.Values)
        {
            var wire = Convert.ToString(v.Value, CultureInfo.InvariantCulture) ?? "";
            var caseName = namingConverter.ToPascalCase(v.Name);
            if (caseName.Length == 0 || !char.IsUpper(caseName[0]))
                caseName = (wire.StartsWith('-') ? "Negative" : "Value") + caseName.TrimStart('_');
            while (!names.Add(caseName))
                caseName += "_";
            cases.Add(new FSharpDuNode.Case(caseName, Payload: null) { WireValue = wire });
        }

        var du = new FSharpDuNode(
            new IdentifierNode(namingConverter.ToPascalCase(irEnum.Name)),
            cases,
            documentation: !string.IsNullOrWhiteSpace(irEnum.Description)
                ? new CommentNode(irEnum.Description!, CommentKind.MultiLine)
                : null);

        return new FSharpFileNode(
            moduleName: moduleName,
            declarations: [du],
            opens: ["System"]);
    }
}
