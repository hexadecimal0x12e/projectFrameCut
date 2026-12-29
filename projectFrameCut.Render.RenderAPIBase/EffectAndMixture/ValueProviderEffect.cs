using projectFrameCut.Drawing.Base;
using projectFrameCut.Drawing.Vector;
using System.Collections.ObjectModel;
using System.Text.Json;

namespace projectFrameCut.Render.RenderAPIBase.EffectAndMixture
{
    /// <summary>
    /// An effect that computes one or many outputs for the full dynamic effect pipeline from one or many inputs in a single evaluation pass.
    /// </summary>
    public interface IFullDynamicValueProviderEffect : IEffect
    {
        EffectType IEffect.TypeOfEffect => EffectType.FullDynamicValueProviderEffect;

        /// <summary>
        /// Evaluates the effect and produces dynamic value provider output field descriptors.
        /// </summary>
        /// <param name="context">The execution context for the effect evaluation.</param>
        /// <param name="inputs">The input field descriptors to evaluate.</param>
        /// <returns>The resulting dynamic value provider effect field descriptors.</returns>
        public DynamicValueProviderEffectFieldDescriptor[] Evaluate(EffectExecutionContext context, DynamicValueProviderEffectFieldDescriptor[] inputs);

        /// <summary>
        /// Describes a field supplied dynamically by a value provider.
        /// </summary>
        /// <param name="Key">The field key.</param>
        /// <param name="Type">The field argument type.</param>
        /// <param name="Payload">The payload that supplies the field value.</param>
        public record struct DynamicValueProviderEffectFieldDescriptor(string Key, EffectArgumentFieldType Type, ValueProviderFieldPayload Payload);

        /// <summary>
        /// Describes an inactive field of a dynamic value provider effect.
        /// </summary>
        /// <param name="Reason">Why this field is inactive (e.g. unconnected, null output, condition not met, upstream inactive).</param>
        public record struct DynamicValueProviderEffectInactiveFieldDescriptor(DynamicValueProviderInactiveReason Reason = DynamicValueProviderInactiveReason.Unspecified);

        /// <summary>
        /// Describes a failure reported by a dynamic value provider effect.
        /// </summary>
        /// <param name="Message">The failure message.</param>
        /// <param name="Exception">The exception that caused the failure, or null when no exception is available.</param>
        public record struct DynamicValueProviderEffectFailedFieldDescriptor(string Message, Exception? Exception);

        /// <summary>
        /// Represent a field with custom contract based on <see cref="CustomEffectPortValue"/>.
        /// </summary>
        /// <param name="ContractId">see <see cref="CustomEffectPortValue.ContractId"/></param>
        /// <param name="Data">see <see cref="CustomEffectPortValue.Data"/></param>
        public record struct DynamicValueProviderEffectCustomContractFieldDescriptor(string ContractId, JsonElement Data);

        /// <summary>
        /// A union type holding all supported payload types for dynamic value provider effect fields.
        /// </summary>
        public union ValueProviderFieldPayload(
            IPicture, IPicture<float16>, IPicture<byte>, IPicture<ushort>, IHwAccelPicture,
            int,
            uint, 
            long,
            ulong,
            float, double,
            string,
            bool,
            PictureExtensions.Pixel<byte>, PictureExtensions.Pixel<ushort>, PictureExtensions.Pixel<float16>,
            ClipPositionTuple,
            VectorCanvasElement, VectorPicture,
            IAudioSamples<float>,
            ISpeedVarianceProvider,
            ValueProviderFieldPayload[], Func<int, ValueProviderFieldPayload>,
            Dictionary<string, ValueProviderFieldPayload>, Func<string, ValueProviderFieldPayload>,
            DynamicValueProviderEffectCustomContractFieldDescriptor,
            DynamicValueProviderEffectInactiveFieldDescriptor,
            DynamicValueProviderEffectFailedFieldDescriptor);
    }

    /// <summary>
    /// Describes why a dynamic value provider field is inactive.
    /// </summary>
    public enum DynamicValueProviderInactiveReason
    {
        Unspecified = 0,
        Unconnected = 1,
        NullOutput = 2,
        ConditionNotMet = 3,
        UpstreamInactive = 4,
        Disabled = 5,
        OutOfScope = 6,
    }

