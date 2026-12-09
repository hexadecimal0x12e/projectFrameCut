using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.Effect;
using projectFrameCut.Render.RenderAPIBase.EffectAndMixture;
using System.Text.Json;

namespace projectFrameCut.Render.RPCProtocol;

public sealed partial class RenderBackendService
{
    private static EffectGroupSerializeResponse SerializeEffectGroup(EffectGroupSerializeRequest request)
    {
        var template = JsonSerializer.Deserialize<EffectGroupTemplate>(request.TemplateJson,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new ArgumentException("The effect group template is empty.");
        return new() { MermaidText = EffectGroupMermaid.Serialize(template) };
    }
}
