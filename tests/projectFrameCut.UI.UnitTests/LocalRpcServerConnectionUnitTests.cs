using Microsoft.VisualStudio.TestTools.UnitTesting;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RPCProtocol;
using projectFrameCut.Rpc;
using projectFrameCut.Services;

namespace projectFrameCut.UI.UnitTests;

[TestClass]
public class LocalRpcServerConnectionUnitTests
{
    private const string SampleToken = "0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF";

    [TestMethod]
    public void TryParse_BareRpcToken_ResolvesEditingAndRenderingPipes()
    {
        bool parsed = LocalRpcServerConnection.TryParse(SampleToken, explicitToken: null,
            out var connection, out var requiresToken, out var error);

        Assert.IsTrue(parsed, error);
        Assert.IsFalse(requiresToken);
        Assert.IsNotNull(connection);
        Assert.AreEqual(LocalRpcEndpointMode.Token, connection.Mode);
        Assert.AreEqual(SampleToken, connection.Token);
        Assert.IsTrue(connection.UsesLocalFilesystem);
        Assert.IsFalse(connection.IsLocalDaemon);
        Assert.AreEqual(RenderProtocol.AdditionalPipePrefix + SampleToken + RenderProtocol.EditingPipeSuffix,
            connection.ResolveEndpoint("editing"));
        Assert.AreEqual(RenderProtocol.AdditionalPipePrefix + SampleToken + RenderProtocol.RenderingPipeSuffix,
            connection.ResolveEndpoint("render"));
        Assert.IsInstanceOfType<NamedPipeRenderClientTransport>(connection.Connect("editing", "test-client"));
    }

    [TestMethod]
    public void TryParse_PrefixedPipeName_ExtractsTokenAndResolvesBothServices()
    {
        string prefixed = $@"\\.\pipe\{RenderProtocol.AdditionalPipePrefix}{SampleToken}{RenderProtocol.EditingPipeSuffix}";

        bool parsed = LocalRpcServerConnection.TryParse(prefixed, explicitToken: null,
            out var connection, out var requiresToken, out var error);

        Assert.IsTrue(parsed, error);
        Assert.IsFalse(requiresToken);
        Assert.IsNotNull(connection);
        Assert.AreEqual(LocalRpcEndpointMode.Token, connection.Mode);
        Assert.AreEqual(SampleToken, connection.Token);
        Assert.AreEqual(RenderProtocol.AdditionalPipePrefix + SampleToken + RenderProtocol.RenderingPipeSuffix,
            connection.ResolveEndpoint("render"));
    }

    [TestMethod]
    public void TryParse_NamedPipeFullPathTemplate_SubstitutesServerPlaceholder()
    {
        bool missingToken = LocalRpcServerConnection.TryParse(@"\\.\pipe\custom-pjfc-<server>", explicitToken: null,
            out _, out var requiresToken, out _);
        Assert.IsFalse(missingToken);
        Assert.IsTrue(requiresToken);

        bool parsed = LocalRpcServerConnection.TryParse(@"\\.\pipe\custom-pjfc-<server>", explicitToken: "secret-token",
            out var connection, out requiresToken, out var error);

        Assert.IsTrue(parsed, error);
        Assert.IsFalse(requiresToken);
        Assert.IsNotNull(connection);
        Assert.AreEqual(LocalRpcEndpointMode.NamedPipeTemplate, connection.Mode);
        Assert.AreEqual("secret-token", connection.Token);
        Assert.AreEqual("custom-pjfc-editing", connection.ResolveEndpoint("editing"));
        Assert.AreEqual("custom-pjfc-render", connection.ResolveEndpoint("render"));
        Assert.IsInstanceOfType<NamedPipeRenderClientTransport>(connection.Connect("render", "test-client"));
    }

    [TestMethod]
    public void TryParse_StandardNamedPipeTemplate_AutoDerivesTokenAndMapsRenderToRendering()
    {
        string template = $@"\\.\pipe\{RenderProtocol.AdditionalPipePrefix}{SampleToken}-<server>_rpc";

        bool parsed = LocalRpcServerConnection.TryParse(template, explicitToken: null,
            out var connection, out var requiresToken, out var error);

        Assert.IsTrue(parsed, error);
        Assert.IsFalse(requiresToken);
        Assert.IsNotNull(connection);
        Assert.AreEqual(LocalRpcEndpointMode.NamedPipeTemplate, connection.Mode);
        Assert.AreEqual(SampleToken, connection.Token);
        Assert.AreEqual(RenderProtocol.AdditionalPipePrefix + SampleToken + RenderProtocol.EditingPipeSuffix,
            connection.ResolveEndpoint("editing"));
        Assert.AreEqual(RenderProtocol.AdditionalPipePrefix + SampleToken + RenderProtocol.RenderingPipeSuffix,
            connection.ResolveEndpoint("render"));
    }

    [TestMethod]
    public void TryParse_UnixSocketTemplate_SubstitutesServerPlaceholderAndSupportsRenderingFallback()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"pjfc-local-rpc-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string template = Path.Combine(tempDir, "pjfc-<server>.sock");
            bool parsed = LocalRpcServerConnection.TryParse(template, explicitToken: "sock-token",
                out var connection, out var requiresToken, out var error);

            Assert.IsTrue(parsed, error);
            Assert.IsFalse(requiresToken);
            Assert.IsNotNull(connection);
            Assert.AreEqual(LocalRpcEndpointMode.UnixSocketTemplate, connection.Mode);
            Assert.AreEqual(Path.Combine(tempDir, "pjfc-editing.sock"), connection.ResolveEndpoint("editing"));
            Assert.AreEqual(Path.Combine(tempDir, "pjfc-render.sock"), connection.ResolveEndpoint("render"));
            Assert.IsInstanceOfType<UnixSocketRenderClientTransport>(connection.Connect("editing", "test-client"));

            string renderingSock = Path.Combine(tempDir, "pjfc-rendering.sock");
            File.WriteAllText(renderingSock, string.Empty);
            Assert.AreEqual(renderingSock, connection.ResolveEndpoint("render"));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void TryParse_HttpUrlAndInvalidPathWithoutPlaceholder_AreRejected()
    {
        Assert.IsFalse(LocalRpcServerConnection.TryParse("https://127.0.0.1:32123", "tok", out _, out var req1, out _));
        Assert.IsFalse(req1);

        Assert.IsFalse(LocalRpcServerConnection.TryParse(@"\\.\pipe\custom-without-placeholder", "tok", out _, out var req2, out _));
        Assert.IsFalse(req2);
    }
}
