# vpp-cli

[English](README.en.md) · [简体中文](README.md)

A Windows x64 CLI and AI-agent engineering harness for Cognex VisionPro. Build maintainable `.vpp` projects that open cleanly in QuickBuild from declarative **VPP project configs (`project.json`)** and local tool templates, covering capability discovery, safe saved-state inspection, out-of-process SDK reopening, frame-by-frame offline job execution, citation-checked handoff documentation, independent JSON Pointer verification, and C# host-caller scaffolding.

- **First verified environment**: Windows x64 · Cognex VisionPro 9.26 SR1 · .NET Framework 4.8 (point `-SdkRoot` or `VPP_SDK_ROOT` to your local installation)
- **Design & conventions**: [DESIGN.md](DESIGN.md) · [AGENTS.md](AGENTS.md) *(Chinese)*
- **Bundled Agent Skills**: [`vpp-build`](.agents/skills/vpp-build/SKILL.md) (build, interactive sign-off & verification) · [`vpp-handoff`](.agents/skills/vpp-handoff/SKILL.md) (evidence collection & handoff docs)

## Command Overview

Operational commands emit machine-readable JSON with `schemaVersion` to stdout (and write `result.json` on disk) while writing progress to stderr, making them straightforward for scripts and AI agents to orchestrate. `vpp --help` and `vpp --version` emit plain text by default (`--version --json` emits JSON):

| Command | Purpose |
| --- | --- |
| `vpp --version [--json]` | Print CLI version (`vpp <version>` text or JSON with `cliVersion`) |
| `vpp capabilities --json [--tool ID] [--probe]` | Scan local VisionPro `.vtt` templates, SDK type metadata, and XML docs; optionally probe properties and writability |
| `vpp inspect FILE.vpp --out DIR [--sdk]` | Decode saved-state NRBF/XML safely without running embedded scripts; add `--sdk` to reopen trusted jobs in an isolated worker process |
| `vpp project-build SPEC.json --out DIR` | Assemble native tools, input/output terminals, native links, training assets, and scripts from `project.json` and save `project.vpp` |
| `vpp run-images FILE.vpp --images MANIFEST.json --out DIR` | Run a single Job instance across an ordered image manifest, recording acquired frames, tool traces, graphics, and states (`--observe`, `--csv-outputs`) |
| `vpp diagnose INSPECT_DIR --out DIR [--run RUN_DIR] [--notes NOTES.md]` | Generate VPP SHA-256-bound diagrams and evidence indices (`[EV-...]`), validate handoff citations, and render `handoff.md` |
| `vpp scaffold-csharp INSPECT_DIR --contract CONTRACT.json --out DIR` | Generate a compilable C# host-integration scaffold from an engineer-confirmed I/O `contract.json` |
| `vpp verify RUN_DIR --expect CHECKS.json --out DIR` | Assert classifications, numeric ranges, execution counts, and missing-frame recovery using JSON Pointers |

## Build & Run

### Prerequisites

- Windows x64 and `.NET Framework 4.8` (uses built-in `Framework64\v4.0.30319\csc.exe`; Visual Studio is not required)
- A legally installed local copy of the Cognex VisionPro SDK and valid runtime license (defaults to `%ProgramFiles%\Cognex\VisionPro\VisionPro`; override via `-SdkRoot` or `VPP_SDK_ROOT`)
- Python 3 (only needed to run the synthetic smoke suite)

### Compile & End-to-End Example

Run `build.ps1` in PowerShell. If using a prebuilt release folder, point `$vp` directly to its `vpp.exe`:

```powershell
.\build.ps1
$vp = (Resolve-Path .\bin\vpp.exe).Path

& $vp --version
& $vp capabilities --json
& $vp capabilities --json --tool CogFitLineTool --probe
& $vp project-build project.json --out results/build
& $vp inspect results/build/project.vpp --sdk --out results/inspection
& $vp run-images results/build/project.vpp --images images.json --out results/run --frame-timeout 60
& $vp diagnose results/inspection --run results/run --out results/evidence
& $vp scaffold-csharp results/inspection --contract contract.json --out results/csharp
& $vp verify results/run --expect checks.json --out results/checks
```

### Runtime Conventions & Exit Codes

- Each invocation must target a **new empty output directory** (paths with spaces are supported). Structures, scripts, run records, and reports are tied together by the VPP SHA-256 digest.
- A completed batch may still contain per-frame tool errors—always inspect `executionErrorFrames` and per-frame status. Distinguish runtime errors, assertion failures, and expected business NG verdicts (an NG image classified as NG passes verification).

| Exit Code | Meaning |
| --- | --- |
| `0` | Command completed |
| `2` | Invalid arguments, missing input, invalid evidence citation, or schema/contract validation error |
| `3` | SDK worker process or runtime execution failure |
| `4` | Verification assertion failed or run incomplete |

### Synthetic Smoke Tests

```powershell
python tests/run_smoke.py bin/vpp.exe .work/smoke-01
```

All test images and project configs are generated synthetically at runtime with zero customer data. Coverage includes: type & instance templates, native links, PMAlign training and save/reopen, static vs. SDK readback, skipped-frame cache & recovery, CSV export, `diagnose` citation checks, `verify` assertions, and `scaffold-csharp` compilation & frame-by-frame parity.

