using System.Collections.Generic;
using System.IO;
using System.Linq;
using Tamp.Scaffold;

namespace Tamp.Cli.Scaffold;

/// <summary>
/// Outcome of a single <see cref="FileSpec"/> write attempt by <see cref="ScaffoldRunner"/>.
/// </summary>
public enum FileWriteOutcome
{
    /// <summary>File was written (didn't exist before).</summary>
    Written,
    /// <summary>File already existed and <see cref="WriteMode.SkipIfExists"/> told the runner to leave it.</summary>
    Skipped,
    /// <summary>Would-write under <c>--dry-run</c>; nothing touched on disk.</summary>
    Planned,
    /// <summary>File existed but <c>--force</c> was set; the runner replaced it. TAM-125.</summary>
    Overwritten,
}

/// <summary>One row in the runner's report.</summary>
public sealed record FileWriteResult(AbsolutePath Path, FileWriteOutcome Outcome);

/// <summary>
/// Applies a sequence of <see cref="FileSpec"/>s to the filesystem, honoring
/// each spec's <see cref="WriteMode"/>. Returns a per-file outcome list.
/// </summary>
public sealed class ScaffoldRunner
{
    private readonly bool _dryRun;
    private readonly bool _force;
    public ScaffoldRunner(bool dryRun = false, bool force = false)
    {
        _dryRun = dryRun;
        _force = force;
    }

    public IReadOnlyList<FileWriteResult> Run(IEnumerable<FileSpec> specs)
    {
        var files = specs.ToList();
        Check(files);

        var results = new List<FileWriteResult>();
        foreach (var spec in files)
        {
            var exists = File.Exists(spec.Path.Value);

            if (exists && spec.Mode == WriteMode.SkipIfExists)
            {
                results.Add(new FileWriteResult(spec.Path, FileWriteOutcome.Skipped));
                continue;
            }

            if (_dryRun)
            {
                results.Add(new FileWriteResult(spec.Path, FileWriteOutcome.Planned));
                continue;
            }

            var parent = Path.GetDirectoryName(spec.Path.Value);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            File.WriteAllText(spec.Path.Value, spec.Content);

            if (spec.Executable && !System.OperatingSystem.IsWindows())
            {
                // 0755 — owner rwx, group/other rx. POSIX-only; no-op on Windows
                // because shell scripts there execute via the .cmd extension association.
                File.SetUnixFileMode(spec.Path.Value,
                    System.IO.UnixFileMode.UserRead | System.IO.UnixFileMode.UserWrite | System.IO.UnixFileMode.UserExecute
                  | System.IO.UnixFileMode.GroupRead | System.IO.UnixFileMode.GroupExecute
                  | System.IO.UnixFileMode.OtherRead | System.IO.UnixFileMode.OtherExecute);
            }

            // When --force overwrote an existing file, report it distinctly so
            // adopters can see what was replaced vs. what was new.
            results.Add(new FileWriteResult(spec.Path,
                exists && _force ? FileWriteOutcome.Overwritten : FileWriteOutcome.Written));
        }
        return results;
    }

    // All of them before the first is written: a refusal leaves nothing behind (#242).
    private void Check(List<FileSpec> files)
    {
        if (files.Find(f => f.Mode == WriteMode.Merge) is { } merge)
            throw new System.NotSupportedException(
                $"FileSpec.Mode = Merge is reserved for v0.2.0+; spec at '{merge.Path}' cannot be applied by v0.1.0.");

        var inTheWay = files.Where(f => f.Mode == WriteMode.Create && !_force && File.Exists(f.Path.Value)).Select(f => $"'{f.Path.Value}'").ToList();
        if (inTheWay.Count > 0)
            throw new System.IO.IOException(
                $"Refusing to overwrite existing file{(inTheWay.Count > 1 ? "s" : "")} {string.Join(", ", inTheWay)}. Nothing was written. Pass --force to override.");
    }
}
