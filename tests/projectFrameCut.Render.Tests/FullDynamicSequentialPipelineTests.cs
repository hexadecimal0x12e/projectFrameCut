using projectFrameCut.Drawing.Base;
using projectFrameCut.Drawing.Base.Picture;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;
using System.Text.Json;
using static projectFrameCut.Render.Contracts.Tests.DynamicEffectGraphTests;
using static projectFrameCut.Render.RenderAPIBase.EffectAndMixture.IFullDynamicValueProviderEffect;

namespace projectFrameCut.Render.Tests;

[TestClass]
public sealed class FullDynamicSequentialPipelineTests
{
    private static readonly Dictionary<string, object> FullDynamicMode = new()
    {
        [DynamicEffectCalculation.ModeKey] = "dynamic",
    };

    [ClassInitialize]
    public static void InitPlugins(TestContext _)
    {
        PluginManager.Init([new InternalPluginBase()]);
    }

    private static PictureFP16 Fp16Picture(float r) =>
        PictureFP16.GenerateSolidColor(2, 2, (Half)r, Half.Zero, Half.Zero, Half.One);

    private static FullDynamicEffectPipeline BuildFullDynamic(IReadOnlyDictionary<Guid, IEffectProvider> providers)
    {
        var built = EffectBindingHelper.RebuildAllEffects(providers, null, extraData: FullDynamicMode)!;
        return built.Values.OfType<FullDynamicEffectPipeline>().Single();
    }

    private static IPicture RunPipeline(FullDynamicEffectPipeline pipeline, IPicture source, uint frame = 0) =>
        pipeline.Evaluate(source, null, frame, source.Width, source.Height, source.Width, source.Height,
            new(0, 0, source.Width, source.Height, false)).Picture;

    [TestMethod]
    public void UnifiedOutFieldsCoverSingleMultiAndSinkProviders()
    {
        IEffectProvider constant = new IntConstantValueProviderProvider();
        Assert.HasCount(1, constant.OutFields);
        Assert.IsTrue(constant.OutFields.ContainsKey(EffectProviderAnchorExtensions.OutputKey));
        Assert.IsFalse(constant.HasNamedOutputs());
        Assert.IsTrue(constant.TryGetOutputField(null, out var singleField));
        Assert.AreEqual(EffectArgumentFieldType.Integer, singleField.FieldType);

        IEffectProvider split = new SplitPictureChannelsEffectProvider();
        Assert.HasCount(5, split.OutFields);
        Assert.IsTrue(split.HasNamedOutputs());
        Assert.IsTrue(split.HasMultipleOutputs());
        Assert.IsFalse(split.TryGetOutputField(null, out _));
        Assert.IsTrue(split.TryGetOutputField("R", out var redField));
        Assert.AreEqual(EffectArgumentFieldType.IPicture, redField.FieldType);

        IEffectProvider sink = new RenderOutputProvider();
        Assert.IsEmpty(sink.OutFields);
        Assert.IsFalse(sink.TryGetOutputField(null, out _));
        sink.ValidateOutputFields();
    }

