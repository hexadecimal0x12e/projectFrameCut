using System.Text.Json;
using projectFrameCut.Drawing.Base;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.Context;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;
using static projectFrameCut.Render.RenderAPIBase.EffectAndMixture.IFullDynamicValueProviderEffect;

namespace projectFrameCut.Render.PluginIsolation;

internal sealed partial class PluginIsolationWorkerService
{
    private async ValueTask<RenderResponseEnvelope> ComputeFullDynamicEffectAsync(RenderRequestEnvelope envelope, CancellationToken token)
    {
        var request = Read<IsolationEffectComputeRequest>(envelope);
        var dynamicRequest = request.FullDynamic ?? throw new InvalidDataException("Missing full dynamic request.");
        var effect = Require<IEffect>(request.Frame.ObjectId) as IFullDynamicValueProviderEffect
            ?? throw new InvalidOperationException("The isolated effect does not implement full dynamic evaluation.");

        using var gpuScope = new HwAccelPictureScope();
        using var gpuEntry = gpuScope.Enter();
        var pictures = new HashSet<IPicture>(ReferenceEqualityComparer.Instance);
        var leases = new List<IsolationPayloadLease>();
        bool transferred = false;
        var previousBuffer = IRenderContext.CurrentFrameBuffer;

        try
        {
            var inputs = new DynamicValueProviderEffectFieldDescriptor[dynamicRequest.Inputs.Count];
            var valueScopeMap = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (int i = 0; i < dynamicRequest.Inputs.Count; i++)
            {
                var item = dynamicRequest.Inputs[i];
                var fieldType = (EffectArgumentFieldType)item.FieldType;
                var payload = await ReadFullDynamicPayloadAsync(item, pictures, token).ConfigureAwait(false);
                if (!ValueProviderFieldPayloadHelper.IsInactive(payload) && !ValueProviderFieldPayloadHelper.IsFailed(payload))
                    valueScopeMap[item.Key] = ValueProviderFieldPayloadHelper.ToObject(payload);
                inputs[i] = new(item.Key, fieldType, payload);
            }

            var initialVariables = dynamicRequest.Variables.ToDictionary(
                p => Guid.Parse(p.Key),
                p => ValueProviderFieldPayloadHelper.FromObject(IsolationValueConverter.ToObject(p.Value)));
            var variables = new Dictionary<Guid, ValueProviderFieldPayload>(initialVariables);

            using var clip = request.Frame.Clip is null ? null : new SnapshotClip(request.Frame.Clip);
            var context = new EffectExecutionContext
            {
                Clip = clip,
                FrameIndex = request.Frame.TargetFrame,
                Progress = request.Frame.Progress,
                ClipProgress = request.Frame.ClipProgress,
                AudioSampleIndex = request.AudioSampleIndex,
                TargetWidth = request.Frame.TargetWidth,
                TargetHeight = request.Frame.TargetHeight,
                RelativeWidth = request.RelativeWidth,
                RelativeHeight = request.RelativeHeight,
                CancellationToken = token,
                InputTypes = request.InputTypes.ToDictionary(p => p.Key, p => (EffectArgumentFieldType)p.Value),
                OutputTypes = dynamicRequest.OutputTypes.ToDictionary(p => p.Key, p => (EffectArgumentFieldType)p.Value),
                OutputContracts = dynamicRequest.OutputContracts.ToDictionary(p => p.Key, p => IsolationFieldTypeCodec.ReadContract(p.Value)),
                Metadata = dynamicRequest.Metadata.ToDictionary(p => p.Key, p => IsolationValueConverter.ToObject(p.Value)!),
                Variables = variables,
            };

            DynamicValueProviderEffectFieldDescriptor[] outputs;
            ApplyEffectState(effect, request.Frame.State);
            using (ValueProviderFrameContext.PushFrame(request.Frame.TargetFrame, request.Frame.ClipProgress))
            using (ValueProviderFrameContext.PushValues(valueScopeMap))
            {
                outputs = effect.Evaluate(context, inputs);
            }

            var response = new IsolationEffectComputeResponse { FullDynamic = new() };
            foreach (var output in outputs)
            {
                var field = await WriteFullDynamicFieldAsync(output.Key, output.Type, output.Payload, pictures, leases, token).ConfigureAwait(false);
                response.FullDynamic.Outputs.Add(field);
            }

            foreach (var (varId, varVal) in variables)
            {
                if (!initialVariables.TryGetValue(varId, out var prev) || !Equals(prev.Value, varVal.Value))
                    response.FullDynamic.VariableWrites[varId.ToString()] = IsolationValueConverter.FromObject(ValueProviderFieldPayloadHelper.ToObject(varVal));
            }

            var resultEnvelope = Success(envelope, response);
            transferred = true;
            return resultEnvelope;
        }
        finally
        {
            IRenderContext.CurrentFrameBuffer = previousBuffer;
            if (!transferred)
                foreach (var lease in leases) await lease.DisposeAsync().ConfigureAwait(false);
            foreach (var picture in pictures) picture.Dispose();
        }
    }

