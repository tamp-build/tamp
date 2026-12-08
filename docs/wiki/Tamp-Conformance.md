# Tamp.Conformance

Model-backed **ADR-conformance checking** — it turns a repo's Architecture Decision Records into machine-checkable rules, checks the code against them, and emits each verdict as a `conformance.evaluated` event ([ADR 0023](https://github.com/tamp-build/tamp/blob/main/docs/adr/0023-attestation-evidence-contract.md)) for [tamp-findings](https://github.com/tamp-build/tamp-findings) to attest. It is not a CLI wrapper: there is no tool to install and no `CommandPlan`. It is a library plus two build targets.

The model is **bring-your-own-key**. `Tamp.Conformance` holds the capability and a provider-neutral seam (`IChatCompletion`). Install one adapter package alongside it for the provider you have a key for:

| Package | Install it for |
|---|---|
| `Tamp.Conformance` | Always — rule generation, the gate, reverse examination, findings clients |
| `Tamp.Conformance.Anthropic` | The Anthropic Messages API |
| `Tamp.Conformance.OpenAiCompatible` | Any `/chat/completions` endpoint — OpenAI, Azure OpenAI, Poolside, self-hosted vLLM / Ollama |
| `Tamp.Conformance.Bedrock` | Claude models on AWS Bedrock (`InvokeModel`, SigV4-signed, no AWS SDK) |
| `Tamp.Conformance.Quality` | A separate, model-free capability: quality + SAST evidence from SonarQube/SonarCloud, Roslyn and opengrep. It references neither `Tamp.Conformance` nor `Tamp.Core`. |

```csharp
using Tamp.Conformance;
using Tamp.Conformance.Anthropic;          // or .OpenAiCompatible / .Bedrock
using Tamp.Conformance.Signing;            // optional: evidence signing
using Tamp.Conformance.Quality;            // optional: quality + SAST evidence
```

Full reference: <https://github.com/tamp-build/tamp-conformance>. The packages target `net10.0;net11.0` (0.6.0).

## What it checks

Three capabilities, each with a different relationship to the build:

| Capability | Entry point | Gates? |
|---|---|---|
| **Rule generation** | `IAdrRules` → `AdrRules` target; `ConformanceRunner.GenerateRules` | Never — writes the working tree only |
| **Rule examination** | `ICheckAdrConformance` → `CheckAdrConformance` target; `ConformanceRunner.Check` / `CheckFetched` | Yes, when `Enforcing` |
| **Reverse examination** | `ReverseExamination.Detect` | Never — advisory notes only |

A rule (`AdrRule`) is one of two kinds:

- **`Deterministic`** — a `ForbiddenPattern` (a regex whose presence in any in-scope line is a violation) or a `RequiredPattern` (a regex that must match at least one in-scope line), scoped by `Scope` globs relative to the repo root. Pure and reproducible; no model is involved at check time.
- **`Semantic`** — a `Claim` that needs judgement. Routed to an `ISemanticEvaluator`; with none configured it resolves to `unknown`.

### The four-valued verdict

Every rule yields `pass | fail | unknown | error`. The one that matters is **`unknown`**: it is never a silent pass. A deterministic rule whose scope matched no files is `unknown` ("the check did not run"), and so is a deterministic rule with no pattern at all. A regex that times out (2 s per match) or will not parse is `error`. On a `fail`, the result carries the rule's claim as the ADR quote and the offending line as code evidence.

The semantic evaluator runs **two passes**. The evaluation pass returns a verdict; only a claimed `fail` goes to an adversarial verify pass, and a fail the model cannot back with both an ADR quote and a code line — or that verify does not confirm — becomes `unknown`, not `fail`.

### Missing and stale rules fail closed

`ConformanceRunner.Check` reads one committed rule-set per ADR (`<RulesDirectory>/<adrId>.json`). Each set records the SHA-256 of the ADR it came from (`SourceSha`). If the file is missing, the ADR yields a `rules-missing` `unknown`; if the ADR has changed since, a `rules-stale` `unknown`, and its rules are not run at all. An edited decision cannot quietly keep enforcing the old reading.

ADRs are files named `NNN-*.md` (three or more digits) directly in the ADR directory; `README.md` and unnumbered files are skipped. Rules are checked against **every file** under `RepoRoot` except the `IgnoreDirs` names — not only source files — so scope your globs.

## Providers

Every adapter implements `IChatCompletion` and is configured by the same `ModelConfig`:

```csharp
new ModelConfig
{
    ModelId     = "claude-opus-5-5",   // required — as the provider expects it
    Endpoint    = null,                // base-URL override; null = the adapter's default
    MaxTokens   = 8192,                // default
    Temperature = null,                // default — omitted from the request
}
```

