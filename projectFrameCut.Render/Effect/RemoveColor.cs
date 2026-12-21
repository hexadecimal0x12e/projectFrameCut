using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using projectFrameCut.Drawing.Processing.Resizing;
using projectFrameCut.Render.Plugin;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using projectFrameCut.Shared;

namespace projectFrameCut.Render.Effect
{


    /// <summary>
    /// The Render-side provider of the RemoveColor effect.
    /// </summary>
    public class RemoveColorEffect_IPicture : RemoveColorEffect<IPicture> { }

    public class RemoveColorEffect<TPicture> : INormalEffect<TPicture> where TPicture : IPicture
    {
        public IEffect WithPictureType<T>() where T : IPicture => new RemoveColorEffect<T>();

        public bool IsDeterministic => true;
        public bool IsFrameIndependent => true;


        public bool Enabled { get; set; } = true;
        public int Index { get; set; }
        public string Name { get; set; }
        public int RelativeWidth { get; set; }
        public int RelativeHeight { get; set; }
        public string Id { get; set; }


        public ushort R { get; init; }
        public ushort G { get; init; }
        public ushort B { get; init; }
        public ushort A { get; init; }
        public ushort Tolerance { get; init; } = 0;
        public Dictionary<string, object> Parameters { get; set; } = new();


        public string FromPlugin => projectFrameCut.Render.Plugin.InternalPluginBase.InternalPluginBaseID;
        public EffectImplementType ImplementType => EffectImplementType.IPicture;
        public bool IsReorderable => true;
        bool IEffect.CanProcessFromCanvas => true;
        public string? BindedEffectProvidingSystemID { get; set; }


        public static List<string> ParametersNeeded { get; } = new List<string>
        {
            "R",
            "G",
            "B",
            "A",
            "Tolerance",
        };

        public static Dictionary<string, string> ParametersType { get; } = new Dictionary<string, string>
        {
            { "R", "ushort" },
            { "G", "ushort" },
            { "B", "ushort" },
            { "A", "ushort" },
            { "Tolerance", "ushort" },
        };

        public string TypeName => "RemoveColor";

        public static IEffect FromParametersDictionary(Dictionary<string, object> parameters)
        {
            ArgumentNullException.ThrowIfNull(parameters);
            if (!ParametersNeeded.All(parameters.ContainsKey))
            {
                throw new ArgumentException($"Missing parameters: {string.Join(", ", ParametersNeeded.Where(p => !parameters.ContainsKey(p)))}");
            }
            if (parameters.Count != ParametersNeeded.Count)
            {
                throw new ArgumentException("Too many parameters provided.");
            }


            var effect = new RemoveColorEffect<TPicture>
            {
                R = DynamicParam.ToUShort(parameters.GetValueOrDefault("R")),
                G = DynamicParam.ToUShort(parameters.GetValueOrDefault("G")),
                B = DynamicParam.ToUShort(parameters.GetValueOrDefault("B")),
                A = DynamicParam.ToUShort(parameters.GetValueOrDefault("A")),
                Tolerance = DynamicParam.ToUShort(parameters.GetValueOrDefault("Tolerance")),
            };
            effect.Parameters = parameters;
            return effect;
        }

        public IEffect WithParameters(Dictionary<string, object> parameters) => FromParametersDictionary(parameters);