    [TestMethod]
    public void UnionPayloadCarriesValuesInactiveReasonsErrorsAndCustomContracts()
    {
        ValueProviderFieldPayload intPayload = 42;
        Assert.AreEqual(42, intPayload.Value);

        ValueProviderFieldPayload inactive = ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.ConditionNotMet);
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsInactive(inactive, out var inactiveDesc));
        Assert.AreEqual(DynamicValueProviderInactiveReason.ConditionNotMet, inactiveDesc.Reason);

        var ex = new DivideByZeroException("div by zero");
        ValueProviderFieldPayload failed = ValueProviderFieldPayloadHelper.Failed(ex);
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsFailed(failed, out var failedDesc));
        Assert.AreEqual("div by zero", failedDesc.Message);
        Assert.AreSame(ex, failedDesc.Exception);

        var json = JsonSerializer.SerializeToElement(new { x = 7 });
        var contractVal = new CustomEffectPortValue("test.contract.v1", json);
        var customPayload = ValueProviderFieldPayloadHelper.FromObject(contractVal);
        Assert.IsInstanceOfType<DynamicValueProviderEffectCustomContractFieldDescriptor>(customPayload.Value);
        var roundTripped = (CustomEffectPortValue)ValueProviderFieldPayloadHelper.ToObject(customPayload)!;
        Assert.AreEqual("test.contract.v1", roundTripped.ContractId);
        Assert.AreEqual(7, roundTripped.Data.GetProperty("x").GetInt32());
    }

    [TestMethod]
    public void ValueProvidersWorkBothNativelyAndViaStaticWrapper()
    {
        var add = new IntArithmeticValueProviderEffect
        {
            Operation = IntArithmeticOperation.Add,
            Parameters = new Dictionary<string, object> { ["A"] = 10, ["B"] = 15 },
        };
        var ctx = new EffectExecutionContext
        {
            OutputTypes = new Dictionary<string, EffectArgumentFieldType>
            {
                [EffectProviderAnchorExtensions.OutputKey] = EffectArgumentFieldType.Numeric,
            },
        };
        var outputs = add.Evaluate(ctx, [
            new("A", EffectArgumentFieldType.Integer, 10),
            new("B", EffectArgumentFieldType.Integer, 15),
        ]);
        Assert.HasCount(1, outputs);
        Assert.AreEqual(25, outputs[0].Payload.Value);

        // Inactive propagation
        var inactiveOut = add.Evaluate(ctx, [
            new("A", EffectArgumentFieldType.Integer, ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.ConditionNotMet)),
            new("B", EffectArgumentFieldType.Integer, 15),
        ]);
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsInactive(inactiveOut[0].Payload, out var reason));
        Assert.AreEqual(DynamicValueProviderInactiveReason.UpstreamInactive, reason.Reason);

        // StaticOrHalfDynamic wrapper
        using var wrapper = new FullDynamicToStaticValueProviderWrapper(add, EffectArgumentFieldType.Numeric, "Value");
        Assert.AreEqual(25, wrapper.GetGetter()());
    }

    private sealed class InlineConsumerProvider(Func<EffectExecutionContext, DynamicValueProviderEffectFieldDescriptor[], DynamicValueProviderEffectFieldDescriptor[]> eval,
        params EffectArgumentFieldDescriptor[] extraInputs) : EffectProviderBase
    {
        public override bool IsDeterministic => true;
        public override string TypeName => "InlineFullDynamicConsumer";
        public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;
        public override EffectType TypeOfEffect => EffectType.NormalEffect;
        public override EffectTarget Target => EffectTarget.Video;
        public override IReadOnlyList<EffectStage> SupportedStages => [EffectStage.Render];
        protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() => extraInputs;
        public override IEffect[] Build(EffectImplementType implementation, Dictionary<string, object> parameters, object? dataFormat = null) =>
            [new InlineConsumerEffect(eval)];
    }

    private sealed class InlineConsumerEffect(Func<EffectExecutionContext, DynamicValueProviderEffectFieldDescriptor[], DynamicValueProviderEffectFieldDescriptor[]> eval)
        : IFullDynamicValueProviderEffect
    {
        public string FromPlugin => InternalPluginBase.InternalPluginBaseID;
        public string TypeName => "InlineFullDynamicConsumer";
        public EffectImplementType ImplementType => EffectImplementType.FullDynamicValueProvider;
        public string Name { get; set; } = "InlineFullDynamicConsumer";
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public Dictionary<string, object> Parameters { get; } = [];
        public bool Enabled { get; set; } = true;
        public int Index { get; set; }
        public bool IsReorderable => false;
        public bool IsDeterministic => true;
        public int RelativeWidth { get; set; }
        public int RelativeHeight { get; set; }
        public string? BindedEffectProvidingSystemID { get; set; }
        public IEffect WithParameters(Dictionary<string, object> parameters) => this;
        public void Initialize() { }
        public DynamicValueProviderEffectFieldDescriptor[] Evaluate(EffectExecutionContext context, DynamicValueProviderEffectFieldDescriptor[] inputs) =>
            eval(context, inputs);
    }

    [TestMethod]
    public void SequentialPipelineEvaluatesNodesInOrderAndPropagatesInactiveAndFallback()
    {
        var executionOrder = new List<string>();
        var a = new IntConstantValueProviderProvider();
        a.Fields = new() { ["Value"] = new StaticEffectArgumentField(10, EffectArgumentFieldType.Integer) };
        var b = new IntConstantValueProviderProvider();
        b.Fields = new() { ["Value"] = new StaticEffectArgumentField(5, EffectArgumentFieldType.Integer) };

        var add = new IntArithmeticValueProviderProvider { Operation = IntArithmeticOperation.Add };
        add.SetFieldBinding("A", a.Id.ToString());
        add.SetFieldBinding("B", b.Id.ToString());

        var gate = new ConditionComputeNodeEffectProvider();
        gate.SetMainInputSource(add.Id);
        gate.Fields = new() { [ConditionComputeNodeEffectProvider.ConditionKey] = new StaticEffectArgumentField(false, EffectArgumentFieldType.Boolean) };

        var fallback = new IsUpstreamAvailableOrDefaultEffectProvider();
        fallback.SetMainInputSource(EffectProviderOutputExtensions.CreateOutputSourceId(gate.Id, ConditionComputeNodeEffectProvider.TrueOutputKey));
        fallback.Fields = new() { ["DefaultValue"] = new StaticEffectArgumentField(99, EffectArgumentFieldType.Integer) };

        var consumer = new InlineConsumerProvider((_, inputs) =>
        {
            executionOrder.Add("consumer");
            ValueProviderFieldPayloadHelper.TryFindInput(inputs, EffectProviderAnchorExtensions.InputKey, out var picIn);
            ValueProviderFieldPayloadHelper.TryFindInput(inputs, "Amount", out var amtIn);
            int amount = Convert.ToInt32(ValueProviderFieldPayloadHelper.ToObject(amtIn.Payload));
            var pic = (IPicture<Half>)ValueProviderFieldPayloadHelper.ToObject(picIn.Payload)!;
            return [new(EffectProviderAnchorExtensions.OutputKey, EffectArgumentFieldType.IPicture, Fp16Picture((float)pic.r[0] + amount))];
        }, new EffectArgumentFieldDescriptor { Id = "Amount", FieldType = EffectArgumentFieldType.Integer });
        consumer.SetMainInputSource(IEffectProvider.InputAnchorGUID);
        consumer.SetFieldBinding("Amount", fallback.Id.ToString());
        consumer.SetFinalOutputSource(true);

        using var pipeline = BuildFullDynamic(Providers(a, b, add, gate, fallback, consumer));
        using var src = Fp16Picture(1f);
        using var output = RunPipeline(pipeline, src);
        Assert.AreEqual(100f, (float)((IPicture<Half>)output).r[0], 0.1f);
        CollectionAssert.AreEqual(new[] { "consumer" }, executionOrder);
    }

    [TestMethod]
    public void SequentialPipelineExecutesConditionalLoopWithVariables()
    {
        var varId = Guid.NewGuid();
        var start = new IntConstantValueProviderProvider();
        start.Fields = new() { ["Value"] = new StaticEffectArgumentField(0, EffectArgumentFieldType.Integer) };

        var step = new IntConstantValueProviderProvider();
        step.Fields = new() { ["Value"] = new StaticEffectArgumentField(1, EffectArgumentFieldType.Integer) };

        var limit = new IntConstantValueProviderProvider();
        limit.Fields = new() { ["Value"] = new StaticEffectArgumentField(4, EffectArgumentFieldType.Integer) };

        var loop = new ConditionalLoopNodeEffectProvider();
        var inc = new IntArithmeticValueProviderProvider { Operation = IntArithmeticOperation.Add };
        var write = new EffectVariableWriteProvider { VariableId = varId, ValueType = EffectArgumentFieldType.Integer };
        var read = new EffectVariableReadProvider { VariableId = varId, ValueType = EffectArgumentFieldType.Integer };
        read.Fields = new() { [EffectVariableReadProvider.InitialValueKey] = new StaticEffectArgumentField(0, EffectArgumentFieldType.Integer) };

        var cmp = new NumericComparisonNodeEffectProvider();
        cmp.Fields = new() { ["Operation"] = new StaticEffectArgumentField("<", EffectArgumentFieldType.String) };
        cmp.SetFieldBinding("A", read.Id.ToString());
        cmp.SetFieldBinding("B", limit.Id.ToString());

        loop.SetFieldBinding(ConditionalLoopNodeEffectProvider.StartValueKey, start.Id.ToString());
        loop.SetFieldBinding(ConditionalLoopNodeEffectProvider.ConditionKey, cmp.Id.ToString());
        inc.SetFieldBinding("A", EffectProviderOutputExtensions.CreateOutputSourceId(loop.Id, ConditionalLoopNodeEffectProvider.LoopOutputKey));
        inc.SetFieldBinding("B", step.Id.ToString());
        write.SetMainInputSource(inc.Id);
        loop.SetFieldBinding(ConditionalLoopNodeEffectProvider.LoopInputKey, write.Id.ToString());

        var finalPic = new InlineConsumerProvider((_, inputs) =>
        {
            ValueProviderFieldPayloadHelper.TryFindInput(inputs, "Value", out var valIn);
            int val = Convert.ToInt32(ValueProviderFieldPayloadHelper.ToObject(valIn.Payload));
            return [new(EffectProviderAnchorExtensions.OutputKey, EffectArgumentFieldType.IPicture, Fp16Picture(val))];
        }, new EffectArgumentFieldDescriptor { Id = "Value", FieldType = EffectArgumentFieldType.Integer });
        finalPic.SetMainInputSource(IEffectProvider.InputAnchorGUID);
        finalPic.SetFieldBinding("Value", EffectProviderOutputExtensions.CreateOutputSourceId(loop.Id, ConditionalLoopNodeEffectProvider.ExitOutputKey));
        finalPic.SetFinalOutputSource(true);

        using var pipeline = BuildFullDynamic(Providers(start, step, limit, read, cmp, loop, inc, write, finalPic));
        using var src = Fp16Picture(0f);
        using var output = RunPipeline(pipeline, src);
        Assert.AreEqual(4f, (float)((IPicture<Half>)output).r[0], 0.1f);
    }

    [TestMethod]
    public void SequentialPipelineSplitAndMergeMultiOutputPictures()
    {
        var split = new SplitPictureChannelsEffectProvider();
        var merge = new MergePictureChannelsEffectProvider();
        split.SetMainInputSource(IEffectProvider.InputAnchorGUID);
        foreach (var ch in new[] { "R", "G", "B", "A" })
            merge.SetFieldBinding($"__{ch}__", EffectProviderOutputExtensions.CreateOutputSourceId(split.Id, ch));
        merge.SetFinalOutputSource(true, "Picture");

        using var pipeline = BuildFullDynamic(Providers(split, merge));
        using var src = Fp16Picture(0.5f);
        using var output = RunPipeline(pipeline, src);
        Assert.AreEqual(0.5f, (float)((IPicture<Half>)output).r[0], 0.01f);
    }

    private sealed class InlineTypedProvider(
        EffectArgumentFieldType outputType,
        Func<EffectExecutionContext, DynamicValueProviderEffectFieldDescriptor[], DynamicValueProviderEffectFieldDescriptor[]> eval,
        params EffectArgumentFieldDescriptor[] extraInputs) : EffectProviderBase
    {
        public override bool IsDeterministic => true;
        public override string TypeName => "InlineTypedFullDynamic";
        public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;
        public override EffectType TypeOfEffect => EffectType.FullDynamicValueProviderEffect;
        public override EffectTarget Target => EffectTarget.Video | EffectTarget.ValueProvider;
        public override IReadOnlyList<EffectStage> SupportedStages => [EffectStage.Render];
        protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() => extraInputs;
        protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineOutFields() =>
            new Dictionary<string, EffectArgumentFieldDescriptor>
            {
                [EffectProviderAnchorExtensions.OutputKey] = new() { Id = EffectProviderAnchorExtensions.OutputKey, FieldType = outputType },
            };
        public override IEffect[] Build(EffectImplementType implementation, Dictionary<string, object> parameters, object? dataFormat = null) =>
            [new InlineConsumerEffect(eval)];
    }

    [TestMethod]
    public void UnionPayloadSupportsArraysAndStringDictionaries()
    {
        ValueProviderFieldPayload[] arr = [1, "two", true];
        ValueProviderFieldPayload arrPayload = arr;
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsArray(arrPayload, out var extractedArr));
        Assert.HasCount(3, extractedArr);
        Assert.AreEqual(1, extractedArr[0].Value);
        Assert.AreEqual("two", extractedArr[1].Value);
        Assert.AreEqual(true, extractedArr[2].Value);

        var roundTrippedArr = ValueProviderFieldPayloadHelper.ToObject(ValueProviderFieldPayloadHelper.FromObject(arr));
        Assert.IsInstanceOfType<ValueProviderFieldPayload[]>(roundTrippedArr);
        Assert.HasCount(3, (ValueProviderFieldPayload[])roundTrippedArr);

        var dict = new Dictionary<string, ValueProviderFieldPayload>(StringComparer.Ordinal)
        {
            ["a"] = 10,
            ["b"] = new ValueProviderFieldPayload[] { 20, 30 },
        };
        ValueProviderFieldPayload dictPayload = dict;
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsDictionary(dictPayload, out var extractedDict));
        Assert.HasCount(2, extractedDict);
        Assert.AreEqual(10, extractedDict["a"].Value);
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsArray(extractedDict["b"], out var nestedArr));
        Assert.HasCount(2, nestedArr);

        // WrapAsArray wraps scalars, keeps arrays, keeps inactive/failed intact
        var wrappedScalar = ValueProviderFieldPayloadHelper.WrapAsArray(42);
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsArray(wrappedScalar, out var singleArr));
        Assert.HasCount(1, singleArr);
        Assert.AreEqual(42, singleArr[0].Value);

        Assert.AreSame(arr, ValueProviderFieldPayloadHelper.WrapAsArray(arrPayload).Value);

        var inactive = ValueProviderFieldPayloadHelper.Inactive(DynamicValueProviderInactiveReason.ConditionNotMet);
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsInactive(ValueProviderFieldPayloadHelper.WrapAsArray(inactive)));

        var failed = ValueProviderFieldPayloadHelper.Failed("boom");
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsFailed(ValueProviderFieldPayloadHelper.WrapAsArray(failed)));
    }

    [TestMethod]
    public void FieldTypesHandleArrayAndStringDictionaryCompatibilityAndValidation()
    {
        var intArr = EffectArgumentFieldType.Integer | EffectArgumentFieldType.Array;
        var numArr = EffectArgumentFieldType.Numeric | EffectArgumentFieldType.Array;
        var strArr = EffectArgumentFieldType.String | EffectArgumentFieldType.Array;
        var intDict = EffectArgumentFieldType.Integer | EffectArgumentFieldType.StringDictionary;
        var numDict = EffectArgumentFieldType.Numeric | EffectArgumentFieldType.StringDictionary;
        var strDict = EffectArgumentFieldType.String | EffectArgumentFieldType.StringDictionary;
        var picArr = EffectArgumentFieldType.IPicture | EffectArgumentFieldType.Array;
        var customContract = new EffectPortTypeContract("test.custom.v1", "Custom");
        var otherContract = new EffectPortTypeContract("test.custom.v2", "Other");
        var customType = EffectArgumentFieldType.CustomType;
        var customArr = customType | EffectArgumentFieldType.Array;

        // BaseType & picture guards
        Assert.AreEqual(EffectArgumentFieldType.IPicture, picArr.BaseType());
        Assert.IsFalse(picArr.IsPicture());
        Assert.IsFalse(picArr.IsContent());
        Assert.AreEqual(EffectArgumentFieldType.Integer, intDict.BaseType());

        // Implicit scalar -> array
        Assert.IsTrue(EffectFieldTypes.AreCompatible(EffectArgumentFieldType.Integer, intArr));
        Assert.IsTrue(EffectFieldTypes.AreCompatible(EffectArgumentFieldType.Numeric, intArr));
        Assert.IsTrue(EffectFieldTypes.AreCompatible(EffectArgumentFieldType.Integer, numArr));
        Assert.IsTrue(EffectFieldTypes.AreCompatible(customType, customArr, customContract, customContract));
        Assert.IsFalse(EffectFieldTypes.AreCompatible(customType, customArr, customContract, otherContract));
        Assert.IsFalse(EffectFieldTypes.AreCompatible(EffectArgumentFieldType.String, intArr));

        // Array -> array
        Assert.IsTrue(EffectFieldTypes.AreCompatible(intArr, numArr));
        Assert.IsFalse(EffectFieldTypes.AreCompatible(strArr, intArr));

        // Array cannot narrow to scalar
        Assert.IsFalse(EffectFieldTypes.AreCompatible(intArr, EffectArgumentFieldType.Integer));

        // Dictionary rules
        Assert.IsTrue(EffectFieldTypes.AreCompatible(intDict, numDict));
        Assert.IsFalse(EffectFieldTypes.AreCompatible(strDict, intDict));
        Assert.IsFalse(EffectFieldTypes.AreCompatible(EffectArgumentFieldType.Integer, intDict));
        Assert.IsFalse(EffectFieldTypes.AreCompatible(intArr, intDict));
        Assert.IsFalse(EffectFieldTypes.AreCompatible(intDict, intArr));
        Assert.IsFalse(EffectFieldTypes.AreCompatible(intDict, EffectArgumentFieldType.Integer));

        // Any targets
        Assert.IsTrue(EffectFieldTypes.AreCompatible(intArr, EffectArgumentFieldType.Any));
        Assert.IsTrue(EffectFieldTypes.AreCompatible(intDict, EffectArgumentFieldType.Any));
        Assert.IsTrue(EffectFieldTypes.AreCompatible(EffectArgumentFieldType.Integer, EffectArgumentFieldType.Any | EffectArgumentFieldType.Array));
        Assert.IsFalse(EffectFieldTypes.AreCompatible(EffectArgumentFieldType.Integer, EffectArgumentFieldType.Any | EffectArgumentFieldType.StringDictionary));
        Assert.IsTrue(EffectFieldTypes.AreCompatible(strDict, EffectArgumentFieldType.Any | EffectArgumentFieldType.StringDictionary));

        // Accepts & InferValueType & ConvertInput
        ValueProviderFieldPayload[] validIntArr = [1, 2, 3];
        ValueProviderFieldPayload[] mixedArr = [1, "bad"];
        Assert.IsTrue(EffectFieldTypes.Accepts(intArr, validIntArr));
        Assert.IsFalse(EffectFieldTypes.Accepts(intArr, mixedArr));
        Assert.IsFalse(EffectFieldTypes.Accepts(intArr, 1));
        Assert.AreEqual(intArr, EffectFieldTypes.InferValueType(validIntArr));

        var validStrDict = new Dictionary<string, ValueProviderFieldPayload>(StringComparer.Ordinal) { ["k"] = "v" };
        Assert.IsTrue(EffectFieldTypes.Accepts(strDict, validStrDict));
        Assert.IsFalse(EffectFieldTypes.Accepts(intDict, validStrDict));
        Assert.AreEqual(strDict, EffectFieldTypes.InferValueType(validStrDict));

        var convertedArr = EffectFieldTypes.ConvertInput(intArr, 7);
        Assert.IsInstanceOfType<ValueProviderFieldPayload[]>(convertedArr);
        Assert.AreEqual(7, ((ValueProviderFieldPayload[])convertedArr)[0].Value);
    }

    [TestMethod]
    public void SequentialPipelineSupportsImplicitScalarToArrayAndCollections()
    {
        var scalar = new IntConstantValueProviderProvider();
        scalar.Fields = new() { ["Value"] = new StaticEffectArgumentField(7, EffectArgumentFieldType.Integer) };

        var arrayProducer = new InlineTypedProvider(
            EffectArgumentFieldType.Integer | EffectArgumentFieldType.Array,
            (_, _) => [new(EffectProviderAnchorExtensions.OutputKey,
                EffectArgumentFieldType.Integer | EffectArgumentFieldType.Array,
                new ValueProviderFieldPayload[] { 10, 20, 30 })]);

        var dictProducer = new InlineTypedProvider(
            EffectArgumentFieldType.String | EffectArgumentFieldType.StringDictionary,
            (_, _) => [new(EffectProviderAnchorExtensions.OutputKey,
                EffectArgumentFieldType.String | EffectArgumentFieldType.StringDictionary,
                new Dictionary<string, ValueProviderFieldPayload>(StringComparer.Ordinal) { ["hello"] = "world" })]);

        var consumer = new InlineConsumerProvider((_, inputs) =>
        {
            ValueProviderFieldPayloadHelper.TryFindInput(inputs, "SingleToArr", out var singleIn);
            ValueProviderFieldPayloadHelper.TryFindInput(inputs, "ArrIn", out var arrIn);
            ValueProviderFieldPayloadHelper.TryFindInput(inputs, "DictIn", out var dictIn);

            Assert.IsTrue(ValueProviderFieldPayloadHelper.IsArray(singleIn.Payload, out var singleArr));
            Assert.HasCount(1, singleArr);
            Assert.AreEqual(7, singleArr[0].Value);

            Assert.IsTrue(ValueProviderFieldPayloadHelper.IsArray(arrIn.Payload, out var realArr));
            Assert.HasCount(3, realArr);
            int sum = realArr.Sum(x => Convert.ToInt32(x.Value));

            Assert.IsTrue(ValueProviderFieldPayloadHelper.IsDictionary(dictIn.Payload, out var realDict));
            Assert.AreEqual("world", realDict["hello"].Value);

            return [new(EffectProviderAnchorExtensions.OutputKey, EffectArgumentFieldType.IPicture, Fp16Picture(sum + 7))];
        },
        new EffectArgumentFieldDescriptor { Id = "SingleToArr", FieldType = EffectArgumentFieldType.Integer | EffectArgumentFieldType.Array },
        new EffectArgumentFieldDescriptor { Id = "ArrIn", FieldType = EffectArgumentFieldType.Integer | EffectArgumentFieldType.Array },
        new EffectArgumentFieldDescriptor { Id = "DictIn", FieldType = EffectArgumentFieldType.String | EffectArgumentFieldType.StringDictionary });

        consumer.SetMainInputSource(IEffectProvider.InputAnchorGUID);
        consumer.SetFieldBinding("SingleToArr", scalar.Id.ToString());
        consumer.SetFieldBinding("ArrIn", arrayProducer.Id.ToString());
        consumer.SetFieldBinding("DictIn", dictProducer.Id.ToString());
        consumer.SetFinalOutputSource(true);

        using var pipeline = BuildFullDynamic(Providers(scalar, arrayProducer, dictProducer, consumer));
        using var src = Fp16Picture(0f);
        using var output = RunPipeline(pipeline, src);
        Assert.AreEqual(67f, (float)((IPicture<Half>)output).r[0], 0.1f);
    }

    [TestMethod]
    public void SequentialPipelineFanOutPictureArrayDoesNotPrematurelyDispose()
    {
        var picArrProducer = new InlineTypedProvider(
            EffectArgumentFieldType.IPicture | EffectArgumentFieldType.Array,
            (_, _) => [new(EffectProviderAnchorExtensions.OutputKey,
                EffectArgumentFieldType.IPicture | EffectArgumentFieldType.Array,
                new ValueProviderFieldPayload[] { Fp16Picture(2f), Fp16Picture(3f) })]);

        var sumA = new InlineTypedProvider(
            EffectArgumentFieldType.Numeric,
            (_, inputs) =>
            {
                ValueProviderFieldPayloadHelper.TryFindInput(inputs, "Pics", out var picsIn);
                Assert.IsTrue(ValueProviderFieldPayloadHelper.IsArray(picsIn.Payload, out var arr));
                float total = arr.Sum(p => (float)((IPicture<Half>)p.Value!).r[0]);
                return [new(EffectProviderAnchorExtensions.OutputKey, EffectArgumentFieldType.Numeric, total)];
            },
            new EffectArgumentFieldDescriptor { Id = "Pics", FieldType = EffectArgumentFieldType.IPicture | EffectArgumentFieldType.Array });
        sumA.SetFieldBinding("Pics", picArrProducer.Id.ToString());

        var consumer = new InlineConsumerProvider((_, inputs) =>
        {
            ValueProviderFieldPayloadHelper.TryFindInput(inputs, "Pics", out var picsIn);
            ValueProviderFieldPayloadHelper.TryFindInput(inputs, "Total", out var totalIn);
            Assert.IsTrue(ValueProviderFieldPayloadHelper.IsArray(picsIn.Payload, out var arr));
            float total = Convert.ToSingle(totalIn.Payload.Value);
            float first = (float)((IPicture<Half>)arr[0].Value!).r[0];
            return [new(EffectProviderAnchorExtensions.OutputKey, EffectArgumentFieldType.IPicture, Fp16Picture(total + first))];
        },
        new EffectArgumentFieldDescriptor { Id = "Pics", FieldType = EffectArgumentFieldType.IPicture | EffectArgumentFieldType.Array },
        new EffectArgumentFieldDescriptor { Id = "Total", FieldType = EffectArgumentFieldType.Numeric });
        consumer.SetMainInputSource(IEffectProvider.InputAnchorGUID);
        consumer.SetFieldBinding("Pics", picArrProducer.Id.ToString());
        consumer.SetFieldBinding("Total", sumA.Id.ToString());
        consumer.SetFinalOutputSource(true);

        using var pipeline = BuildFullDynamic(Providers(picArrProducer, sumA, consumer));
        using var src = Fp16Picture(0f);
        using var output = RunPipeline(pipeline, src);
        Assert.AreEqual(7f, (float)((IPicture<Half>)output).r[0], 0.1f);
    }

    [TestMethod]
    public void PayloadHelperSupportsArrayAndDictionaryManipulationImmutably()
    {
        ValueProviderFieldPayload[] originalArr = [10, 20];
        Assert.IsTrue(ValueProviderFieldPayloadHelper.TryGetArrayElement(originalArr, 1, out var el));
        Assert.AreEqual(20, el.Value);
        Assert.IsFalse(ValueProviderFieldPayloadHelper.TryGetArrayElement(originalArr, -1, out _));
        Assert.IsFalse(ValueProviderFieldPayloadHelper.TryGetArrayElement(originalArr, 2, out _));

        // SetArrayElement copies and pads with Inactive(NullOutput)
        var extended = ValueProviderFieldPayloadHelper.SetArrayElement(originalArr, 3, 40);
        Assert.HasCount(2, originalArr);
        Assert.HasCount(4, extended);
        Assert.AreEqual(10, extended[0].Value);
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsInactive(extended[2], out var padReason));
        Assert.AreEqual(DynamicValueProviderInactiveReason.NullOutput, padReason.Reason);
        Assert.AreEqual(40, extended[3].Value);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => ValueProviderFieldPayloadHelper.SetArrayElement(originalArr, -1, 1));

        // AppendToArray without and with flatten
        ValueProviderFieldPayload nested = new ValueProviderFieldPayload[] { 30, 40 };
        var unflattened = ValueProviderFieldPayloadHelper.AppendToArray(originalArr, [nested, 50], flatten: false);
        Assert.HasCount(4, unflattened);
        Assert.IsTrue(ValueProviderFieldPayloadHelper.IsArray(unflattened[2], out _));
        var flattened = ValueProviderFieldPayloadHelper.AppendToArray(originalArr, [nested, 50], flatten: true);
        Assert.HasCount(5, flattened);
        Assert.AreEqual(30, flattened[2].Value);
        Assert.AreEqual(40, flattened[3].Value);
        Assert.AreEqual(50, flattened[4].Value);
        Assert.HasCount(2, originalArr);

        // Dictionary helpers
        var originalDict = new Dictionary<string, ValueProviderFieldPayload>(StringComparer.Ordinal) { ["a"] = 1 };
        Assert.IsTrue(ValueProviderFieldPayloadHelper.TryGetDictionaryValue(originalDict, "a", out var dv));
        Assert.AreEqual(1, dv.Value);
        Assert.IsFalse(ValueProviderFieldPayloadHelper.TryGetDictionaryValue(originalDict, "missing", out _));

        var updatedDict = ValueProviderFieldPayloadHelper.SetDictionaryValue(originalDict, "b", 2);
        Assert.HasCount(1, originalDict);
        Assert.HasCount(2, updatedDict);
        Assert.AreEqual(2, updatedDict["b"].Value);

        var appendedDict = ValueProviderFieldPayloadHelper.AppendToDictionary(updatedDict, [("a", 10), ("c", 3)]);
        Assert.AreEqual(1, updatedDict["a"].Value);
        Assert.HasCount(3, appendedDict);
        Assert.AreEqual(10, appendedDict["a"].Value);
        Assert.AreEqual(2, appendedDict["b"].Value);
        Assert.AreEqual(3, appendedDict["c"].Value);
    }

    [TestMethod]
    public void SequentialPipelineExecutesArrayAppendSetAndGetNodes()
    {
        var c1 = new IntConstantValueProviderProvider();
        c1.Fields = new() { ["Value"] = new StaticEffectArgumentField(10, EffectArgumentFieldType.Integer) };
        var c2 = new IntConstantValueProviderProvider();
        c2.Fields = new() { ["Value"] = new StaticEffectArgumentField(20, EffectArgumentFieldType.Integer) };
        var c3 = new IntConstantValueProviderProvider();
        c3.Fields = new() { ["Value"] = new StaticEffectArgumentField(30, EffectArgumentFieldType.Integer) };
        var fallbackVal = new IntConstantValueProviderProvider();
        fallbackVal.Fields = new() { ["Value"] = new StaticEffectArgumentField(99, EffectArgumentFieldType.Integer) };

        // Create array from c1, c2
        var create = new ArrayAppendProvider();
        create.SetFieldBinding("Item0", c1.Id.ToString());
        create.SetFieldBinding("Item1", c2.Id.ToString());

        // Flatten-append create + c3
        var append = new ArrayAppendProvider();
        append.Fields = new() { [ArrayAppendProvider.FlattenKey] = new StaticEffectArgumentField(true, EffectArgumentFieldType.Boolean) };
        append.SetFieldBinding(ArrayAppendProvider.ArrayKey, create.Id.ToString());
        append.SetFieldBinding("Item0", c3.Id.ToString());
        append.SetFieldBinding("Item1", create.Id.ToString());

        // Set index 1 to 25 and extend index 6 to 7
        var setMid = new ArraySetProvider();
        setMid.Fields = new() { [ArraySetProvider.IndexKey] = new StaticEffectArgumentField(1, EffectArgumentFieldType.Integer) };
        setMid.SetFieldBinding(ArraySetProvider.ArrayKey, append.Id.ToString());
        var v25 = new IntConstantValueProviderProvider();
        v25.Fields = new() { ["Value"] = new StaticEffectArgumentField(25, EffectArgumentFieldType.Integer) };
        setMid.SetFieldBinding(ArraySetProvider.ValueKey, v25.Id.ToString());

        // Get index 1 -> 25
        var getHit = new ArrayGetProvider();
        getHit.Fields = new() { [ArrayGetProvider.IndexKey] = new StaticEffectArgumentField(1, EffectArgumentFieldType.Integer) };
        getHit.SetFieldBinding(ArrayGetProvider.ArrayKey, setMid.Id.ToString());

        // Get index 42 (out of range) -> DefaultValue (99)
        var getMiss = new ArrayGetProvider();
        getMiss.Fields = new() { [ArrayGetProvider.IndexKey] = new StaticEffectArgumentField(42, EffectArgumentFieldType.Integer) };
        getMiss.SetFieldBinding(ArrayGetProvider.ArrayKey, setMid.Id.ToString());
        getMiss.SetFieldBinding(ArrayGetProvider.DefaultValueKey, fallbackVal.Id.ToString());

        var sum = new IntArithmeticValueProviderProvider { Operation = IntArithmeticOperation.Add };
        sum.SetFieldBinding("A", getHit.Id.ToString());
        sum.SetFieldBinding("B", getMiss.Id.ToString());

        var consumer = new InlineConsumerProvider((_, inputs) =>
        {
            ValueProviderFieldPayloadHelper.TryFindInput(inputs, "Total", out var t);
            ValueProviderFieldPayloadHelper.TryFindInput(inputs, "Arr", out var a);
            Assert.IsTrue(ValueProviderFieldPayloadHelper.IsArray(a.Payload, out var arr));
            Assert.HasCount(5, arr); // [10, 25, 30, 10, 20]
            Assert.AreEqual(20, arr[4].Value);
            return [new(EffectProviderAnchorExtensions.OutputKey, EffectArgumentFieldType.IPicture, Fp16Picture(Convert.ToSingle(t.Payload.Value)))];
        },
        new EffectArgumentFieldDescriptor { Id = "Total", FieldType = EffectArgumentFieldType.Numeric },
        new EffectArgumentFieldDescriptor { Id = "Arr", FieldType = EffectArgumentFieldType.Integer | EffectArgumentFieldType.Array });
        consumer.SetMainInputSource(IEffectProvider.InputAnchorGUID);
        consumer.SetFieldBinding("Total", sum.Id.ToString());
        consumer.SetFieldBinding("Arr", setMid.Id.ToString());
        consumer.SetFinalOutputSource(true);

        using var pipeline = BuildFullDynamic(Providers(c1, c2, c3, v25, fallbackVal, create, append, setMid, getHit, getMiss, sum, consumer));
        using var src = Fp16Picture(0f);
        using var output = RunPipeline(pipeline, src);
        Assert.AreEqual(124f, (float)((IPicture<Half>)output).r[0], 0.1f);
    }

    [TestMethod]
    public void SequentialPipelineExecutesDictionaryAppendSetAndGetNodes()
    {
        var v1 = new IntConstantValueProviderProvider();
        v1.Fields = new() { ["Value"] = new StaticEffectArgumentField(15, EffectArgumentFieldType.Integer) };
        var v2 = new IntConstantValueProviderProvider();
        v2.Fields = new() { ["Value"] = new StaticEffectArgumentField(25, EffectArgumentFieldType.Integer) };
        var fallbackVal = new IntConstantValueProviderProvider();
        fallbackVal.Fields = new() { ["Value"] = new StaticEffectArgumentField(50, EffectArgumentFieldType.Integer) };

        var create = new DictionaryAppendProvider();
        create.Fields = new()
        {
            ["Key0"] = new StaticEffectArgumentField("alpha", EffectArgumentFieldType.String),
            ["Key1"] = new StaticEffectArgumentField("beta", EffectArgumentFieldType.String),
        };
        create.SetFieldBinding("Value0", v1.Id.ToString());
        create.SetFieldBinding("Value1", v2.Id.ToString());

        var set = new DictionarySetProvider();
        set.Fields = new() { [DictionarySetProvider.KeyName] = new StaticEffectArgumentField("alpha", EffectArgumentFieldType.String) };
        set.SetFieldBinding(DictionarySetProvider.DictionaryKey, create.Id.ToString());
        set.SetFieldBinding(DictionarySetProvider.ValueKey, v2.Id.ToString());

        var getHit = new DictionaryGetProvider();
        getHit.Fields = new() { [DictionaryGetProvider.KeyName] = new StaticEffectArgumentField("alpha", EffectArgumentFieldType.String) };
        getHit.SetFieldBinding(DictionaryGetProvider.DictionaryKey, set.Id.ToString());

        var getMiss = new DictionaryGetProvider();
        getMiss.Fields = new() { [DictionaryGetProvider.KeyName] = new StaticEffectArgumentField("gamma", EffectArgumentFieldType.String) };
        getMiss.SetFieldBinding(DictionaryGetProvider.DictionaryKey, set.Id.ToString());
        getMiss.SetFieldBinding(DictionaryGetProvider.DefaultValueKey, fallbackVal.Id.ToString());

        var sum = new IntArithmeticValueProviderProvider { Operation = IntArithmeticOperation.Add };
        sum.SetFieldBinding("A", getHit.Id.ToString());
        sum.SetFieldBinding("B", getMiss.Id.ToString());

        var consumer = new InlineConsumerProvider((_, inputs) =>
        {
            ValueProviderFieldPayloadHelper.TryFindInput(inputs, "Total", out var t);
            return [new(EffectProviderAnchorExtensions.OutputKey, EffectArgumentFieldType.IPicture, Fp16Picture(Convert.ToSingle(t.Payload.Value)))];
        }, new EffectArgumentFieldDescriptor { Id = "Total", FieldType = EffectArgumentFieldType.Numeric });
        consumer.SetMainInputSource(IEffectProvider.InputAnchorGUID);
        consumer.SetFieldBinding("Total", sum.Id.ToString());
        consumer.SetFinalOutputSource(true);

        using var pipeline = BuildFullDynamic(Providers(v1, v2, fallbackVal, create, set, getHit, getMiss, sum, consumer));
        using var src = Fp16Picture(0f);
        using var output = RunPipeline(pipeline, src);
        Assert.AreEqual(75f, (float)((IPicture<Half>)output).r[0], 0.1f);
    }

    [TestMethod]
    public void HeterogeneousCollectionsResolveAndInferDefaultValueType()
    {
        var num = new IntConstantValueProviderProvider();
        num.Fields = new() { ["Value"] = new StaticEffectArgumentField(42, EffectArgumentFieldType.Integer) };
        var str = new InlineTypedProvider(
            EffectArgumentFieldType.String,
            (_, _) => [new(EffectProviderAnchorExtensions.OutputKey, EffectArgumentFieldType.String, "hello")]);

        var mixedArr = new ArrayAppendProvider();
        mixedArr.SetFieldBinding("Item0", num.Id.ToString());
        mixedArr.SetFieldBinding("Item1", str.Id.ToString());

        var get = new ArrayGetProvider();
        get.Fields = new() { [ArrayGetProvider.IndexKey] = new StaticEffectArgumentField(0, EffectArgumentFieldType.Integer) };
        get.SetFieldBinding(ArrayGetProvider.ArrayKey, mixedArr.Id.ToString());
        get.SetFieldBinding(ArrayGetProvider.DefaultValueKey, num.Id.ToString());

        var consumer = new InlineConsumerProvider((_, inputs) =>
        {
            ValueProviderFieldPayloadHelper.TryFindInput(inputs, "Val", out var v);
            return [new(EffectProviderAnchorExtensions.OutputKey, EffectArgumentFieldType.IPicture, Fp16Picture(Convert.ToSingle(v.Payload.Value)))];
        }, new EffectArgumentFieldDescriptor { Id = "Val", FieldType = EffectArgumentFieldType.Integer });
        consumer.SetMainInputSource(IEffectProvider.InputAnchorGUID);
        consumer.SetFieldBinding("Val", get.Id.ToString());
        consumer.SetFinalOutputSource(true);

        var all = Providers(num, str, mixedArr, get, consumer);
        var types = new EffectFieldTypeResolution(all);
        Assert.AreEqual(EffectArgumentFieldType.Array, types.GetOutputType(mixedArr));
        Assert.AreEqual(EffectArgumentFieldType.Integer, types.GetOutputType(get));

        using var pipeline = BuildFullDynamic(all);
        using var src = Fp16Picture(0f);
        using var output = RunPipeline(pipeline, src);
        Assert.AreEqual(42f, (float)((IPicture<Half>)output).r[0], 0.1f);
    }
}
