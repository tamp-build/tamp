# Tamp.McpScanner

Wrapper for Cisco's **`mcp-scanner`** — scans MCP (Model Context Protocol) servers for tool poisoning, prompt injection, credential harvesting and related threats. The scanner emits JSON, not SARIF, so this package's real contribution is the normaliser: a scan becomes a SARIF 2.1.0 `IFindingSource` that slots into the security chain like any other.

```csharp
using Tamp.McpScanner;
using Tamp.Sarif;      // SarifLog, SarifWriter
```

Full reference: <https://github.com/tamp-build/tamp-mcpscanner>.

> **Use 0.3.0 or later.** 0.2.0 cannot complete a scan against the real `mcp-scanner`: it put the scanner's top-level options after the subcommand, which the scanner rejects (`unrecognized arguments`, exit 2), and its `LlmEndpointUrl` went to the wrong flag ([tamp-mcpscanner#9](https://github.com/tamp-build/tamp-mcpscanner/issues/9), [#8](https://github.com/tamp-build/tamp-mcpscanner/issues/8)). 0.3.0 fixes both and its CI runs the real scanner.

## A different kind of scanner

Every other scanner in the pipeline reports against a file, a package or a URL. An MCP finding is about an **advertised tool, prompt or resource** — the description a server hands to a model — and there is no file path to point at. The wrapper never synthesises one: each result carries a SARIF `logicalLocation` instead. That needs `Tamp.Sarif`'s `logicalLocations` support (1.17.5+, [tamp#114](https://github.com/tamp-build/tamp/issues/114)); 0.3.0 pins `Tamp.*` 1.21.0 and targets `net10.0;net11.0`.

It is also a different shape of API. The verbs don't return a `CommandPlan` to hand to `ProcessRunner` — they return an `McpScanSource`, and `ScanAsync()` runs the scanner, reads its JSON and hands back a `SarifLog`. Writing that to disk is your call.

> **Noisy by nature.** MCP pattern detectors are high-false-positive — the package cites a 2026 audit measuring ~78% on the pattern layer. It is built for **nightly, non-blocking evidence** that `tamp-findings` triages and trends, not a per-push gate. Don't fail a build on its raw output; if you want a gate, gate on a triaged view.

## Three verbs

```csharp
McpScanner.ScanRemote(s => …)   // a running server over HTTP/SSE    -> mcp-scanner remote --server-url …
McpScanner.ScanStatic(s => …)   // saved tools/prompts/resources manifests; no live server -> mcp-scanner static …
McpScanner.ScanConfig(s => …)   // the servers declared in an MCP client config (covers stdio) -> mcp-scanner --config-path …
```

Each returns an `McpScanSource` (an `IFindingSource`); `await source.ScanAsync()` runs it. Each verb also takes an optional `IMcpScannerProcess` — the seam tests use to substitute canned scanner JSON. The default, `DefaultMcpScannerProcess`, runs the plan through `ProcessRunner.Capture`.

**`ScanStatic` is the air-gapped path.** Point it at a saved `tools/list` response and nothing needs to be running. It requires at least one of `ToolsPath` / `PromptsPath` / `ResourcesPath` and throws `InvalidOperationException` otherwise; `ScanRemote` requires `ServerUrl` and `ScanConfig` requires `ConfigPath` the same way.

## The binary is not downloaded

The wrapper runs whatever `Executable` names — `mcp-scanner` on `PATH` by default, or an absolute path. Nothing is fetched. The README installs it with `uv tool install --python 3.13 cisco-ai-mcp-scanner`.

What the scanner has to reach depends on the verb: a live server URL for `ScanRemote`, manifest files on disk for `ScanStatic`, and for `ScanConfig` a client config file from which the scanner reaches the servers it declares.

## Exit codes: findings are not failures

Cisco doesn't document `mcp-scanner`'s exit codes, so a **non-zero exit with parseable JSON is read as findings**, not a crash. The scan throws `InvalidDataException` only when there is no output at all — the message carries the exit code and stderr — or when the output isn't valid JSON.