        public IPicture Render(TPicture source, int targetWidth, int targetHeight)
        {
            ushort colorR = DynamicParam.Resolve(Parameters.GetValueOrDefault("R"), R);
            ushort colorG = DynamicParam.Resolve(Parameters.GetValueOrDefault("G"), G);
            ushort colorB = DynamicParam.Resolve(Parameters.GetValueOrDefault("B"), B);
            ushort colorA = DynamicParam.Resolve(Parameters.GetValueOrDefault("A"), A);
            ushort colorTolerance = DynamicParam.Resolve(Parameters.GetValueOrDefault("Tolerance"), Tolerance);
            if (source is IPicture<Half> fp)
            {
                var result = FP16Conversion.FromPicture(fp);
                result.EnsureAlpha();
                using (var e = result.Edit())
                    for (int i = 0; i < result.Pixels; i++)
                        if (Math.Abs((float)e.Red[i] - colorR / 65535f) <= colorTolerance / 65535f
                            && Math.Abs((float)e.Green[i] - colorG / 65535f) <= colorTolerance / 65535f
                            && Math.Abs((float)e.Blue[i] - colorB / 65535f) <= colorTolerance / 65535f)
                            e.Alpha[i] = Half.Zero;
                if (result.Width == targetWidth && result.Height == targetHeight) return result;
                try { return new EffectPictureResizer(ImplementType).ResizePicture(result, targetWidth, targetHeight); }
                finally { result.Dispose(); }
            }

            var sw = Stopwatch.StartNew();
            float[] r, g, b;
            Half[] a;
            if (PictureCalculation<TPicture>.Is16 || !PictureCalculation<TPicture>.Is8 && source is IPicture<ushort>)
            {
                var p16 = (IPicture<ushort>)(object)source;
                r = new float[p16.Pixels];
                g = new float[p16.Pixels];
                b = new float[p16.Pixels];
                for (int i = 0; i < p16.Pixels; i++)
                {
                    r[i] = p16.r[i];
                    g[i] = p16.g[i];
                    b[i] = p16.b[i];
                }
                if (p16.a is null)
                {
                    a = new Half[p16.Pixels];
                    Array.Fill(a, Half.One);
                }
                else
                {
                    a = p16.a;
                }
            }
            else if (PictureCalculation<TPicture>.Is8 || source is IPicture<byte>)
            {
                var p8 = (IPicture<byte>)(object)source;
                r = new float[p8.Pixels];
                g = new float[p8.Pixels];
                b = new float[p8.Pixels];
                for (int i = 0; i < p8.Pixels; i++)
                {
                    r[i] = p8.r[i] * 257f;
                    g[i] = p8.g[i] * 257f;
                    b[i] = p8.b[i] * 257f;
                }
                if (p8.a is null)
                {
                    a = new Half[p8.Pixels];
                    Array.Fill(a, Half.One);
                }
                else
                {
                    a = p8.a;
                }
            }
            else
            {
                throw new NotSupportedException($"Unsupported picture type: {source.GetType().Name}");
            }

            Half[] alpha;
            alpha = ComputeRemoveColor(r, g, b, a, colorR, colorG, colorB, colorTolerance, source.Pixels);


            if (PictureCalculation<TPicture>.Is16 || !PictureCalculation<TPicture>.Is8 && source is IPicture<ushort>)
            {
                var p16_out = (IPicture<ushort>)(object)source;
                var result = new Picture16bpp(p16_out)
                {
                    r = p16_out.r.ToArray(),
                    g = p16_out.g.ToArray(),
                    b = p16_out.b.ToArray(),
                    a = alpha,
                    HasAlphaChannel = true
                };
                for (int i = 0; i < result.Pixels; i++)
                {
                    if (result.a[i] == Half.Zero)
                    {
                        result.r[i] = 0;
                        result.g[i] = 0;
                        result.b[i] = 0;
                        result.a[i] = Half.Zero;
                    }
                }
                result.ProcessStack = source.ProcessStack.Concat(new List<PictureProcessStack>
                {
                    new PictureProcessStack
                    {
                        OperationDisplayName = $"Replace color",
                        Operator = typeof(RemoveColorEffect_IPicture),
                        ProcessingFuncStackTrace = new StackTrace(true),
                        Properties = new Dictionary<string, object>
                        {
                            { "R", colorR },
                            { "G", colorG },
                            { "B", colorB },
                            { "A", colorA },
                            { "Tolerance", colorTolerance },
                        }
                    }
                }).ToList();

                return new EffectPictureResizer(ImplementType).ResizePicture((TPicture)PictureEffectChannels.PreserveHdr(result, source), targetWidth, targetHeight);
            }
            else if (PictureCalculation<TPicture>.Is8 || source is IPicture<byte>)
            {
                var p8_out = (IPicture<byte>)(object)source;
                var result = new Picture8bpp(p8_out)
                {
                    r = p8_out.r.ToArray(),
                    g = p8_out.g.ToArray(),
                    b = p8_out.b.ToArray(),
                    a = alpha,
                    HasAlphaChannel = true
                };
                for (int i = 0; i < result.Pixels; i++)
                {
                    if (result.a[i] == Half.Zero)
                    {
                        result.r[i] = 0;
                        result.g[i] = 0;
                        result.b[i] = 0;
                        result.a[i] = Half.Zero;
                    }
                }
                sw.Stop();

                result.ProcessStack = source.ProcessStack.Append(new PictureProcessStack
                {
                    OperationDisplayName = $"Replace color",
                    Operator = typeof(RemoveColorEffect_IPicture),
                    ProcessingFuncStackTrace = new StackTrace(true),
                    Properties = new Dictionary<string, object>
                    {
                        { "R", colorR },
                        { "G", colorG },
                        { "B", colorB },
                        { "A", colorA },
                        { "Tolerance", colorTolerance },
                    },
                    Elapsed = sw.Elapsed
                }).ToList();

                return new EffectPictureResizer(ImplementType).ResizePicture((TPicture)(IPicture)result, targetWidth, targetHeight);
            }
            throw new NotSupportedException($"Unsupported picture type: {source.GetType().Name}");

        }


