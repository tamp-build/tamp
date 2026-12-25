using System.Diagnostics;
using Tamp.Tests;
using Xunit;

namespace Tamp.Cli.Tests;

/// <summary>
/// #336: the real <c>tamp</c> with a build that runs on the newest SDK (11) and starts the <c>dotnet</c> of an older one.
/// SDK 10 is the older one here, because the repository's own build needs it anyway.
/// </summary>
public sealed class OlderSdkTests(OlderSdkTests.Repository repository) : IClassFixture<OlderSdkTests.Repository>
{
    private const string Sdks = "MSBuildSDKsPath";

    [Fact]
    public void A_Project_Of_An_Older_Sdk_Builds()
    {
        using var tamp = repository.Tamp("Compile");
        Assert.True(tamp.WaitForEnd() == 0, tamp.Report);
        AssertDotnetRunSetThem(tamp);
        Assert.True(tamp.Output.Contains("SDK 10.", StringComparison.Ordinal), tamp.Report);
    }

    [Fact]
    public void No_Child_Gets_What_Dotnet_Run_Set()
    {
        using var tamp = repository.Tamp("Children");
        Assert.True(tamp.WaitForEnd() == 0, tamp.Report);
        AssertDotnetRunSetThem(tamp);
        foreach (var how in new[] { "Execute", "Capture", "ManagedProcess", "Process.Start" })
            Assert.True(tamp.Output.Contains($"{how}: sdks='' extensions='' recorded=''", StringComparison.Ordinal), $"{how}: {tamp.Report}");
    }

    [Fact]
    public void What_The_Plan_Sets_Gets_There()
    {
        using var tamp = repository.Tamp("Children");
        Assert.True(tamp.WaitForEnd() == 0, tamp.Report);
        Assert.True(tamp.Output.Contains("Plan: sdks='of the plan'", StringComparison.Ordinal), tamp.Report);
    }

    /// <summary>A value that <c>dotnet run</c> could have set itself, so only <c>tamp</c> can tell whose it is.</summary>
    [Fact]
    public void What_The_User_Set_Before_Tamp_Gets_There()
    {
        using var tamp = repository.Tamp("Children", (Sdks, repository.NewestSdks));
        Assert.True(tamp.WaitForEnd() == 0, tamp.Report);
        foreach (var how in new[] { "Execute", "Capture", "ManagedProcess", "Process.Start" })
            Assert.True(tamp.Output.Contains($"{how}: sdks='{repository.NewestSdks}' extensions='' recorded=''", StringComparison.Ordinal), $"{how}: {tamp.Report}");
    }

    /// <summary>Otherwise there was nothing to remove, and the test shows nothing.</summary>
    private void AssertDotnetRunSetThem(InterruptedBuild.Run tamp) =>
        Assert.True(tamp.Output.Contains($"At the start: sdks='{repository.NewestSdks}' extensions='{Path.GetDirectoryName(repository.NewestSdks)}'", StringComparison.Ordinal), tamp.Report);

    public sealed class Repository : IDisposable
    {
        private readonly TempDirectory _root = new();

