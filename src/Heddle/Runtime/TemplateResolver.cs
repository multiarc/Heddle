using System;
using System.Collections.Generic;
using System.IO;
using Heddle.Data;
using Heddle.Exceptions;
using Heddle.Precompiled;

namespace Heddle.Runtime {
    public class TemplateResolver : ITemplateResolver
    {
        // Root-relative and separator-neutral. These were written with backslashes and a leading one, which made a
        // location a path only Windows reads — and only from the current drive's root, since a leading separator
        // makes Path.Combine discard the root it was given. Off Windows a backslash is an ordinary file-name
        // character, so every candidate was one long file name that File.Exists never found: the hosted arms served
        // precompiled templates and nothing else. `/` is a separator on every host, and Path.Combine joins these to
        // the root the resolver was constructed with, the way the TemplatePathType.None arm always has.
        private readonly string[] _viewPath = { "views/{1}/{0}", "views/{0}" };
        private readonly string[] _masterPath = { "views/base/{1}/{0}", "views/base/{0}" };

        private readonly string[] _partialPath =
            { "views/partial/{1}/{0}", "views/partial/{0}", "views/{1}/{0}", "views/{0}" };


        private readonly Dictionary<CacheKey, HeddleTemplate> _cache = new Dictionary<CacheKey, HeddleTemplate>();

        private readonly string _rootPath;
        private readonly bool _checkFileChange;
        private readonly OutputProfile _defaultProfile;
        private readonly bool _trimDirectiveLines;
        private readonly TemplateOptions _hostedDefaults;

        public TemplateResolver(string rootPath, bool checkFileChange = false)
            : this(rootPath, checkFileChange, OutputProfile.Html)
        {
        }

        /// <summary>
        /// Creates a resolver whose templates compile under the given default output profile; a per-call
        /// <see cref="CompileContext"/>'s options override it. The two-parameter constructor uses the 2.0
        /// default <see cref="OutputProfile.Html"/>.
        /// </summary>
        public TemplateResolver(string rootPath, bool checkFileChange, OutputProfile defaultProfile)
            : this(rootPath, checkFileChange, defaultProfile, true)
        {
        }

        /// <summary>
        /// Creates a resolver whose resolver-built templates compile under the given default profile and
        /// directive-line trimming setting; a per-call <see cref="CompileContext"/>'s options override both.
        /// The shorter constructors use the 2.0 defaults <c>(Html, true)</c>.
        /// </summary>
        public TemplateResolver(string rootPath, bool checkFileChange, OutputProfile defaultProfile,
            bool trimDirectiveLines) {
            if (string.IsNullOrWhiteSpace(rootPath)) throw new ArgumentException();
            _checkFileChange = checkFileChange;
            _rootPath = Path.GetDirectoryName(rootPath);
            _defaultProfile = defaultProfile;
            _trimDirectiveLines = trimDirectiveLines;
            _hostedDefaults = new TemplateOptions
            {
                RootPath = _rootPath, FileNamePostfix = TemplateKey.TemplateExtension,
                EnableFileChangeCheck = checkFileChange, ExpressionMode = ExpressionMode.FullCSharp,
                TrimDirectiveLines = trimDirectiveLines, OutputProfile = defaultProfile
            };
        }

