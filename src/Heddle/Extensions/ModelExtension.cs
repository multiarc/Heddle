using System;
using Heddle.Attributes;
using Heddle.Core;
using Heddle.Data;

namespace Heddle.Extensions
{
    [ExtensionName("model")]
    [ZeroOutput]
    public class ModelExtension : AbstractExtension
    {
        public override ExType InitStart(InitContext initContext, ExType dataType, ExType chainedType, ExType parent)
        {
            if (initContext.CompileScope == null)
                throw new ArgumentNullException(nameof(initContext.CompileScope));
            base.InitStart(initContext, dataType, chainedType, parent);
            var nullScope = Scope.Null;
            initContext.ParameterTemplate = GetInnerResult(nullScope);
            if (!string.IsNullOrWhiteSpace(initContext.ParameterTemplate))
            {
                try
                {
                    ExType modelType = new ExType(initContext.ParameterTemplate, initContext.CompileScope.Namespaces);
                    initContext.CompileScope.ScopeType = modelType;
                    initContext.CompileScope.RootScopeType = modelType;
                    initContext.CompileScope.CompileContext.HasModelDirective = true;
                }
                catch (InvalidOperationException e)
                {
                    initContext.CompileScope.CompileErrors.Add(e.ToError(Position));
                }
            }
            return null;
        }

        public override object ProcessData(in Scope scope)
        {
            return null;
        }

        public override void RenderData(in Scope scope)
        {
        }
    }
}
