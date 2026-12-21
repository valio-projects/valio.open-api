using System.Runtime.CompilerServices;
using NUnit.Framework;

namespace ValIO.Generators.TypeScript.Tests.TestHelpers;

/// <summary>
/// Compares generated modules with the source project's golden files regardless of the binary output path.
/// </summary>
public static class Snapshot
{
    /// <summary>Compares a generated file or updates the baseline when explicitly requested or missing.</summary>
    /// <param name="actual">The generated module text.</param>
    /// <param name="snapshotName">The path relative to the project snapshots directory, without its extension.</param>
    /// <exception cref="InvalidOperationException">The test source project cannot be located.</exception>
    /// <exception cref="AssertionException">The normalized contents differ from the baseline.</exception>
    public static void Match(string actual, string snapshotName)
    {
        var snapshotsDir = ResolveSnapshotsDir();
        var snapshotPath = Path.Combine(snapshotsDir, snapshotName + ".txt");
        Directory.CreateDirectory(Path.GetDirectoryName(snapshotPath)!);

        var update = string.Equals(
            Environment.GetEnvironmentVariable("UPDATE_SNAPSHOTS"),
            "1", StringComparison.Ordinal);

        if (update || !File.Exists(snapshotPath))
        {
            File.WriteAllText(snapshotPath, NormalizeLineEndings(actual));
            // First-write counts as a passing test — no expected file existed yet.
            Assert.Pass($"Snapshot written: {snapshotPath}");
            return;
        }

        var expected = NormalizeLineEndings(File.ReadAllText(snapshotPath));
        var actualNormalized = NormalizeLineEndings(actual);

        if (expected != actualNormalized)
        {
            Assert.Fail($"Snapshot mismatch for {snapshotName}.\n" +
                        $"Run with UPDATE_SNAPSHOTS=1 to regenerate.\n" +
                        $"--- expected ---\n{expected}\n" +
                        $"--- actual ---\n{actualNormalized}");
        }
    }

    /// <summary>Removes platform-specific line endings and trailing whitespace for stable comparisons.</summary>
    /// <param name="text">The generated or expected text.</param>
    /// <returns>The comparable module text.</returns>
    private static string NormalizeLineEndings(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd();

    /// <summary>Resolves snapshots across both in-tree and external build artifact layouts.</summary>
    /// <param name="sourceFile">The compiler-provided path to this helper.</param>
    /// <returns>The absolute baseline directory in the source checkout.</returns>
    /// <exception cref="InvalidOperationException">Neither location resolves to this test project.</exception>
    private static string ResolveSnapshotsDir([CallerFilePath] string sourceFile = "")
    {
        foreach (var start in new[] { Path.GetDirectoryName(sourceFile), AppContext.BaseDirectory })
        {
            if (string.IsNullOrEmpty(start))
                continue;
            for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "ValIO.Generators.TypeScript.Tests.csproj")))
                    return Path.Combine(dir.FullName, "__snapshots__");
        }
        throw new InvalidOperationException("Could not locate ValIO.Generators.TypeScript.Tests from " + AppContext.BaseDirectory);
    }
}