        // A cached template captures both the compilation environment and its render policy.
        // Snapshot value settings before any @model or @profile directive changes the context.
        private readonly struct CacheKey : IEquatable<CacheKey>
        {
            private static readonly StringComparer Paths = Path.DirectorySeparatorChar == '\\'
                ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            private readonly string _path;
            private readonly (string Controller, string SourceName, ExType Model, ExType Root) _binding;
            private readonly (string Root, string Postfix, OutputProfile Profile, ExpressionMode Mode,
                bool Trim, bool Watch, bool Language, int Recursion, PrecompiledMismatchPolicy Mismatch, bool Strict) _options;
            private readonly object _functions, _encoder, _data, _reader, _identifier;
            private readonly (bool Present, long? Characters, long? Operations, TimeSpan? Time) _budget;

            internal CacheKey(string path, string sourceName, string controller, TemplateOptions options, CompileContext context,
                ExType explicitRoot = null)
            {
                _path = path;
                // GetTemplate creates a standalone binding. Only public Create accepts
                // a context whose root and current scope can differ.
                var scope = context?.ScopeType ?? Untyped;
                _binding = (controller, sourceName, scope, explicitRoot ?? scope);
                _options = (options.RootPath, options.FileNamePostfix, context?.OutputProfile ?? options.OutputProfile, options.ExpressionMode,
                    options.TrimDirectiveLines, options.EnableFileChangeCheck, options.ProvideLanguageFeatures,
                    options.MaxRecursionCount, options.PrecompiledMismatchPolicy, options.PrecompiledStrictLoad);
                _functions = options.Functions;
                _encoder = options.Encoder;
                var budget = options.RenderBudget;
                _budget = (budget != null, budget?.MaxOutputChars, budget?.MaxRenderOps, budget?.MaxRenderTime);
                _data = options.Data;
                _reader = context?.ImportReader;
                _identifier = context?.ImportIdentifier;
            }

            private static readonly ExType Untyped = typeof(object);

            public bool Equals(CacheKey other) => Paths.Equals(_path, other._path)
                && _binding.Equals(other._binding) && _options.Equals(other._options)
                && ReferenceEquals(_functions, other._functions) && ReferenceEquals(_encoder, other._encoder)
                && _budget.Equals(other._budget) && ReferenceEquals(_data, other._data)
                && ReferenceEquals(_reader, other._reader) && ReferenceEquals(_identifier, other._identifier);

            public override bool Equals(object obj) => obj is CacheKey other && Equals(other);
            public override int GetHashCode() => Paths.GetHashCode(_path) ^ _binding.GetHashCode()
                ^ _options.GetHashCode() ^ Identity(_functions) ^ Identity(_encoder) ^ _budget.GetHashCode() ^ Identity(_data);

            private static int Identity(object value) =>
                value == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
        }

        private bool TryCached(CacheKey key, out HeddleTemplate template)
        {
            lock (_cache)
                return _cache.TryGetValue(key, out template);
        }

        public HeddleTemplate GetTemplate(string viewName, string controllerName, out IEnumerable<string> searchedLocations, CompileContext context = null, TemplatePathType searchType = TemplatePathType.None) {
            if (viewName == null) throw new ArgumentNullException(nameof(viewName));
            if (controllerName == null) throw new ArgumentNullException(nameof(controllerName));
            HeddleTemplate result;
            TemplateOptions options;
            string path;
            string relative;
            // The effective profile/trimming for this operation: the caller's context options win, else the
            // resolver default. Probe and write always agree because Create keys on
            // the same values.
            OutputProfile profile = context?.OutputProfile ?? _defaultProfile;
            bool trim = context?.Options.TrimDirectiveLines ?? _trimDirectiveLines;
            switch (searchType) {
            case TemplatePathType.None:
                // Registry-first: consult before the cache probe and file check so a registered
                // manifest is looked up, not parsed and compiled. A miss (or a Fallback-policy gauntlet failure)
                // falls through to the unchanged dynamic path; with zero manifests this is one volatile read.
                if (ConsultPrecompiled(viewName, context, profile, trim, out result)) {
                    searchedLocations = null;
                    return result;
                }
                path = Path.Combine(_rootPath, viewName);
                options = context?.Options ?? RequestOptions(viewName, null, profile, trim);
                if (TryCached(new CacheKey(path, Path.ChangeExtension(viewName, null), controllerName, options, context), out result)) {
                    searchedLocations = null;
                    return result;
                }
                if (File.Exists(path)) {
                    searchedLocations = null;
                    if (context != null)
                        options = RequestOptions(viewName, context, profile, trim);
                    return Create(viewName, NewBinding(options, controllerName, context));
                }
                searchedLocations = new[] { path };
                return null;
            case TemplatePathType.View:
            case TemplatePathType.PartialView:
                // Both arms retain the caller's model binding. Only the expression
                // mode has a view-specific default, independent of how the file is found.
                path = Search(viewName, controllerName, searchType, profile, trim, context,
                    RequestModelType(context), out searchedLocations, out result, out relative);
                if (result != null || path == null)
                    return result;
                options = HostedOptions(relative, profile, trim, context, searchType);
                return Create(relative, NewBinding(options, controllerName, context));
            case TemplatePathType.Master:
                throw new TemplateCreateException("You cannot get master template using GetTemplate, please see Search method.");
            default:
                throw new ArgumentOutOfRangeException(nameof(searchType));
            }
        }

