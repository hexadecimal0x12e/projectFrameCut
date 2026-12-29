using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;
using System.Globalization;
using System.Text.Json;

namespace projectFrameCut.Render.Effect;

/// <summary>
/// Applies a chain of <see cref="AdvancedMathEffectProvider"/> operations selected by the numeric input's range.
/// </summary>
public sealed class LinearRangeFunctionNodeEffectProvider : EffectProviderBase
{
    public const string InputKey = "Input";
    public const string ConfigKey = "Config";

    public LinearRangeFunctionNodeEffectProvider() => Name = TypeName;
    public override string TypeName => "LinearRangeFunctionNode";
    public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public override bool IsDeterministic => true;
    public override bool IsFrameIndependent => true;
    public override EffectType TypeOfEffect => EffectType.NormalEffect;
    public override EffectTarget Target => EffectTarget.Pipeline | EffectTarget.ValueProvider;
    public override IReadOnlyList<EffectStage> SupportedStages => EffectStages.Values;

    public static object ParseNumber(object value) => AdvancedMathMethods.ReadNumber(value);

    protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields() =>
    [
        Field(ConfigKey, EffectArgumentFieldType.String | EffectArgumentFieldType.CannotBeDynamic, "{}",
            remarks: "JSON mapping from numeric intervals (such as [0,1)) or Default to ordered math operations."),
    ];

    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineInFields() =>
        new Dictionary<string, EffectArgumentFieldDescriptor>
        {
            [InputKey] = Field(InputKey, EffectArgumentFieldType.Numeric, "0"),
        };

    protected override IReadOnlyDictionary<string, EffectArgumentFieldDescriptor> DefineOutFields() =>
        SingleOutput(Field(OutputAnchorKey, EffectArgumentFieldType.Numeric, "0"));
}

public sealed class LinearRangeFunctionNodeEffect : IEffect
{
    private readonly Lock cacheLock = new();
    private string? cachedConfig;
    private LinearRangeFunctionProgram? cachedProgram;

    public bool IsDeterministic => true;
    public bool IsFrameIndependent => true;
    public string TypeName => "LinearRangeFunctionNode";
    public string FromPlugin => InternalPluginBase.InternalPluginBaseID;
    public EffectType TypeOfEffect => EffectType.NormalEffect;
    public EffectImplementType ImplementType => EffectImplementType.NotSpecified;
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string Name { get; set; } = "LinearRangeFunctionNode";
    public bool Enabled { get; set; } = true;
    public int Index { get; set; }
    public int RelativeWidth { get; set; }
    public int RelativeHeight { get; set; }
    public bool IsReorderable => false;
    public string? BindedEffectProvidingSystemID { get; set; }
    public Dictionary<string, object> Parameters { get; set; } = new();
    public IEffect WithParameters(Dictionary<string, object> parameters) => new LinearRangeFunctionNodeEffect { Parameters = parameters };

    public object? Compute(EffectExecutionContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        object? rawInput = context.Parameters.GetValueOrDefault(LinearRangeFunctionNodeEffectProvider.InputKey) ?? context.Input;
        object input = AdvancedMathMethods.ReadNumber(Unwrap(rawInput) ?? 0);
        string config = ReadConfig(Unwrap(context.Parameters.GetValueOrDefault(LinearRangeFunctionNodeEffectProvider.ConfigKey)));
        return GetProgram(config).Evaluate(input);
    }

    private LinearRangeFunctionProgram GetProgram(string config)
    {
        lock (cacheLock)
        {
            if (cachedProgram is not null && string.Equals(cachedConfig, config, StringComparison.Ordinal))
                return cachedProgram;
            cachedProgram = LinearRangeFunctionProgram.Parse(config);
            cachedConfig = config;
            return cachedProgram;
        }
    }

    private static object? Unwrap(object? value) => value is Func<object> getter ? Unwrap(getter()) : value;

    private static string ReadConfig(object? value) => value switch
    {
        string text => text,
        JsonElement { ValueKind: JsonValueKind.String } json => json.GetString() ?? "",
        null => "",
        _ => value.ToString() ?? "",
    };
}

internal sealed class LinearRangeFunctionProgram
{
    private static readonly LinearRangeFunctionProgram Empty = new([], null);

    private readonly RangeEntry[] ranges;
    private readonly OperationStep[]? defaultSteps;

    private LinearRangeFunctionProgram(RangeEntry[] ranges, OperationStep[]? defaultSteps)
    {
        this.ranges = ranges;
        this.defaultSteps = defaultSteps;
    }

