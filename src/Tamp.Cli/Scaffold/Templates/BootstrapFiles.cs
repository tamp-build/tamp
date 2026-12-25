namespace Tamp.Cli.Scaffold.Templates;

/// <summary>
/// The repository bootstrap that <c>tamp init</c> writes (<c>tamp.sh</c>, <c>tamp.cmd</c>,
/// <c>.config/dotnet-tools.json</c>). One copy, compiled into both Tamp.Cli and Tamp.Migrate
/// (linked source), so a migrated NUKE build gets byte-for-byte the scaffold a new one does,
/// including the line-ending rules tamp#120 settled.
/// </summary>
internal static class BootstrapFiles
{
    internal static string ToolsJson(string tampVersion)
        => $$"""
        {
          "version": 1,
          "isRoot": true,
          "tools": {
            "dotnet-tamp": {
              "version": "{{tampVersion}}",
              "commands": ["dotnet-tamp"]
            }
          }
        }

        """;

    /// <summary>
    /// POSIX shim. Restores the local tool manifest so a fresh
    /// clone works without an explicit `dotnet tool restore`, then forwards
    /// args verbatim to <c>dotnet tamp</c>. It restores on every run: what is restored is kept per user, outside the
    /// repository, so no file in the repository can tell whether it is done (#242). When it is, restoring takes a few
    /// tenths of a second and no network. Its report goes nowhere, because standard output is the build's; errors are on
    /// standard error.
    /// </summary>
    /// <remarks>
    /// Always LF, whatever line endings this source file had when the CLI was
    /// compiled (a Windows checkout with <c>core.autocrlf</c> would otherwise
    /// bake CRLF into the raw literal and break bash). See tamp#120.
    /// </remarks>
    internal static string TampSh()
        => """
        #!/usr/bin/env bash
        # Tamp build-script entry point. Scaffolded by `tamp init` — safe to edit; safe to delete.
        # Restores the local tool manifest (quick when there is nothing to do), then forwards to `dotnet tamp <args>`.
        set -euo pipefail

        SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
        cd "$SCRIPT_DIR"

        if [ -f .config/dotnet-tools.json ]; then
            dotnet tool restore >/dev/null
        fi

        exec dotnet tamp "$@"
        """.ReplaceLineEndings("\n");

    /// <summary>
    /// Windows shim (cmd.exe). Mirrors <see cref="TampSh"/> behavior so
    /// adopters on Windows have the same one-line entry point.
    /// </summary>
    /// <remarks>
    /// tamp#120: cmd.exe misparses batch files that are LF-only, especially when
    /// they also contain multi-byte characters under an OEM code page such as
    /// 437 (it loses its place and runs a fragment of a later line, e.g.
    /// <c>'m' is not recognized</c>). So this shim is always CRLF, normalized
    /// here because the raw literal carries the line endings of whatever
    /// checkout the CLI was built from (LF on the ubuntu release runner), and
    /// the text must stay pure ASCII. <c>%~dp0</c> always ends in <c>\</c>, so
    /// paths are joined directly onto it with no trim.
    /// </remarks>
    internal static string TampCmd()
        => """
        @echo off
        rem Tamp build-script entry point. Scaffolded by `tamp init` - safe to edit; safe to delete.
        rem Restores the local tool manifest (quick when there is nothing to do), then forwards to `dotnet tamp <args>`.
        setlocal

        set "SCRIPT_DIR=%~dp0"

        pushd "%SCRIPT_DIR%" >nul
        if exist "%SCRIPT_DIR%.config\dotnet-tools.json" (
            dotnet tool restore >nul || exit /b 1
        )
        dotnet tamp %*
        set "EXIT=%ERRORLEVEL%"
        popd >nul
        exit /b %EXIT%

        """.ReplaceLineEndings("\r\n");
}