`Temperature` is opt-in on purpose: the source notes that the newest Claude models reject a request that sends it. Reproducibility does not come from sampling settings; a semantic verdict is made once and frozen as evidence.

| Adapter | Default endpoint | Request | `ModelId` reported as |
|---|---|---|---|
| `AnthropicChat` | `https://api.anthropic.com` | `POST {Endpoint}/v1/messages` | `anthropic/<model>` |
| `OpenAiCompatibleChat` | `https://api.openai.com/v1` | `POST {Endpoint}/chat/completions` | `<providerLabel>/<model>` (label defaults to `openai`) |
| `BedrockChat` | `https://bedrock-runtime.{region}.amazonaws.com` | `POST {Endpoint}/model/<model>/invoke` | `bedrock/<model>` |

You choose the provider by constructing its adapter. Nothing auto-selects one.

- **OpenAI-compatible** covers several providers with one class. Pass `authHeader: "api-key", authPrefix: ""` for Azure's raw-key header (the default is `Authorization: Bearer …`). `OpenAiCompatibleChat.ForPoolside(apiKey, config)` defaults the endpoint to Poolside's hosted URL and labels it `poolside`. For Ollama, point `Endpoint` at its OpenAI-compatible base URL and pass `providerLabel: "ollama"`. The request body is the plain standard shape, with no provider extras.
- **Bedrock** sends the Bedrock-flavoured Anthropic Messages body (`anthropic_version: "bedrock-2023-05-31"`). Override `Endpoint` for GovCloud, FIPS or a VPC endpoint.
- **Truncation is an error, not short output.** The Anthropic adapter throws when `stop_reason` is `max_tokens`, and the OpenAI-compatible adapter throws when `finish_reason` is `length`. The message tells you to raise `ModelConfig.MaxTokens`. The Bedrock adapter has no equivalent check.

Wrap an adapter in the capability that uses it:

```csharp
new LlmRuleExtractor(chat, profile: null)                         // IRuleExtractor — ADR prose → rules
new LlmSemanticEvaluator(chat, maxFileChars: 16000, verify: true) // ISemanticEvaluator — judges semantic rules
new LlmDecisionDetector(chat)                                     // IDecisionDetector — reverse examination
```

`maxFileChars` is a budget for the **whole** prompt's file content, not a per-file cap; files past it are omitted.

The extraction prompt's integrity rules (when to classify a rule as deterministic or semantic, when to abstain, strict JSON output) are fixed. Only project context can be injected, through an `ExtractionProfile`. Its `ControlFramework` defaults to `NIST 800-53`; you can also set a control example, a catalogue hint, a project description and stack conventions. `ControlProfileSource` resolves the framework from **one** of two tracks: `Manual(framework)`, or `FromFindings(endpoint, ingestToken)` to fetch the project's compliance profile. `FromConfig` throws if both are set, or neither. Feed the profile in with `.Resolve().ToExtractionProfile()`.

## Credentials

Each adapter takes its credential as a plain `string`. **None of them use Tamp's `Secret` type.** Each also has a `FromEnvironment` factory that reads the standard variables:

| Adapter | Factory | Reads | Sent as |
|---|---|---|---|
| Anthropic | `AnthropicChat.FromEnvironment(config)` | `ANTHROPIC_API_KEY`, then `anthropic_api_key` in `~/.claude/credentials.json` | `x-api-key` header |
| OpenAI-compatible | `OpenAiCompatibleChat.FromEnvironment(config, authHeader, authPrefix, providerLabel)` | `CONFORMANCE_MODEL_API_KEY`, then `OPENAI_API_KEY` | `Authorization: Bearer …` (or your `authHeader`/`authPrefix`) |
| Bedrock | `BedrockChat.FromEnvironment(config, regionOverride)` | `AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY`, optional `AWS_SESSION_TOKEN`; region from `regionOverride`, `AWS_REGION` or `AWS_DEFAULT_REGION` | SigV4 signature only |

Each factory throws `InvalidOperationException` naming the missing variable, rather than sending an unauthenticated request. The key goes only into the request header or signature. It is never written to the event stream, and the token-usage records hold counts, never prompt or response text.

If your build already holds the key as a `[Secret]` (see [Parameter & Secret Injection](Parameter-And-Secret-Injection)), pass it as one: `new AnthropicChat(secret, config)`, `new OpenAiCompatibleChat(secret, config, …)`, `OpenAiCompatibleChat.ForPoolside(secret, config)`, and Bedrock's `AwsSigV4.Credentials { SecretKey = …, Token = … }`. Each adapter reveals the key only where it builds the header or signature. The `string` overloads (and Bedrock's `SecretAccessKey` / `SessionToken`) still work but are `[Obsolete]` since 0.6.0.

