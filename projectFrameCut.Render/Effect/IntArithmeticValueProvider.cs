using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using static projectFrameCut.Render.RenderAPIBase.EffectAndMixture.IFullDynamicValueProviderEffect;

namespace projectFrameCut.Render.Effect
{
    /// <summary>
    /// The arithmetic operation performed by an <see cref="IntArithmeticValueProviderEffect"/>.
    /// </summary>
    public enum IntArithmeticOperation
    {
        Add,
        Subtract,
        Multiply,
        Divide,
    }

    /// <summary>
    /// A value provider effect that computes the arithmetic result of two numeric inputs
    /// (<c>A</c> and <c>B</c>). Implements <see cref="IFullDynamicValueProviderEffect"/>; wrap with
    /// <see cref="FullDynamicToStaticValueProviderWrapper"/> for the <c>StaticOrHalfDynamic</c> pipeline.
    /// </summary>
    public class IntArithmeticValueProviderEffect : IFullDynamicValueProviderEffect
    {
        /// <summary>
        /// allow returning zero when divided by zero, instead of throwing an exception. 
        /// This is a global setting that affects all instances of this effect.
        /// </summary>
        public static bool ReturnZeroWhenDividedByZero = false;

        public bool IsDeterministic => true;
        public bool IsFrameIndependent => true;

        public bool Enabled { get; set; } = true;
        public int Index { get; set; }
        public string Name { get; set; } = "Int Arithmetic";
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string TypeName { get; set; } = "IntArithmeticAdd";
        public string? BindedEffectProvidingSystemID { get; set; }
        public string FromPlugin => InternalPluginBase.InternalPluginBaseID;
        public EffectImplementType ImplementType => EffectImplementType.FullDynamicValueProvider;
        public bool IsReorderable => false;
        public int RelativeWidth { get; set; }
        public int RelativeHeight { get; set; }

        /// <summary>
        /// The arithmetic operation to apply.
        /// </summary>
        public IntArithmeticOperation Operation { get; set; } = IntArithmeticOperation.Add;

        public Dictionary<string, object> Parameters { get; set; } = new();

        public static IEffect FromParametersDictionary(string typeName, IntArithmeticOperation operation, Dictionary<string, object> parameters)
        {
            return new IntArithmeticValueProviderEffect
            {
                TypeName = typeName,
                Operation = operation,
                Parameters = parameters ?? new Dictionary<string, object>(),
                Name = typeName,
            };
        }

        public IEffect WithParameters(Dictionary<string, object> parameters) => FromParametersDictionary(TypeName, Operation, parameters);
        public void Initialize() { }

        public DynamicValueProviderEffectFieldDescriptor[] Evaluate(EffectExecutionContext context, DynamicValueProviderEffectFieldDescriptor[] inputs)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            string outKey = context.OutputTypes.Count == 1 ? context.OutputTypes.Keys.First() : EffectProviderAnchorExtensions.OutputKey;
            var outType = context.OutputTypes.GetValueOrDefault(outKey, EffectArgumentFieldType.Numeric);

