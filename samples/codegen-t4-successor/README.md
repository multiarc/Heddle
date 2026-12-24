# codegen-t4-successor

This sample uses Heddle as a T4-style code generator. `Heddle.Build` compiles
`templates/report.heddle` into a typed entry point at build time. The program calls it
to render the report. See [Build-Time Pre-compilation](../../docs/precompilation.md).

## Run it

```bash
dotnet run --project samples/codegen-t4-successor
```

The host writes `Heddle.CompiledForm.g.cs` and `Heddle.CompiledForm.bin` under
`obj/<Configuration>/net10.0/heddle/` in this sample. The project embeds the binary.
`Program.cs` calls `Heddle.Generated.Templates_Report.Generate` and checks that no
`Heddle.Build*.dll` ships alongside the application. Rendering uses `Heddle.dll` at runtime.

The project file supplies two examples of `HeddleTemplate` metadata.

- `templates/report.heddle` has no `@model` directive. Its item declares
  `ModelType="Heddle.Samples.Codegen.BuildInfo"`, so the generated method takes a `BuildInfo`.
- `templates/_banner.heddle` uses `Precompile="false"`. Its raw text remains in the binary
  for imports, with no generated entry point or callable runtime registry entry.
  `Name="Banner"` gives the file an additional build-time import name. Both
  `@<<{{Banner}}` and `@<<{{templates/_banner.heddle}}` resolve. Importing by key emits
  `HED7028`. If the alias is removed, the sample's `@<<{{Banner}}` fails with `HED4009`.

## Capture mode (what CI runs)

```bash
dotnet run --project samples/codegen-t4-successor -c Release -- --capture out
bash samples/tools/compare-golden.sh samples/codegen-t4-successor
```

Writes `codegen-output.txt` (the rendered report), `dependency-report.txt` (the structural check result), and
`generated-source.cs.txt` (the emitted entry-point source, with the engine version and content digests masked).
Capture reads the intermediate source path recorded by the current build, so a Debug build can coexist
with the Release comparison.

## What the golden pins

The rendered output, the dependency report, and the shape of the generated source — build-output changes are
reviewed diffs.