        public string Search(string viewName, string controllerName, TemplatePathType searchType,
            out IEnumerable<string> searchedLocations, out HeddleTemplate cached)
        {
            return Search(viewName, controllerName, searchType, _defaultProfile, _trimDirectiveLines, null,
                requestModelType: typeof(object), out searchedLocations, out cached, out _);
        }

        private string Search(string viewName, string controllerName, TemplatePathType searchType,
            OutputProfile profile, bool trim, CompileContext requestContext, Type requestModelType,
            out IEnumerable<string> searchedLocations, out HeddleTemplate cached, out string relativePath)
        {
            if (viewName == null) throw new ArgumentNullException(nameof(viewName));
            if (controllerName == null) throw new ArgumentNullException(nameof(controllerName));
            // Path normalization here differs deliberately from TemplateKey grammar; must stay in sync with registry consult.
            if (!Path.HasExtension(viewName))
            {
                viewName += TemplateKey.TemplateExtension;
            }
            if (viewName.Contains(".."))
                throw new ArgumentException("The view path cannot contain parent directory specifier ..");
            // `~/` is the host idiom for "from the root", and the locations below are already root-relative, so it
            // is dropped rather than turned into a leading separator that would root the candidate elsewhere.
            viewName = viewName.Replace("~/", "/").TrimStart('/', '\\');
            switch (searchType)
            {
                case TemplatePathType.None:
                    throw new TemplateCreateException("Search is not eligiable to non hosted views.");
                case TemplatePathType.View:
                    return Search(viewName, controllerName, _viewPath, profile, trim, requestContext,
                        requestModelType, out searchedLocations, out cached, out relativePath, searchType);
                case TemplatePathType.PartialView:
                    return Search(viewName, controllerName, _partialPath, profile, trim, requestContext,
                        requestModelType, out searchedLocations, out cached, out relativePath, searchType);
                case TemplatePathType.Master:
                    return Search(viewName, controllerName, _masterPath, profile, trim, requestContext,
                        requestModelType, out searchedLocations, out cached, out relativePath, searchType);
                default:
                    throw new ArgumentOutOfRangeException(nameof(searchType));
            }
        }

