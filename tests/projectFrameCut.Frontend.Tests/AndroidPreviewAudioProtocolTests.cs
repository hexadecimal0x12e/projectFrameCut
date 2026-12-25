using projectFrameCut.Services;

namespace projectFrameCut.Frontend.Tests;

[TestClass]
public sealed class AndroidPreviewAudioProtocolTests
{
    [TestMethod]
    public void GetKeyIsDeterministicDistinctAndRejectsInvalidHex()
    {
        var tokenA = "00112233445566778899AABBCCDDEEFF";
        var tokenB = "FFEEDDCCBBAA99887766554433221100";

        var keyA1 = AndroidPreviewAudioProtocol.GetKey(tokenA);
        var keyA2 = AndroidPreviewAudioProtocol.GetKey(tokenA);
        var keyB = AndroidPreviewAudioProtocol.GetKey(tokenB);

        Assert.HasCount(32, keyA1);
        CollectionAssert.AreEqual(keyA1, keyA2);
        Assert.IsFalse(keyA1.SequenceEqual(keyB));

        Assert.ThrowsExactly<FormatException>(() => AndroidPreviewAudioProtocol.GetKey("not-hex!"));
    }
}
