using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using Heddle.Attributes;
using Heddle.Core;
using Heddle.Data;
using Heddle.Language;
using Heddle.Runtime;

namespace Heddle.Extensions {
    /// <summary>
    /// <para>Partial Template</para>
    /// <para>Optional parameter is sub-template (fully inclusive)</para>
    /// </summary>
    [ExtensionName ("partial")]
    [ChildTemplateHost]
    public class PartialExtension: AbstractExtension
    {
        protected HeddleTemplate InnerTemplate;
        internal RuntimeDocument ChildDocument => InnerTemplate?.CurrentDocument;

        public override object ProcessData (in Scope scope)
        {
            if (InnerTemplate == null || scope.Renderer == null)
                return InnerTemplate?.Generate(scope.ModelData, scope.ChainedData);

            // A compiled strategy is shared across requests. Collect the value under the
            // active render's encoder and deadline, even when the child was bound earlier.
            var value = new ScopeRenderer(0);
            value.SetOutputEncoder((scope.Renderer as IEncoderCarrier)?.Encoder);
            var sink = (scope.Renderer as IBudgetProbe)?.ForValue(value) ?? value;
            InnerTemplate.Render(scope.ModelData, scope.ChainedData, null, sink);
            return value.ToString();
        }

        public override void RenderData(in Scope scope)
        {
            // Stream through caller's renderer instead of materializing. Argument signature matches Generate for byte-identity.
            InnerTemplate?.Render(scope.ModelData, scope.ChainedData, null, scope.Renderer);
        }

        public override ExType InitStart(InitContext initContext, ExType dataType, ExType chainedType, ExType parent)
        {
            if (initContext.CompileScope == null)
                throw new ArgumentNullException(nameof(initContext.CompileScope));
            base.InitStart(initContext, dataType, chainedType, parent);
            var nullScope = Scope.Null;
            initContext.ParameterTemplate = GetInnerResult(nullScope);
            if (!string.IsNullOrEmpty(initContext.ParameterTemplate)) {
                string templateName = initContext.ParameterTemplate.Trim();
                if (!string.IsNullOrEmpty(templateName))
                {
                    initContext.CompileScope.CompileContext.AddDelayedCompileTemplate(
                        new CompileScope(new CompileContext(initContext.CompileScope.CompileContext, dataType, templateName),
                            initContext.CompileScope.CSharpContext), initContext.ParseContext, this);
                }
            }
            return typeof (string);
        }

        public override void CompleteInit(CompileScope newScope, ParseContext parseContext)
        {
            var context = newScope.CompileContext;
            var settings = new ParserSettings { RootPath = newScope.Options.RootPath };
            string file = newScope.Options.TemplateName + newScope.Options.FileNamePostfix;
            string path = settings.ResolveImportPath(file);
            string key = settings.ImportIdentity(file);
            var active = context.ActivePartials ??= new HashSet<string>(StringComparer.Ordinal);
            int errors = newScope.CompileErrors.Count;
            int warnings = newScope.CompileWarnings.Count;
            // Each partial starts another parser and compiler on this stack. Editor requests
            // also use the existing composition import depth and expansion bounds.
            if (!HasStackSpace() || (context.Analysis != null && active.Count >= ParserSettings.MaxImportDepth))
                newScope.CompileErrors.Add("Partial templates are nested too deeply."
                    .ToError(Position, HeddleDiagnosticIds.TemplateNestedTooDeeply));
            else if (context.Analysis != null && context.Analysis.RemainingPartials-- <= 0)
                newScope.CompileErrors.Add("Too many partial templates in one compile.".ToError(Position));
            else if (!active.Add(key))
                newScope.CompileErrors.Add($"Partial template cycle at '{path}'.".ToError(Position));
            else
            {
                try
                {
                    CompileChild(context, path);
                }
                finally
                {
                    active.Remove(key);
                }
            }

            if (newScope.Options.ProvideLanguageFeatures)
            {
                var origin = new ImportOrigin(path, parseContext?.ImportOrigin?.Site ?? Position);
                Stamp(newScope.CompileErrors, errors, origin);
                Stamp(newScope.CompileWarnings, warnings, origin);
            }
        }

        private static bool HasStackSpace()
        {
#if NETSTANDARD2_0
            try
            {
                RuntimeHelpers.EnsureSufficientExecutionStack();
                return true;
            }
            catch (InsufficientExecutionStackException)
            {
                return false;
            }
#else
            return RuntimeHelpers.TryEnsureSufficientExecutionStack();
#endif
        }

        private void CompileChild(CompileContext context, string path)
        {
            InnerTemplate = new HeddleTemplate();
            var child = context.ForPartialCompilation();
            HeddleCompileResult result;
            if (context.Analysis == null || !string.IsNullOrEmpty(context.Options.FileNamePostfix))
                result = InnerTemplate.Compile(child);
            else
            {
                // With no postfix the editor resolves explicit filenames. The public file
                // compilation API requires a nonempty postfix.
                string text;
                try
                {
                    text = File.ReadAllText(path);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException ||
                    e is ArgumentException || e is NotSupportedException)
                {
                    context.CompileErrors.Add($"File not found [{path}].".ToError(Position));
                    return;
                }
                result = InnerTemplate.Compile(text, child);
            }

            // Append only this child's result. Earlier sibling failures must neither
            // block finalization nor be copied and searched once per later call.
            if (!result.Success)
                context.CompileErrors.AddRange(result.Errors);
            context.CompileWarnings.AddRange(child.CompileWarnings);
            if (context.Options.ProvideLanguageFeatures && result.Context != null)
                context.CompileWarnings.AddRange(result.Context.Warnings);
        }

        private static void Stamp<T>(List<T> entries, int start, ImportOrigin origin) where T : HeddleCompileError
        {
            for (int i = start; i < entries.Count; i++)
            {
                if (entries[i].ImportOrigin == null)
                    entries[i].ImportOrigin = origin;
                else
                    entries[i].ImportOrigin.Site = origin.Site;
            }
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            InnerTemplate?.Dispose();
        }
    }
}
