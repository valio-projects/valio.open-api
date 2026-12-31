using System.Text.Json.Serialization;

namespace ValIO.Configuration.Models;

/// <summary>Describes a single external command to run from a trusted CLI configuration.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class GenerationHookConfig
{
    /// <summary>Gets or sets the executable to launch.</summary>
    /// <value>An executable name or filesystem path.</value>
    public string Executable { get; set; } = string.Empty;

    /// <summary>Gets or sets the arguments to pass directly to the executable.</summary>
    /// <value>One string per argument, with optional CLI placeholders. The default is an empty list.</value>
    public List<string> Arguments { get; set; } = [];

    /// <summary>Gets or sets the hook's working directory.</summary>
    /// <value>An absolute directory or a path relative to the config directory. The default is the config directory. Placeholders such as {output} use the final target.</value>
    public string? WorkingDirectory { get; set; }

    /// <summary>Gets or sets the maximum execution time for this hook.</summary>
    /// <value>A timeout from 1 to 3600 seconds. The default is 120 seconds.</value>
    public int TimeoutSeconds { get; set; } = 120;

    /// <summary>Gets or sets whether to advance after this hook fails.</summary>
    /// <value><see langword="true"/> to log a warning and continue. The default is <see langword="false"/>.</value>
    public bool ContinueOnError { get; set; }

    /// <summary>Gets or sets whether to expose this hook's standard output and error streams.</summary>
    /// <value><see langword="true"/> to show the subprocess output. The default is <see langword="false"/>.</value>
    public bool ShowOutput { get; set; }

    /// <summary>Validates command fields without including their contents in diagnostic messages.</summary>
    /// <param name="location">The config path to the hook entry.</param>
    /// <exception cref="InvalidOperationException">A command field has an invalid value.</exception>
    internal void Validate(string location)
    {
        if (string.IsNullOrWhiteSpace(Executable) || Executable.Contains('\0'))
            throw new InvalidOperationException($"{location}.executable must be a non-empty executable name or path");

        if (Arguments is null || Arguments.Any(argument => argument is null || argument.Contains('\0')))
            throw new InvalidOperationException($"{location}.arguments must be an array of strings without NUL characters");

        if (WorkingDirectory is not null &&
            (string.IsNullOrWhiteSpace(WorkingDirectory) || WorkingDirectory.Contains('\0')))
            throw new InvalidOperationException($"{location}.workingDirectory must be a non-empty directory path");

        if (TimeoutSeconds is < 1 or > 3600)
            throw new InvalidOperationException($"{location}.timeoutSeconds must be between 1 and 3600");
    }
}
