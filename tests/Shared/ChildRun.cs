using System.Diagnostics;
using System.Text;

namespace Tamp.Tests;

/// <summary>
/// Runs a real command to its end and keeps what it printed. Each stream is read on a thread of its own, not by the thread
/// pool, which on a busy machine can be too late (#319).
/// </summary>
internal sealed class ChildRun
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(5);

    private readonly string? _hang;

    private ChildRun(int? exitCode, string stdout, string stderr, TimeSpan elapsed, string? hang) =>
        (ExitCode, Stdout, Stderr, Elapsed, _hang) = (exitCode, stdout, stderr, elapsed, hang);

    /// <summary>Null if it had not ended after five minutes and was killed.</summary>
    public int? ExitCode { get; }

    public string Stdout { get; }

    public string Stderr { get; }

    public TimeSpan Elapsed { get; }

    /// <summary>What a failed assertion prints.</summary>
    public string Report =>
        $"""
        exit code {ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none (killed)"} after {Elapsed.TotalSeconds:0.000} s
        --- stdout
        {Stdout}
        --- stderr
        {Stderr}
        {_hang ?? "---"}
        """;

    public static ChildRun Of(CommandPlan plan) => Of(plan.Executable, plan.Arguments, plan.WorkingDirectory, plan.Environment);

    public static ChildRun Of(string executable, IEnumerable<string> arguments, string? directory, IReadOnlyDictionary<string, string>? environment = null)
    {
        var start = new ProcessStartInfo(executable, arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = directory ?? "",
        };
        // Otherwise a build server or node that the command starts keeps its output open after it has ended.
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        start.Environment["UseSharedCompilation"] = "false";
        foreach (var (name, value) in environment ?? new Dictionary<string, string>()) start.Environment[name] = value;

        var watch = new HangWatch();
        using var process = Process.Start(start)!;
        var (stdout, stderr) = (new StringBuilder(), new StringBuilder());
        var readers = new[] { Read(process.StandardOutput, stdout), Read(process.StandardError, stderr) };
        var ended = process.WaitForExit(Limit);
        var hang = ended ? null : watch.Report(process.Id);
        if (!ended) process.Kill(entireProcessTree: true);
        foreach (var reader in readers) reader.Join(TimeSpan.FromSeconds(30));
        return new ChildRun(ended ? process.ExitCode : null, Text(stdout), Text(stderr), watch.Elapsed, hang);
    }

    private static Thread Read(StreamReader from, StringBuilder to)
    {
        var thread = new Thread(() =>
        {
            try
            {
                while (from.ReadLine() is { } line)
                    lock (to) to.AppendLine(line);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { /* the report shows what there was */ }
        }) { IsBackground = true };
        thread.Start();
        return thread;
    }

    private static string Text(StringBuilder read)
    {
        lock (read) return read.ToString();
    }
}
