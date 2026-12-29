using System.Text.Json;
using projectFrameCut.Drawing.Base;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;
using static projectFrameCut.Render.RenderAPIBase.EffectAndMixture.IFullDynamicValueProviderEffect;

namespace projectFrameCut.Render.PluginIsolation;

internal sealed class RemoteFullDynamicEffect(IPluginIsolationSession session, IsolationEffectDescriptor descriptor)
    : RemoteEffectBase(session, descriptor), IFullDynamicValueProviderEffect, IFullDynamicSchedulingEffect
{
    public bool HasSideEffects => descriptor.HasSideEffects;
    public FullDynamicFeedback? Feedback => descriptor.FeedbackPorts is [var start, var feedback, var condition, var body, var exit]
        ? new(start, feedback, condition, body, exit) : null;

    public DynamicValueProviderEffectFieldDescriptor[] Evaluate(EffectExecutionContext context, DynamicValueProviderEffectFieldDescriptor[] inputs)
    {
        List<IsolationPayloadLease> leases = [];
        var serializedInputs = new List<IsolationFullDynamicField>(inputs.Length);
        try
        {
            foreach (var input in inputs)
            {
                var field = WriteFullDynamicField(input.Key, input.Type, input.Payload, leases, context.CancellationToken);
                serializedInputs.Add(field);
            }

            var request = new IsolationEffectComputeRequest
            {
                Frame = new()
                {
                    ObjectId = ObjectId,
                    State = CreateState(),
                    TargetFrame = context.FrameIndex,
                    Progress = context.Progress,
                    ClipProgress = context.ClipProgress,
                    TargetWidth = context.TargetWidth,
                    TargetHeight = context.TargetHeight,
                    Clip = context.Clip is null ? null : IsolationClipSnapshotFactory.Create(context.Clip),
                },
                AudioSampleIndex = context.AudioSampleIndex,
                RelativeWidth = context.RelativeWidth,
                RelativeHeight = context.RelativeHeight,
                InputTypes = context.InputTypes.ToDictionary(p => p.Key, p => (int)p.Value),
                FullDynamic = new()
                {
                    Inputs = serializedInputs,
                    OutputTypes = context.OutputTypes.ToDictionary(p => p.Key, p => (int)p.Value),
                    OutputContracts = context.OutputContracts.Where(p => p.Value is not null).ToDictionary(p => p.Key, p => IsolationFieldTypeCodec.WriteContract(p.Value)!),
                    Metadata = context.Metadata.ToDictionary(p => p.Key, p => IsolationValueConverter.FromObject(p.Value)),
                    Variables = context.Variables?.ToDictionary(
                        p => p.Key.ToString(),
                        p => IsolationValueConverter.FromObject(ValueProviderFieldPayloadHelper.ToObject(p.Value))) ?? [],
                },
            };

            var response = Session.InvokeAsync<IsolationEffectComputeRequest, IsolationEffectComputeResponse>(
                RenderOperation.IsolationFullDynamicEffect, request, context.CancellationToken).AsTask().GetAwaiter().GetResult();
            var dynamicResponse = response.FullDynamic ?? throw new InvalidDataException("Missing full dynamic response.");

            if (context.Variables is not null)
            {
                foreach (var (varKey, varVal) in dynamicResponse.VariableWrites)
                {
                    if (Guid.TryParse(varKey, out var varId))
                        context.Variables[varId] = ValueProviderFieldPayloadHelper.FromObject(IsolationValueConverter.ToObject(varVal));
                }
            }

            var results = new DynamicValueProviderEffectFieldDescriptor[dynamicResponse.Outputs.Count];
            var pictures = new List<IPicture>();
            try
            {
                for (int i = 0; i < dynamicResponse.Outputs.Count; i++)
                {
                    var item = dynamicResponse.Outputs[i];
                    var fieldType = (EffectArgumentFieldType)item.FieldType;
                    var payload = ReadFullDynamicPayload(item, pictures, context.CancellationToken);
                    results[i] = new(item.Key, fieldType, payload);
                }
                return results;
            }
            catch
            {
                foreach (var pic in pictures) pic.Dispose();
                throw;
            }
            finally
            {
                foreach (var item in dynamicResponse.Outputs)
                    ReleaseFullDynamicPayloads(item);
            }
        }
        finally
        {
            foreach (var lease in leases) lease.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private IsolationFullDynamicField WriteFullDynamicField(
        string key,
        EffectArgumentFieldType fieldType,
        ValueProviderFieldPayload payload,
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
        else if (payload.Value is IPicture picture)
        {
            field.PayloadKind = IsolationFullDynamicFieldKind.Picture;
            var lease = PicturePayloadCodec.WriteAsync(picture, Session.Payloads, Session.PreferredPayloadKind, token).AsTask().GetAwaiter().GetResult();
            leases.Add(lease);
            field.Picture = lease.Reference;
        }
        else if (payload.Value is IAudioSamples audio)
        {
            field.PayloadKind = IsolationFullDynamicFieldKind.Audio;
            field.Audio = AudioPayloadCodec.WriteAsync(audio, Session.Payloads, Session.PreferredPayloadKind, leases, token).AsTask().GetAwaiter().GetResult();
        }
        else if (payload.Value is ValueProviderFieldPayload[] arr)
        {
            field.PayloadKind = IsolationFullDynamicFieldKind.Array;
            var elemType = fieldType.ElementType();
            for (int i = 0; i < arr.Length; i++)
                field.ArrayItems.Add(WriteFullDynamicField(string.Empty, elemType, arr[i], leases, token));
        }
        else if (payload.Value is Dictionary<string, ValueProviderFieldPayload> dict)
        {
            field.PayloadKind = IsolationFullDynamicFieldKind.StringDictionary;
            var elemType = fieldType.ElementType();
            foreach (var (k, v) in dict)
                field.DictionaryItems[k] = WriteFullDynamicField(k, elemType, v, leases, token);
        }
        else if (payload.Value is Func<int, ValueProviderFieldPayload> or Func<string, ValueProviderFieldPayload>)
        {
            throw new NotSupportedException($"Dynamic read-only collection delegate '{payload.Value.GetType().Name}' cannot be transferred across plugin isolation.");
        }
        else
        {
            field.PayloadKind = IsolationFullDynamicFieldKind.Value;
            field.Value = IsolationValueConverter.FromObject(ValueProviderFieldPayloadHelper.ToObject(payload));
        }
        return field;
    }

    private ValueProviderFieldPayload ReadFullDynamicPayload(
        IsolationFullDynamicField item,
        List<IPicture> pictures,
        CancellationToken token)
    {
        switch (item.PayloadKind)
        {
            case IsolationFullDynamicFieldKind.Inactive:
                return ValueProviderFieldPayloadHelper.Inactive((DynamicValueProviderInactiveReason)item.InactiveReason);
            case IsolationFullDynamicFieldKind.Failed:
                return ValueProviderFieldPayloadHelper.Failed(item.ErrorMessage);
            case IsolationFullDynamicFieldKind.CustomContract:
                return new DynamicValueProviderEffectCustomContractFieldDescriptor(
                    item.ContractId,
                    JsonSerializer.Deserialize<JsonElement>(string.IsNullOrEmpty(item.ContractDataJson) ? "null" : item.ContractDataJson));
            case IsolationFullDynamicFieldKind.Picture:
                var pic = PicturePayloadCodec.ReadAsync(item.Picture!, Session.Payloads, token).AsTask().GetAwaiter().GetResult();
                pictures.Add(pic);
                return pic;
            case IsolationFullDynamicFieldKind.Audio:
                var audio = AudioPayloadCodec.ReadAsync(item.Audio!, Session.Payloads, token).AsTask().GetAwaiter().GetResult();
                return (IAudioSamples<float>)audio;
            case IsolationFullDynamicFieldKind.Array:
                var array = new ValueProviderFieldPayload[item.ArrayItems.Count];
                for (int i = 0; i < item.ArrayItems.Count; i++)
                    array[i] = ReadFullDynamicPayload(item.ArrayItems[i], pictures, token);
                return array;
            case IsolationFullDynamicFieldKind.StringDictionary:
                var dict = new Dictionary<string, ValueProviderFieldPayload>(item.DictionaryItems.Count, StringComparer.Ordinal);
                foreach (var (k, v) in item.DictionaryItems)
                    dict[k] = ReadFullDynamicPayload(v, pictures, token);
                return dict;
            case IsolationFullDynamicFieldKind.ReadOnlyArray:
            {
                long accessorId = item.AccessorObjectId;
                var elementType = ((EffectArgumentFieldType)item.FieldType).ElementType();
                return (Func<int, ValueProviderFieldPayload>)(index =>
                    ReadRemoteCollectionItem(accessorId, false, index, string.Empty, elementType));
            }
            case IsolationFullDynamicFieldKind.ReadOnlyStringDictionary:
            {
                long accessorId = item.AccessorObjectId;
                var elementType = ((EffectArgumentFieldType)item.FieldType).ElementType();
                return (Func<string, ValueProviderFieldPayload>)(key =>
                    ReadRemoteCollectionItem(accessorId, true, 0, key, elementType));
            }
            default:
                return ValueProviderFieldPayloadHelper.FromObject(IsolationValueConverter.ToObject(item.Value));
        }
    }

    private ValueProviderFieldPayload ReadRemoteCollectionItem(
        long objectId,
        bool isStringKey,
        int intKey,
        string stringKey,
        EffectArgumentFieldType elementType)
    {
        var request = new IsolationReadDynamicCollectionItemRequest
        {
            ObjectId = objectId,
            IsStringKey = isStringKey,
            IntKey = intKey,
            StringKey = stringKey,
            FieldType = (int)elementType,
        };
        var response = Session.InvokeAsync<IsolationReadDynamicCollectionItemRequest, IsolationReadDynamicCollectionItemResponse>(
            RenderOperation.IsolationReadDynamicCollectionItem,
            request,
            CancellationToken.None).AsTask().GetAwaiter().GetResult();
        var pictures = new List<IPicture>();
        try
        {
            return ReadFullDynamicPayload(response.Item, pictures, CancellationToken.None);
        }
        catch
        {
            foreach (var pic in pictures) pic.Dispose();
            throw;
        }
        finally
        {
            ReleaseFullDynamicPayloads(response.Item);
        }
    }

    private void ReleaseFullDynamicPayloads(IsolationFullDynamicField item)
    {
        if (item.Picture is not null)
        {
            try { Session.Payloads.ReleaseAsync(item.Picture).AsTask().GetAwaiter().GetResult(); }
            catch (Exception ex) { Logger.Log(ex, $"Release isolated picture output of '{TypeName}'", this); }
        }
        if (item.Audio is not null)
        {
            try { Session.Payloads.ReleaseAsync(item.Audio.Samples).AsTask().GetAwaiter().GetResult(); }
            catch (Exception ex) { Logger.Log(ex, $"Release isolated audio output of '{TypeName}'", this); }
        }
        for (int i = 0; i < item.ArrayItems.Count; i++)
            ReleaseFullDynamicPayloads(item.ArrayItems[i]);
        foreach (var v in item.DictionaryItems.Values)
            ReleaseFullDynamicPayloads(v);
    }
}
