using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.EncodeAndDecode;
using projectFrameCut.Render.Sources;

namespace projectFrameCut.Render.RPCProtocol;

public sealed partial class RenderBackendService
{
    private async Task<ExternalSourcePathResponse> CreateExternalSourcePathAsync(ExternalSourcePathRequest request,
        CancellationToken cancellationToken)
    {
        List<ExternalVideoSourceDescriptor> videos;
        List<ExternalAudioSourceDescriptor> audios;
        List<ExternalMaskSourceDescriptor> masks;
        bool project;
        if (request.ImportId != Guid.Empty)
        {
            var catalog = await ListProjectExternalSourcesAsync(new ProjectExternalSourceCatalogRequest { ProjectRoot = request.ProjectRoot },
                cancellationToken).ConfigureAwait(false);
            var source = catalog.Sources.FirstOrDefault(item => item.ImportId == request.ImportId)
                ?? throw new KeyNotFoundException("External source not found.");
            if (!source.Loaded || !string.IsNullOrEmpty(source.Error))
                throw new InvalidOperationException("External source is not loaded successfully.");
            videos = source.Sources;
            audios = source.AudioSources;
            masks = source.MaskSources;
            project = true;
        }
        else if (request.ClientId != Guid.Empty)
        {
            var clients = ExternalVideoSourceRegistry.ListClients().Clients
                .Concat(ExternalAudioSourceRegistry.ListClients().Clients)
                .Concat(ExternalMaskSourceRegistry.ListClients().Clients)
                .GroupBy(client => client.ClientId).Select(group => group.First())
                .ToArray();
            var client = clients.FirstOrDefault(item => item.ClientId == request.ClientId)
                ?? throw new KeyNotFoundException("External source client not found.");
            if (!client.Loaded) throw new InvalidOperationException("External source client is not loaded.");
            videos = client.Sources;
            audios = client.AudioSources;
            masks = client.MaskSources;
            project = false;
        }
        else
        {
            throw new ArgumentException("Either ImportId or ClientId is required.");
        }

        if (request.SourceKind.Equals("Mask", StringComparison.OrdinalIgnoreCase))
        {
            var source = masks.FirstOrDefault(item => item.SourceId == request.SourceId)
                ?? throw new KeyNotFoundException("Mask source not found.");
            return new()
            {
                Path = project ? ProjectExternalMaskSource.CreatePath(request.ImportId, source) : RemoteRpcMaskSource.CreatePath(source),
                Name = source.Name,
            };
        }
        if (request.SourceKind.Equals("Audio", StringComparison.OrdinalIgnoreCase))
        {
            var source = audios.FirstOrDefault(item => item.SourceId == request.SourceId)
                ?? throw new KeyNotFoundException("Audio source not found.");
            return new()
            {
                Path = project ? ProjectExternalAudioSource.CreatePath(request.ImportId, source) : RemoteRpcAudioSource.CreatePath(source),
                Name = source.Name,
                Duration = source.Duration,
            };
        }
        if (request.SourceKind.Equals("Video", StringComparison.OrdinalIgnoreCase))
        {
            var source = videos.FirstOrDefault(item => item.SourceId == request.SourceId)
                ?? throw new KeyNotFoundException("Video source not found.");
            return new()
            {
                Path = project ? ProjectExternalVideoSource.CreatePath(request.ImportId, source) : RemoteRpcVideoSource.CreatePath(source),
                Name = source.Name,
                Duration = source.TotalFrames,
                Fps = source.Fps,
                Width = source.Width,
                Height = source.Height,
                BitsPerPixel = source.HasKnownResultBitsPerPixel ? source.ResultBitsPerPixel : 0,
            };
        }
        throw new ArgumentException("SourceKind must be Video, Audio or Mask.");
    }
}
