# Third-Party Notices

Heddle is licensed under the Apache License 2.0 (see [LICENSE](LICENSE)). It
makes use of the third-party components listed below. This file records
attribution for components whose source is **bundled into a shipped artifact**.
Components that are merely *declared dependencies* (restored independently by the
consumer from NuGet/npm) are listed afterwards for transparency; they are not
redistributed by this project and carry no attribution obligation of their own.

---

## Bundled / redistributed

### ANTLR — generated parser & runtime

The C# lexer/parser under `src/Heddle.Language/generated/` is produced by the
[ANTLR](https://www.antlr.org/) 4 tool from the project's own grammars and is
compiled into the shipped `Heddle.Language` assembly. At run time the assembly
depends on the **ANTLR 4 C# Runtime** (`Antlr4.Runtime.Standard`).

> Copyright (c) 2012-2022 The ANTLR Project. All rights reserved.
>
> Licensed under the **BSD 3-Clause License**.
> <https://github.com/antlr/antlr4/blob/master/LICENSE.txt>

The Heddle grammars themselves (`HeddleLexer.g4`, `HeddleParser.g4`,
`CSharp.g4`) are original works authored for this project and are covered by the
Heddle Apache-2.0 license.

### Ace editor & ANTLR JavaScript runtime (npm package `@multiarc/ace_heddle`)

The published npm bundle is a custom build of the **Ace** code editor that embeds
the **ANTLR 4 JavaScript runtime**. Both are redistributed as part of that
package and are covered by their own licenses (see the `LICENSE` and
`THIRD-PARTY-NOTICES` shipped inside the npm package):

> **Ace (Ajax.org Cloud9 Editor)** — Copyright (c) 2010, Ajax.org B.V.
> Licensed under the **BSD 3-Clause License**.
> <https://github.com/ajaxorg/ace/blob/master/LICENSE>

> **ANTLR 4 JavaScript Runtime** — Copyright (c) 2012-2022 The ANTLR Project.
> Licensed under the **BSD 3-Clause License**.
> <https://github.com/antlr/antlr4/blob/master/LICENSE.txt>

### VS Code extension (`multiarc.heddle`)

Every per-target VSIX bundles the extension's one runtime dependency, **vscode-languageclient**, and
its dependency closure into `dist/extension.js`. The license text of every package in the bundle ships
beside it in `dist/ThirdPartyNotices.txt`, generated at bundle time from what esbuild actually bundled,
so it is the authoritative list:

| Component | License |
| --- | --- |
| vscode-languageclient, vscode-languageserver-protocol, vscode-languageserver-types, vscode-languageserver-textdocument, vscode-jsonrpc | MIT |
| minimatch, @isaacs/nonrecursive-glob-match | BlueOak-1.0.0 |
| brace-expansion, balanced-match | MIT |
| semver | ISC |

### Packed tools (`Heddle.Tool`, `Heddle.LanguageServer`, `Heddle.Build`)

The two .NET tool packages and the build package carry their dependency closure inside the
package, so these are redistributed there, and every VSIX carries the `Heddle.LanguageServer` rows too:
its `server/` is that tool's publish output. The `Heddle` and `Heddle.Language` library packages declare
them instead:

| Component | License | Carried by |
| --- | --- | --- |
| Microsoft.CodeAnalysis.Common, Microsoft.CodeAnalysis.CSharp (Roslyn) | MIT | Heddle.Tool, Heddle.LanguageServer, Heddle.Build |
| Microsoft.CSharp | MIT | Heddle.Tool, Heddle.LanguageServer, Heddle.Build |
| Microsoft.Extensions.FileProviders.Abstractions, Microsoft.Extensions.FileProviders.Embedded, Microsoft.Extensions.Primitives | MIT | Heddle.Tool, Heddle.LanguageServer, Heddle.Build |
| System.Memory, System.Text.Encodings.Web | MIT | Heddle.Tool, Heddle.LanguageServer, Heddle.Build |
| Antlr4.Runtime.Standard | BSD-3-Clause | Heddle.Tool, Heddle.LanguageServer, Heddle.Build |
| StreamJsonRpc, Nerdbank.Streams | MIT | Heddle.LanguageServer |
| MessagePack, MessagePack.Annotations, Microsoft.NET.StringTools | MIT | Heddle.LanguageServer |
| Nerdbank.MessagePack, PolyType, Newtonsoft.Json | MIT | Heddle.LanguageServer |
| Microsoft.VisualStudio.Threading.Only, Microsoft.VisualStudio.Validation | MIT | Heddle.LanguageServer |
| System.Reflection.Metadata | MIT | Heddle.Build (beside the MSBuild task) |

---

## Declared dependencies (not redistributed by this project)

These are resolved from NuGet by consumers of the `Heddle` / `Heddle.Language`
packages and are listed here only for transparency.

| Component | License |
| --- | --- |
| Antlr4.Runtime.Standard | BSD-3-Clause |
| Microsoft.CodeAnalysis.CSharp (Roslyn) | MIT |
| Microsoft.CSharp | MIT |
| Microsoft.Extensions.FileProviders.Embedded | MIT |
| System.Memory | MIT |
| System.Text.Encodings.Web | MIT |

## Build- and test-time only (never shipped)

Used to build, test, benchmark, or document the project. Not part of any shipped
artifact.

| Component | License | Used for |
| --- | --- | --- |
| ANTLR 4 tool (`antlr-4.13.1-complete.jar`) | BSD-3-Clause | Grammar code generation |
| Java / JDK | (vendor-dependent) | Running the ANTLR tool |
| xunit.v3 (on Microsoft.Testing.Platform) | Apache-2.0 | Unit tests |
| BenchmarkDotNet | MIT | Performance benchmarks |
| Microsoft.AspNetCore.Mvc.* (Razor) | MIT | Benchmark comparison baseline |
| VitePress, Vue, Mermaid, Shiki (and transitive deps) | MIT / ISC / BSD | Documentation site |