    public static LinearRangeFunctionProgram Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Empty;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"Linear range function config is not valid JSON: {ex.Message}", ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("Linear range function config root must be a JSON object.");
            var ranges = new List<RangeEntry>();
            OperationStep[]? defaultSteps = null;
            foreach (var property in root.EnumerateObject())
            {
                string key = property.Name.Trim();
                if (string.Equals(key, "Default", StringComparison.OrdinalIgnoreCase))
                {
                    defaultSteps = ParseSteps(property.Value, key);
                    continue;
                }
                if (!TryParseRange(key, out double lower, out double upper, out bool lowerInclusive, out bool upperInclusive))
                    throw new ArgumentException($"Invalid range key '{property.Name}'. Expected an interval such as [0,1) or Default.");
                ranges.Add(new RangeEntry(lower, upper, lowerInclusive, upperInclusive, ParseSteps(property.Value, key)));
            }
            return new LinearRangeFunctionProgram(ranges.ToArray(), defaultSteps);
        }
    }

    public object Evaluate(object input)
    {
        double numeric = ToDouble(input);
        OperationStep[]? steps = null;
        foreach (var range in ranges)
        {
            if (!range.Contains(numeric)) continue;
            steps = range.Steps;
            break;
        }
        steps ??= defaultSteps;
        if (steps is null) return input;

        object current = input;
        foreach (var step in steps)
        {
            if (step.Kind == OperationKind.Passthrough) continue;
            var arguments = new object[step.Inputs.Length];
            for (int i = 0; i < arguments.Length; i++)
                arguments[i] = step.Inputs[i].UseInput ? current : step.Inputs[i].Value!;
            if (step.Kind == OperationKind.Arithmetic)
            {
                current = step.Operation switch
                {
                    "Add" => IntArithmeticValueProviderEffect.Calculate(arguments[0], arguments[1], IntArithmeticOperation.Add),
                    "Subtract" => IntArithmeticValueProviderEffect.Calculate(arguments[0], arguments[1], IntArithmeticOperation.Subtract),
                    "Multiply" => IntArithmeticValueProviderEffect.Calculate(arguments[0], arguments[1], IntArithmeticOperation.Multiply),
                    "Divide" => IntArithmeticValueProviderEffect.Calculate(arguments[0], arguments[1], IntArithmeticOperation.Divide),
                    _ => throw new InvalidOperationException($"Unknown arithmetic operation '{step.Operation}'."),
                };
                continue;
            }
            var outputs = AdvancedMathMethods.Compute(step.Operation, arguments);
            current = SelectOutput(outputs, step.OutputNames);
        }
        return current;
    }

    private static OperationStep[] ParseSteps(JsonElement element, string rangeKey)
    {
        if (element.ValueKind != JsonValueKind.Object)
            throw new ArgumentException($"Range '{rangeKey}' must map to a JSON object of operations.");
        var steps = new List<OperationStep>();
        foreach (var operation in element.EnumerateObject())
        {
            string operationName = operation.Name.Trim();
            if (string.Equals(operationName, "Passthrough", StringComparison.OrdinalIgnoreCase))
            {
                steps.Add(OperationStep.PassthroughStep);
                continue;
            }
            if (operation.Value.ValueKind != JsonValueKind.Array)
                throw new ArgumentException($"Operation '{operation.Name}' in range '{rangeKey}' must map to an array of arguments.");

            var inputs = new List<StepInput>();
            var outputNames = new List<string>();
            foreach (var argument in operation.Value.EnumerateArray())
            {
                if (argument.ValueKind != JsonValueKind.Object)
                    throw new ArgumentException($"Each argument of operation '{operation.Name}' in range '{rangeKey}' must be a JSON object.");
                string name = argument.TryGetProperty("Name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
                    ? nameElement.GetString() ?? "" : "";
                if (!argument.TryGetProperty("Value", out var valueElement))
                    throw new ArgumentException($"Argument '{name}' of operation '{operation.Name}' in range '{rangeKey}' is missing Value.");
                if (valueElement.ValueKind == JsonValueKind.String && IsToken(valueElement.GetString(), "$Output"))
                {
                    outputNames.Add(name);
                    continue;
                }
                if (valueElement.ValueKind == JsonValueKind.String && IsToken(valueElement.GetString(), "$Input"))
                {
                    inputs.Add(StepInput.FromInput());
                    continue;
                }
                inputs.Add(StepInput.FromValue(ReadLiteral(valueElement, operation.Name, rangeKey, name)));
            }
            if (inputs.Count is < 1 or > 3)
                throw new ArgumentException($"Operation '{operation.Name}' in range '{rangeKey}' must provide 1 to 3 input arguments.");
            if (TryResolveBuiltIn(operationName, inputs.Count, out var builtIn, out var kind))
            {
                steps.Add(new OperationStep(builtIn, inputs.ToArray(), outputNames.ToArray(), kind));
                continue;
            }
            string canonical = AdvancedMathMethods.Names(inputs.Count)
                .FirstOrDefault(n => string.Equals(n, operationName, StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"Unknown {inputs.Count}-input math operation '{operation.Name}' in range '{rangeKey}'.");
            steps.Add(new OperationStep(canonical, inputs.ToArray(), outputNames.ToArray(), OperationKind.Math));
        }
        return steps.ToArray();
    }

    private static bool TryResolveBuiltIn(string operationName, int inputCount, out string canonical, out OperationKind kind)
    {
        canonical = "";
        kind = OperationKind.Math;
        if (inputCount == 1)
        {
            string? alias = operationName.ToLowerInvariant() switch
            {
                "sine" => "Sin",
                "cosine" => "Cos",
                "tangent" => "Tan",
                _ => null,
            };
            if (alias is null) return false;
            canonical = alias;
            return true;
        }
        if (inputCount != 2) return false;
        string? arithmetic = operationName.ToLowerInvariant() switch
        {
            "add" => "Add",
            "subtract" => "Subtract",
            "multiply" => "Multiply",
            "divide" => "Divide",
            _ => null,
        };
        if (arithmetic is null) return false;
        canonical = arithmetic;
        kind = OperationKind.Arithmetic;
        return true;
    }

    private static bool IsToken(string? text, string token) =>
        string.Equals(text?.Trim(), token, StringComparison.OrdinalIgnoreCase);

    private static object ReadLiteral(JsonElement value, string operation, string rangeKey, string name)
    {
        try
        {
            return value.ValueKind switch
            {
                JsonValueKind.Number => AdvancedMathMethods.ReadNumber(value),
                JsonValueKind.String => AdvancedMathMethods.ReadNumber(value.GetString() ?? ""),
                _ => throw new ArgumentException("Value must be a number, \"$Input\" or \"$Output\"."),
            };
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException or DivideByZeroException)
        {
            throw new ArgumentException(
                $"Invalid Value for argument '{name}' of operation '{operation}' in range '{rangeKey}': {ex.Message}", ex);
        }
    }

    private static object? SelectOutput(IReadOnlyDictionary<string, object?> outputs, string[] outputNames)
    {
        if (outputs.Count == 0) throw new InvalidOperationException("Math operation returned no outputs.");
        if (outputNames.Length == 1)
        {
            string name = outputNames[0];
            foreach (var key in outputs.Keys)
                if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase)) return outputs[key];
        }
        return outputs.TryGetValue("Value", out var value) ? value : outputs.Values.First();
    }

    private static double ToDouble(object value) => value switch
    {
        double d => d,
        float f => f,
        Half h => (double)h,
        decimal m => (double)m,
        Int128 i => (double)i,
        UInt128 u => (double)u,
        sbyte or byte or short or ushort or int or uint or long or ulong => Convert.ToDouble(value, CultureInfo.InvariantCulture),
        _ => Convert.ToDouble(value, CultureInfo.InvariantCulture),
    };

    private static bool TryParseRange(string key, out double lower, out double upper, out bool lowerInclusive, out bool upperInclusive)
    {
        lower = upper = 0;
        lowerInclusive = upperInclusive = false;
        if (key.Length < 3) return false;
        char first = key[0], last = key[^1];
        if (first is not ('[' or '(') || last is not (']' or ')')) return false;
        string inner = key[1..^1];
        int comma = inner.IndexOf(',');
        if (comma < 0 || inner.IndexOf(',', comma + 1) >= 0) return false;
        if (!TryParseBound(inner[..comma], out lower, false)) return false;
        if (!TryParseBound(inner[(comma + 1)..], out upper, true)) return false;
        lowerInclusive = first == '[';
        upperInclusive = last == ']';
        return true;
    }

    private static bool TryParseBound(string text, out double value, bool isUpper)
    {
        text = text.Trim();
        if (text.Length == 0)
        {
            value = isUpper ? double.PositiveInfinity : double.NegativeInfinity;
            return true;
        }
        string normalized = text.ToLowerInvariant();
        if (normalized is "∞" or "+∞" or "inf" or "+inf" or "infinity" or "+infinity")
        {
            value = double.PositiveInfinity;
            return true;
        }
        if (normalized is "-∞" or "-inf" or "-infinity")
        {
            value = double.NegativeInfinity;
            return true;
        }
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private sealed class RangeEntry(double lower, double upper, bool lowerInclusive, bool upperInclusive, OperationStep[] steps)
    {
        public OperationStep[] Steps { get; } = steps;

        public bool Contains(double value) =>
            (lowerInclusive ? value >= lower : value > lower)
            && (upperInclusive ? value <= upper : value < upper);
    }

    private sealed class StepInput
    {
        public bool UseInput { get; init; }
        public object? Value { get; init; }

        public static StepInput FromInput() => new() { UseInput = true };
        public static StepInput FromValue(object value) => new() { Value = value };
    }

    private enum OperationKind
    {
        Math,
        Arithmetic,
        Passthrough,
    }

    private sealed class OperationStep(string operation, StepInput[] inputs, string[] outputNames, OperationKind kind)
    {
        public static readonly OperationStep PassthroughStep = new("Passthrough", [], [], OperationKind.Passthrough);

        public string Operation { get; } = operation;
        public StepInput[] Inputs { get; } = inputs;
        public string[] OutputNames { get; } = outputNames;
        public OperationKind Kind { get; } = kind;
    }
}