## VPP Project Config (`project.json`)

Declare tools, parameters, input/output terminals, and links in `project.json` so `project-build` can generate or rebuild a `.vpp` file. Once the CLI binary is built, adding another vendor tool only requires referencing its template ID from your local capability catalog.

`$root` refers to the root ToolBlock and `$image` refers to the Job's native Image Source. Additional nodes are declared in order and placed under `$root` by default unless `host` specifies another container.

```json
{
  "schemaVersion": 1,
  "host": { "job": "MeasureJob", "name": "Inspector" },
  "acquisition": { "manifest": "images.json" },
  "nodes": [
    {
      "id": "measure",
      "template": "CogDistancePointPointTool",
      "name": "Measure",
      "set": { "StartX": 10, "StartY": 10, "EndX": 16, "EndY": 18 }
    }
  ],
  "terminals": [{ "name": "Distance", "direction": "output", "type": "double" }],
  "links": [
    { "from": { "node": "$image", "member": "InputImage" },
      "to": { "node": "measure", "member": "InputImage" } },
    { "from": { "node": "measure", "member": "Distance" },
      "to": { "node": "$root", "direction": "output", "terminal": "Distance" } }
  ]
}
```

Property assignments accept scalars, enum names, and `{"$type":"Full.SDK.TypeName","set":{...}}`. Configs may also declare `assets` and `prepare` steps (`set`, `load-image`, `load-object`, `call`, `assert`) for pattern training or model setup. Cognex assemblies of listed nodes are automatically referenced by scripts; extra local SDK assemblies can be listed in `script.references`.

- Schemas & fixtures: [project.schema.json](schemas/project.schema.json) · [images.schema.json](schemas/images.schema.json) · [checks.schema.json](schemas/checks.schema.json) · [tests/make_fixtures.py](tests/make_fixtures.py)

## Evidence Collection & Handoff

- **Safe saved-state decoding & trusted reopening**: `inspect` without `--sdk` decodes the saved state without executing embedded scripts, letting you review `coverage`, warnings, and script source first. Add `--sdk` once trusted to reopen in an isolated worker process.
- **Per-frame trace & cached value detection**: `run-images` runs frames sequentially in one Job instance, writing `trace.json`, `frame.json`, `acquired.png`, `records.json`, and `graphics.json` per frame. Unexecuted nodes can still hold cached end-of-frame values from earlier frames; check `executions` and event records to verify freshness.
- **Citation-checked handoff docs**: `diagnose --notes notes.md` checks the `<!-- vpp-sha256: SHA256 -->` header and every `[EV-T0000]` / `[EV-S0000#L12]` / `[EV-F0000-0001]` citation before generating `handoff.md`.
- **Capability probing & local evidence**: `capabilities --evidence evidence.json` overlays local test records bound to SDK version and template digests; `--probe` with `--tool` instantiates a template in an isolated process to report live types and writable members.

## Generating a C# Host Caller (`scaffold-csharp`)

Supports executing a trusted single-file-acquisition Job on Windows x64 via the local VisionPro SDK.

1. Reopen the saved VPP with `inspect --sdk` and confirm inputs, outputs, units, `allowMissing`, and `validWhen` in `contract.json` ([scaffold-contract.schema.json](schemas/scaffold-contract.schema.json)).
2. Generate and compile the caller scaffold:

```powershell
& $vp inspect results/build/project.vpp --sdk --out results/inspection
& $vp scaffold-csharp results/inspection --contract contract.json --out results/csharp
& ./results/csharp/build.ps1
```

3. Verify frame-by-frame parity against `run-images` across normal, missing/skipped (`not-run` / `invalid`), and recovery frames:

```powershell
& $vp run-images results/build/project.vpp --images images.json --out results/baseline --frame-timeout 60
& ./results/csharp/bin/VppSample.exe results/build/project.vpp images.json - 60
```

## Security Boundaries & Disclaimers

- **Untrusted VPP execution risk**: `inspect --sdk`, `project-build`, `run-images`, and the generated C# scaffold load and execute C# scripts embedded inside `.vpp` files. Always run static `inspect` (without `--sdk`) first on unknown or untrusted `.vpp` files before enabling SDK execution.
- **Data isolation**: Keep real customer jobs, training images, production samples, and run evidence outside this repository. Generated reports may embed file paths, images, and scripts; use synthetic fixtures in `tests/` when sharing reproducible examples.
- **SDK compatibility boundary**: Parts of the builder and offline runner use the internal `Cognex.VisionPro.Implementation.Internal` namespace (such as synthetic acquisition and link implementation types). This has only been verified on **Cognex VisionPro 9.26 SR1**; run `build.ps1` and `tests/run_smoke.py` when targeting other VisionPro versions.
- **Unofficial project & trademark notice**: This is an independent open-source project ([Apache-2.0](LICENSE)) with no official affiliation, authorization, or endorsement from Cognex Corporation. Cognex, VisionPro, and QuickBuild are trademarks or registered trademarks of Cognex Corporation. This repository **does not contain or distribute** any proprietary Cognex assemblies, templates, or runtime licenses; users must provide a legally installed local VisionPro environment.
