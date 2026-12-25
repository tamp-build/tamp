using System.Diagnostics;
using System.Reflection;
using Tamp.Cli.Scaffold.Commands;

namespace Tamp.Cli;

/// <summary>
/// Tamp global-tool entry point. Locates a build project in the current
/// working tree (or an ancestor) and forwards the invocation to it via
/// <c>dotnet run</c>. The build project itself is a regular .NET console
/// project that calls <see cref="Tamp.TampBuild.Execute{T}"/>.
/// </summary>
internal static class Program
{
    private const int ExitNoBuildProject = 2;
    private const int ExitDispatchFailed = 3;
    private const int InterruptedExitCode = 130; // 128 + SIGINT

    public static int Main(string[] args)
    {
        if (OperatingSystem.IsWindows() && args is [ConsoleInterrupt.Verb, var processId]) return ConsoleInterrupt.Run(processId);

        // Built-in informational flags handled here, not delegated.
        if (args.Length == 1 && (args[0] == "--version" || args[0] == "-v"))
        {
            Console.WriteLine($"tamp {MigrateForwarder.PackageVersion}");
            return 0;
        }
        if (args.Length == 1 && (args[0] == "--help" || args[0] == "-h"))
        {
            PrintHelp(Console.Out, ToolCommandName);
            return 0;
        }

        // Built-in subcommands handled by the CLI itself (no build-project dispatch).
        // `init` scaffolds a new Build.cs into the current directory — by design it runs
        // BEFORE a build project exists, so the BuildProjectLocator-based forwarder is
        // skipped.
        if (args.Length > 0 && args[0] == "init")
        {
            var initArgs = new string[args.Length - 1];
            System.Array.Copy(args, 1, initArgs, 0, initArgs.Length);
            return InitCommand.Run(initArgs);
        }

        // `tamp migrate nuke ...` (ADR 0021): forwarded to the separate Tamp.Migrate tool, which carries Roslyn.
        if (args.Length > 0 && args[0] == "migrate")
            return MigrateForwarder.Run(args[1..]);

                // `tamp mcp` (#22) — start the MCP control-surface server over stdio. It introspects
        // and drives the build project (found the same way as normal dispatch).
        if (args.Length > 0 && args[0] == "mcp")
        {
            var mcpBuildProject = BuildProjectLocator.Locate(Environment.CurrentDirectory);
            if (mcpBuildProject is null)
            {
                Console.Error.WriteLine("tamp: no build project found for the mcp server.");
                return ExitNoBuildProject;
            }
            return Mcp.TampMcpServer.RunAsync(mcpBuildProject).GetAwaiter().GetResult();
        }

        var cwd = Environment.CurrentDirectory;
        var buildProject = BuildProjectLocator.Locate(cwd);
        if (buildProject is null)
        {
            Console.Error.WriteLine("tamp: no build project found.");
            Console.Error.WriteLine();
            Console.Error.WriteLine("Looked for one of:");
            Console.Error.WriteLine("  build/Build.csproj   build/_build.csproj   build/build.csproj");
            Console.Error.WriteLine("  _build/...           .tamp/build/...");
            Console.Error.WriteLine("  (or any folder above) containing a single .csproj");
            Console.Error.WriteLine();
            Console.Error.WriteLine("To bootstrap, create build/Build.csproj referencing Tamp.Core,");
            Console.Error.WriteLine("derive a class from TampBuild, and call Execute<T>(args) from Main.");
            return ExitNoBuildProject;
        }

        // For a person who waits while the build compiles, and never in what a program reads (#238): stdout is the
        // build's, JSON perhaps, and some callers take any text on stderr for a failure.
        if (!Console.IsErrorRedirected) Console.Error.WriteLine($"tamp: dispatching to {buildProject}");

        if (ExecutableLocator.Current.ResolveDotnet() is not { } dotnet)
        {
            Console.Error.WriteLine($"tamp: {Mcp.BuildProjectInvoker.DotnetNotFound}");
            return ExitDispatchFailed;
        }
        ProcessStartInfo Dotnet(IEnumerable<string> arguments)
        {
            var psi = new ProcessStartInfo(dotnet, arguments) { UseShellExecute = false };
            SdkVariables.Record(psi.Environment);
            return psi;
        }

        try
        {
            // `dotnet run` prints the warnings of the compile on stdout, before the build's JSON (#332). So compile first,
            // with that output on stderr. Not with `dotnet build`: it prints a summary when there is nothing to say, too.
            var json = PrintsJson(args);
            var ended = json
                ? ForegroundProcess.Run(Dotnet(["msbuild", buildProject, "-restore", "-nologo", "-nodeReuse:false", "-tl:off", "-verbosity:quiet"]), Console.Error)
                : null;
            if (!json || ended is { ExitCode: 0, Interrupted: false })
                ended = ForegroundProcess.Run(Dotnet(["run", .. json ? ["--no-build"] : Array.Empty<string>(), "--project", buildProject, "--", .. args]));
            else if (ended is { ExitCode: 0 })
                ended = new(InterruptedExitCode, Interrupted: true); // the compile had just ended, and there was no build

            if (ended is not { } build)
            {
                Console.Error.WriteLine("tamp: failed to start dotnet.");
                return ExitDispatchFailed;
            }
            if (build is { ExitCode: not 0, Interrupted: false }
                && RestoreDowngradeDiagnostic.TryDescribe(buildProject) is { } diagnostic)
            {
                // #119: a satellite built against a newer Tamp.Core fails restore with NU1605.
                // Say which package needs which version, instead of leaving raw NuGet output.
                Console.Error.WriteLine();
                Console.Error.WriteLine(diagnostic);
            }
            return build.ExitCode;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"tamp: dispatch failed — {ex.Message}");
            return ExitDispatchFailed;
        }
    }

    /// <summary>
    /// Whether the build is asked for JSON on standard output: <c>--format json</c> or <c>--reporter json</c>, also with
    /// <c>=</c>, read as <c>TampBuild.ParseInvocation</c> reads them.
    /// </summary>
    internal static bool PrintsJson(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
            foreach (var option in new[] { "--format", "--reporter" })
            {
                var value = args[i] == option && i + 1 < args.Count ? args[i + 1]
                    : args[i].StartsWith(option + "=", StringComparison.Ordinal) ? args[i][(option.Length + 1)..] : "";
                if (value.Trim().Equals("json", StringComparison.OrdinalIgnoreCase)) return true;
            }
        return false;
    }

    /// <summary>The command of the package this was built for (CliFlavor in the project file): <c>tamp</c> or <c>dotnet-tamp</c>.</summary>
    private static string ToolCommandName
        => typeof(Program).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "ToolCommandName").Value!;

    internal static void PrintHelp(TextWriter writer, string toolCommandName)
    {
        var (tamp, package) = toolCommandName == "dotnet-tamp" ? ("dotnet tamp", "dotnet-tamp") : ("tamp", "Tamp.Cli");
        void Usage(string arguments, string what) => writer.WriteLine($"  {$"{tamp} {arguments}",-50}  {what}");

        writer.WriteLine("tamp — small-core, plugin-driven build automation framework");
        writer.WriteLine();
        writer.WriteLine("USAGE:");
        Usage("init [--solution <path>] [--dry-run]", "scaffold Build.cs into the current dir");
        Usage("mcp", "start the MCP control-surface server (stdio)");
        Usage("migrate nuke [--dry-run] [--verify]", "convert a NUKE build to Tamp (preview; downloads and runs Tamp.Migrate)");
        writer.WriteLine($"  {tamp} <target> [--dry-run | --plan | --list | --list-tree] [--<param> <value>]");
        writer.WriteLine($"  {tamp} --version | --help");
        writer.WriteLine();
        writer.WriteLine("INSTALL:");
        writer.WriteLine($"  dotnet tool install --global {package}         (or --local, with a tool manifest)");
        writer.WriteLine();
        writer.WriteLine("FLAGS:");
        writer.WriteLine("  --dry-run            Print every CommandPlan that would run; execute nothing.");
        writer.WriteLine("  --plan               Render the target dependency graph; execute nothing.");
        writer.WriteLine("  --list               List top-level targets (or all, if none are marked).");
        writer.WriteLine("  --list-tree          List targets with their dependencies.");
        writer.WriteLine("  --all                Used with --list / --list-tree: show internal targets too.");
        writer.WriteLine("  --verbosity <level>  quiet | minimal | normal | verbose | diagnostic");
        writer.WriteLine("  --quiet | --verbose  Shortcuts for --verbosity quiet | --verbosity verbose");
        writer.WriteLine();
        writer.WriteLine("Tamp locates a build project under build/, _build/, or .tamp/build/ in the");
        writer.WriteLine("current working tree (or an ancestor) and forwards the invocation to it.");
        writer.WriteLine();
        writer.WriteLine("Documentation: https://github.com/tamp-build/tamp");
    }
}
