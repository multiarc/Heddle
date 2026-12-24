using System.Collections.Generic;
using System.IO;
using System.Text;
using Heddle.Language;

namespace Heddle.Tool.Compile
{
    /// <summary>The design-time probe: a parse-only pass that collects each item's model spelling
    /// (<c>@model</c> directive or <c>ModelType</c> metadata) and writes <c>probe.json</c> with
    /// <c>stubs</c> (sanitized name, model spelling, generated namespace) and <c>unresolved</c>
    /// (spellings no image resolves). No engine compile, no image load beyond name resolution.</summary>
    internal static class Probe
    {
        internal sealed class Entry
        {
            internal string Key;
            internal string Sanitized;
            internal string ModelSpelling;
        }

        internal static void Run(CompileRequest request, IReadOnlyList<TemplateInput> templates,
            ImageLoadContext images, string generatedNamespace, ParserSettings settings)
        {
            var stubs = new List<Entry>();
            var unresolved = new List<string>();
            var seenUnresolved = new HashSet<string>(System.StringComparer.Ordinal);
            void CheckModel(string spelling, ICollection<string> usings)
            {
                if (!string.IsNullOrEmpty(spelling) && images.ResolveModelType(spelling, usings) == null &&
                    seenUnresolved.Add(spelling))
                    unresolved.Add(spelling);
            }

            foreach (var template in templates)
            {
                // Import-only rows serve the import map but declare no entry point.
                if (template.Item.IsImportOnly)
                    continue;
                var directives = ReadDirectives(template.Text, settings, CheckModel);
                string spelling = !string.IsNullOrEmpty(template.Item.ModelType)
                    ? template.Item.ModelType
                    : directives.Model;
                var entry = new Entry
                {
                    Key = template.Key,
                    Sanitized = SanitizeName.ForKey(template.Key),
                    ModelSpelling = spelling ?? string.Empty
                };
                stubs.Add(entry);
                CheckModel(spelling, directives.Usings);
            }

            var json = new StringBuilder();
            json.Append("{\"stubs\":[");
            for (int i = 0; i < stubs.Count; i++)
            {
                if (i > 0)
                    json.Append(',');
                json.Append("{\"key\":").Append(Quote(stubs[i].Key))
                    .Append(",\"name\":").Append(Quote(stubs[i].Sanitized))
                    .Append(",\"model\":").Append(Quote(stubs[i].ModelSpelling))
                    .Append(",\"namespace\":").Append(Quote(generatedNamespace ?? string.Empty))
                    .Append('}');
            }

            json.Append("],\"unresolved\":[");
            for (int i = 0; i < unresolved.Count; i++)
            {
                if (i > 0)
                    json.Append(',');
                json.Append(Quote(unresolved[i]));
            }

            json.Append("]}");
            string directory = Path.GetDirectoryName(request.Probe);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            File.WriteAllText(request.Probe, json.ToString(), new UTF8Encoding(false));
        }

        internal sealed class Directives
        {
            internal string Model;
            internal readonly List<string> Usings = new List<string>();
        }

        /// <summary>Expand imports in place so every chain has the definitions visible when it
        /// was parsed. Only an entry-file model supplies its design-time stub. Imported models
        /// still participate in deciding whether the intermediate model compile is needed.</summary>
        internal static Directives ReadDirectives(string text, ParserSettings settings = null,
            System.Action<string, ICollection<string>> importedModel = null)
        {
            var result = new Directives();
            if (string.IsNullOrEmpty(text) || !text.Contains('@'))
                return result;

            var root = DocumentParser.Parse(text, new ParserSettings
            {
                RootPath = settings?.RootPath ?? string.Empty,
                ImportReader = settings?.ImportReader,
                ImportIdentifier = settings?.ImportIdentifier,
                ProbeDirectiveLiterals = true
            }, out _);
            foreach (var output in root.OutputChains)
            {
                // Only the first call owns the chain's {{...}} body. As in HeddleCompiler,
                // a visible definition takes precedence over the same-named extension.
                var call = output.Chain[0];
                if (string.IsNullOrWhiteSpace(call.ParameterTemplate) ||
                    output.Context.DefenitionExists(call.ExtensionName))
                    continue;

                if (call.ExtensionName == "model")
                {
                    string spelling = call.ParameterTemplate.Trim();
                    if (output.ImportSource == null)
                        result.Model ??= spelling;
                    else
                        importedModel?.Invoke(spelling, result.Usings);
                }
                else if (call.ExtensionName == "using")
                    result.Usings.Add(call.ParameterTemplate.Trim());
            }
            return result;
        }

        private static string Quote(string value)
        {
            var sb = new StringBuilder(value.Length + 2);
            sb.Append('"');
            foreach (char c in value)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                            sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else
                            sb.Append(c);
                        break;
                }
            }

            sb.Append('"');
            return sb.ToString();
        }
    }
}
