using System.Security.Cryptography;

namespace projectFrameCut.Render.Contracts;

internal static class LoopbackRpcAuthentication
{
    private const int KeySize = 32;

    internal static async Task AuthenticateAsync(Stream stream, byte[] key, bool initiator, CancellationToken cancellationToken)
    {
        // The two proofs cover both fresh nonces, with different labels for each endpoint.
        var transcript = new byte[1 + KeySize * 2];
        var initiatorNonce = transcript.AsMemory(1, KeySize);
        var responderNonce = transcript.AsMemory(1 + KeySize, KeySize);
        byte[] proof = new byte[KeySize];
        if (initiator)
        {
            RandomNumberGenerator.Fill(initiatorNonce.Span);
            await stream.WriteAsync(initiatorNonce, cancellationToken).ConfigureAwait(false);
            await stream.ReadExactlyAsync(responderNonce, cancellationToken).ConfigureAwait(false);
            await stream.ReadExactlyAsync(proof, cancellationToken).ConfigureAwait(false);
            Verify(2);
            await stream.WriteAsync(Sign(1), cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await stream.ReadExactlyAsync(initiatorNonce, cancellationToken).ConfigureAwait(false);
            RandomNumberGenerator.Fill(responderNonce.Span);
            await stream.WriteAsync(responderNonce, cancellationToken).ConfigureAwait(false);
            await stream.WriteAsync(Sign(2), cancellationToken).ConfigureAwait(false);
            await stream.ReadExactlyAsync(proof, cancellationToken).ConfigureAwait(false);
            Verify(1);
        }

        byte[] Sign(byte role)
        {
            transcript[0] = role;
            return HMACSHA256.HashData(key, transcript);
        }

        void Verify(byte role)
        {
            if (!CryptographicOperations.FixedTimeEquals(proof, Sign(role)))
                throw new UnauthorizedAccessException("Loopback RPC authentication failed.");
        }
    }
}
