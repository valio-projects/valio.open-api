using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using ValIO.Application.DependencyInjection;
using ValIO.Cli.Commands;
using ValIO.Localization.DependencyInjection;
using ValIO.Output.DependencyInjection;
using ValIO.Plugins.Bootstrap;

namespace ValIO.Cli.Tests;

/// <summary>
/// Exercises configured generation hooks through the CLI with real generator, sink, and process implementations.
/// </summary>
[TestFixture]
public sealed class GenerateHooksTests
{
    /// <summary>The selected project name contains a space to exercise substitution as a single argument.</summary>
    private const string ProjectName = "api client";

    /// <summary>Controls JSON config and probe serialization while preserving omitted settings.</summary>
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>Owns every file created during a test.</summary>
    private string _root = null!;

    /// <summary>Holds the config and verifies the default hook working directory.</summary>
    private string _configDirectory = null!;

    /// <summary>Provides a local input to the real generator.</summary>
    private string _schema = null!;

    /// <summary>Identifies the configured output before CLI overrides.</summary>
    private string _output = null!;

    /// <summary>Records hook execution independently of standard process output.</summary>
    private string _log = null!;

    /// <summary>Identifies the hook probe via a path that needs argument boundaries preserved.</summary>
    private string _probe = null!;

    /// <summary>Creates a minimal API contract and isolated working directories for each test.</summary>
    [SetUp]
    public void SetUp()
    {
        _root = Directory.CreateTempSubdirectory("valio cli hooks ").FullName;
        _configDirectory = Directory.CreateDirectory(Path.Combine(_root, "config directory")).FullName;
        _schema = Path.Combine(_root, "schema input.json");
        _output = Path.Combine(_root, "configured output");
        _log = Path.Combine(_root, "hook log.jsonl");
        _probe = Path.Combine(_root, "hook probe.mjs");

        File.Copy(Path.Combine(AppContext.BaseDirectory, "HookProbe.mjs"), _probe);
        File.WriteAllText(Path.Combine(_configDirectory, "working directory.txt"), "config");
        File.WriteAllText(_schema, """
            {
              "openapi": "3.0.3",
              "info": { "title": "Hook probe API", "version": "1.0.0" },
              "paths": {},
              "components": {
                "schemas": {
                  "Item": { "type": "object", "properties": { "name": { "type": "string" } } }
                }
              }
            }
            """);
    }

    /// <summary>Deletes the directory created for the current test.</summary>
    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    /// <summary>Checks that configured hooks require an explicit execution policy.</summary>
    /// <returns>The asynchronous end-to-end assertion.</returns>
    [Test]
    public async Task ConfiguredHooksRequireExplicitOptInOrSkip()
    {
        var config = WriteJson(Project(before: [Hook("before")]));

        var result = await GenerateAsync(config);

        Assert.That(result.ExitCode, Is.Not.Zero, result.Messages);
        Assert.That(result.Messages, Does.Contain("--allow-hooks").And.Contain("--skip-hooks"));
        Assert.That(File.Exists(_log) || Directory.Exists(_output), Is.False);
    }

    /// <summary>Checks that a repeated project selector cannot execute a post-generation command twice.</summary>
    /// <returns>The asynchronous end-to-end assertion.</returns>
    [Test]
    public async Task RepeatedProjectSelectorRunsOnce()
    {
        var config = WriteJson(Project(after: [Hook("only once")]));

        var result = await GenerateAsync(config, "--allow-hooks", "--projects", ProjectName, ProjectName);

        Assert.That(result.ExitCode, Is.Zero, result.Messages);
        Assert.That(ReadHooks().Single().Label, Is.EqualTo("only once"));
    }

    /// <summary>Checks that an explicit skip preserves generation while bypassing both hook phases.</summary>
    /// <returns>The asynchronous end-to-end assertion.</returns>
    [Test]
    public async Task SkipHooksWritesOutputWithoutStartingProcesses()
    {
        var config = WriteJson(Project(before: [Hook("before")], after: [Hook("after")]));

        var result = await GenerateAsync(config, "--skip-hooks");

        Assert.That(result.ExitCode, Is.Zero, result.Messages);
        Assert.That(Directory.EnumerateFiles(_output, "*.cs", SearchOption.AllDirectories), Is.Not.Empty);
        Assert.That(File.Exists(_log), Is.False);
    }