        /// <summary>The hosted probe ladder — three tiers: <b>registry</b>, then cache, then
        /// disk, each in location order — mirroring the <see cref="TemplatePathType.None"/> arm, which also consults
        /// the registry ahead of both tiers. Tier order beats location order, exactly as it already
        /// did for the cache: a cached location-2 template has always won over a location-1 file on disk.</summary>
        private string Search(string viewName, string controllerName, string[] locations, OutputProfile profile, bool trim,
            CompileContext requestContext, Type requestModelType, out IEnumerable<string> searchedLocations,
            out HeddleTemplate cached, out string relativePath, TemplatePathType searchType) {
            if (viewName == null) throw new ArgumentNullException(nameof(viewName));
            if (controllerName == null) throw new ArgumentNullException(nameof(controllerName));
            if (locations == null) throw new ArgumentNullException(nameof(locations));
            relativePath = null;
            // One substitution and one combine per location, reused by all three tiers. Each pass used to
            // re-run both, so a four-location partial formatted twelve strings to probe four places.
            var candidates = new string[locations.Length];
            var fullPaths = new string[locations.Length];
            for (int i = 0; i < locations.Length; i++) {
                candidates[i] = string.Format(locations[i], viewName, controllerName);
                fullPaths[i] = Path.Combine(_rootPath, candidates[i]);
            }
            for (int i = 0; i < candidates.Length; i++) {
                // Candidate path uses the same shared TemplateKey normalization as the build.
                if (!TemplateKey.TryNormalize(candidates[i], out var key))
                    continue;
                // Membership first: a location the registry never heard of — which is every location of
                // every view in a host that precompiles nothing — must not cost an options instance.
                if (!PrecompiledTemplates.CouldResolve(key))
                    continue;
                var options = HostedOptions(candidates[i], profile, trim, requestContext, searchType);
                // A miss, or a Fallback-policy gauntlet failure (an options fingerprint built Native cannot answer
                // these arms' FullCSharp request), falls through to the unchanged cache/disk ladder.
                if (PrecompiledTemplates.TryResolveNormalized(key, options, requestModelType, out var entry,
                    requestModelType == null ? (bool?)null : requestContext?.ScopeType?.IsDynamic ?? false)) {
                    // The strategy for the request the gauntlet just validated: its function registry,
                    // root path, recursion limit and strict-load setting, not the default shape.
                    // The registry already memoizes strategies by request shape.
                    cached = Bind(entry, options);
                    searchedLocations = null;
                    relativePath = candidates[i];
                    return fullPaths[i];
                }
            }
            for (int i = 0; i < fullPaths.Length; i++) {
                // The path already identifies the template. Reuse the default shape for
                // the common hosted cache lookup without allocating per-location options.
                var options = requestContext == null && profile == _defaultProfile && trim == _trimDirectiveLines
                    && candidates[i].EndsWith(TemplateKey.TemplateExtension, StringComparison.Ordinal)
                    ? _hostedDefaults : HostedOptions(candidates[i], profile, trim, requestContext, searchType);
                if (TryCached(new CacheKey(fullPaths[i], Path.ChangeExtension(candidates[i], null),
                    controllerName, options, requestContext), out cached)) {
                    searchedLocations = null;
                    relativePath = candidates[i];
                    return fullPaths[i];
                }
            }
            List<string> searched = new List<string>();
            for (int i = 0; i < fullPaths.Length; i++) {
                if (File.Exists(fullPaths[i])) {
                    cached = null;
                    searchedLocations = null;
                    relativePath = candidates[i];
                    return fullPaths[i];
                }
                // The path that was probed, not the pattern it came from: the un-substituted form reported
                // `views/{1}/{0}/index.heddle` as a location nobody had looked in.
                searched.Add(fullPaths[i]);
            }
            cached = null;
            searchedLocations = searched;
            return null;
        }

        // Resolver requests are independent compiles. Inheriting the parent's mutable
        // diagnostics and compiled-item map would make a failed sibling poison the next lookup.
        private static CompileContext NewBinding(TemplateOptions options, string controller, CompileContext parent)
        {
            // Generate supplies one model as both the initial scope and the root. A
            // separately resolved partial cannot read an enclosing render's root object.
            var context = new CompileContext(options, parent?.ScopeType) { ControllerName = controller };
            if (parent != null)
            {
                context.ImportReader = parent.ImportReader;
                context.ImportIdentifier = parent.ImportIdentifier;
            }
            return context;
        }

        private TemplateOptions HostedOptions(string relativePath, OutputProfile profile, bool trim,
            CompileContext parent, TemplatePathType searchType)
        {
            var options = RequestOptions(relativePath, parent, profile, trim);
            options.RootPath = _rootPath;
            options.FileNamePostfix = Path.GetExtension(relativePath);
            if (parent == null || searchType == TemplatePathType.View)
            {
                options.ExpressionMode = ExpressionMode.FullCSharp;
                options.EnableFileChangeCheck = _checkFileChange || options.EnableFileChangeCheck;
            }
            return options;
        }