The wrapper passes the scanner's top-level options first, then the subcommand, with `--format raw` and `--output` to a temp file. It reads that file, falls back to stdout when the scanner didn't write it (`static` mode never does; it prints raw JSON instead), and deletes the file afterwards.

## Analyzers: offline by default

`McpAnalyzer` is `Yara`, `Readiness`, `PromptDefense`, `Llm`, `Api`. The default `Analyzers` list is the three offline ones (`--analyzers yara,readiness,prompt_defense`) — no key, no egress.

- **`Llm`** — behavioural/source analysis via a model. Set `LlmEndpointUrl` to a local endpoint such as Ollama to keep it on-prem; it reaches the scanner as the `MCP_SCANNER_LLM_BASE_URL` environment variable, because the scanner has no flag for it. The scanner still requires `LlmApiKey` for a local model; any value works.
- **`Api`** — Cisco AI Defense. Needs `ApiKey` and egresses. `ApiEndpointUrl` (`--endpoint-url`) selects a non-default Cisco region.

Enabling either — or setting either key — marks the plan `CapabilityTier.SideEffectful`. So does an empty `Analyzers` list, which omits `--analyzers` and leaves the scanner on its own default, `api,yara,llm`. The offline default is `Safe`.

## Stack-aware YARA rule packs

Cisco's rules match regexes over tool *descriptions* with shell and Python idioms baked in, so idiomatic phrasing for another stack misfires. The package embeds tuned rule packs and selects one with `Stack`:

| `McpStack` | Pack |
|---|---|
| `Common` | Faithful copies of Cisco's 10 base rules (Apache-2.0) |
| `DotNet` | `Common` with a .NET-tuned `credential_harvesting.yara` overlaid, so ordinary configuration access (`app.config`, `appsettings.json`, `IConfiguration`, `GetConnectionString`, …) isn't flagged |

`--rules-path` **replaces** the scanner's built-in rules, so every pack is a complete set: the common base is written first and the stack's files overwrite same-named rules. The pack is materialised to a temp directory per scan and deleted afterwards.

`CustomRulesPath` brings your own complete rule directory instead, and wins over `Stack` if both are set. A `CustomRulesPath` is never deleted. `StackRules.Materialize(stack, dir)`, `StackRules.MaterializeToTemp(stack)` and `StackRules.PackFiles(stack)` are public if you want to inspect or reuse a pack.

## Settings worth knowing

Shared by all three verbs (`McpScanSettingsBase`):

| Area | Setting |
|---|---|
| Binary | `Executable` (default `mcp-scanner`), `WorkingDirectory`, `EnvironmentVariables` |
| Analysis | `Analyzers` (default the offline three), `SeverityFilter` (`--severity-filter`, a string such as `"high"`; null = scanner default) |
| Rules | `Stack`, `CustomRulesPath` |
| Model / vendor | `LlmEndpointUrl`, `LlmApiKey`, `ApiKey`, `ApiEndpointUrl` |

`McpRemoteScanSettings` adds `ServerUrl` (required), `BearerToken` (`--bearer-token`), `Headers` (`--header`, repeated, each `"Name: value"`) and `AddHeader(name, value)`, which takes a `string` or a `Secret`. `McpStaticScanSettings` adds `ToolsPath`, `PromptsPath`, `ResourcesPath`. `McpConfigScanSettings` adds `ConfigPath` (required).

These are **plain properties set inside the configure lambda** — there is no fluent `Set*` chain on this package (`AddHeader` is the one chainable call).

### Credentials

Every credential setting is a typed `Secret`, so Tamp's logs and dry-run output never show it. How each reaches the scanner differs, because `mcp-scanner` accepts only some of them outside the command line:

| Setting | Reaches mcp-scanner as | In the OS process table? |
|---|---|---|
| `ApiKey` | `MCP_SCANNER_API_KEY` environment variable | no |
| `LlmApiKey` | `MCP_SCANNER_LLM_API_KEY` environment variable | no |
| `BearerToken` | `--bearer-token` argument | **yes**, for the lifetime of the scan |
| `AddHeader(name, Secret)` | `--header "name: value"` argument | **yes**, for the lifetime of the scan |
| `Headers` / `AddHeader(name, string)` | `--header` argument | yes, and **not redacted** anywhere |

