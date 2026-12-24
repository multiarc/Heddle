# Editor support

Heddle ships a Language Server Protocol implementation and a VS Code extension that give `.heddle`
authors **typed** member completion, live diagnostics at template positions, hover types, semantic
coloring, and go‑to‑definition across imports. Because the compiler threads real type information
through every scope, completion is *correct*, not heuristic — and per‑use‑site type errors in
abstract definitions surface at the exact position that caused them.

Everything is a projection of the real engine pipeline: the server contains no compiler logic of its
own. The same [`Heddle.LanguageServices`](csharp-api.md) facade that powers the LSP is a public
package you can host yourself.

When hosting the facade, replace the span in `CompletionItem.Replacement` with `InsertText`
when the span is present. This replaces the whole identifier even when the cursor is in the
middle. Property suggestions preserve a colon already in the document. At the first argument
both positional expressions and property names can be valid.

Check `CompletionItem.RegionEdit` before applying a region suggestion.
Its ranges use zero-based UTF-16 offsets in the original document. If `BaseStart` has a value,
replace `BaseLength` code units there with `Label` first. Then replace `Length` code units at
`Start` with `InsertText`. Apply both edits together to keep the names equal and preserve
intervening comments. When `BaseStart` is null, `InsertText` already contains both names.

## Installing

### VS Code

Install the **Heddle Template Language** extension (`multiarc.heddle`) from the Visual Studio
Marketplace. Each release ships a per‑target VSIX with the language server bundled in, so no
separate server install is needed; the same VSIXs are attached to the CI run of every release tag
for *Extensions: Install from VSIX…*. The extension keeps working (TextMate coloring) even when the
server is unavailable.

### The dotnet tool (any editor)

The server is a .NET tool, `heddle-lsp`. Install it version‑pinned:

```
dotnet tool install --global Heddle.LanguageServer --version <x.y.z>
```

or, recommended for teams, as a repo‑local tool so the pin lives in source control:

```
dotnet new tool-manifest
dotnet tool install Heddle.LanguageServer --version <x.y.z>
```

The tool targets .NET 10 and requires the .NET 10 runtime. Distribution is **explicit‑install only** —
the extension never downloads and executes the server from a feed at launch.

### Neovim (or any generic LSP client)

Point your client at the `heddle-lsp` executable over stdio. For Neovim `lspconfig`:

```lua
require('lspconfig.configs').heddle = {
  default_config = {
    cmd = { 'heddle-lsp' },
    filetypes = { 'heddle' },
    root_dir = require('lspconfig.util').root_pattern('.heddle-lsp.json', '.git'),
  },
}
require('lspconfig').heddle.setup {}
```

## Configuring

Two configuration channels. When a **`.heddle-lsp.json`** is present at the workspace root it
**replaces** client settings entirely — it does not merge field‑by‑field, so put every field you
need in the file (any field you omit falls back to the built‑in default, not to the client
setting). Because it is a single file, it is the editor‑agnostic carrier.

```json
{
  "assemblies": ["bin/Debug/net10.0/MyApp.dll"],
  "rootPath": "Views",
  "outputProfile": "html",
  "expressionMode": "native",
  "fileNamePostfix": ".heddle",
  "trimDirectiveLines": true,
  "maxRecursionCount": 100
}
```

The editor follows the same configuration surface the engine permits: every compile option that
affects analysis has a key here, and its name is the option's own name camel‑cased, with the same
default the engine and the build tier use.

The following options have **no** configuration key. The parity test checks this list against
the options the language service excludes.

| Option | Why it has no key |
| --- | --- |
| `TemplateName` | Per‑document identity; the analyzer derives it from the file being analyzed. |
| `FullPath` | Computed from `RootPath`/`TemplateName`/`FileNamePostfix` — not an input. |
| `Functions` | A `FunctionRegistry` object with no literal JSON form; represented by `assemblies`, which the export scan reads each time the workspace loads. |
| `Data` | Render input (the model instance); analysis compiles, never renders. |
| `Encoder` | Render‑time output encoding, object‑valued; changes rendered bytes, never a diagnostic. |
| `RenderBudget` | Per‑render resource limits, object‑valued; no lint depends on them. |
| `PrecompiledMismatchPolicy` | Selects run‑tier fallback vs throw; the analyzer never consults the precompiled registry. |
| `PrecompiledStrictLoad` | Fails materialization instead of compiling a site at load; analysis compiles, never materializes precompiled entries. |
| `EnableFileChangeCheck` | The runtime's file watcher; the editor owns document versioning itself. |
| `ProvideLanguageFeatures` | Always on in the LSP — the analyzer's operating mode, not a workspace choice. |
| `AllowCSharp` | Obsolete bridge over `ExpressionMode`; wiring both would let a config contradict itself. |

