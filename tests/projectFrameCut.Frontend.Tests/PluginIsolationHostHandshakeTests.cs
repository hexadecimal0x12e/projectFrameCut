using System.Security.Cryptography;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.PluginIsolation;
using projectFrameCut.Services;

namespace projectFrameCut.Frontend.Tests;

[TestClass]
public sealed class PluginIsolationHostHandshakeTests
{
    private static PluginIsolationLaunchContext MakeContext(string root, string token = "secret-token-123456") => new()
    {
        PluginId = "com.example.plugin",
        InstancePackageName = "pkg-instance-1",
        AuthenticationToken = token,
        PluginRoot = root,
        SessionRoot = root,
        PluginEncryptionKey = "enc-key-value",
    };

    [TestMethod]
    public async Task AuthorizeExternalBackendAcceptsValidRequestAndEchoesChallenge()
    {
        using var dir = new TempDir();
        var context = MakeContext(dir.Path);
        var challenge = RandomNumberGenerator.GetBytes(16);

        var req = new RenderRequestEnvelope
        {
            RequestId = Guid.NewGuid(),
            ProtocolVersion = RenderProtocol.CurrentVersion,
            Operation = RenderOperation.IsolationAuthorizeExternalBackend,
            Payload = RenderRpcSerializer.Serialize(new IsolationExternalBackendAuthorizationRequest
            {
                ProtocolVersion = PluginIsolationProtocol.CurrentVersion,
                PluginId = context.PluginId,
                InstancePackageName = context.InstancePackageName,
                AuthenticationToken = context.AuthenticationToken,
                Challenge = challenge,
            }),
        };

        using var stream = await WriteRequestAsync(req);
        await PluginIsolationHostHandshake.AuthorizeExternalBackendAsync(stream, context, CancellationToken.None);

        stream.Position = 0;
        _ = await IsolationFrame.ReadAsync(stream, CancellationToken.None); // request frame
        var replyBytes = await IsolationFrame.ReadAsync(stream, CancellationToken.None);
        Assert.IsNotNull(replyBytes);
        var reply = RenderRpcSerializer.Deserialize<RenderResponseEnvelope>(replyBytes);
        Assert.IsNull(reply.Error);
        var authResp = RenderRpcSerializer.Deserialize<IsolationExternalBackendAuthorizationResponse>(reply.Payload);
        Assert.AreEqual(context.PluginId, authResp.PluginId);
        CollectionAssert.AreEqual(challenge, authResp.Challenge);
    }

    [TestMethod]
    public async Task AuthorizeExternalBackendRejectsWrongTokenShortChallengeAndWrongOperation()
    {
        using var dir = new TempDir();
        var context = MakeContext(dir.Path);

        var badToken = new RenderRequestEnvelope
        {
            RequestId = Guid.NewGuid(),
            ProtocolVersion = RenderProtocol.CurrentVersion,
            Operation = RenderOperation.IsolationAuthorizeExternalBackend,
            Payload = RenderRpcSerializer.Serialize(new IsolationExternalBackendAuthorizationRequest
            {
                ProtocolVersion = PluginIsolationProtocol.CurrentVersion,
                PluginId = context.PluginId,
                InstancePackageName = context.InstancePackageName,
                AuthenticationToken = "wrong-token",
                Challenge = RandomNumberGenerator.GetBytes(16),
            }),
        };
        using (var stream = await WriteRequestAsync(badToken))
        {
            var ex = await Assert.ThrowsExactlyAsync<RemoteRenderException>(() =>
                PluginIsolationHostHandshake.AuthorizeExternalBackendAsync(stream, context, CancellationToken.None));
            Assert.AreEqual(RenderErrorCode.Unauthorized, ex.ErrorCode);
        }

        var shortChallenge = new RenderRequestEnvelope
        {
            RequestId = Guid.NewGuid(),
            ProtocolVersion = RenderProtocol.CurrentVersion,
            Operation = RenderOperation.IsolationAuthorizeExternalBackend,
            Payload = RenderRpcSerializer.Serialize(new IsolationExternalBackendAuthorizationRequest
            {
                ProtocolVersion = PluginIsolationProtocol.CurrentVersion,
                PluginId = context.PluginId,
                InstancePackageName = context.InstancePackageName,
                AuthenticationToken = context.AuthenticationToken,
                Challenge = RandomNumberGenerator.GetBytes(8),
            }),
        };
        using (var stream = await WriteRequestAsync(shortChallenge))
        {
            var ex = await Assert.ThrowsExactlyAsync<RemoteRenderException>(() =>
                PluginIsolationHostHandshake.AuthorizeExternalBackendAsync(stream, context, CancellationToken.None));
            Assert.AreEqual(RenderErrorCode.Unauthorized, ex.ErrorCode);
        }

        var wrongOp = new RenderRequestEnvelope
        {
            RequestId = Guid.NewGuid(),
            ProtocolVersion = RenderProtocol.CurrentVersion,
            Operation = RenderOperation.GetCapabilities,
            Payload = [],
        };
        using (var stream = await WriteRequestAsync(wrongOp))
        {
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() =>
                PluginIsolationHostHandshake.AuthorizeExternalBackendAsync(stream, context, CancellationToken.None));
        }