        private TemplateOptions RequestOptions(string path, CompileContext parent, OutputProfile profile, bool trim)
        {
            string name = Path.ChangeExtension(path, null);
            var supplied = parent?.Options;
            var options = supplied == null ? new TemplateOptions(name)
            {
                EnableFileChangeCheck = _checkFileChange,
                RootPath = _rootPath,
                FileNamePostfix = Path.GetExtension(path)
            } : new TemplateOptions(supplied, name);
            options.RenderBudget = options.RenderBudget?.Snapshot();
            options.OutputProfile = profile;
            options.TrimDirectiveLines = trim;
            return options;
        }

        // Ordinary member access uses the current model, which can differ from the root.
        private static Type RequestModelType(CompileContext context) => context?.ScopeType?.Type ?? typeof(object);

        /// <summary>Registry consult for a <see cref="TemplatePathType.None"/> request. Derives the request's
        /// effective options (the caller's when present, else a synthesized view carrying this resolver's
        /// profile/trim/root/change-check) and its model type, then
        /// <see cref="PrecompiledTemplates.TryResolve(string,TemplateOptions,Type,out PrecompiledTemplateInfo)"/>.
        /// A hit returns a <see cref="HeddleTemplate"/> in precompiled-adapter mode; a miss or Fallback failure
        /// returns false.</summary>
        private bool ConsultPrecompiled(string viewName, CompileContext context, OutputProfile profile, bool trim,
            out HeddleTemplate result)
        {
            result = null;
            // Membership before options: with no manifest registered this is a normalization and a
            // dictionary probe, and the synthesized options a caller-less request would need are never built.
            if (!TemplateKey.TryNormalize(viewName, out var key) || !PrecompiledTemplates.CouldResolve(key))
                return false;

            var options = RequestOptions(viewName, context, profile, trim);
            if (!PrecompiledTemplates.TryResolveNormalized(key, options, RequestModelType(context), out var entry,
                context?.ScopeType?.IsDynamic ?? false))
                return false;

            // Bind under the same options that passed validation.
            result = Bind(entry, options);
            return true;
        }

        private static HeddleTemplate Bind(PrecompiledTemplateInfo entry, TemplateOptions options)
        {
            var binding = entry.GetBinding(options);
            return new HeddleTemplate(binding.Strategy, options.Encoder, options.RenderBudget,
                options, entry.ModelType, binding.Profile);
        }

        public HeddleTemplate Create(string viewName, CompileContext context) {
            if (context == null) throw new ArgumentNullException(nameof(context));
            var key = new CacheKey(Path.Combine(_rootPath, viewName), context.Options.TemplateName, context.ControllerName,
                context.Options, context, context.RootScopeType);
            var result = new HeddleTemplate(context);
            if (!result.Compiled)
                return result;
            result.CacheOwner = this;
            result.OnFileDeleted += OnDeleted;
            result.OnFileRenamed += OnRenamed;
            // Do not run compilation, extension hooks or watcher teardown under the cache lock.
            HeddleTemplate winner;
            lock (_cache)
            {
                if (!_cache.TryGetValue(key, out winner))
                {
                    _cache.Add(key, result);
                    return result;
                }
            }
            result.Dispose();
            return winner;
        }

        public void RemoveFromCache(HeddleTemplate template) {
            if (template == null)
                return;
            lock (_cache)
            {
                var keys = new List<CacheKey>();
                foreach (var pair in _cache)
                    if (pair.Value == template)
                        keys.Add(pair.Key);
                foreach (var key in keys)
                    _cache.Remove(key);
                if (ReferenceEquals(template.CacheOwner, this))
                {
                    template.CacheOwner = null;
                    template.OnFileDeleted -= OnDeleted;
                    template.OnFileRenamed -= OnRenamed;
                }
            }
        }

        private void OnRenamed(object sender, RenamedEventArgs e) {
            if (e.ChangeType == WatcherChangeTypes.Renamed) {
                var template = sender as HeddleTemplate;
                RemoveFromCache(template);
            }
        }

        private void OnDeleted(object sender, FileSystemEventArgs e) {
            if (e.ChangeType == WatcherChangeTypes.Deleted) {
                var template = sender as HeddleTemplate;
                RemoveFromCache(template);
            }
        }
    }
}