| Field | Meaning | Default |
| --- | --- | --- |
| `assemblies` | Model assemblies for typed completion/hover, **and** the input of the export scan (see below). List your own assemblies; one of the engine's own assemblies listed here (the engine, its language assembly, the ANTLR runtime — a glob over an output directory picks them up) is skipped and logged, never loaded. Relative to the workspace root. | none |
| `rootPath` | Template root for `@<<` import and `@partial` resolution (`TemplateOptions.RootPath`). | the workspace root |
| `outputProfile` | `text` or `html` — so diagnostics match your host's compile options. | `html` |
| `expressionMode` | `memberPathsOnly` / `native` / `fullCSharp`. | `native` |
| `fileNamePostfix` | Template file name postfix. | empty |
| `trimDirectiveLines` | Whether whole‑line directives swallow their line (`TemplateOptions.TrimDirectiveLines`). | `true` |
| `maxRecursionCount` | Compile‑time recursion bound (`TemplateOptions.MaxRecursionCount`). | `100` |

An unrecognized value never breaks editing: the option keeps its default and the server writes a
log line naming the accepted values (visible in the client's Heddle output channel). A key of the
wrong JSON type is ignored the same way.

The editor resolves `@partial(){{sidebar.heddle}}` under `rootPath` when `fileNamePostfix` is
empty. With `.heddle` configured, use `@partial(){{sidebar}}`. After a successful first pass,
the editor checks partials and runs delayed initialization in every expression mode. A nested
error points to the outer partial call and names the file that produced the error.

To bound work while editing, one document analysis can follow up to 64 nested partials and
16,384 partial expansions. A cycle or insufficient stack space can stop traversal earlier.
The `maxRecursionCount` setting controls definition recursion separately. In `fullCSharp`
mode the editor checks generated C# through compilation and emission. It leaves binding
of render delegates to the runtime.

::: warning The default output profile is `html`
The editor, the engine and the build all default to `html`, so a workspace with no `outputProfile`
sees the encoding lints (`HED2004` and friends) its build produces. If your templates
really are text‑profile, set `"outputProfile": "text"` — that is the opt‑out, and it is also what
your host should be passing.
:::

The VS Code extension contributes mirror settings (`heddle.model.assemblies`,
`heddle.workspace.rootPath`, `heddle.compile.outputProfile`, `heddle.compile.expressionMode`,
`heddle.compile.fileNamePostfix`, `heddle.compile.trimDirectiveLines`,
`heddle.compile.maxRecursionCount`, plus `heddle.server.path` and `heddle.trace.server`) and
forwards them to the server.

**The server's engine is the only engine.** A build output directory has a `Heddle.dll` beside your
models; the server never loads it — not as a dependency, and not when `assemblies` names it outright (the path is skipped with one log line). Your assemblies' references to the engine resolve to the engine
the server itself runs, so `[Hidden]`, `[ExportFunctions]`, `[ExportExtensions]` and extension base
classes mean to the editor what they mean at run time. If your project is built against a different
Heddle version than the installed server, the server still uses its own and writes one line to its
log (`window/logMessage`) naming your assembly and both versions: completions and diagnostics then
follow the **server's** version, so keep the tool version-pinned to the package you build with.

**Completion and hover work at the top level of a document** as they do inside a body: an expression
outside every `{{ … }}` sees the `@model` type's members (wherever in the file the directive is
written), filtered by the same hidden-member rule the compiler applies. A document with no `@model`
is dynamic, so it gets functions and keywords but no guessed members.

