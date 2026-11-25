using projectFrameCut.Render.Contracts;

namespace projectFrameCut.Render.RPCProtocol;

public sealed partial class RenderBackendService
{
    private ContentCatalog GetContentCatalog() => RenderContentCatalogBuilder.Build();
}