The findings integration uses a project ingest token (`prj_…`), sent as `Authorization: Bearer`. Supply it as a `Secret`: `IHazConformance.FindingsIngestSecret`, and the `Secret` overload on every findings client. The string forms (`FindingsIngestToken`, the `string ingestToken` parameters) are `[Obsolete]`.

## Wiring it into a build

The targets are default interface members, in the Tamp.Components style. A build that implements `IAdrRules` / `ICheckAdrConformance` supplies values through `IHazConformance`:

```csharp
ConformanceOptions ConformanceOptions { get; }           // required
IRuleExtractor RuleExtractor { get; }                    // required (used by AdrRules)
ISemanticEvaluator? SemanticEvaluator => null;           // null → semantic rules are `unknown`
IAdrRulesStore? AdrRulesStore => null;                   // + the next two → integrated (findings) path
string? FindingsEndpoint => null;
Secret? FindingsIngestSecret => null;
```

`ConformanceOptions` is an init-only record:

| Property | Default |
|---|---|
| `RepoRoot` | **required** |
| `AdrDirectory` | `RepoRoot/docs/adr` |
| `RulesDirectory` | `<AdrDirectory>/.rules` |
| `Enforcing` | `true` — non-pass verdicts block; `false` = advisory, emit only |
| `CommitSha` | `null` — stamped into each verdict's provenance |
| `IgnoreDirs` | `.git`, `bin`, `obj`, `artifacts`, `node_modules`, `.vs`, `.rules` |

**`AdrRules` is the write path.** It re-extracts every ADR and overwrites `<RulesDirectory>/<adrId>.json`. It performs no git operation; commit the result through a reviewed PR. Generated sets record `ExtractedBy` as the extractor's type name.

**`CheckAdrConformance` is read-only.** Whether `AdrRulesStore` is set decides where the rules come from, and the target logs which source it used:

- **No store:** `ConformanceRunner.Check` against the committed rules.
- **Store, endpoint and `FindingsIngestSecret` all set:** it fetches the active rule-set from tamp-findings (`GET /projects/self/adr-ruleset`) and runs `ConformanceRunner.CheckFetched`. That path has no local rule files and no staleness check, because findings is the source of truth.
- **Store set but the endpoint or token missing:** a configuration error, recorded as one `unknown` verdict with rule id `findings-misconfigured` naming what's missing. It never falls back to the committed rules.

**A gate that can't see its rules never passes.** A run that produces no verdicts — a findings 404, an empty active set, no ADRs, or ADRs with no rules — records one `unknown` with ADR ref `*` and rule id `rules-missing`, naming the endpoint and HTTP status where there is one. Like `findings-misconfigured`, it blocks when `Enforcing` and is only reported when advisory. Before 0.6.0 such a run passed ([tamp-conformance#30](https://github.com/tamp-build/tamp-conformance/issues/30), [#34](https://github.com/tamp-build/tamp-conformance/issues/34)).

To publish rules to findings, use `FindingsAdrRulesClient.PushGeneration(endpoint, ingestToken, extractionModelId, rules)`. It replaces the whole set; rules absent from the push are retired. Pushed rules default to `reviewStatus` `Draft`. Whether a Draft rule may block is findings-side policy, not something this package decides.

Reverse examination has no target. Call `ReverseExamination.Detect(repoRoot, files, signals, detector, knownAdrSummaries)` yourself. `signals` maps a candidate kind (for example `"new-dependency"`) to a regex, and there is no built-in set. Only lines that match a signal reach the model. Pass `RuleStore.AdrCoverageContext(adrDir)` as `knownAdrSummaries`: it gives the model each ADR's title plus a body excerpt, where `AdrSummaries` gives titles alone.

## Output / evidence

**Events.** Each verdict is emitted through `BuildEvents.Conformance` as `conformance.evaluated`, carrying:

- ADR ref, rule id, verdict and method (`deterministic` / `semantic` / `verify`)
- the ADR quote, code evidence, file and line
- `blocks` and control refs
- the rule's Zero-Trust / mandate overlay (`ztPillar`, `ztFunction`, `ztStage`, `mandateId`)
- a `Provenance` record

The runner fills `Provenance.CommitSha`, `RulesSha` (the rule-set's `SourceSha`) and `Method`. Semantic and verify verdicts also carry `ModelId` (the adapter's id, e.g. `anthropic/claude-opus-5-5`), and verdicts that went through the verify pass carry `VerifyVerdict`: `fail` when it confirmed the violation, `not-confirmed` or `unparseable` when it didn't. tamp-findings reads a `verifyVerdict` equal to the verdict as confirmed and a different one as disputed. Both fields arrived in 0.6.0. Reverse examination emits `diagnostic.emitted` at level `note` with rule id `undocumented-decision:<kind>`.

These events go to the build's canonical event stream (`--events <path>` / `TAMP_EVENTS`). Called outside a running build, the emit is a no-op.