**After changing model types or exports**, rebuild the project and reload the assemblies.
In VS Code, run **Heddle: Restart Language Server** from the Command Palette. In another
editor, restart its Heddle LSP client. The server keeps a copy of the loaded assemblies in
memory and does not watch DLLs for changes.

## Host registrations reach the editor via the export scan

The server process never runs your host's startup code, so functions and extensions you register at
runtime are invisible to it *unless they are declared in the assembly*. At workspace load the editor
scans the configured `assemblies`, and scans again whenever they are reconfigured or reloaded:

- Assembly‑level [`[ExportExtensions]`](custom-extensions.md#registering-your-extensions) — the
  exported extensions become offerable names and their calls stop drawing "unknown extension".
- Assembly‑level [`[ExportFunctions]`](custom-extensions.md#declaratively-exporting-functions) — the
  exported functions register into the workspace registry, so their calls resolve (no false
  "unknown function"), complete with real signatures, and participate in expression typing.

For runtime parity, do the same two registrations on the same assemblies in your host startup — a
`new FunctionRegistry()` filled with
[`RegisterFrom(assembly)`](custom-extensions.md#declaratively-exporting-functions) and assigned to
`TemplateOptions.Functions`, plus
[`HeddleTemplate.Register(assembly)`](csharp-api.md#registration-register). The editor and the host
then see one set.

**And the build tier is the third reader of the same declarations.** `assemblies` is how the editor is told
which model assemblies to load; the build tier is told by a reference, which
[`[HeddleModelAssembly(typeof(T))]`](precompilation.md#assemblies-the-build-must-see) makes exist and
`HeddleTemplate.Register` reads at startup. Declaring it once covers the run and build tiers; point
`assemblies` at the same DLLs and all three agree about what `@model Foo` names.

**Exports follow the configured assemblies.** When the client sends a configuration change, the
server reloads the configured assemblies and rescans their exports. VS Code sends that change
automatically when you edit `.heddle-lsp.json` or change the Heddle model, workspace or compile
settings. Rebuilding a DLL at the same path does not trigger a configuration change.
A workspace built against a different engine version than the server's
is served by the server's engine (the log says so once); an export or member that needs something the
server's engine does not have is skipped and named in the log, and the rest keeps working.

**Delegate‑only registrations stay host‑only.** A purely runtime `Register(name, delegate)` closure
cannot be discovered by scanning metadata; its calls draw an editor‑only "unknown function" even
though your host resolves them. Export the function declaratively to share it.

## No-server fallback

VS Code applies semantic tokens *on top of* the TextMate grammar, so when the server is down or not
installed the extension still colors `.heddle` files from the grammar — no configuration needed.

## Troubleshooting

| Symptom | Cause / fix |
| --- | --- |
| "language server not found" | Set `heddle.server.path` or install the tool (`dotnet tool install --global Heddle.LanguageServer --version <x.y.z>`). Restart the language server. |
| "The .NET 10 runtime was not found" | Install the .NET 10 runtime and restart the language server. |
| "Could not run dotnet --list-runtimes" | Check that `dotnet` is on `PATH` and that `dotnet --list-runtimes` lists `Microsoft.NETCore.App 10.x`. Restart VS Code after changing `PATH`. |
| Types don't complete | Check the `assemblies` paths in the active configuration. Build the project and restart the language server. |
| A definition or property shows stale types | Rebuild the model project and run **Heddle: Restart Language Server** in VS Code. |
| An extension or function is not offered | The export attribute is missing, the method is not an eligible public static, or the assembly that exports it is not in `assemblies`. The server's log (`window/logMessage`) names every export it skipped and why. Exported names are the **lowercase** method names; lookup is ordinal and case‑sensitive. |

## Precompilation notes

The editor uses the model types from the last assembly load. After rebuilding, restart the
language server to refresh diagnostics and completions. The properties `HeddleObserveEngine`, `HeddleNodeFallback` and
`HeddleEmitUtf8Pieces` have no editor effect — where set, the build warns `HED7037` and ignores them.

See also: [syntax highlighting](syntax-highlighting.md) (grammar‑only setups),
[getting started](getting-started.md), and [the C# API](csharp-api.md) (hosting the facade
programmatically).