    /// <summary>
    /// Conversion and inspection helpers for <see cref="IFullDynamicValueProviderEffect.ValueProviderFieldPayload"/>.
    /// </summary>
    public static class ValueProviderFieldPayloadHelper
    {
        public static bool IsInactive(IFullDynamicValueProviderEffect.ValueProviderFieldPayload payload) =>
            payload.Value is IFullDynamicValueProviderEffect.DynamicValueProviderEffectInactiveFieldDescriptor;

        public static bool IsInactive(IFullDynamicValueProviderEffect.ValueProviderFieldPayload payload, out IFullDynamicValueProviderEffect.DynamicValueProviderEffectInactiveFieldDescriptor inactive)
        {
            if (payload.Value is IFullDynamicValueProviderEffect.DynamicValueProviderEffectInactiveFieldDescriptor desc)
            {
                inactive = desc;
                return true;
            }
            inactive = default;
            return false;
        }

        public static bool IsFailed(IFullDynamicValueProviderEffect.ValueProviderFieldPayload payload) =>
            payload.Value is IFullDynamicValueProviderEffect.DynamicValueProviderEffectFailedFieldDescriptor;

        public static bool IsFailed(IFullDynamicValueProviderEffect.ValueProviderFieldPayload payload, out IFullDynamicValueProviderEffect.DynamicValueProviderEffectFailedFieldDescriptor failed)
        {
            if (payload.Value is IFullDynamicValueProviderEffect.DynamicValueProviderEffectFailedFieldDescriptor desc)
            {
                failed = desc;
                return true;
            }
            failed = default;
            return false;
        }

        public static bool IsArray(IFullDynamicValueProviderEffect.ValueProviderFieldPayload payload) =>
            payload.Value is IFullDynamicValueProviderEffect.ValueProviderFieldPayload[]
                or Func<int, IFullDynamicValueProviderEffect.ValueProviderFieldPayload>;

        public static bool IsArray(IFullDynamicValueProviderEffect.ValueProviderFieldPayload payload, out IFullDynamicValueProviderEffect.ValueProviderFieldPayload[] array)
        {
            if (payload.Value is IFullDynamicValueProviderEffect.ValueProviderFieldPayload[] arr)
            {
                array = arr;
                return true;
            }
            array = [];
            return false;
        }

        public static bool IsReadOnlyArray(IFullDynamicValueProviderEffect.ValueProviderFieldPayload payload, out Func<int, IFullDynamicValueProviderEffect.ValueProviderFieldPayload> getter)
        {
            if (payload.Value is Func<int, IFullDynamicValueProviderEffect.ValueProviderFieldPayload> fn)
            {
                getter = fn;
                return true;
            }
            getter = null!;
            return false;
        }

        public static bool IsDictionary(IFullDynamicValueProviderEffect.ValueProviderFieldPayload payload) =>
            payload.Value is Dictionary<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload>
                or Func<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload>;

        public static bool IsDictionary(IFullDynamicValueProviderEffect.ValueProviderFieldPayload payload, out Dictionary<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload> dictionary)
        {
            if (payload.Value is Dictionary<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload> dict)
            {
                dictionary = dict;
                return true;
            }
            dictionary = null!;
            return false;
        }

        public static bool IsReadOnlyDictionary(IFullDynamicValueProviderEffect.ValueProviderFieldPayload payload, out Func<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload> getter)
        {
            if (payload.Value is Func<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload> fn)
            {
                getter = fn;
                return true;
            }
            getter = null!;
            return false;
        }

        public static IFullDynamicValueProviderEffect.ValueProviderFieldPayload WrapAsArray(IFullDynamicValueProviderEffect.ValueProviderFieldPayload payload) =>
            IsInactive(payload)
            || IsFailed(payload)
            || payload.Value is IFullDynamicValueProviderEffect.ValueProviderFieldPayload[]
            || payload.Value is Func<int, IFullDynamicValueProviderEffect.ValueProviderFieldPayload>
                ? payload
                : new IFullDynamicValueProviderEffect.ValueProviderFieldPayload[] { payload };

        public static bool TryGetArrayElement(
            IFullDynamicValueProviderEffect.ValueProviderFieldPayload payload,
            int index,
            out IFullDynamicValueProviderEffect.ValueProviderFieldPayload element)
        {
            if (payload.Value is IFullDynamicValueProviderEffect.ValueProviderFieldPayload[] arr
                && (uint)index < (uint)arr.Length)
            {
                element = arr[index];
                return true;
            }
            if (payload.Value is Func<int, IFullDynamicValueProviderEffect.ValueProviderFieldPayload> getter)
            {
                element = getter(index);
                return true;
            }
            element = default;
            return false;
        }

