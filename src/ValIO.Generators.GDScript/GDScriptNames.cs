using ValIO.Core.Interfaces;
using ValIO.Core.IR;

namespace ValIO.Generators.GDScript;

/// <summary>Shares Godot identifiers and portable script paths between models and clients.</summary>
internal static class GDScriptNames
{
    /// <summary>Names already defined by GDScript, Object, RefCounted or the model API.</summary>
    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal)
    {
        "_", "and", "as", "assert", "await", "break", "breakpoint", "class", "class_name",
        "const", "continue", "elif", "else", "enum", "extends", "false", "for", "func", "if",
        "in", "is", "match", "namespace", "not", "null", "or", "pass", "preload", "return",
        "self", "signal", "static", "super", "trait", "true", "var", "void", "when", "while", "yield",
        "bool", "float", "int", "load", "new", "str", "absf", "floorf", "is_finite", "to_dict", "from_dict",
        "parse", "serialize", "_encode_value", "_decode_value", "_present",
        "init_ref", "reference", "unreference", "get_reference_count", "free", "get_class",
        "is_class", "set", "get", "set_indexed", "get_indexed", "get_property_list", "get_method_list",
        "property_can_revert", "property_get_revert", "notification", "to_string", "get_instance_id",
        "script", "set_script", "get_script", "set_meta", "remove_meta", "get_meta", "has_meta",
        "get_meta_list", "add_user_signal", "has_user_signal", "remove_user_signal", "emit_signal",
        "call", "call_deferred", "set_deferred", "callv", "has_method", "get_method_argument_count",
        "has_signal", "get_signal_list", "get_signal_connection_list", "get_incoming_connections",
        "connect", "disconnect", "is_connected", "has_connections", "set_block_signals",
        "is_blocking_signals", "notify_property_list_changed", "set_message_translation",
        "can_translate_messages", "tr", "tr_n", "get_translation_domain", "set_translation_domain",
        "is_queued_for_deletion", "cancel_free", "script_changed", "property_list_changed"
    };

    /// <summary>Converts a source name to a safe member or local name.</summary>
    /// <param name="naming">The shared converter for this generation.</param>
    /// <param name="raw">The unescaped source identifier.</param>
    /// <returns>A snake-case name with a suffix for reserved names.</returns>
    public static string Identifier(INamingConverter naming, string raw)
    {
        var name = naming.SanitizeIdentifier(naming.ToSnakeCase(raw));
        return Reserved.Contains(name) ? name + "_" : name;
    }

    /// <summary>Allocates a distinct name when two wire names normalize to the same spelling.</summary>
    /// <param name="name">The preferred identifier.</param>
    /// <param name="used">The names allocated for this scope.</param>
    /// <returns>The identifier registered for the current declaration.</returns>
    public static string Unique(string name, HashSet<string> used)
    {
        var candidate = name;
        for (var suffix = 2; !used.Add(candidate); suffix++)
            candidate = $"{name}_{suffix}";
        return candidate;
    }

    /// <summary>Locates a model independently of declaration affixes and the export directory.</summary>
    /// <param name="naming">The shared converter for this generation.</param>
    /// <param name="model">The model to import or emit.</param>
    /// <returns>The script path relative to the generated API root.</returns>
    public static string ModelPath(INamingConverter naming, IrModel model) =>
        $"models/{naming.SanitizeIdentifier(naming.ToSnakeCase(model.OriginalName))}.gd";
}
