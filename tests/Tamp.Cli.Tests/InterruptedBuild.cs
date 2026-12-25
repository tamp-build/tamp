using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Tamp.Tests;
using Xunit;

namespace Tamp.Cli.Tests;

/// <summary>A repository with a real build project, compiled once; the tests start it through the real <c>tamp</c> command.</summary>
public sealed class InterruptedBuild : IDisposable
{
    /// <summary>The exit code the build's <c>Main</c> makes of 130 (SIGINT) and 143 (SIGTERM): only the build itself can have chosen it.</summary>
    public const int OwnCodeForSigInt = 77, OwnCodeForSigTerm = 78;

    /// <summary>The exit code of the build's own Ctrl+Break handler (Tamp has none), a while after the event.</summary>
    public const int OwnCodeForCtrlBreak = 79;

    private static readonly TimeSpan Limit = HangWatch.Guard;
    private readonly string _root = Directory.CreateTempSubdirectory("tamp-interrupt-").FullName;

    public InterruptedBuild()
    {
        var build = Directory.CreateDirectory(Path.Combine(_root, "build")).FullName;
        Directory.CreateDirectory(Path.Combine(_root, ".tamp"));
        File.WriteAllText(Path.Combine(_root, "Directory.Build.props"), "<Project />");
        File.WriteAllText(Path.Combine(_root, "Directory.Build.targets"), "<Project />");
        File.WriteAllText(Path.Combine(build, "Build.csproj"), $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net{Environment.Version.Major}.0</TargetFramework>
                <ImplicitUsings>enable</ImplicitUsings>
                <UseAppHost>false</UseAppHost>
                <UseSharedCompilation>false</UseSharedCompilation>
              </PropertyGroup>
              <ItemGroup><Reference Include="{typeof(TampBuild).Assembly.Location}" /></ItemGroup>
              <!-- Something to interrupt before the build itself runs. -->
              <Target Name="Slow" BeforeTargets="CoreCompile;CopyFilesToOutputDirectory" Condition="'$(SLOW_COMPILE)' != ''">
                <WriteLinesToFile File="$(SLOW_COMPILE)" Lines="compiling" /><!-- `dotnet run` does not print messages -->
                <Exec Command="sleep 40" />
              </Target>
            </Project>
            """);
        File.WriteAllText(Path.Combine(build, "Build.cs"), $$"""
            using System.Runtime.InteropServices;
            using Tamp;

            class Build : TampBuild
            {
                public static int Main(string[] args)
                {
                    Console.WriteLine($"BUILD PID {Environment.ProcessId}.");
                    using var ctrlBreak = !OperatingSystem.IsWindows() ? null : PosixSignalRegistration.Create(PosixSignal.SIGQUIT, _ =>
                    {
                        Thread.Sleep(2000);
                        Console.WriteLine("CTRL+BREAK HANDLED.");
                        Environment.Exit({{OwnCodeForCtrlBreak}});
                    });
                    var code = Execute<Build>(args);
                    Console.WriteLine($"BUILD ENDS WITH {code}.");
                    return code switch { 130 => {{OwnCodeForSigInt}}, 143 => {{OwnCodeForSigTerm}}, _ => code };
                }

                Target Hang => _ => _.Executes(async ct =>
                {
                    Console.Error.WriteLine("RUNNING."); // with --reporter json, a target has no standard output
                    if (Environment.GetEnvironmentVariable("RAISE") is { } control) GenerateConsoleCtrlEvent(uint.Parse(control), 0);
                    await Task.Delay(TimeSpan.FromMinutes(10), ct); // longer than a test waits: only an interrupt ends it
                });

                Target Cleanup => _ => _.DependsOn(nameof(Hang)).AssuredAfterFailure().Executes(async ct =>
                {
                    Console.Error.WriteLine("CLEANUP STARTS.");
                    // Long enough that a process that does not wait for the build is gone well before the end of it.
                    await Task.Delay(TimeSpan.FromSeconds(Environment.GetEnvironmentVariable("LONG_CLEANUP") is null ? 2 : 600), ct);
                    Console.Error.WriteLine("CLEANUP DONE.");
                });

                [DllImport("kernel32.dll")] static extern bool GenerateConsoleCtrlEvent(uint control, uint group);
            }
            """);

        using var compile = new Run(StartInfo("dotnet", ["build", build, "--nologo"]));
        var code = compile.WaitForEnd();
        Assert.True(code == 0, $"The build project of the test did not compile: {compile.Report}");
    }

    /// <summary>The tamp command as this test project has it, asked for the cleanup target (and so for the hanging one).</summary>
    private static string[] Tamp => [Path.Combine(AppContext.BaseDirectory, "Tamp.Cli.dll"), "Cleanup"];

    /// <summary>
    /// <c>tamp Cleanup</c> on a new Windows console, where the build raises <paramref name="control"/> itself: the event
    /// goes to everything on that console, and only that.
    /// </summary>
    internal Run StartOnConsoleThatGets(int control, params string[] options)
    {
        // "Ignore Ctrl+C" is inherited, and whatever started the tests may have set it: then nothing would be tested.
        Assert.True(SetConsoleCtrlHandler(0, false));
        return Start(options, ("RAISE", control.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCtrlHandler(nint handler, bool add);

    /// <summary><c>tamp Cleanup</c>.</summary>
    internal Run Start(params (string Name, string Value)[] environment) => Start([], environment);

    private Run Start(string[] options, params (string Name, string Value)[] environment) => new(StartInfo("dotnet", [.. Tamp, .. options], environment));

    /// <summary><c>tamp Cleanup</c> with <paramref name="options"/>, once its <c>dotnet</c> is compiling, which then takes a while.</summary>
    internal Run StartAndWaitForTheCompile(params string[] options)
    {
        var compiling = Path.Combine(_root, $"compiling-{Guid.NewGuid():N}");
        var tamp = Start(options, ("SLOW_COMPILE", compiling));
        tamp.WaitUntil(() => File.Exists(compiling), "start the compile");
        return tamp;
    }

    /// <summary><c>tamp Cleanup</c> in a session, and so a process group, of its own; its pid is the group's id.</summary>
    internal Run StartInOwnGroup() => new(StartInfo("/usr/bin/setsid", ["dotnet", .. Tamp]));

    /// <summary>The same as the foreground job of a pseudo-terminal (<c>exec</c>: no shell in between, which Ctrl+C would end too); what is written to its standard input is typed there.</summary>
    internal Run StartOnTerminal(params (string Name, string Value)[] environment) => StartOnTerminal("", environment);

    internal Run StartOnTerminal(string options, params (string Name, string Value)[] environment) =>
        new(StartInfo("/usr/bin/script", ["-qec", $"exec dotnet '{Tamp[0]}' {Tamp[1]} {options}", "/dev/null"], environment));

    private ProcessStartInfo StartInfo(string program, IEnumerable<string> arguments, params (string Name, string Value)[] environment)
    {
        var start = new ProcessStartInfo(program, arguments)
        {
            WorkingDirectory = _root,
            UseShellExecute = false,
            CreateNoWindow = true, // on Windows: a console of its own, which console control events do not leave
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        // `dotnet test` sets some of these for its own MSBuild, and a server or node that stays would hold the output open.
        foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("MSBUILD", StringComparison.OrdinalIgnoreCase)).ToList())
            start.Environment.Remove(name);
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        foreach (var (name, value) in environment) start.Environment[name] = value;
        return start;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* a scanner may still have a file open */ }
    }

    /// <summary>One started process and everything it and its children have printed.</summary>
    internal sealed class Run : IDisposable
    {
        private readonly Process _process;
        private readonly StringBuilder _output = new(); // both streams, a line at a time as they come
        private readonly HangWatch _watch = new();
        private readonly Thread[] _readers;

        public Run(ProcessStartInfo start)
        {
            _process = new Process { StartInfo = start };
            _process.Start();
            // Not BeginOutputReadLine: it needs the thread pool, and on Windows holds a thread of it per stream (#319).
            _readers = [Read(_process.StandardOutput), Read(_process.StandardError)];
        }

        public int Pid => _process.Id;

        public string Output { get { lock (_output) return _output.ToString(); } }

        /// <summary>What a failed assertion prints.</summary>
        public string Report => ProcessReport.Of(_process.HasExited ? _process.ExitCode : null, Output, "(with stdout)", _watch.Elapsed);

        /// <summary>The same with the processes that are running, for when it took too long.</summary>
        private string HangReport => $"{Report}{Environment.NewLine}{_watch.Report(Pid)}";

        private Thread Read(StreamReader from)
        {
            var reader = new Thread(() =>
            {
                try
                {
                    while (from.ReadLine() is { } line)
                        lock (_output) _output.Append(line).Append('\n');
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { /* disposed of while it ran */ }
            }) { IsBackground = true };
            reader.Start();
            return reader;
        }

        /// <summary>Wait until <paramref name="text"/> has been printed.</summary>
        public void WaitFor(string text) => WaitUntil(() => Output.Contains(text, StringComparison.Ordinal), $"print '{text}'");

        /// <summary>Wait until <paramref name="done"/>. The limit only ends a test that has failed.</summary>
        public void WaitUntil(Func<bool> done, string what)
        {
            var waited = Stopwatch.StartNew();
            while (!done())
            {
                Assert.False(_process.HasExited, $"It ended and did not {what}: {Report}");
                if (waited.Elapsed >= Limit) Assert.Fail($"It did not {what}: {HangReport}");
                Thread.Sleep(20);
            }
        }

        public void Type(char key)
        {
            _process.StandardInput.Write(key);
            _process.StandardInput.Flush();
        }

        public void Signal(int signal) => Assert.Equal(0, SysKill(Pid, signal));

        public void SignalGroup(int signal) => Assert.Equal(0, SysKill(-Pid, signal));

        /// <summary>Wait for the process and the end of its output; its exit code.</summary>
        public int WaitForEnd()
        {
            if (!_process.WaitForExit(Limit)) Assert.Fail($"It did not end: {HangReport}");
            if (!_readers.All(r => r.Join(Limit))) Assert.Fail($"It ended and its output did not: {HangReport}");
            return _process.ExitCode;
        }

        /// <summary>The build process says its pid; whether that process is gone.</summary>
        public bool BuildIsGone()
        {
            var pid = int.Parse(Regex.Match(Output, @"BUILD PID (\d+)\.", RegexOptions.None, TimeSpan.FromSeconds(5)).Groups[1].Value);
            try
            {
                using var build = Process.GetProcessById(pid);
                return build.HasExited;
            }
            catch (ArgumentException) { return true; }
        }

        public void Dispose()
        {
            try { _process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { /* it has ended */ }
            _process.Dispose();
        }

        [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
        private static extern int SysKill(int pid, int signal);
    }
}
