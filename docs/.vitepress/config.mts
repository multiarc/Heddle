import { defineConfig } from 'vitepress'
import { withMermaid } from 'vitepress-plugin-mermaid'
import { existsSync, readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
// Bundled grammars the Heddle grammar embeds. `@shikijs/langs/html` also carries its
// own javascript + css dependencies.
import csharpLangs from '@shikijs/langs/csharp'
import htmlLangs from '@shikijs/langs/html'

// Reuse the project's existing TextMate grammar as the single source of truth so
// every ```heddle block is highlighted at build time by VitePress's built-in Shiki.
// The grammar embeds `source.cs` (csharp) and `text.html.basic` (html); listing
// those under `embeddedLangs` makes Shiki load the bundled grammars so the grammar's
// `include`s resolve. If a build ever errors with "missing grammar for scope
// source.cs / text.html.basic", that list is the place to fix it.
const heddleGrammar = JSON.parse(
  readFileSync(
    fileURLToPath(new URL('../coloring-scheme/heddle.tmLanguage.json', import.meta.url)),
    'utf-8'
  )
)

const REPO_BLOB = 'https://github.com/multiarc/Heddle/blob/main/'

// Mermaid 11 bundles all the newer diagram grammars in one parser module. State
// diagrams have their own parser. Only prune loaders when every page is unambiguous.
// Includes, directives, comments before the diagram type and other diagrams keep
// Mermaid's full loader set, so authors can use them without editing this config.
function usesOnlyStateDiagrams(file: string) {
  if (!existsSync(file)) return false
  const source = readFileSync(file, 'utf8')
  const rest = source.replace(/^(?:`{3,}|~{3,})[ \t]*mermaid[ \t]*\r?\nstateDiagram(?:-v2)?[ \t]*$/gm, '')
  return !/mermaid|<!--\s*@include|^\s*<<</im.test(rest)
}

let stateDiagramsOnly = false

export default withMermaid(
  defineConfig({
    title: 'Heddle',
    description: 'A compiled, strongly-typed text template engine for .NET.',
    // Project Pages are served from https://multiarc.github.io/Heddle/.
    base: '/Heddle/',
    lastUpdated: true,

    // Windows fix: VitePress's resolvePageImports() canonicalizes the page path with
    // fs.realpathSync(), which "fixes" a lowercase drive letter (e:\) — as used by the
    // VS Code integrated terminal — to the real casing (E:\), while Rollup's
    // facadeModuleId keeps the lowercase form. The mismatch makes pageChunk undefined and
    // the build crashes with "Cannot read properties of undefined (reading 'imports')".
    // preserveSymlinks skips that realpathSync call, so both stay consistently cased.
    vite: {
      resolve: { preserveSymlinks: true },
      plugins: [{
        name: 'heddle-mermaid',
        apply: 'build',
        buildStart({ input }) {
          const pages = Object.values(input).filter(id => id.endsWith('.md'))
          stateDiagramsOnly = pages.length > 0 && pages.every(usesOnlyStateDiagrams)
        },
        resolveDynamicImport(id, importer) {
          if (!stateDiagramsOnly || !importer.endsWith('/mermaid/dist/mermaid.core.mjs')) return
          if (typeof id !== 'string' || !id.startsWith('./chunks/mermaid.core/')) return
          // Keep the full set if an upgrade changes the state loader naming scheme.
          if (!this.getModuleInfo(importer)?.code?.includes('/stateDiagram-v2-')) return
          if (!id.includes('/stateDiagram-')) return '\0unused-mermaid-diagram'
        },
        load(id) {
          if (id === '\0unused-mermaid-diagram') return 'throw Error("Unsupported Mermaid diagram")'
        },
        outputOptions(options) {
          // Split the shared rendering dependencies while keeping VitePress's
          // framework and theme chunk assignments.
          const fallback = options.manualChunks
          if (typeof fallback !== 'function') return
          options.manualChunks = (id, context) => {
            if (id.includes('/node_modules/cytoscape/')) return 'cytoscape'
            if (/\/node_modules\/(d3-[^/]+|dompurify|marked|roughjs|es-toolkit|khroma|stylis|@iconify|dagre-d3-es|dayjs|@braintree)\//.test(id))
              return 'diagram-utils'
            return fallback(id, context)
          }
        }
      }]
    },

    // Serve docs/README.md as the site home (/) without renaming the file, so the
    // existing README stays the single source and links to it still resolve.
    rewrites: { 'README.md': 'index.md' },

    // Contributor material that stays in the repo but is not published to the docs
    // site (D9): the spec set under docs/spec/**. The archive/** glob is retained for
    // any legacy contributor material that may return.
    srcExclude: [
      'archive/**',
      'spec/**'
    ],

    markdown: {
      languages: [
        ...(csharpLangs as any[]),
        ...(htmlLangs as any[]),
        {
          ...heddleGrammar,
          name: 'heddle',
          embeddedLangs: ['csharp', 'html']
        } as any
      ],
      // Rewrite repo-relative source links (../src/..., ../lib/..., ...) to GitHub blob
      // URLs opened in a new tab. Same-folder .md links and absolute URLs are untouched
      // and resolved natively by VitePress.
      config(md) {
        const defaultRender =
          md.renderer.rules.link_open ||
          ((tokens, idx, options, _env, self) => self.renderToken(tokens, idx, options))
        md.renderer.rules.link_open = (tokens, idx, options, env, self) => {
          const href = tokens[idx].attrGet('href')
          if (href && href.startsWith('../')) {
            tokens[idx].attrSet('href', REPO_BLOB + href.replace(/^(\.\.\/)+/, ''))
            tokens[idx].attrSet('target', '_blank')
            tokens[idx].attrSet('rel', 'noreferrer')
          }
          return defaultRender(tokens, idx, options, env, self)
        }

        // Heddle uses `{{ }}` pervasively. In Markdown prose and inline code Vue would
        // otherwise treat them as interpolation, so entity-encode the braces here.
        // This is scoped to rendered content only and never touches the VitePress
        // theme's own templates; fenced code blocks are already v-pre safe.
        const escapeMustache = (html: string) =>
          html.replace(/\{\{/g, '&#123;&#123;').replace(/\}\}/g, '&#125;&#125;')
        const defaultText = md.renderer.rules.text!
        md.renderer.rules.text = (tokens, idx, options, env, self) =>
          escapeMustache(defaultText(tokens, idx, options, env, self))
        const defaultCodeInline = md.renderer.rules.code_inline!
        md.renderer.rules.code_inline = (tokens, idx, options, env, self) =>
          escapeMustache(defaultCodeInline(tokens, idx, options, env, self))
      }
    },

    themeConfig: {
      nav: [
        { text: 'Getting Started', link: '/getting-started' },
        { text: 'Language', link: '/language-reference' },
        { text: 'C# API', link: '/csharp-api' },
        // Static page under docs/public/. `target` forces a real navigation so the
        // VitePress SPA router doesn't try to resolve it as an internal route.
        { text: 'Demo', link: '/demo.html', target: '_blank', rel: 'noreferrer' },
        { text: 'GitHub', link: 'https://github.com/multiarc/Heddle' }
      ],
      sidebar: [
        {
          text: 'Overview',
          items: [
            { text: 'Introduction', link: '/' },
            { text: 'Getting Started', link: '/getting-started' }
          ]
        },
        {
          text: 'Authoring Templates',
          items: [
            { text: 'Coming from Liquid', link: '/coming-from-liquid' },
            { text: 'Coming from Razor', link: '/coming-from-razor' },
            { text: 'Language Reference', link: '/language-reference' },
            { text: 'Native Expressions', link: '/native-expressions' },
            { text: 'Built-in Extensions', link: '/built-in-extensions' },
            { text: 'Patterns & Recipes', link: '/patterns' },
            { text: 'Editor Support', link: '/editor-support' }
          ]
        },
        {
          text: 'Using from C#',
          items: [
            { text: 'C# API Reference', link: '/csharp-api' },
            { text: 'Build-Time Pre-compilation', link: '/precompilation' }
          ]
        },
        {
          text: 'Extending & Internals',
          items: [
            { text: 'Writing Custom Extensions', link: '/custom-extensions' },
            { text: 'Architecture', link: '/architecture' },
            { text: 'Syntax Highlighting', link: '/syntax-highlighting' },
            { text: 'Building & Testing', link: '/building' }
          ]
        }
      ],
      search: { provider: 'local' },
      editLink: {
        pattern: 'https://github.com/multiarc/Heddle/edit/main/docs/:path',
        text: 'Edit this page on GitHub'
      },
      socialLinks: [{ icon: 'github', link: 'https://github.com/multiarc/Heddle' }]
    }
  })
)