            object? a = Parameters.GetValueOrDefault("A");
            object? b = Parameters.GetValueOrDefault("B");
            if (ValueProviderFieldPayloadHelper.TryFindInput(inputs, "A", out var inputA))
            {
                if (ValueProviderFieldPayloadHelper.IsFailed(inputA.Payload, out var failedA))
                    return [new(outKey, outType, failedA)];
                if (ValueProviderFieldPayloadHelper.IsInactive(inputA.Payload, out var inactiveA))
                {
                    if (inactiveA.Reason != DynamicValueProviderInactiveReason.Unconnected)
                        return [new(outKey, outType, ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.UpstreamInactive))];
                }
                else a = ValueProviderFieldPayloadHelper.ToObject(inputA.Payload);
            }
            if (ValueProviderFieldPayloadHelper.TryFindInput(inputs, "B", out var inputB))
            {
                if (ValueProviderFieldPayloadHelper.IsFailed(inputB.Payload, out var failedB))
                    return [new(outKey, outType, failedB)];
                if (ValueProviderFieldPayloadHelper.IsInactive(inputB.Payload, out var inactiveB))
                {
                    if (inactiveB.Reason != DynamicValueProviderInactiveReason.Unconnected)
                        return [new(outKey, outType, ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.UpstreamInactive))];
                }
                else b = ValueProviderFieldPayloadHelper.ToObject(inputB.Payload);
            }

            try
            {
                object result = Calculate(a, b, Operation);
                return [new(outKey, outType, ValueProviderFieldPayloadHelper.FromObject(result))];
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return [new(outKey, outType, ValueProviderFieldPayloadHelper.Failed(ex))];
            }
        }

        internal static object Calculate(object? a, object? b, IntArithmeticOperation operation)
        {
            if (TryGetWhole(a, out var ai) && TryGetWhole(b, out var bi))
                return operation switch
                {
                    IntArithmeticOperation.Add => ai + bi,
                    IntArithmeticOperation.Subtract => ai - bi,
                    IntArithmeticOperation.Multiply => ai * bi,
                    IntArithmeticOperation.Divide => bi == 0 ? 0 : ai / bi,
                    _ => 0,
                };
            double da = ToDouble(a), db = ToDouble(b);
            return operation switch
            {
                IntArithmeticOperation.Add => da + db,
                IntArithmeticOperation.Subtract => da - db,
                IntArithmeticOperation.Multiply => da * db,
                IntArithmeticOperation.Divide => db == 0 && ReturnZeroWhenDividedByZero ? 0 : da / db,
                _ => 0d,
            };
        }

        private static object? Unwrap(object? raw) => raw is Func<object> func ? Unwrap(func()) : raw;

        private static bool TryGetWhole(object? raw, out int value)
        {
            value = 0;
            switch (EffectParamConvert.Normalize(Unwrap(raw)))
            {
                case int i: value = i; return true;
                case short s: value = s; return true;
                case long l when l is >= int.MinValue and <= int.MaxValue: value = (int)l; return true;
                case uint ui when ui <= int.MaxValue: value = (int)ui; return true;
                case ushort us: value = us; return true;
                case byte b: value = b; return true;
                case sbyte sb: value = sb; return true;
                case string text when int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed):
                    value = parsed; return true;
            }
            return false;
        }

        private static double ToDouble(object? raw) => TryParseDouble(Unwrap(raw), out var value) ? value : 0d;

        private static bool TryParseDouble(object? raw, out double value)
        {
            object? normalized = EffectParamConvert.Normalize(Unwrap(raw));
            switch (normalized)
            {
                case Half h: value = (double)h; return true;
                case float f when float.IsFinite(f): value = f; return true;
                case double d when double.IsFinite(d): value = d; return true;
                case decimal m: value = (double)m; return true;
                case sbyte or byte or short or ushort or int or uint or long or ulong:
                    value = Convert.ToDouble(normalized, CultureInfo.InvariantCulture); return true;
                case string text:
                    return double.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out value)
                        || double.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out value);
                default: value = 0d; return false;
            }
        }
    }

    /// <summary>
    /// The Render-side provider of the arithmetic value sources.
    /// Each registered type (IntArithmeticAdd, IntArithmeticSubtract, IntArithmeticMultiply,
    /// IntArithmeticDivide) is an instance with the corresponding <see cref="Operation"/>.
    /// </summary>
    public class IntArithmeticValueProviderProvider : EffectProviderBase
    {
        public override IReadOnlyList<EffectStage> SupportedStages => EffectStages.Values;

        public override bool IsDeterministic => true;
        public override bool IsFrameIndependent => true;

        public IntArithmeticValueProviderProvider()
        {
            Name = "Int Arithmetic";
        }

        /// <summary>
        /// The arithmetic operation of this provider instance.
        /// </summary>
        public IntArithmeticOperation Operation { get; init; } = IntArithmeticOperation.Add;

        public override string TypeName => "IntArithmetic" + Operation;

        public override EffectType TypeOfEffect => EffectType.NonIPictureOutputValueProvider;

        public override EffectTarget Target => EffectTarget.Pipeline | EffectTarget.ValueProvider;

        public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;

        protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineInFields() =>
            new Dictionary<string, EffectArgumentFieldDescriptor>
            {
                ["A"] = Field("A", EffectArgumentFieldType.Numeric, "0"),
                ["B"] = Field("B", EffectArgumentFieldType.Numeric, "0"),
            };

        protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineOutFields() =>
            SingleOutput(Field(OutputAnchorKey, EffectArgumentFieldType.Numeric, "0"));

        protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() => [];

        protected override EffectImplementType[] SupportedImplementTypes() => [EffectImplementType.NotSpecified];
    }
}