**Return values.** `Check` / `CheckFetched` return a `ConformanceRunResult`: `Results`, `Passed`, and `Fails` / `Unknowns` / `Errors` counts. `Passed` is true when every verdict is `pass`, or when `Enforcing` is false.

**Exit behaviour.** When `Passed` is false, `CheckAdrConformance` throws `InvalidOperationException` and the target fails. The message gives the fail / unknown / error / blocking counts. Generation fails loudly too: unusable model output throws `FormatException` (or `ModelOutputParseTimeoutException` when parsing times out), so "the model broke" never turns into "this ADR has no rules". A semantic evaluation whose model call fails with an HTTP or format error is recorded as `error`.

**Sending it to tamp-findings.** The clients are explicit calls; nothing posts automatically:

| Client | Endpoint | Sends |
|---|---|---|
| `FindingsEvidenceClient.PostNdjson` / `PostEventsFile` | `POST /ingest/conformance` | The NDJSON event stream — findings keeps `conformance.evaluated` and skips the rest |
| `FindingsDiagnosticsClient.PostNdjson` | `POST /ingest/diagnostics` | Reverse-examination notes — advisory, never gated |
| `FindingsAdrRulesClient.PushGeneration` / `FetchActive` / `FetchRuleset` | `POST /projects/self/adr-rules`, `GET /projects/self/adr-ruleset` | Rule sets |

**Token usage** is opt-in. The built-in extractor, evaluator and detector call `Complete`, which does not report usage. To count tokens, call `CompleteWithUsage` and feed a `UsageAccumulator` (rolled up per capability and model id). `ModelPricing.Default` estimates cost and returns `null` for a model it does not know.

**Signing** (`Tamp.Conformance.Signing`) is optional and never throws. `EvidenceSignerFactory.Detect()` picks a signer from the environment, in this order:

1. a managed key reference in `TAMP_SIGN_KEY` (a KMS or `pkcs11:` URI, never a raw key)
2. ambient keyless OIDC on GitHub Actions or GitLab.com
3. otherwise, unsigned

`SignSafelyAsync` returns `null` instead of failing.

## Quick example

```csharp
using Tamp;
using Tamp.Conformance;
using Tamp.Conformance.Anthropic;

class Build : TampBuild, IAdrRules, ICheckAdrConformance
{
    public static int Main(string[] args) => Execute<Build>(args);

    [GitRepository] readonly GitRepository Git = null!;

    static readonly ModelConfig Model = new() { ModelId = "claude-opus-5-5" };

    // Built on first use, so a build that never runs these targets never needs ANTHROPIC_API_KEY.
    AnthropicChat? _chat;
    AnthropicChat Chat => _chat ??= AnthropicChat.FromEnvironment(Model);

    public ConformanceOptions ConformanceOptions => new()
    {
        RepoRoot = RootDirectory,          // ADRs in docs/adr, rules in docs/adr/.rules
        CommitSha = Git.Commit,
    };

    public IRuleExtractor RuleExtractor => new LlmRuleExtractor(Chat);
    public ISemanticEvaluator? SemanticEvaluator => new LlmSemanticEvaluator(Chat);
}
```

`AdrRules` regenerates `docs/adr/.rules/*.json` for review. `CheckAdrConformance` fails the build on any `fail`, `unknown` or `error` verdict. To keep `unknown` as the outcome for semantic rules and spend no tokens at check time, leave `SemanticEvaluator` unimplemented.

## Quality + SAST evidence

`Tamp.Conformance.Quality` normalises findings from several sources into one `NormalizedFinding` shape:

- `SonarQubeApiSource` (from `issues/search` + `hotspots/search` JSON)
- `RoslynSarifSource` (SonarAnalyzer SARIF; Sonar-categorised rules only by default)
- `OpenGrepSarifSource`

`QualityAdapter.Run()` dedups on `(ruleId, filePath, line)` and routes each finding by **type, not by scanner**: bugs and code smells go to the quality report, vulnerabilities and security hotspots to SAST.

`SonarCloudFetcher.FetchAsync(projectKey, branch)` pulls a live snapshot. Its `baseUrl` defaults to `https://sonarcloud.io`, and the token is sent as Bearer. `SonarQualityGate.Parse` turns measures into a gate verdict.

`AnalysisCoverageAccountant.Compute` reports how much of each language's file footprint was actually analysed. This is the check that stops "0 findings" from passing for "never analysed".

`QualityEmit` serialises the payloads for findings' `/ingest/findings`, `/ingest/quality-gate` and `/ingest/analysis-coverage`. The package builds the request bodies only; sending them is up to you.

## See also

- [Module Catalog](Module-Catalog)
- [Parameter & Secret Injection](Parameter-And-Secret-Injection)
- Satellite repo: <https://github.com/tamp-build/tamp-conformance>