        using (var empty = new MemoryStream())
        {
            await Assert.ThrowsExactlyAsync<EndOfStreamException>(() =>
                PluginIsolationHostHandshake.AuthorizeExternalBackendAsync(empty, context, CancellationToken.None));
        }
    }

    [TestMethod]
    public async Task AuthorizeRuntimeVerifiesEncryptedAssemblyHash()
    {
        using var dir = new TempDir();
        var context = MakeContext(dir.Path);
        var encBytes = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        File.WriteAllBytes(Path.Combine(dir.Path, context.PluginId + ".dll.enc"), encBytes);
        var validHash = Convert.ToHexString(SHA256.HashData(encBytes)).ToLowerInvariant();
        var challenge = RandomNumberGenerator.GetBytes(16);

        var okReq = new RenderRequestEnvelope
        {
            RequestId = Guid.NewGuid(),
            ProtocolVersion = RenderProtocol.CurrentVersion,
            Operation = RenderOperation.IsolationAuthorizePlugin,
            Payload = RenderRpcSerializer.Serialize(new IsolationPluginAuthorizationRequest
            {
                ProtocolVersion = PluginIsolationProtocol.CurrentVersion,
                PluginId = context.PluginId,
                InstancePackageName = context.InstancePackageName,
                AuthenticationToken = context.AuthenticationToken,
                Challenge = challenge,
                EncryptedAssemblyHash = validHash,
            }),
        };
        using (var stream = await WriteRequestAsync(okReq))
        {
            await PluginIsolationHostHandshake.AuthorizeRuntimeAsync(stream, context, CancellationToken.None);
        }

        var badHashReq = new RenderRequestEnvelope
        {
            RequestId = Guid.NewGuid(),
            ProtocolVersion = RenderProtocol.CurrentVersion,
            Operation = RenderOperation.IsolationAuthorizePlugin,
            Payload = RenderRpcSerializer.Serialize(new IsolationPluginAuthorizationRequest
            {
                ProtocolVersion = PluginIsolationProtocol.CurrentVersion,
                PluginId = context.PluginId,
                InstancePackageName = context.InstancePackageName,
                AuthenticationToken = context.AuthenticationToken,
                Challenge = challenge,
                EncryptedAssemblyHash = new string('0', 64),
            }),
        };
        using (var stream = await WriteRequestAsync(badHashReq))
        {
            var ex = await Assert.ThrowsExactlyAsync<RemoteRenderException>(() =>
                PluginIsolationHostHandshake.AuthorizeRuntimeAsync(stream, context, CancellationToken.None));
            Assert.AreEqual(RenderErrorCode.Unauthorized, ex.ErrorCode);
        }
    }

    private static async Task<MemoryStream> WriteRequestAsync(RenderRequestEnvelope request)
    {
        var stream = new MemoryStream();
        await IsolationFrame.WriteAsync(stream, RenderRpcSerializer.Serialize(request), CancellationToken.None);
        stream.Position = 0;
        return stream;
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pjfc-iso-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
    }
}
