using System.Security.Cryptography;
using projectFrameCut.Render.Contracts;
using projectFrameCut.Render.RPCProtocol;

namespace projectFrameCut.Render.Contracts.Tests;

[TestClass]
[DoNotParallelize]
public sealed class ExternalRpcAuthorizationStoreTests
{
    public ExternalRpcAuthorizationStoreTests() =>
        ExternalRpcAuthorizationStore.SetEncryptionKey(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());

    [TestMethod]
    public void SetEncryptionKeyValidatesKeyLengths()
    {
        Assert.ThrowsExactly<ArgumentException>(() => ExternalRpcAuthorizationStore.SetEncryptionKey(new byte[15]));
        Assert.ThrowsExactly<ArgumentException>(() => ExternalRpcAuthorizationStore.SetEncryptionKey([]));
        ExternalRpcAuthorizationStore.SetEncryptionKey(new byte[16]);
        ExternalRpcAuthorizationStore.SetEncryptionKey(new byte[24]);
        ExternalRpcAuthorizationStore.SetEncryptionKey(new byte[32]);
    }

    [TestMethod]
    public void AddFindMarkUsedRevokeAndDuplicateChecksPersistEncrypted()
    {
        using var dir = new TempDir();
        var storePath = ExternalRpcAuthorizationStore.GetPath(Path.Combine(dir.Path, "RpcRequest"));
        var clientId = Guid.NewGuid();
        var pubKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var fingerprint = ExternalRpcAuthorizationStore.Fingerprint(pubKey);

        Assert.HasCount(0, ExternalRpcAuthorizationStore.Read(storePath));
        Assert.IsNull(ExternalRpcAuthorizationStore.Find(storePath, clientId));

        ExternalRpcAuthorizationStore.Add(storePath, new ExternalRpcClientAuthorization
        {
            ClientId = clientId,
            AppName = "UnitTestApp",
            Author = "Tester",
            Purpose = "Testing",
            PublicKey = pubKey,
            PublicKeyFingerprint = fingerprint,
        });

        var found = ExternalRpcAuthorizationStore.Find(storePath, clientId);
        Assert.IsNotNull(found);
        Assert.AreEqual("UnitTestApp", found.AppName);
        Assert.IsFalse(found.Revoked);
        Assert.IsNull(found.LastUsedAt);

        Assert.ThrowsExactly<InvalidOperationException>(() => ExternalRpcAuthorizationStore.Add(storePath, new ExternalRpcClientAuthorization
        {
            ClientId = clientId,
            PublicKey = pubKey,
            PublicKeyFingerprint = fingerprint,
        }));

        ExternalRpcAuthorizationStore.MarkUsed(storePath, clientId);
        Assert.IsNotNull(ExternalRpcAuthorizationStore.Find(storePath, clientId)!.LastUsedAt);

        ExternalRpcAuthorizationStore.Revoke(storePath, clientId);
        Assert.IsTrue(ExternalRpcAuthorizationStore.Find(storePath, clientId)!.Revoked);

        Assert.ThrowsExactly<KeyNotFoundException>(() => ExternalRpcAuthorizationStore.MarkUsed(storePath, Guid.NewGuid()));
        Assert.ThrowsExactly<KeyNotFoundException>(() => ExternalRpcAuthorizationStore.Revoke(storePath, Guid.NewGuid()));
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "pjfc-rpcauth-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() { if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true); }
    }
}
