# Captured SARIF samples

Real tool output, used by `SarifEffectiveLevelTests`, `SarifSuppressionTests` and
`Tamp.Security.Pipeline.Tests`.

- `opengrep-1.30.0.sarif`: `opengrep scan --config rules.yml --sarif` (v1.30.0) over one C# file with
  three demo rules (ERROR, INFO, WARNING). One of the two MD5 hits carries `// nosemgrep: demo-md5`.
  Unedited apart from re-indentation. Semgrep 1.156.0 writes the same shape.
- `roslyn-errorlog.sarif`: `dotnet build -p:ErrorLog=ros.sarif%2cversion=2.1 -p:AnalysisLevel=latest-all`
  (SDK 11.0.101) over one C# file with an active CS0618, one under `#pragma warning disable`, and a
  CA1822 under `[SuppressMessage]`. **Edited:** cut from 338 rules to three, with `ruleIndex` and the
  override indexes renumbered to match, and the source path replaced.