        public static IFullDynamicValueProviderEffect.ValueProviderFieldPayload[] SetArrayElement(
            IFullDynamicValueProviderEffect.ValueProviderFieldPayload payload,
            int index,
            IFullDynamicValueProviderEffect.ValueProviderFieldPayload value)
        {
            if (payload.Value is Func<int, IFullDynamicValueProviderEffect.ValueProviderFieldPayload>)
                throw new NotSupportedException("Cannot modify a read-only dynamic array provider (Func<int, ValueProviderFieldPayload>).");
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            var source = payload.Value is IFullDynamicValueProviderEffect.ValueProviderFieldPayload[] arr ? arr : [];
            int newLength = Math.Max(source.Length, index + 1);
            var copy = new IFullDynamicValueProviderEffect.ValueProviderFieldPayload[newLength];
            if (source.Length > 0)
                Array.Copy(source, copy, source.Length);
            for (int i = source.Length; i < index; i++)
                copy[i] = Inactive(DynamicValueProviderInactiveReason.NullOutput);
            copy[index] = value;
            return copy;
        }

        public static IFullDynamicValueProviderEffect.ValueProviderFieldPayload[] AppendToArray(
            IFullDynamicValueProviderEffect.ValueProviderFieldPayload? baseArray,
            ReadOnlySpan<IFullDynamicValueProviderEffect.ValueProviderFieldPayload> items,
            bool flatten = false)
        {
            var result = new List<IFullDynamicValueProviderEffect.ValueProviderFieldPayload>();
            if (baseArray is { } existing && !IsInactive(existing) && !IsFailed(existing))
            {
                if (existing.Value is Func<int, IFullDynamicValueProviderEffect.ValueProviderFieldPayload>)
                    throw new NotSupportedException("Cannot append to a read-only dynamic array provider (Func<int, ValueProviderFieldPayload>).");
                if (existing.Value is IFullDynamicValueProviderEffect.ValueProviderFieldPayload[] arr)
                    result.AddRange(arr);
                else
                    result.Add(existing);
            }
            for (int i = 0; i < items.Length; i++)
            {
                var item = items[i];
                if (flatten && item.Value is Func<int, IFullDynamicValueProviderEffect.ValueProviderFieldPayload>)
                    throw new NotSupportedException("Cannot flatten a read-only dynamic array provider (Func<int, ValueProviderFieldPayload>) into an array.");
                if (flatten && item.Value is IFullDynamicValueProviderEffect.ValueProviderFieldPayload[] nested)
                    result.AddRange(nested);
                else
                    result.Add(item);
            }
            return result.ToArray();
        }

        public static bool TryGetDictionaryValue(
            IFullDynamicValueProviderEffect.ValueProviderFieldPayload payload,
            string key,
            out IFullDynamicValueProviderEffect.ValueProviderFieldPayload value)
        {
            if (payload.Value is Dictionary<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload> dict
                && dict.TryGetValue(key, out value))
                return true;
            if (payload.Value is Func<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload> getter)
            {
                value = getter(key);
                return true;
            }
            value = default;
            return false;
        }

        public static Dictionary<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload> SetDictionaryValue(
            IFullDynamicValueProviderEffect.ValueProviderFieldPayload payload,
            string key,
            IFullDynamicValueProviderEffect.ValueProviderFieldPayload value)
        {
            if (payload.Value is Func<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload>)
                throw new NotSupportedException("Cannot modify a read-only dynamic string dictionary provider (Func<string, ValueProviderFieldPayload>).");
            var copy = payload.Value is Dictionary<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload> dict
                ? new Dictionary<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload>(dict, StringComparer.Ordinal)
                : new Dictionary<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload>(StringComparer.Ordinal);
            copy[key] = value;
            return copy;
        }

        public static Dictionary<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload> AppendToDictionary(
            IFullDynamicValueProviderEffect.ValueProviderFieldPayload? baseDictionary,
            ReadOnlySpan<(string Key, IFullDynamicValueProviderEffect.ValueProviderFieldPayload Value)> entries)
        {
            if (baseDictionary is { } existingBase
                && !IsInactive(existingBase)
                && !IsFailed(existingBase)
                && existingBase.Value is Func<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload>)
                throw new NotSupportedException("Cannot append to a read-only dynamic string dictionary provider (Func<string, ValueProviderFieldPayload>).");
            var copy = baseDictionary is { } existing
                && !IsInactive(existing)
                && !IsFailed(existing)
                && existing.Value is Dictionary<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload> dict
                ? new Dictionary<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload>(dict, StringComparer.Ordinal)
                : new Dictionary<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload>(StringComparer.Ordinal);
            for (int i = 0; i < entries.Length; i++)
                copy[entries[i].Key] = entries[i].Value;
            return copy;
        }

