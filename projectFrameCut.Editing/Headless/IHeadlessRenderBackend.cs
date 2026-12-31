using projectFrameCut.Render.Contracts;

namespace projectFrameCut.Editing;

public interface IHeadlessRenderBackend : IRenderService, IAsyncDisposable
{
    bool HasEditing { get; }

    ProjectExternalSourceAuthorizer? ExternalSourceAuthorizer { get; set; }

    void AttachEditing(EditingStateClient? editingState);

    ValueTask VerifyEditingProjectAsync(string root, CancellationToken ct);

    (byte[] Content, string Path) ReadArtifact(ArtifactRequest request);
}
