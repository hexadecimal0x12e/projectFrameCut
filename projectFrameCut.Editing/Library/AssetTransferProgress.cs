namespace projectFrameCut.Editing;

public readonly record struct AssetTransferProgress(long BytesTransferred, long? TotalBytes, bool IsFinalizing = false);