    /// <summary>Checks that conflicting hook flags fail before either hook execution or generation.</summary>
    /// <returns>The asynchronous end-to-end assertion.</returns>
    [Test]
    public async Task AllowAndSkipHooksAreMutuallyExclusive()
    {
        var config = WriteJson(Project(before: [Hook("before")]));

        var result = await GenerateAsync(config, "--allow-hooks", "--skip-hooks");

        Assert.That(result.ExitCode, Is.Not.Zero, result.Messages);
        Assert.That(File.Exists(_log) || Directory.Exists(_output), Is.False);
    }

    /// <summary>Checks that a config without hooks still generates without extra flags.</summary>
    /// <returns>The asynchronous end-to-end assertion.</returns>
    [Test]
    public async Task GenerationWithoutHooksRemainsCompatible()
    {
        var result = await GenerateAsync(WriteJson(Project()));

        Assert.That(result.ExitCode, Is.Zero, result.Messages);
        Assert.That(Directory.EnumerateFiles(_output, "*.cs", SearchOption.AllDirectories), Is.Not.Empty);
    }

    /// <summary>Checks ordering, real output timing, working directory selection, and literal argument substitution.</summary>
    /// <returns>The asynchronous end-to-end assertion.</returns>
    [Test]
    public async Task JsonHooksRunInOrderWithLiteralArgumentsAndEffectiveFolderTarget()
    {
        var hookDirectory = Directory.CreateDirectory(Path.Combine(_root, "hook working directory")).FullName;
        File.WriteAllText(Path.Combine(hookDirectory, "working directory.txt"), "explicit");
        var output = Path.Combine(_root, "overridden folder.zip");
        const string literal = "literal \"quoted\" & | ; $HOME %PATH% *";
        var config = WriteJson(Project(
            before:
            [
                Hook("before first", args: ["{project}", "dir={configDir}", literal, ""]),
                Hook("before second", workingDirectory: "../hook working directory")
            ],
            after: [Hook("after first"), Hook("after second")]));

        var result = await GenerateAsync(config, "--allow-hooks", "--output", output, "--format", "folder");

        Assert.That(result.ExitCode, Is.Zero, result.Messages);
        var hooks = ReadHooks();
        Assert.That(hooks.Select(hook => hook.Label), Is.EqualTo(new[] { "before first", "before second", "after first", "after second" }));
        Assert.That(hooks.Select(hook => hook.OutputReady), Is.EqualTo(new[] { false, false, true, true }));
        Assert.That(hooks.Select(hook => hook.WorkingDirectory), Is.EqualTo(new[] { "config", "explicit", "config", "config" }));
        Assert.That(hooks.Select(hook => hook.Output), Is.All.EqualTo(output));
        Assert.That(hooks.Select(hook => hook.Format), Is.All.EqualTo("folder"));
        Assert.That(hooks[0].Args, Is.EqualTo(new[] { ProjectName, $"dir={_configDirectory}", literal, "" }));
        Assert.That(Directory.Exists(_output), Is.False);
    }

    /// <summary>Checks that a formatter can run at the final destination even if it did not exist before generation.</summary>
    /// <returns>The asynchronous end-to-end assertion.</returns>
    [Test]
    public async Task AfterHookCanUseOverriddenOutputAsWorkingDirectory()
    {
        var output = Path.Combine(_root, "sdk {project} directory");
        var config = WriteJson(Project(
            before: [Hook("before", workingDirectory: "{configDir}")],
            after: [Hook("formatter", mode: "output-cwd", workingDirectory: "{output}")]));

        var result = await GenerateAsync(config, "--allow-hooks", "--output", output);

        Assert.That(result.ExitCode, Is.Zero, result.Messages);
        var hooks = ReadHooks();
        Assert.That(hooks.Select(hook => hook.WorkingDirectory), Is.EqualTo(new[] { "config", "output" }));
        Assert.That(hooks.Select(hook => hook.Output), Is.All.EqualTo(output));
        Assert.That(hooks[1].OutputReady, Is.True);
        Assert.That(Directory.Exists(_output), Is.False);
    }

    /// <summary>Ensures a ZIP file is never silently treated as a hook working directory.</summary>
    /// <returns>The asynchronous end-to-end assertion.</returns>
    [Test]
    public async Task InvalidWorkingDirectoryForZipFailsBeforeRunningHooks()
    {
        var config = WriteJson(Project(
            before: [Hook("before")], after: [Hook("formatter", workingDirectory: "{output}")]));

        var result = await GenerateAsync(config, "--allow-hooks", "--format", "zip");

        Assert.That(result.ExitCode, Is.Not.Zero, result.Messages);
        Assert.That(result.Messages, Does.Contain("workingDirectory"));
        Assert.That(File.Exists(_log) || File.Exists(_output + ".zip"), Is.False);
    }

