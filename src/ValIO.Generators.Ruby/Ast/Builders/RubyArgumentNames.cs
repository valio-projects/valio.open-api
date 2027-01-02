namespace ValIO.Generators.Ruby.Ast.Builders;

/// <summary>Allocates Ruby identifiers without changing their separately stored OpenAPI wire names.</summary>
internal static class RubyArgumentNames
{
    /// <summary>Returns a unique, non-keyword local or formal parameter name.</summary>
    /// <param name="snakeName">The schema name converted to snake case.</param>
    /// <param name="used">Names reserved by or already allocated in the enclosing declaration.</param>
    /// <returns>The safe Ruby identifier shared by declarations and references.</returns>
    internal static string Allocate(string snakeName, HashSet<string> used)
    {
        var name = snakeName.Length == 0 ? "value" : snakeName;
        if (char.IsAsciiDigit(name[0]))
            name = "value_" + name;
        if (name is "alias" or "and" or "begin" or "break" or "case" or "class" or "def" or "defined"
            or "do" or "else" or "elsif" or "end" or "ensure" or "false" or "for" or "if" or "in"
            or "module" or "next" or "nil" or "not" or "or" or "redo" or "rescue" or "retry"
            or "return" or "self" or "super" or "then" or "true" or "undef" or "unless" or "until" or "when"
            or "while" or "yield")
            name += "_";
        while (!used.Add(name))
            name += "_";
        return name;
    }
}
