using System.Diagnostics;
using System.Text;
using FluentAssertions;
using Microsoft.OpenApi;
using NUnit.Framework;
using ValIO.Core.Plugins;
using ValIO.Generators.Kotlin.Options;
using ValIO.Generators.Kotlin.Tests.TestHelpers;

namespace ValIO.Generators.Kotlin.Tests.Integration;

/// <summary>Compiles generated suspend clients and runs an OkHttp interceptor and loopback HTTP server.</summary>
[TestFixture]
[Category("NativeIntegration")]
[NonParallelizable]
public sealed class GeneratedKotlinClientNativeTests
{
    /// <summary>Checks both diagnostic modes against the same embedded contract and Kotlin serialization plugin.</summary>
    /// <returns>The asynchronous generation, compilation and execution.</returns>
    [Test]
    public async Task GeneratedClientPreservesWireValuesAndNativeCauses()
    {
        var java = Environment.GetEnvironmentVariable("VALIO_KOTLIN_JAVA");
        var compiler = Environment.GetEnvironmentVariable("VALIO_KOTLIN_COMPILER_CLASSPATH");
        var runtime = Environment.GetEnvironmentVariable("VALIO_KOTLIN_CLASSPATH");
        var plugin = Environment.GetEnvironmentVariable("VALIO_KOTLIN_SERIALIZATION_PLUGIN");
        if (string.IsNullOrWhiteSpace(java) || string.IsNullOrWhiteSpace(compiler) ||
            string.IsNullOrWhiteSpace(runtime) || string.IsNullOrWhiteSpace(plugin))
        {
            Assert.Ignore("Configure VALIO_KOTLIN_JAVA, VALIO_KOTLIN_COMPILER_CLASSPATH, VALIO_KOTLIN_CLASSPATH and VALIO_KOTLIN_SERIALIZATION_PLUGIN to run the native client.");
            return;
        }

        foreach (var path in compiler.Split(Path.PathSeparator).Concat(runtime.Split(Path.PathSeparator)).Append(java).Append(plugin))
            File.Exists(path).Should().BeTrue("the configured compiler, plugin and dependency files must exist: {0}", path);

        var assembly = typeof(GeneratedKotlinClientNativeTests).Assembly;
        var contract = SourceResource.Read(assembly, "ValIO.Tests.Kotlin.contract.json");
        await using var input = new MemoryStream(Encoding.UTF8.GetBytes(contract));
        var parsed = await OpenApiDocument.LoadAsync(input, "json");
        parsed.Document.Should().NotBeNull();
        (parsed.Diagnostic?.Errors.Select(error => error.Message) ?? []).Should().BeEmpty();

        using var harness = new KotlinPipelineTestHarness();
        var workspace = Path.Combine(Path.GetTempPath(), $"valio-kotlin-client-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workspace);
        var passed = false;
        try
        {
            var sources = new List<string>();
            foreach (var enabled in new[] { false, true })
            {
                var package = enabled ? "audit.enabled" : "audit.disabled";
                var context = await harness.RunAsync(parsed.Document!, new KotlinGenerationOptions
                {
                    Package = package, TransportDiagnostics = enabled
                });
                var directory = Directory.CreateDirectory(Path.Combine(workspace, package)).FullName;
                foreach (var file in context.GeneratedFiles.Where(file => file.RelativePath.EndsWith(".kt", StringComparison.Ordinal)))
                {
                    var path = Path.Combine(directory, Path.GetFileName(file.RelativePath));
                    await File.WriteAllTextAsync(path, file.Content, new UTF8Encoding(false));
                    sources.Add(path);
                }
            }

            var consumer = Path.Combine(workspace, "Audit.kt");
            await File.WriteAllTextAsync(consumer, SourceResource.Read(assembly, "ValIO.Tests.Kotlin.Audit.kt"), new UTF8Encoding(false));
            sources.Add(consumer);
            var jar = Path.Combine(workspace, "audit.jar");
            await RunJava(java, workspace, [
                "-cp", compiler, "org.jetbrains.kotlin.cli.jvm.K2JVMCompiler", "-no-stdlib", "-no-reflect",
                "-jvm-target", "17", $"-Xplugin={plugin}", "-classpath", runtime, "-d", jar, .. sources
            ]);
            await RunJava(java, workspace, ["-cp", jar + Path.PathSeparator + runtime, "AuditKt"]);
            passed = true;
        }
        finally
        {
            if (passed) Directory.Delete(workspace, recursive: true);
            else TestContext.Out.WriteLine($"Generated Kotlin client integration retained at {workspace}");
        }
    }

    /// <summary>Runs a bounded compiler or consumer process and captures the full native diagnostic stream.</summary>
    /// <param name="java">The JDK executable.</param>
    /// <param name="workspace">The isolated source and output directory.</param>
    /// <param name="arguments">The unquoted compiler or application arguments.</param>
    /// <returns>The asynchronous process completion and exit status assertions.</returns>
    private static async Task RunJava(string java, string workspace, IReadOnlyList<string> arguments)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(java)
            {
                WorkingDirectory = workspace,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            }
        };
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        process.Start().Should().BeTrue();
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            Assert.Fail($"Kotlin native process timed out in {workspace}\n{await output}\n{await errors}");
        }
        TestContext.Out.WriteLine(await output);
        process.ExitCode.Should().Be(0, "native Kotlin execution must succeed in {0}\n{1}\n{2}", workspace, await output, await errors);
    }
}
