# Captured CycloneDX samples

Real tool output, used by `SbomLosslessTests`.

- `dotnet-cyclonedx-6.2.0.cdx.json`: `dotnet-CycloneDX <project> -F Json -spv 1.6` over
  `Tamp.Security.Pipeline`. **Edited:** cut to two components and their dependencies.
- `syft-1.44.0.cdx.json`: `syft scan docker:alpine:3.20 -o cyclonedx-json`. **Edited:** cut to two
  components and their dependencies.