    /// <summary>Checks that YAML hooks see the absolute zip target including its suffix and finalized archive data.</summary>
    /// <returns>The asynchronous end-to-end assertion.</returns>
    [Test]
    public async Task YamlHookObservesFinalizedZipAtTheEffectiveOutputPath()
    {
        const string output = "archive override";
        var config = Path.Combine(_configDirectory, "valio config.yaml");
        File.WriteAllText(config, $$"""
            projects:
              {{ProjectName}}:
                language: csharp
                schema: {{JsonSerializer.Serialize(_schema)}}
                outputPath: {{JsonSerializer.Serialize(_output)}}
                generateClients: false
                hooks:
                  afterGenerate:
                    - executable: node
                      timeoutSeconds: 30
                      workingDirectory: .
                      arguments: [{{JsonSerializer.Serialize(_probe)}}, {{JsonSerializer.Serialize(_log)}}, yaml, record, "{output}", "{format}"]
            """);

        var result = await GenerateAsync(config, "--allow-hooks", "--output", output, "--format", "zip");

        Assert.That(result.ExitCode, Is.Zero, result.Messages);
        var hook = ReadHooks().Single();
        Assert.That(hook.Label, Is.EqualTo("yaml"));
        Assert.That(hook.Format, Is.EqualTo("zip"));
        Assert.That(hook.OutputReady, Is.True);
        Assert.That(Path.IsPathFullyQualified(hook.Output), Is.True);
        Assert.That(Path.GetFileName(hook.Output), Is.EqualTo(output + ".zip"));
        using var archive = ZipFile.OpenRead(Path.Combine(_root, output + ".zip"));
        Assert.That(archive.Entries.Select(entry => entry.Name), Has.Some.EndsWith(".cs"));
    }

    /// <summary>Checks that an invalid selected project prevents earlier selected projects from starting hooks.</summary>
    /// <param name="badHook">Whether the invalid definition is a hook setting or generator language.</param>
    /// <returns>The asynchronous end-to-end assertion.</returns>
    [TestCase(true)]
    [TestCase(false)]
    public async Task AllSelectedProjectsAreValidatedBeforeAnyHookStarts(bool badHook)
    {
        var invalid = badHook
            ? Project(before: [Hook("invalid timeout", timeoutSeconds: 0)])
            : Project(language: "unknown-probe-language");
        var config = WriteJson(Project(before: [Hook("valid project")]), invalid);

        var result = await GenerateAsync(config, "--allow-hooks");

        Assert.That(result.ExitCode, Is.Not.Zero, result.Messages);
        Assert.That(File.Exists(_log) || Directory.Exists(_output), Is.False);

        var selected = await GenerateAsync(config, "--allow-hooks", "--projects", ProjectName);

        Assert.That(selected.ExitCode, Is.Zero, selected.Messages);
        Assert.That(ReadHooks().Single().Label, Is.EqualTo("valid project"));
    }

    /// <summary>Checks that a failing hook stops the remainder of its project unless continuation is configured.</summary>
    /// <param name="before">Whether the first before hook or the first after hook fails.</param>
    /// <param name="continueOnError">Whether the failing hook permits the project to continue.</param>
    /// <param name="expectedLabels">The expected labels in execution order.</param>
    /// <returns>The asynchronous end-to-end assertion.</returns>
    [TestCase(true, false, "before first")]
    [TestCase(true, true, "before first,before second,after first,after second")]
    [TestCase(false, false, "before first,before second,after first")]
    [TestCase(false, true, "before first,before second,after first,after second")]
    public async Task HookFailureHonorsContinueOnError(bool before, bool continueOnError, string expectedLabels)
    {
        var config = WriteJson(Project(
            before: [Hook("before first", mode: before ? "fail" : "record", continueOnError: continueOnError), Hook("before second")],
            after: [Hook("after first", mode: before ? "record" : "fail", continueOnError: continueOnError), Hook("after second")]));

        var result = await GenerateAsync(config, "--allow-hooks");

        Assert.That(result.ExitCode == 0, Is.EqualTo(continueOnError), result.Messages);
        Assert.That(ReadHooks().Select(hook => hook.Label), Is.EqualTo(expectedLabels.Split(',')));
        Assert.That(Directory.Exists(_output), Is.EqualTo(!before || continueOnError));
    }