    private async ValueTask<ValueProviderFieldPayload> ReadFullDynamicPayloadAsync(
        IsolationFullDynamicField item,
        HashSet<IPicture> pictures,
        CancellationToken token)
    {
        switch (item.PayloadKind)
        {
            case IsolationFullDynamicFieldKind.Inactive:
                return ValueProviderFieldPayloadHelper.Inactive((DynamicValueProviderInactiveReason)item.InactiveReason);
            case IsolationFullDynamicFieldKind.Failed:
                return ValueProviderFieldPayloadHelper.Failed(item.ErrorMessage);
            case IsolationFullDynamicFieldKind.CustomContract:
                var elem = JsonSerializer.Deserialize<JsonElement>(string.IsNullOrEmpty(item.ContractDataJson) ? "null" : item.ContractDataJson);
                return new DynamicValueProviderEffectCustomContractFieldDescriptor(item.ContractId, elem);
            case IsolationFullDynamicFieldKind.Picture:
                var pic = await PicturePayloadCodec.ReadAsync(item.Picture!, _payloads, token).ConfigureAwait(false);
                pictures.Add(pic);
                return pic;
            case IsolationFullDynamicFieldKind.Audio:
                var audio = await AudioPayloadCodec.ReadAsync(item.Audio!, _payloads, token).ConfigureAwait(false);
                return (IAudioSamples<float>)audio;
            case IsolationFullDynamicFieldKind.Array:
                var array = new ValueProviderFieldPayload[item.ArrayItems.Count];
                for (int i = 0; i < item.ArrayItems.Count; i++)
                    array[i] = await ReadFullDynamicPayloadAsync(item.ArrayItems[i], pictures, token).ConfigureAwait(false);
                return array;
            case IsolationFullDynamicFieldKind.StringDictionary:
                var dict = new Dictionary<string, ValueProviderFieldPayload>(item.DictionaryItems.Count, StringComparer.Ordinal);
                foreach (var (k, v) in item.DictionaryItems)
                    dict[k] = await ReadFullDynamicPayloadAsync(v, pictures, token).ConfigureAwait(false);
                return dict;
            case IsolationFullDynamicFieldKind.ReadOnlyArray:
            case IsolationFullDynamicFieldKind.ReadOnlyStringDictionary:
                throw new NotSupportedException("Host-to-worker dynamic read-only collection delegates are not supported over plugin isolation.");
            default:
                var obj = IsolationValueConverter.ToObject(item.Value);
                return ValueProviderFieldPayloadHelper.FromObject(obj, DynamicValueProviderInactiveReason.Unconnected);
        }
    }