        public static IFullDynamicValueProviderEffect.ValueProviderFieldPayload Inactive(DynamicValueProviderInactiveReason reason = DynamicValueProviderInactiveReason.Unspecified) =>
            new IFullDynamicValueProviderEffect.DynamicValueProviderEffectInactiveFieldDescriptor(reason);

        public static IFullDynamicValueProviderEffect.ValueProviderFieldPayload Failed(string message, Exception? exception = null) =>
            new IFullDynamicValueProviderEffect.DynamicValueProviderEffectFailedFieldDescriptor(message, exception);

        public static IFullDynamicValueProviderEffect.ValueProviderFieldPayload Failed(Exception exception) =>
            new IFullDynamicValueProviderEffect.DynamicValueProviderEffectFailedFieldDescriptor(exception.Message, exception);

        public static IFullDynamicValueProviderEffect.ValueProviderFieldPayload FromObject(object? value, DynamicValueProviderInactiveReason nullReason = DynamicValueProviderInactiveReason.NullOutput) =>
            value switch
            {
                null => Inactive(nullReason),
                IFullDynamicValueProviderEffect.ValueProviderFieldPayload existing => existing,
                IFullDynamicValueProviderEffect.DynamicValueProviderEffectInactiveFieldDescriptor inactive => inactive,
                IFullDynamicValueProviderEffect.DynamicValueProviderEffectFailedFieldDescriptor failed => failed,
                IFullDynamicValueProviderEffect.DynamicValueProviderEffectCustomContractFieldDescriptor custom => custom,
                CustomEffectPortValue customPort => new IFullDynamicValueProviderEffect.DynamicValueProviderEffectCustomContractFieldDescriptor(customPort.ContractId, customPort.Data),
                IPicture picture => picture,
                int i => i,
                uint u => u,
                long l => l,
                ulong ul => ul,
                float f => f,
                double d => d,
                Half h => (float)h,
                decimal m => (double)m,
                sbyte sb => (int)sb,
                byte b => (int)b,
                short s => (int)s,
                ushort us => (uint)us,
                string str => str,
                bool bo => bo,
                PictureExtensions.Pixel<byte> p8 => p8,
                PictureExtensions.Pixel<ushort> p16 => p16,
                PictureExtensions.Pixel<float16> pf16 => pf16,
                ClipPositionTuple pos => pos,
                VectorCanvasElement vce => vce,
                VectorPicture vp => vp,
                IAudioSamples<float> audio => audio,
                ISpeedVarianceProvider speed => speed,
                IFullDynamicValueProviderEffect.ValueProviderFieldPayload[] array => array,
                Func<int, IFullDynamicValueProviderEffect.ValueProviderFieldPayload> arrayGetter => arrayGetter,
                Dictionary<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload> dict => dict,
                Func<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload> dictGetter => dictGetter,
                IReadOnlyDictionary<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload> roDict => new Dictionary<string, IFullDynamicValueProviderEffect.ValueProviderFieldPayload>(roDict, StringComparer.Ordinal),
                IEnumerable<IFullDynamicValueProviderEffect.ValueProviderFieldPayload> seq => seq.ToArray(),
                JsonElement json => json.ValueKind switch
                {
                    JsonValueKind.Null or JsonValueKind.Undefined => Inactive(nullReason),
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.String => json.GetString() ?? string.Empty,
                    JsonValueKind.Number when json.TryGetInt32(out var ji) => ji,
                    JsonValueKind.Number when json.TryGetInt64(out var jl) => jl,
                    JsonValueKind.Number when json.TryGetUInt64(out var jul) => jul,
                    JsonValueKind.Number => json.GetDouble(),
                    _ => json.GetRawText(),
                },
                _ => throw new NotSupportedException($"Value of type '{value.GetType().FullName}' ({value?.ToString()}) cannot be stored in ValueProviderFieldPayload."),
            };

