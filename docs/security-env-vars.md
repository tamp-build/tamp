# Security & Compliance Environment Variables

Standardised env-var contract for the `Tamp.Security.*` family of packages
(Wave 1–3 of the Security & Compliance epic, [TAM-234]). The variables are
read by `SecurityPipelineBuild` in `Tamp.Security.Pipeline`. The satellites
(`Tamp.DependencyTrack.V1`, `Tamp.DefectDojo.V2`, …) read no environment
variables: they take the values as settings.

This doc is the contract: every variable in it is read by the code, and the
satellites never invent variable names locally.

## Naming convention

```
TAMP_<TOOL>_<FIELD>
```

* `TOOL` is the short canonical name of the wrapped service or tool:
  `DT` (Dependency-Track), `DD` (DefectDojo).
* `FIELD` is the role: `URL`, `API_KEY`, `TOKEN`, `PROJECT_UUID`,
  `ENGAGEMENT_ID`.

Tamp does not recognise a secret by the name of its variable. Declare keys
and tokens as `[Secret]` members of type `Secret`, as in the
[example](#discovery-in-the-build-script) below.

## Variables

"Required" means required to push to that server. If one of its three
variables is missing, `SecurityPush` skips the server and the build goes on.

### Dependency-Track ([TAM-241])

| Variable | Required | Description |
|---|---|---|
| `TAMP_DT_URL` | yes | Base URL of the DT instance (e.g. `https://dt.example.com`). No trailing slash. |
| `TAMP_DT_API_KEY` | yes | API key from a DT team with `VIEW_PORTFOLIO` + `VIEW_VULNERABILITY` + `BOM_UPLOAD`. |
| `TAMP_DT_PROJECT_UUID` | yes | UUID of the DT project this build maps to. Per-project; resolve in the build script. |

`SecurityPush` waits up to 5 minutes for the analysis. There is no variable for that.

### DefectDojo ([TAM-242])

| Variable | Required | Description |
|---|---|---|
| `TAMP_DD_URL` | yes | Base URL of the DefectDojo instance. No trailing slash. |
| `TAMP_DD_TOKEN` | yes | DefectDojo User API v2 Key. |
| `TAMP_DD_ENGAGEMENT_ID` | yes | Integer ID of the engagement findings get attached to. Per-project. |

### OpenGrep ([TAM-240])

No env vars. The pipeline runs OpenGrep with `--config auto`. For other rules,
override the `SecurityScanOpenGrep` target.

### Tamp.CycloneDx ([TAM-239])

No env vars. The SBOM producer is fully driven by build-script settings.

### osv-scanner, Trivy and Syft

No env vars.

## Discovery in the build script

Resolve env vars at the boundary (your `TampBuild` class) and pass typed
values into satellite settings. This keeps env-var coupling at the
adopter layer; satellite code reads typed properties, not strings.

```csharp
[Parameter("DT base URL", EnvironmentVariable = "TAMP_DT_URL")]
readonly string? DtUrl = null;

[Secret("DT API key", EnvironmentVariable = "TAMP_DT_API_KEY")]
readonly Secret? DtApiKey = null;
```

`SecurityPipelineBuild` already declares all six. You need this only in a build
that does not inherit it.

[TAM-234]: https://yt.brewingcoder.com/issue/TAM-234
[TAM-239]: https://yt.brewingcoder.com/issue/TAM-239
[TAM-240]: https://yt.brewingcoder.com/issue/TAM-240
[TAM-241]: https://yt.brewingcoder.com/issue/TAM-241
[TAM-242]: https://yt.brewingcoder.com/issue/TAM-242
