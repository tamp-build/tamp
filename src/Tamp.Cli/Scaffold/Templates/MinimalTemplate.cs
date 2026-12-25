using System.Collections.Generic;
using Tamp.Scaffold;

namespace Tamp.Cli.Scaffold.Templates;

/// <summary>
/// The v0.1.0 minimal scaffold. Writes <c>build/Build.cs</c>,
/// <c>build/Build.csproj</c>, and <c>.config/dotnet-tools.json</c> (if absent).
/// Embedded into the CLI binary so the on-ramp works offline.
/// </summary>
public sealed class MinimalTemplate : IScaffoldTemplate
{
    public string Name => "minimal";
    public string Description => "Minimal .NET solution scaffold: Build.cs with Clean / Restore / Compile / Test targets.";
    public string MinimumTampCoreVersion => "1.3.0";

    public IEnumerable<FileSpec> Render(ScaffoldContext ctx) => BuildScaffold.Files(ctx, RenderBuildCs(ctx));

    internal static string RenderBuildCs(ScaffoldContext ctx)
    {
        var shared = SharedTargets.For(ctx.SettingsStyle);
        return BuildScaffold.BuildCs(ctx, shared, BuildScaffold.ArtifactsPath, $$"""
            {{shared.TestSolution}}

                Target Default => _ => _
                    .Default()
                    .DependsOn(Compile);
            """);
    }

    /// <summary>
    /// Renders <c>build/Build.csproj</c>. Shared by <see cref="LibraryTemplate"/> and
    /// <see cref="MonorepoTemplate"/> — neither has its own, so this is the single place
    /// the generated build project's properties are decided.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>Nullable</c> and <c>ImplicitUsings</c> are both <c>enable</c> deliberately
    /// (tamp#174). Tamp's own <c>build/Build.csproj</c> does not set them either — it
    /// inherits both from the repo's <c>Directory.Build.props</c> — and the Build.cs this
    /// template renders was derived from that codebase, so it is written in nullable style
    /// (<c>[Solution] readonly Solution Solution = null!;</c>). A consumer repo has no such
    /// props file, so without these two properties the scaffold hands them nullable-style
    /// code with no nullable context: any <c>?</c> annotation they add raises CS8632, and
    /// any <c>System</c> type they reference raises CS0246.
    /// </para>
    /// <para>
    /// The project imports the SDK explicitly so that it can switch off the repository's
    /// <c>Directory.Build.props</c>, <c>Directory.Build.targets</c> and <c>Directory.Packages.props</c>
    /// first (#272); in a <c>&lt;Project Sdk="..."&gt;</c> the props are already imported when the first
    /// property is read. Turning off <c>ManagePackageVersionsCentrally</c> alone is not enough: an analyzer
    /// that the repository references without a version, as Central Package Management requires, then fails
    /// restore with NU1015.
    /// </para>
    /// <para>
    /// <c>RollForward</c> as in the tools themselves (#240): <c>dotnet run</c> starts a net10.0 program on .NET 10 only,
    /// so on a machine with nothing but the .NET 11 SDK the build compiled and did not start. With .NET 10 installed, it
    /// still runs on that.
    /// </para>
    /// <para>
    /// Deliberately NOT retrofitted to existing repos: this file is
    /// <see cref="WriteMode.Create"/>, so an already-scaffolded build keeps its own csproj.
    /// </para>
    /// </remarks>
    internal static string RenderBuildCsproj(ScaffoldContext ctx)
        => $$"""
        <Project>
          <!--
            The build script stands apart from the projects it builds: it does not use the repository's
            Directory.Build.props, Directory.Build.targets or Directory.Packages.props. Package versions go
            in this file. Remove a line below to share that file with the rest of the repository.
          -->
          <PropertyGroup>
            <ImportDirectoryBuildProps>false</ImportDirectoryBuildProps>
            <ImportDirectoryBuildTargets>false</ImportDirectoryBuildTargets>
            <ImportDirectoryPackagesProps>false</ImportDirectoryPackagesProps>
          </PropertyGroup>
          <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />

          <PropertyGroup>
            <OutputType>Exe</OutputType>
            <TargetFramework>net10.0</TargetFramework>
            <!-- Run on a newer .NET where .NET 10 is not installed. -->
            <RollForward>Major</RollForward>
            <Nullable>enable</Nullable>
            <ImplicitUsings>enable</ImplicitUsings>
            <IsPackable>false</IsPackable>
            <RootNamespace>Build</RootNamespace>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="Tamp.Core" Version="{{ctx.TampCoreVersion}}" />
            <PackageReference Include="Tamp.NetCli.V10" Version="{{ctx.TampCoreVersion}}" />
          </ItemGroup>

          <Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" />
        </Project>

        """;

    internal static string RenderToolsJson(ScaffoldContext ctx) => BootstrapFiles.ToolsJson(ctx.TampCoreVersion);

    /// <inheritdoc cref="BootstrapFiles.TampSh"/>
    internal static string RenderTampSh() => BootstrapFiles.TampSh();

    /// <inheritdoc cref="BootstrapFiles.TampCmd"/>
    internal static string RenderTampCmd() => BootstrapFiles.TampCmd();
}