        public static object? ToObject(IFullDynamicValueProviderEffect.ValueProviderFieldPayload payload) =>
            payload.Value switch
            {
                null => null,
                IFullDynamicValueProviderEffect.DynamicValueProviderEffectInactiveFieldDescriptor => null,
                IFullDynamicValueProviderEffect.DynamicValueProviderEffectFailedFieldDescriptor => null,
                IFullDynamicValueProviderEffect.DynamicValueProviderEffectCustomContractFieldDescriptor custom => new CustomEffectPortValue(custom.ContractId, custom.Data),
                var value => value,
            };

        public static bool TryFindInput(
            IFullDynamicValueProviderEffect.DynamicValueProviderEffectFieldDescriptor[] inputs,
            string key,
            out IFullDynamicValueProviderEffect.DynamicValueProviderEffectFieldDescriptor descriptor)
        {
            for (int i = 0; i < inputs.Length; i++)
            {
                if (string.Equals(inputs[i].Key, key, StringComparison.Ordinal))
                {
                    descriptor = inputs[i];
                    return true;
                }
            }
            descriptor = default;
            return false;
        }
    }

    /// <summary>
    /// Legacy value provider effect that does not produce picture output, but instead provides a dynamic value to other effects. 
    /// <para />
    /// It implements both <see cref="IEffect"/> and <see cref="IEffectArgumentField"/>, allowing it to be used as a source of dynamic parameters for other effects in the rendering pipeline.
    /// </summary>
    /// <remarks>
    /// This was not recommend for new effect implementations. New effects should implement <see cref="IFullDynamicValueProviderEffect"/> instead, which provides a more flexible and robust mechanism for dynamic value provision.
    /// </remarks>
    [Obsolete("Recommend migrate to IFullDynamicValueProviderEffect for a more simple style. This will be removed in projectFrameCut GA 2 (API 11).")]
    public interface IValueProviderEffect : IEffect, IEffectArgumentField
    {
        EffectType IEffect.TypeOfEffect => EffectType.NonIPictureOutputValueProvider;

        bool IEffectArgumentField.IsDynamic => true;
    }

    /// <summary>Legacy effect that computes all named outputs once for the current node invocation.</summary>
    /// <remarks>
    /// This was not recommend for new effect implementations. New effects should implement <see cref="IFullDynamicValueProviderEffect"/> instead, which provides a more flexible and robust mechanism for dynamic value provision.
    /// </remarks>
    [Obsolete("Recommend migrate to IFullDynamicValueProviderEffect for a more simple style. This will be removed in projectFrameCut GA 2 (API 11).")]
    public interface IMultipleOutputEffect : IEffect
    {
        public IReadOnlyDictionary<string, object?> ComputeOutputs(EffectExecutionContext context);
    }

    /// <summary>
    /// Adapts a supported <see cref="IFullDynamicValueProviderEffect"/> into an <see cref="IValueProviderEffect"/>
    /// for use in the <c>StaticOrHalfDynamic</c> pipeline.
    /// </summary>
    public sealed class FullDynamicToStaticValueProviderWrapper : IValueProviderEffect, IDisposable
    {
        private readonly IFullDynamicValueProviderEffect inner;
        private readonly string outputKey;
        private readonly IReadOnlyDictionary<string, EffectArgumentFieldType> inputTypes;
        private readonly EffectArgumentFieldType outputType;
        private readonly EffectPortTypeContract? outputContract;
        private readonly IReadOnlyDictionary<string, object> metadata;

        public FullDynamicToStaticValueProviderWrapper(
            IFullDynamicValueProviderEffect inner,
            EffectArgumentFieldType outputType,
            string outputKey = EffectProviderAnchorExtensions.OutputKey,
            IReadOnlyDictionary<string, EffectArgumentFieldType>? inputTypes = null,
            EffectPortTypeContract? outputContract = null,
            IReadOnlyDictionary<string, object>? metadata = null)
        {
            this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
            this.outputType = outputType;
            this.outputKey = outputKey;
            this.inputTypes = inputTypes ?? new Dictionary<string, EffectArgumentFieldType>();
            this.outputContract = outputContract;
            this.metadata = metadata ?? new Dictionary<string, object>();
        }