    private async ValueTask<IsolationFullDynamicField> WriteFullDynamicFieldAsync(
        string key,
        EffectArgumentFieldType fieldType,
        ValueProviderFieldPayload payload,
        HashSet<IPicture> pictures,
        List<IsolationPayloadLease> leases,
        CancellationToken token)
    {
        var field = new IsolationFullDynamicField
        {
            Key = key,
            FieldType = (int)fieldType,
        };
        if (ValueProviderFieldPayloadHelper.IsInactive(payload, out var inactive))
        {
            field.PayloadKind = IsolationFullDynamicFieldKind.Inactive;
            field.InactiveReason = (int)inactive.Reason;
        }
        else if (ValueProviderFieldPayloadHelper.IsFailed(payload, out var failed))
        {
            field.PayloadKind = IsolationFullDynamicFieldKind.Failed;
            field.ErrorMessage = failed.Message;
        }
        else if (payload.Value is DynamicValueProviderEffectCustomContractFieldDescriptor custom)
        {
            field.PayloadKind = IsolationFullDynamicFieldKind.CustomContract;
            field.ContractId = custom.ContractId;
            field.ContractDataJson = custom.Data.GetRawText();
        }
        else if (payload.Value is IPicture outPic)
        {
            field.PayloadKind = IsolationFullDynamicFieldKind.Picture;
            pictures.Add(outPic);
            var lease = await PicturePayloadCodec.WriteAsync(outPic, _payloads, _payloadKind, token).ConfigureAwait(false);
            leases.Add(lease);
            field.Picture = lease.Reference;
        }
        else if (payload.Value is IAudioSamples outAudio)
        {
            field.PayloadKind = IsolationFullDynamicFieldKind.Audio;
            field.Audio = await AudioPayloadCodec.WriteAsync(outAudio, _payloads, _payloadKind, leases, token).ConfigureAwait(false);
        }
        else if (payload.Value is ValueProviderFieldPayload[] arr)
        {
            field.PayloadKind = IsolationFullDynamicFieldKind.Array;
            var elemType = fieldType.ElementType();
            for (int i = 0; i < arr.Length; i++)
                field.ArrayItems.Add(await WriteFullDynamicFieldAsync(string.Empty, elemType, arr[i], pictures, leases, token).ConfigureAwait(false));
        }
        else if (payload.Value is Dictionary<string, ValueProviderFieldPayload> dict)
        {
            field.PayloadKind = IsolationFullDynamicFieldKind.StringDictionary;
            var elemType = fieldType.ElementType();
            foreach (var (k, v) in dict)
                field.DictionaryItems[k] = await WriteFullDynamicFieldAsync(k, elemType, v, pictures, leases, token).ConfigureAwait(false);
        }
        else if (payload.Value is Func<int, ValueProviderFieldPayload> arrayGetter)
        {
            field.PayloadKind = IsolationFullDynamicFieldKind.ReadOnlyArray;
            field.AccessorObjectId = AddObject(arrayGetter);
        }
        else if (payload.Value is Func<string, ValueProviderFieldPayload> dictGetter)
        {
            field.PayloadKind = IsolationFullDynamicFieldKind.ReadOnlyStringDictionary;
            field.AccessorObjectId = AddObject(dictGetter);
        }
        else
        {
            field.PayloadKind = IsolationFullDynamicFieldKind.Value;
            field.Value = IsolationValueConverter.FromObject(ValueProviderFieldPayloadHelper.ToObject(payload));
        }
        return field;
    }

    private async ValueTask<RenderResponseEnvelope> ReadDynamicCollectionItemAsync(RenderRequestEnvelope envelope, CancellationToken token)
    {
        var request = Read<IsolationReadDynamicCollectionItemRequest>(envelope);
        var accessor = Require<object>(request.ObjectId);
        ValueProviderFieldPayload itemPayload;
        try
        {
            itemPayload = request.IsStringKey
                ? accessor is Func<string, ValueProviderFieldPayload> dictGetter
                    ? dictGetter(request.StringKey)
                    : throw new InvalidDataException($"Object {request.ObjectId} is not a read-only dynamic string dictionary accessor.")
                : accessor is Func<int, ValueProviderFieldPayload> arrayGetter
                    ? arrayGetter(request.IntKey)
                    : throw new InvalidDataException($"Object {request.ObjectId} is not a read-only dynamic array accessor.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            itemPayload = ValueProviderFieldPayloadHelper.Failed(ex);
        }

        using var gpuScope = new HwAccelPictureScope();
        using var gpuEntry = gpuScope.Enter();
        var pictures = new HashSet<IPicture>(ReferenceEqualityComparer.Instance);
        var leases = new List<IsolationPayloadLease>();
        bool transferred = false;
        try
        {
            var item = await WriteFullDynamicFieldAsync(
                request.IsStringKey ? request.StringKey : string.Empty,
                (EffectArgumentFieldType)request.FieldType,
                itemPayload,
                pictures,
                leases,
                token).ConfigureAwait(false);
            var resultEnvelope = Success(envelope, new IsolationReadDynamicCollectionItemResponse { Item = item });
            transferred = true;
            return resultEnvelope;
        }
        finally
        {
            if (!transferred)
                foreach (var lease in leases) await lease.DisposeAsync().ConfigureAwait(false);
            foreach (var picture in pictures) picture.Dispose();
        }
    }
}