        private static Half[] ComputeRemoveColor(float[] r, float[] g, float[] b, Half[] a,
            float targetR, float targetG, float targetB, float range, int pixels)
        {
            var alpha = new Half[pixels];
            for (int i = 0; i < pixels; i++)
                alpha[i] = Math.Abs(r[i] - targetR) <= range && Math.Abs(g[i] - targetG) <= range && Math.Abs(b[i] - targetB) <= range ? Half.Zero : a[i];
            return alpha;
        }
    }

    public class RemoveColorEffectProvider : EffectProviderBase
    {
        public override IReadOnlyList<EffectStage> SupportedStages => [EffectStage.Render];

        public override bool IsDeterministic => true;
        public override bool IsFrameIndependent => true;

        public RemoveColorEffectProvider()
        {
            Name = string.Empty;
            SetField("R", (ushort)0);
            SetField("G", (ushort)0);
            SetField("B", (ushort)0);
            SetField("A", ushort.MaxValue);
            SetField("Tolerance", (ushort)1200);
        }

        public override string TypeName => "RemoveColor";

        public override EffectType TypeOfEffect => EffectType.NormalEffect;

        public override EffectTarget Target => EffectTarget.Video;

        public override string FromPlugin => InternalPluginBase.InternalPluginBaseID;

        protected override IReadOnlyList<EffectArgumentFieldDescriptor> DefineFields()
        {
            return
            [
                Field("Color", EffectArgumentFieldType.CustomType, """{"r":0,"g":0,"b":0,"a":1.0}""", remarks: "Color to remove (16-bit RGBA)"),
                // The R/G/B/A components are spread from the Color field; declared here so NormalizedParameters
                // knows their param types.
                Field("R", EffectArgumentFieldType.UnsignedInteger, "0"),
                Field("G", EffectArgumentFieldType.UnsignedInteger, "0"),
                Field("B", EffectArgumentFieldType.UnsignedInteger, "0"),
                Field("A", EffectArgumentFieldType.UnsignedInteger, "65535"),
                Field("Tolerance", EffectArgumentFieldType.UnsignedInteger, "1200", min: "0", max: "65535")
            ];
        }

        protected override EffectImplementType[] SupportedImplementTypes() => [EffectImplementType.HwAcceleration, EffectImplementType.IPicture];


    }
}