        public IFullDynamicValueProviderEffect Inner => inner;
        public string TypeName => inner.TypeName;
        public string FromPlugin => inner.FromPlugin;
        public EffectImplementType ImplementType => EffectImplementType.StaticOrHalfDynamicValueProvider;
        public string Id { get => inner.Id; set => inner.Id = value; }
        public string Name { get => inner.Name; set => inner.Name = value; }
        public bool Enabled { get => inner.Enabled; set => inner.Enabled = value; }
        public int Index { get => inner.Index; set => inner.Index = value; }
        public int RelativeWidth { get => inner.RelativeWidth; set => inner.RelativeWidth = value; }
        public int RelativeHeight { get => inner.RelativeHeight; set => inner.RelativeHeight = value; }
        public string? BindedEffectProvidingSystemID { get => inner.BindedEffectProvidingSystemID; set => inner.BindedEffectProvidingSystemID = value; }
        public Dictionary<string, object> Parameters => inner.Parameters;
        public bool IsDeterministic => inner.IsDeterministic;
        public bool IsFrameIndependent => inner.IsFrameIndependent;
        public bool IsReorderable => false;
        public void Initialize() => inner.Initialize();
        public void Dispose() => (inner as IDisposable)?.Dispose();

        public IEffect WithParameters(Dictionary<string, object> parameters) =>
            new FullDynamicToStaticValueProviderWrapper(
                (IFullDynamicValueProviderEffect)inner.WithParameters(parameters),
                outputType, outputKey, inputTypes, outputContract, metadata);

        string IEffectArgumentField.Id => outputKey;
        string IEffectArgumentField.TypeName => EffectProviderContractMapping.FieldTypeToParamType(outputType);
        public EffectArgumentFieldType FieldType => outputType;
        public EffectPortTypeContract? TypeContract => outputContract;
        public bool IsDynamicAtRenderTime => true;
        public string DefaultValue { get; set; } = string.Empty;
        public string MinValue { get; set; } = string.Empty;
        public string MaxValue { get; set; } = string.Empty;
        public string[]? PresetOptions { get; set; }
        public string? Remarks { get; set; }

        public Func<object> GetGetter() => EvaluateOnce;

        private object EvaluateOnce()
        {
            var inputs = new List<IFullDynamicValueProviderEffect.DynamicValueProviderEffectFieldDescriptor>(Parameters.Count);
            var resolvedInputTypes = new Dictionary<string, EffectArgumentFieldType>(inputTypes, StringComparer.Ordinal);
            foreach (var (key, raw) in Parameters)
            {
                object? val = raw is Func<object> getter ? getter() : raw;
                var type = resolvedInputTypes.TryGetValue(key, out var declared)
                    ? declared
                    : EffectFieldTypes.InferValueType(val);
                resolvedInputTypes[key] = type;
                if (val is string { Length: 0 } && (type.HasFlag(EffectArgumentFieldType.Any) || type.IsContent()))
                    val = null;
                inputs.Add(new(key, type, ValueProviderFieldPayloadHelper.FromObject(val, DynamicValueProviderInactiveReason.Unconnected)));
            }
            uint frame = 0;
            if (ValueProviderFrameContext.Get(ValueProviderFrameContext.BuiltInFrameProviderId) is { } fVal)
                frame = (uint)Math.Max(0, Convert.ToInt64(fVal));
            float progress = 0f;
            if (ValueProviderFrameContext.Get(ValueProviderFrameContext.BuiltInProgressProviderId) is { } pVal)
                progress = Convert.ToSingle(pVal);
            var context = new EffectExecutionContext
            {
                Clip = ValueProviderFrameContext.CurrentClip,
                FrameIndex = frame,
                Progress = progress,
                ClipProgress = progress,
                AudioSampleIndex = ValueProviderFrameContext.AudioSampleIndex,
                TargetWidth = RelativeWidth,
                TargetHeight = RelativeHeight,
                RelativeWidth = RelativeWidth,
                RelativeHeight = RelativeHeight,
                CancellationToken = ValueProviderFrameContext.CancellationToken,
                InputTypes = resolvedInputTypes,
                OutputTypes = new Dictionary<string, EffectArgumentFieldType>(StringComparer.Ordinal) { [outputKey] = outputType },
                OutputContracts = new Dictionary<string, EffectPortTypeContract?>(StringComparer.Ordinal) { [outputKey] = outputContract },
                Metadata = metadata,
            };
            var outputs = inner.Evaluate(context, inputs.ToArray());
            if (outputs.Length == 0) return null!;
            var selected = ValueProviderFieldPayloadHelper.TryFindInput(outputs, outputKey, out var matched) ? matched : outputs[0];
            if (ValueProviderFieldPayloadHelper.IsFailed(selected.Payload, out var failed))
            {
                if (failed.Exception is not null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failed.Exception).Throw();
                throw new InvalidOperationException(failed.Message);
            }
            return ValueProviderFieldPayloadHelper.ToObject(selected.Payload)!;
        }
    }
}
