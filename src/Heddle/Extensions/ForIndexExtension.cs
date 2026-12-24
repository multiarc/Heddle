using Heddle.Attributes;
using Heddle.Core;
using Heddle.Data;
using Heddle.Exceptions;
using Heddle.Strings;
using Range = Heddle.Models.Range;

namespace Heddle.Extensions
{
    [ExtensionName("for")]
    [DataType(typeof(Heddle.Models.Range))]
    [DataType(typeof(int))]   // @for(5) / @for(Count): iterate 0…n−1
    public class ForIndexExtension : AbstractExtension
    {
        public override ExType InitStart(InitContext initContext, ExType dataType, ExType chainedType, ExType parent)
        {
            return base.InitStart(initContext, parent, typeof(int), null);
        }

        private static Range GetRange(object data)
        {
            if (data is int count)
                return new Range(0, count);
            if (!(data is Range range))
                return default;
            // Host-supplied ranges can bypass the built-in function's step validation.
            if (range.Start < range.Last && range.Step <= 0)
                throw new TemplateProcessingException("@for requires a positive range step.");
            return range;
        }

        public override object ProcessData(in Scope scope)
        {
            var range = GetRange(scope.ModelData);
            // One-time probe type-test, then a per-iteration deadline check (the value path accumulates before
            // it reaches the sink, so the deadline is its only bound).
            var probe = scope.Renderer as IBudgetProbe;
            var builder = new ExStringBuilder();
            // The final increment can exceed Int32.MaxValue. Every visited index still fits in int.
            for (long i = range.Start; i < range.Last; i += range.Step)
            {
                probe?.TickDeadline();
                var parentData = scope.Parent((int)i);
                builder.Append(GetInnerResult(parentData));
            }

            return builder.ToString();
        }

        public override void RenderData(in Scope scope)
        {
            var range = GetRange(scope.ModelData);

            // Type-test the held renderer for the budget probe once, before the loop, then enforce the
            // wall-clock deadline per iteration so a zero-output loop (no render op) still terminates.
            var probe = scope.Renderer as IBudgetProbe;
            for (long i = range.Start; i < range.Last; i += range.Step)
            {
                probe?.TickDeadline();
                var parentData = scope.Parent((int)i);
                RenderInnerResult(parentData);
            }
        }
    }
}