    /// <summary>Checks that after hooks require both successful generation and successful output writing.</summary>
    /// <param name="sinkFailure">Whether the generation fails at the sink or while parsing its schema.</param>
    /// <returns>The asynchronous end-to-end assertion.</returns>
    [TestCase(false)]
    [TestCase(true)]
    public async Task AfterHooksRequireGenerationAndSinkSuccess(bool sinkFailure)
    {
        if (sinkFailure)
            File.WriteAllText(_output, "This file blocks creation of the output directory.");
        else
            File.WriteAllText(_schema, "{ invalid JSON");
        var config = WriteJson(Project(before: [Hook("before")], after: [Hook("after")]));

        var result = await GenerateAsync(config, "--allow-hooks");

        Assert.That(result.ExitCode, Is.Not.Zero, result.Messages);
        Assert.That(ReadHooks().Single().Label, Is.EqualTo("before"));
    }

    /// <summary>Checks that process startup errors stop the project with a failed exit code.</summary>
    /// <returns>The asynchronous end-to-end assertion.</returns>
    [Test]
    public async Task MissingExecutableStopsGeneration()
    {
        var config = WriteJson(Project(before: [new { executable = Path.Combine(_root, "missing executable") }, Hook("second")]));

        var result = await GenerateAsync(config, "--allow-hooks");

        Assert.That(result.ExitCode, Is.Not.Zero, result.Messages);
        Assert.That(File.Exists(_log) || Directory.Exists(_output), Is.False);
    }

    /// <summary>Checks that a hook deadline ends a long-running process and fails generation.</summary>
    /// <returns>The asynchronous end-to-end assertion.</returns>
    [Test]
    public async Task HookTimeoutStopsGeneration()
    {
        var config = WriteJson(Project(before: [Hook("slow", mode: "wait", timeoutSeconds: 2), Hook("second")]));

        var result = await GenerateAsync(config, "--allow-hooks");

        Assert.That(result.ExitCode, Is.Not.Zero, result.Messages);
        Assert.That(result.Messages, Does.Match("(?i)timed out|timeout"));
        Assert.That(ReadHooks().Skip(1), Is.Empty);
        Assert.That(Directory.Exists(_output), Is.False);
    }

    /// <summary>Checks that invocation cancellation terminates the active hook even when ordinary hook errors can continue.</summary>
    /// <returns>The asynchronous end-to-end assertion.</returns>
    [Test]
    public async Task CancellationKillsTheRunningHookAndStopsGeneration()
    {
        var config = WriteJson(Project(before: [Hook("waiting", mode: "wait", continueOnError: true), Hook("second")]));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient();
        services.AddValIOCore();
        services.AddValIOLocalization();
        services.AddValIOOutputs();
        services.AddValIOApplication();
        services.AddAllGeneratorPlugins();
        await using var provider = services.BuildServiceProvider();
        using var cancellation = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var invocation = new RootCommand(provider).Parse(["generate", "--config", config, "--allow-hooks"])
            .InvokeAsync(new(), cancellationToken: cancellation.Token);

        try
        {
            while (!File.Exists(_log + ".ready"))
            {
                Assert.That(invocation.IsCompleted, Is.False, "CLI finished before the hook started.");
                await Task.Delay(TimeSpan.FromMilliseconds(20), deadline.Token);
            }

            var processId = int.Parse(File.ReadAllText(_log + ".ready"), System.Globalization.CultureInfo.InvariantCulture);
            using var hook = Process.GetProcessById(processId);
            await cancellation.CancelAsync();
            try
            {
                Assert.That(await invocation.WaitAsync(deadline.Token), Is.Not.Zero);
                await hook.WaitForExitAsync(deadline.Token);
            }
            finally
            {
                if (!hook.HasExited)
                    hook.Kill(entireProcessTree: true);
            }
        }
        finally
        {
            await cancellation.CancelAsync();
        }

        Assert.That(ReadHooks().Single().Label, Is.EqualTo("waiting"));
        Assert.That(Directory.Exists(_output), Is.False);
    }

    /// <summary>Checks that hook output is hidden by default and inherited only when requested.</summary>
    /// <param name="showOutput">The explicit visibility choice, or null to leave it unspecified.</param>
    /// <returns>The asynchronous end-to-end assertion.</returns>
    [TestCase(null)]
    [TestCase(true)]
    public async Task HookOutputVisibilityIsOptIn(bool? showOutput)
    {
        var config = WriteJson(Project(before: [Hook("output", mode: "output", showOutput: showOutput)]));

        var result = await GenerateAsync(config, "--allow-hooks");

        Assert.That(result.ExitCode, Is.Zero, result.Messages);
        Assert.That(result.Messages.Contains("probe stdout marker", StringComparison.Ordinal), Is.EqualTo(showOutput == true));
        Assert.That(result.Messages.Contains("probe stderr marker", StringComparison.Ordinal), Is.EqualTo(showOutput == true));
    }