The scanner has no environment or stdin form for a bearer token or a header, so — like Nuclei's `AddSecretHeader` — use a **short-lived, narrowly scoped token** minted for the scan. Never put a credential in the plain `Headers` list.

## What the SARIF carries

`CiscoSarifMapper.ToSarif(json, scanTarget)` does the normalisation. It's pure — string in, `SarifLog` out — and accepts either a bare array of results or an object wrapping them under `results` / `scan_results` / `scanResults`.

- **One result per item × analyzer × threat.** Rule ids are `MCP-<ANALYZER>-<THREAT>`, e.g. `MCP-YARA-TOOL_POISONING`; a block with no threat names gets `UNSPECIFIED`. Analyzer blocks with no findings and a non-finding severity (e.g. `SAFE`) are skipped. The driver is `mcp-scanner`.
- **Severity is mapped, never promoted:** `HIGH` → `error`, `MEDIUM` → `warning`, `LOW` and `INFO` → `note`, anything else → `none`. Each result carries its level explicitly, and the rule declares the same level as its `defaultConfiguration`.
- **Location is logical only.** `name` is the tool name, prompt name or resource URI; `kind` is `mcpTool`, `mcpPrompt` or `mcpResource`; `fullyQualifiedName` is `<server>/<item>`. The server comes from the result itself, else the top-level JSON, else the verb's scan target (the server URL, the first manifest path set, or the config path).
- **Stable identity for dedup.** `partialFingerprints` carries `mcpItem` (the fully qualified name) and `mcpThreat`, so the same finding collapses across nightly runs instead of accumulating.
- **Context in the property bag:** tags `mcp`, analyzer, kind and threat, plus `mcpAnalyzer`, `mcpThreat`, `mcpSeverity` (the raw scanner value), `mcpTotalFindings`, `mcpItemKind`, and when present `mcpServer`, `mcpItemDescription`, `mcpThreatNames`.
- **Incomplete coverage is visible.** An analyzer block with status `error` or `partial` becomes a `level: none` result under rule `MCP-<ANALYZER>-COVERAGE`, saying the item is *unassessed* by that analyzer, not clean. It carries `mcpStatus` and any `mcpErrors`. A partial scan never reads as a clean one.

## Quick example — nightly evidence from a running server

```csharp
[Secret("MCP server bearer token", EnvironmentVariable = "MCP_BEARER_TOKEN")]
readonly Secret? McpBearerToken = null!;

Target SecurityScanMcp => _ => _
    .Description("Nightly MCP scan; non-blocking SARIF evidence for tamp-findings.")
    .DependsOn(Deploy)
    .Executes(async () =>
    {
        var source = McpScanner.ScanRemote(s =>
        {
            s.ServerUrl = McpServerUrl;
            s.BearerToken = McpBearerToken;
            s.Stack = McpStack.DotNet;          // .NET-tuned rule pack
        });

        SarifLog sarif = await source.ScanAsync();
        SarifWriter.WriteToFile(sarif, SecurityArtifactsDir / "mcp.sarif");
        // Deliberately no gate: this output is evidence for triage, not a pass/fail signal.
    });
```

The air-gapped variant needs no server at all:

```csharp
var source = McpScanner.ScanStatic(s =>
{
    s.ToolsPath = SecurityArtifactsDir / "tools-list.json";   // a saved tools/list response
    s.Stack = McpStack.DotNet;
});
```

## See also

- [Module Catalog](Module-Catalog)
- [Tamp.Nuclei](Tamp-Nuclei) — the same `Secret`-on-the-command-line trade-off, for HTTP headers
- [Tamp.Zap](Tamp-Zap) — scans a running application, where this scans what an MCP server advertises
- [Tamp.TruffleHog](Tamp-TruffleHog) — secret scanning; a scanner you *can* gate on
- [Parameter & Secret Injection](Parameter-And-Secret-Injection) — typed `Secret` and the redaction table
- Satellite repo: <https://github.com/tamp-build/tamp-mcpscanner>
