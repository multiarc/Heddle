using System;
using Heddle.Attributes;
using Heddle.Core;
using Heddle.Data;
using Heddle.Exceptions;
using Heddle.Language;
using Heddle.Runtime.Expressions;
using Heddle.Strings.Core;

namespace Heddle.Extensions
{
    [ExtensionName("out")]
    [SlotProjection]
    public class OutExtension : AbstractExtension
    {
        private bool _slotMode;
        private bool _forwardValue;
        private bool _composedGuard;
        private Func<object, object> _convertSlot;

        private const string GuardMessage =
            "'@out' expected the definition's projected content on the chained channel; it cannot take a value after a chained call.";

        public override ExType InitStart(InitContext initContext, ExType dataType, ExType chainedType, ExType parent)
        {
            var compileContext = initContext.CompileScope.CompileContext;
            var slotType = compileContext.SlotParameterType;
            var source = initContext.SourceItem;
            bool hasValue = source != null && HasOutValue(source.CallParameter);
            bool hasBody = !string.IsNullOrEmpty(initContext.ParameterTemplate);

            if (slotType != null)
            {
                // In slot-declaring contexts, every @out must pass a value; its type must be assignable to the slot type.
                _slotMode = true;
                _composedGuard = source != null && source.IsChainedConsumer;

                if (!hasValue)
                {
                    compileContext.CompileErrors.Add(
                        $"A definition with a slot parameter (out:: {slotType}) requires every '@out' in its body to pass a value: '@out(expr)'."
                            .ToError(source?.Position ?? Position, HeddleDiagnosticIds.SlotValueRequired));
                }
                else
                {
                    if (hasBody)
                    {
                        compileContext.CompileErrors.Add(
                            "'@out' cannot take both a slot value and a body."
                                .ToError(source.Position, HeddleDiagnosticIds.SlotValueWithBody));
                    }

                    if (dataType == null || dataType.IsDynamic)
                    {
                        compileContext.CompileErrors.Add(
                            "The slot value must have a static type, but it is 'dynamic' here."
                                .ToError(source.Position, HeddleDiagnosticIds.SlotValueTypeMismatch));
                    }
                    else if (!PropConversion.CanConvert(dataType, slotType, allowBoxToObject: false))
                    {
                        compileContext.CompileErrors.Add(
                            $"The slot value type {dataType.Type} is not assignable to the declared slot parameter type {slotType.Type}."
                                .ToError(source.Position, HeddleDiagnosticIds.SlotValueTypeMismatch));
                    }
                    else
                    {
                        _convertSlot = PropConversion.BuildNumericConvert(dataType.Type, slotType.Type);
                    }
                }

                base.InitStart(initContext, chainedType, parent, null);
                return typeof(string);
            }

            if (hasValue)
            {
                // @out(value) requires a slot parameter; different error message inside vs outside definition body.
                bool insideDefinition = initContext.ParseContext != null && initContext.ParseContext.InDefintionContext;
                var message = insideDefinition
                    ? "'@out' with a value requires the enclosing definition to declare a slot parameter: '<name(out:: Type)>'."
                    : "'@out' with a value is only valid inside a definition body.";
                compileContext.CompileErrors.Add(
                    message.ToError(source.Position, HeddleDiagnosticIds.SlotValueWithoutSlot));
            }

            base.InitStart(initContext, chainedType, parent, null);
            // Only a terminal output needs text. An enclosing call can consume
            // the actual typed value, such as the integer index of a loop.
            _forwardValue = !InnerExist && (initContext.IsArgument || initContext.IsChainedConsumer);
            return _forwardValue ? chainedType : typeof(string);
        }

        private Scope Project(in Scope scope)
        {
            if (_composedGuard || scope.SlotCarrier == null)
                throw new TemplateProcessingException(GuardMessage);
            var value = _convertSlot == null ? scope.ModelData : _convertSlot(scope.ModelData);
            return scope.SlotCarrier.InvocationScope.Model(value);
        }

        public override object ProcessData(in Scope scope)
        {
            if (_slotMode)
            {
                var projectionScope = Project(scope);
                return scope.SlotCarrier.RenderCallerContent(projectionScope);
            }

            if (_forwardValue)
                return scope.ChainedData;
            if (!InnerExist)
                return scope.ChainedData?.ToString() ?? string.Empty;

            var innerScope = scope.Model(scope.ChainedData, scope.ParentModelData);
            return GetInnerResult(innerScope);
        }

        public override void RenderData(in Scope scope)
        {
            if (_slotMode)
            {
                var projectionScope = Project(scope);
                scope.SlotCarrier.RenderCallerContentInto(projectionScope);
                return;
            }

            if (!InnerExist)
            {
                scope.Renderer.Render(scope.ChainedData?.ToString() ?? string.Empty);
                return;
            }

            var innerScope = scope.Model(scope.ChainedData, scope.ParentModelData);
            RenderInnerResult(innerScope);
        }

        /// <summary>The canonical five-way test lives in <see cref="SlotRules"/>; this stays as the extension's
        /// own vocabulary.</summary>
        private static bool HasOutValue(CallParameter callParameter) => SlotRules.HasOutValue(callParameter);
    }
}