    /// <summary>Builds a project config using the minimal C# generation input.</summary>
    /// <param name="before">The optional ordered before hooks.</param>
    /// <param name="after">The optional ordered after hooks.</param>
    /// <param name="language">The generator language.</param>
    /// <returns>The shape written to the CLI config file.</returns>
    private object Project(object[]? before = null, object[]? after = null, string language = "csharp") => new
    {
        language,
        schema = _schema,
        outputPath = _output,
        generateClients = false,
        hooks = before is not null || after is not null ? new { beforeGenerate = before, afterGenerate = after } : null
    };

    /// <summary>Builds a hook that observes its invocation and the current output target.</summary>
    /// <param name="label">The observation identifier.</param>
    /// <param name="mode">The probe behavior.</param>
    /// <param name="args">The arguments checked verbatim by the test.</param>
    /// <param name="workingDirectory">An optional config-relative working directory.</param>
    /// <param name="continueOnError">An optional override of hook failure behavior.</param>
    /// <param name="timeoutSeconds">An optional hook deadline.</param>
    /// <param name="showOutput">An optional override of hook output visibility.</param>
    /// <returns>The hook shape written to the CLI config file.</returns>
    private object Hook(
        string label,
        string mode = "record",
        string[]? args = null,
        string? workingDirectory = null,
        bool? continueOnError = null,
        int? timeoutSeconds = null,
        bool? showOutput = null) => new
    {
        executable = "node",
        arguments = new[] { _probe, _log, label, mode, "{output}", "{format}" }.Concat(args ?? []).ToArray(),
        workingDirectory,
        continueOnError,
        timeoutSeconds,
        showOutput
    };

    /// <summary>Writes a JSON config with a primary project and an optional later project.</summary>
    /// <param name="primary">The primary project configuration.</param>
    /// <param name="secondary">The optional later project configuration.</param>
    /// <returns>The absolute config path.</returns>
    private string WriteJson(object primary, object? secondary = null)
    {
        var projects = new Dictionary<string, object> { [ProjectName] = primary };
        if (secondary is not null)
            projects.Add("later project", secondary);

        var config = Path.Combine(_configDirectory, "valio config.json");
        File.WriteAllText(config, JsonSerializer.Serialize(new { projects }, JsonOptions));
        return config;
    }

    /// <summary>Reads observed hook invocations in execution order.</summary>
    /// <returns>The recorded invocations, or an empty array before the first hook runs.</returns>
    private HookObservation[] ReadHooks() => File.Exists(_log)
        ? File.ReadLines(_log).Select(line => JsonSerializer.Deserialize<HookObservation>(line, JsonOptions)!).ToArray()
        : [];

    /// <summary>Starts the application entry point in a separate process rooted at the isolated test directory.</summary>
    /// <param name="config">The config supplied to generate.</param>
    /// <param name="options">Additional generate arguments.</param>
    /// <returns>The process exit code and diagnostic output.</returns>
    /// <exception cref="TimeoutException">The CLI did not finish within the test deadline.</exception>
    private async Task<(int ExitCode, string Messages)> GenerateAsync(string config, params string[] options)
    {
        var testAssembly = typeof(GenerateHooksTests).Assembly.Location;
        var startInfo = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            WorkingDirectory = _root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        string[] args =
        [
            "exec", "--runtimeconfig", Path.ChangeExtension(testAssembly, ".runtimeconfig.json"),
            "--depsfile", Path.ChangeExtension(testAssembly, ".deps.json"), typeof(GenerateCommand).Assembly.Location,
            "generate", "--config", config, .. options
        ];
        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);

        using var process = Process.Start(startInfo)!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            return (process.ExitCode, string.Concat(await stdout, await stderr));
        }
        catch (OperationCanceledException ex)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw new TimeoutException("ValIO CLI did not finish before the test deadline.", ex);
        }
    }

    /// <summary>Captures what the hook observed when the CLI started it.</summary>
    /// <param name="Label">The hook identifier.</param>
    /// <param name="Output">The substituted output argument.</param>
    /// <param name="Format">The substituted format argument.</param>
    /// <param name="Args">The remaining arguments passed to the probe as individual tokens.</param>
    /// <param name="OutputReady">Whether the generated directory or finalized archive is readable.</param>
    /// <param name="WorkingDirectory">The marker read relative to the hook process.</param>
    private sealed record HookObservation(string Label, string Output, string Format, string[] Args, bool OutputReady, string WorkingDirectory);
}
