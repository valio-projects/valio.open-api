using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using ValIO.Configuration.Models;
using ValIO.Output.Abstractions;

namespace ValIO.Cli.Commands;

/// <summary>Prepares and runs one project's explicitly trusted generation hooks.</summary>
/// <param name="hooks">The validated hook phases from the CLI config file.</param>
/// <param name="projectName">The project's name in the config file.</param>
/// <param name="configDirectory">The absolute directory containing the config file.</param>
/// <param name="target">The resolved disk or ZIP output target.</param>
/// <exception cref="InvalidOperationException">A hook has an invalid launch path.</exception>
internal sealed partial class GenerationHookRunner(
    GenerationHooksConfig hooks,
    string projectName,
    string configDirectory,
    OutputTarget target)
{
    /// <summary>The commands to execute before generation.</summary>
    private readonly PreparedHook[] _before = Prepare(hooks.BeforeGenerate, "beforeGenerate", projectName, configDirectory, target);

    /// <summary>The commands to execute after the output sink closes.</summary>
    private readonly PreparedHook[] _after = Prepare(hooks.AfterGenerate, "afterGenerate", projectName, configDirectory, target);

    /// <summary>Executes the pre-generation phase in configuration order.</summary>
    /// <param name="logger">The CLI diagnostic logger.</param>
    /// <param name="cancellationToken">The CLI invocation cancellation token.</param>
    /// <returns>Whether generation can proceed.</returns>
    /// <exception cref="OperationCanceledException">The CLI invocation was cancelled.</exception>
    internal Task<bool> RunBeforeAsync(ILogger logger, CancellationToken cancellationToken)
        => RunAsync(_before, "beforeGenerate", projectName, logger, cancellationToken);

    /// <summary>Executes the post-generation phase in configuration order.</summary>
    /// <param name="logger">The CLI diagnostic logger.</param>
    /// <param name="cancellationToken">The CLI invocation cancellation token.</param>
    /// <returns>Whether the phase completed without a blocking failure.</returns>
    /// <exception cref="OperationCanceledException">The CLI invocation was cancelled.</exception>
    internal Task<bool> RunAfterAsync(ILogger logger, CancellationToken cancellationToken)
        => RunAsync(_after, "afterGenerate", projectName, logger, cancellationToken);

    /// <summary>Builds direct invocations with resolved paths and literal argument boundaries.</summary>
    /// <param name="hooks">The hooks in the phase.</param>
    /// <param name="phase">The serialized phase name used in diagnostics.</param>
    /// <param name="projectName">The project placeholder value.</param>
    /// <param name="configDirectory">The directory for resolving hook working directories.</param>
    /// <param name="target">The effective output target for argument placeholders.</param>
    /// <returns>The launch instructions in execution order.</returns>
    /// <exception cref="InvalidOperationException">A hook has an invalid launch path or a Windows batch executable.</exception>
    private static PreparedHook[] Prepare(
        IReadOnlyList<GenerationHookConfig> hooks,
        string phase,
        string projectName,
        string configDirectory,
        OutputTarget target)
    {
        var prepared = new PreparedHook[hooks.Count];
        for (var index = 0; index < hooks.Count; index++)
        {
            var hook = hooks[index];
            var executable = hook.Executable;
            string workingDirectory;
            try
            {
                var directory = Expand(hook.WorkingDirectory ?? ".", projectName, configDirectory, target);
                workingDirectory = Path.GetFullPath(directory, configDirectory);
                if (target.Kind == OutputTargetKind.ZipFile &&
                    string.Equals(workingDirectory, target.Path,
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"hooks.{phase}[{index}].workingDirectory cannot be the ZIP file");
                }
                if (Path.IsPathRooted(executable) || executable.Contains(Path.DirectorySeparatorChar) ||
                    executable.Contains(Path.AltDirectorySeparatorChar))
                {
                    executable = Path.GetFullPath(executable, workingDirectory);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new InvalidOperationException($"hooks.{phase}[{index}] has an invalid executable or workingDirectory path");
            }

            var executableExtension = Path.GetExtension(executable.TrimEnd(' ', '.'));
            if (OperatingSystem.IsWindows() &&
                (executableExtension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
                 executableExtension.Equals(".bat", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException($"hooks.{phase}[{index}].executable must be a directly runnable program");
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = executable,
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = !hook.ShowOutput,
                RedirectStandardError = !hook.ShowOutput
            };

            foreach (var argument in hook.Arguments)
            {
                var expanded = Expand(argument, projectName, configDirectory, target);
                if (expanded.Contains('\0'))
                    throw new InvalidOperationException($"hooks.{phase}[{index}] has a placeholder value containing a NUL character");

                startInfo.ArgumentList.Add(expanded);
            }

            prepared[index] = new PreparedHook(startInfo, hook.TimeoutSeconds, hook.ContinueOnError);
        }

        return prepared;
    }

    /// <summary>Substitutes known tokens exactly once without interpreting placeholder text in a resolved path.</summary>
    /// <param name="value">One argument or the working directory supplied in the project.</param>
    /// <param name="projectName">The project key as written in the configuration.</param>
    /// <param name="configDirectory">The absolute parent directory of the configuration file.</param>
    /// <param name="target">The final destination resolved from project settings and command-line overrides.</param>
    /// <returns>The expanded string, preserving spaces and unknown placeholders.</returns>
    private static string Expand(string value, string projectName, string configDirectory, OutputTarget target)
        => Placeholders().Replace(value, match => match.Value switch
            {
                "{project}" => projectName,
                "{configDir}" => configDirectory,
                "{output}" => target.Path!,
                _ => target.Kind == OutputTargetKind.ZipFile ? "zip" : "folder"
            });

    /// <summary>Matches the supported arguments and directory placeholders.</summary>
    /// <returns>The regular expression for supported placeholders.</returns>
    [GeneratedRegex(@"\{(?:project|configDir|output|format)\}", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholders();

    /// <summary>Executes each hook and applies its failure policy before advancing.</summary>
    /// <param name="hooks">The prepared commands in execution order.</param>
    /// <param name="phase">The config phase name.</param>
    /// <param name="projectName">The name used to identify the project in diagnostics.</param>
    /// <param name="logger">The CLI diagnostic logger.</param>
    /// <param name="cancellationToken">The CLI invocation cancellation token.</param>
    /// <returns>Whether the phase completed without a blocking failure.</returns>
    /// <exception cref="OperationCanceledException">The CLI invocation was cancelled.</exception>
    private static async Task<bool> RunAsync(
        IReadOnlyList<PreparedHook> hooks,
        string phase,
        string projectName,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        for (var index = 0; index < hooks.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hook = hooks[index];
            if (!hook.StartInfo.RedirectStandardOutput)
            {
                logger.LogWarning("Output from {Phase} hook {HookNumber} for project {ProjectName} is visible",
                    phase, index + 1, projectName);
            }

            var failure = await ExecuteAsync(hook, cancellationToken);
            if (failure is null)
                continue;

            logger.Log(hook.ContinueOnError ? LogLevel.Warning : LogLevel.Error,
                "{Phase} hook {HookNumber} failed for project {ProjectName}: {Reason}",
                phase, index + 1, projectName, failure);

            if (!hook.ContinueOnError)
                return false;
        }

        return true;
    }

    /// <summary>Starts one hook and waits for its exit within the timeout or cancellation budget.</summary>
    /// <param name="hook">The direct process invocation.</param>
    /// <param name="cancellationToken">The CLI invocation cancellation token.</param>
    /// <returns>A sanitized failure reason, or <see langword="null"/> after a successful exit.</returns>
    /// <exception cref="OperationCanceledException">The CLI invocation was cancelled.</exception>
    private static async Task<string?> ExecuteAsync(PreparedHook hook, CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = hook.StartInfo };
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lifetime.CancelAfter(TimeSpan.FromSeconds(hook.TimeoutSeconds));

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!process.Start())
                return "the executable did not start";
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ArgumentException)
        {
            return "could not start the executable in its working directory";
        }

        using var output = hook.StartInfo.RedirectStandardOutput ? process.StandardOutput : null;
        using var error = hook.StartInfo.RedirectStandardError ? process.StandardError : null;
        try
        {
            process.StandardInput.Close();
            if (output is not null && error is not null)
            {
                _ = DrainAsync(output.BaseStream, lifetime.Token);
                _ = DrainAsync(error.BaseStream, lifetime.Token);
            }

            await process.WaitForExitAsync(lifetime.Token);
            cancellationToken.ThrowIfCancellationRequested();
            return process.ExitCode == 0 ? null : $"exit code {process.ExitCode.ToString(CultureInfo.InvariantCulture)}";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            var stopped = await StopAsync(process);
            cancellationToken.ThrowIfCancellationRequested();
            return stopped
                ? $"timed out after {hook.TimeoutSeconds.ToString(CultureInfo.InvariantCulture)} seconds"
                : "timed out and the hook process could not be stopped";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception)
        {
            return await StopAsync(process)
                ? "could not wait for the executable"
                : "could not wait for or stop the executable";
        }
        finally
        {
            lifetime.Cancel();
        }
    }

    /// <summary>Discards subprocess output using bounded memory and tolerates the pipe closing during cleanup.</summary>
    /// <param name="pipe">A redirected standard output or error stream.</param>
    /// <param name="cancellationToken">The hook lifetime token.</param>
    /// <returns>A task that completes when the pipe is closed or cancelled.</returns>
    private static async Task DrainAsync(Stream pipe, CancellationToken cancellationToken)
    {
        try
        {
            await pipe.CopyToAsync(Stream.Null, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // A hook can exit while descendants still hold an inherited output pipe open.
        }
    }

    /// <summary>Terminates this hook's process tree and bounds the wait for the root process to exit.</summary>
    /// <param name="process">The process created for the hook.</param>
    /// <returns>Whether the root process stopped.</returns>
    private static async Task<bool> StopAsync(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await process.WaitForExitAsync(timeout.Token);
            return true;
        }
        catch (InvalidOperationException)
        {
            return process.HasExited;
        }
        catch (Exception ex) when (ex is Win32Exception or AggregateException or OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>Holds the prepared process settings and failure policy for one hook.</summary>
    /// <param name="StartInfo">The shell-free invocation settings.</param>
    /// <param name="TimeoutSeconds">The time limit for the process.</param>
    /// <param name="ContinueOnError">Whether to treat failures as warnings.</param>
    private sealed record PreparedHook(ProcessStartInfo StartInfo, int TimeoutSeconds, bool ContinueOnError);
}