        public Repository()
        {
            foreach (var directory in new[] { ".tamp", "build", "old" }) Directory.CreateDirectory(_root.File(directory));
            File.WriteAllText(_root.File("Directory.Build.props"), "<Project />");
            File.WriteAllText(_root.File("Directory.Build.targets"), "<Project />");
            File.WriteAllText(_root.File("old/global.json"), """{ "sdk": { "version": "10.0.100", "rollForward": "latestFeature" } }""");
            File.WriteAllText(_root.File("old/Old.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <Target Name="Say" AfterTargets="Build"><Message Importance="high" Text="SDK $(NETCoreSdkVersion)" /></Target>
                </Project>
                """);
            File.WriteAllText(_root.File("build/Build.csproj"), $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net{Environment.Version.Major}.0</TargetFramework>
                    <ImplicitUsings>enable</ImplicitUsings>
                    <UseAppHost>false</UseAppHost>
                    <UseSharedCompilation>false</UseSharedCompilation>
                  </PropertyGroup>
                  <ItemGroup><Reference Include="{ForChildProcesses.File("Tamp.Core")}" /></ItemGroup>
                </Project>
                """);
            // The build is its own child: the program that prints what it was given.
            File.WriteAllText(_root.File("build/Build.cs"), """
                using System.Diagnostics;
                using Tamp;

                class Build : TampBuild
                {
                    public static int Main(string[] args)
                    {
                        var how = args is ["print", var given] ? given : "At the start";
                        string Get(string name) => Environment.GetEnvironmentVariable(name) ?? "";
                        Console.WriteLine($"{how}: sdks='{Get("MSBuildSDKsPath")}' extensions='{Get("MSBuildExtensionsPath")}' recorded='{Get("TAMP_USER_MSBUILD_VARIABLES")}'");
                        // A service stays until it is stopped: one that has ended before it is ready has failed (#372).
                        if (how == "ManagedProcess") Thread.Sleep(TimeSpan.FromMinutes(10));
                        return how == "At the start" ? Execute<Build>(args) : 0;
                    }

                    static CommandPlan Print(string how) => new() { Executable = "dotnet", Arguments = [typeof(Build).Assembly.Location, "print", how] };

                    Target Compile => _ => _.Executes(() => new CommandPlan
                    {
                        Executable = "dotnet",
                        Arguments = ["build", "--nologo", "-p:UseSharedCompilation=false"],
                        WorkingDirectory = RootDirectory / "old",
                    });

                    Target Children => _ => _.Executes(async () =>
                    {
                        ProcessRunner.Run(Print("Execute"));
                        Console.WriteLine(ProcessRunner.Capture(Print("Capture")).StdoutText);
                        await using (var managed = await ManagedProcess.StartAsync(Print("ManagedProcess"), new ManagedProcessOptions { Kind = "printer" }))
                            while (managed.Tail.Count == 0 && !managed.HasExited) await Task.Delay(50); // what is in the tail has been printed
                        using (var started = Process.Start("dotnet", Print("Process.Start").Arguments))
                            started.WaitForExit();
                        ProcessRunner.Run(Print("Plan") with { Environment = new Dictionary<string, string> { ["MSBuildSDKsPath"] = "of the plan" } });
                    });
                }
                """);

            NewestSdks = SdksFor(_root.Path);
        }

        /// <summary>The Sdks directory of the SDK that runs the build project of a repository.</summary>
        internal static string SdksFor(string repository)
        {
            using var info = new InterruptedBuild.Run(StartInfo(repository, ["msbuild", "-getProperty:MSBuildSDKsPath", Path.Combine(repository, "build", "Build.csproj")]));
            Assert.True(info.WaitForEnd() == 0, info.Report);
            var sdks = info.Output.Trim();
            Assert.True(Directory.Exists(sdks), info.Report);
            return sdks;
        }

        /// <summary>What <c>dotnet run</c> of the SDK that runs the build sets.</summary>
        public string NewestSdks { get; }

        internal InterruptedBuild.Run Tamp(string target, params (string Name, string Value)[] environment) =>
            new(StartInfo(_root.Path, [ForChildProcesses.File("Tamp.Cli"), target], environment));

        private static ProcessStartInfo StartInfo(string directory, string[] arguments, params (string Name, string Value)[] environment)
        {
            var start = new ProcessStartInfo("dotnet", arguments)
            {
                WorkingDirectory = directory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            // `dotnet test` sets these for the tests. With a DOTNET_ROOT_X64, `dotnet run` does not set what this is about.
            foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("MSBUILD", StringComparison.OrdinalIgnoreCase) || k.StartsWith("DOTNET_ROOT_", StringComparison.Ordinal)).ToList())
                start.Environment.Remove(name);
            start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
            start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0";
            start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
            foreach (var (name, value) in environment) start.Environment[name] = value;
            return start;
        }

        public void Dispose() => _root.Dispose();
    }
}
