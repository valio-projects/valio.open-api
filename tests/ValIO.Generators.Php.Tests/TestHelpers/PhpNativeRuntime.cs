using System.Diagnostics;
using FluentAssertions;
using NUnit.Framework;
using ValIO.Core.Plugins;

namespace ValIO.Generators.Php.Tests.TestHelpers;

/// <summary>Runs a PHP consumer fixture against generated files and the configured Composer Guzzle autoloader.</summary>
internal static class PhpNativeRuntime
{
    /// <summary>Executes a consumer fixture in an isolated temporary output directory.</summary>
    /// <param name="fixture">The file name of the PHP consumer fixture.</param>
    /// <param name="files">The generated sources to materialize.</param>
    /// <returns>A task that completes after PHP and its assertions exit.</returns>
    /// <exception cref="OperationCanceledException">The PHP process exceeded the 30-second timeout.</exception>
    internal static async Task RunAsync(string fixture, IReadOnlyList<GeneratedFile> files)
    {
        var autoload = Environment.GetEnvironmentVariable("VALIO_PHP_GUZZLE_AUTOLOAD");
        if (string.IsNullOrWhiteSpace(autoload))
            Assert.Ignore("Set VALIO_PHP_GUZZLE_AUTOLOAD to the Composer autoloader containing Guzzle.");

        var directory = Directory.CreateTempSubdirectory("valio-php-");
        try
        {
            foreach (var file in files)
            {
                var path = Path.Combine(directory.FullName, file.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, file.Content);
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = Environment.GetEnvironmentVariable("VALIO_PHP_EXECUTABLE") ?? "php",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Integration", fixture));
            startInfo.ArgumentList.Add(Path.GetFullPath(autoload!));
            startInfo.ArgumentList.Add(directory.FullName);
            using var process = Process.Start(startInfo)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
                throw;
            }

            process.ExitCode.Should().Be(0, "the native Guzzle fixture must pass ({0}{1})", await stdout, await stderr);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
