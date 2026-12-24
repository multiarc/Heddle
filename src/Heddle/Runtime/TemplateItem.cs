using System;
using System.Globalization;
using Heddle.Data;
using Heddle.Exceptions;
using Heddle.Helpers;
using Heddle.Runtime.Parameters;
using Heddle.Strings.Core;

namespace Heddle.Runtime {
    internal class TemplateItem: IDataProcessor {
        private bool _disposed;

        public ExType ReturnType { get; set; }

        public IRuntimeParameter Parameter { get; set; }

        public IExtension Extension { get; set; }

        internal IExtension InertBody { get; set; }

        public object ProcessData(in Scope scope)
        {
            var model = Parameter.GetParameter(scope);
            var modelScope = scope.Model(model);
            var result = Extension.ProcessData(modelScope);
#if DEBUG
            if (result != null && ReturnType != null && !ReturnType.Type.IsType(result))
            {
                throw new TemplateProcessingException
                    (string.Format
                        (CultureInfo.InvariantCulture, "Returned data type not valid. Needed [{0}] Got [{1}]",
                            ReturnType.Type.FullName,
                            result.GetType().FullName));
            }
#endif
            return result;
        }

        public void RenderData(in Scope scope)
        {
            var model = Parameter.GetParameter(scope);
            var modelScope = scope.Model(model);
            Extension.RenderData(modelScope);
        }

        public BlockPosition Position
        {
            get; set;
        }

        public void Dispose()
        {
            // CompiledItems shares these nodes between calls, including recursive definitions.
            // Mark before walking either edge so cycles terminate and each resource is released once.
            if (_disposed || FormCursor.Current?.Retains(this) == true)
                return;
            _disposed = true;
            Release(Parameter);
            Release(Extension);
            Release(InertBody);
        }

        // A user hook may throw. Keep walking the graph so parameters, siblings and
        // removed directives all get a chance to release their resources.
        private static void Release(IDisposable resource)
        {
            try
            {
                resource?.Dispose();
            }
            catch (Exception error)
            {
                System.Diagnostics.Trace.TraceError("Template resource disposal failed: {0}", error);
            }
        }
    }
}
