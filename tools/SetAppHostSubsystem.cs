using System;
using System.ComponentModel;
using System.IO;
using Microsoft.Build.Framework;

public sealed class SetAppHostSubsystem : Microsoft.Build.Utilities.Task
{
    [Required]
    public string AppHostPath { get; set; }

    [Required]
    public string Subsystem { get; set; }

    public override bool Execute()
    {
        try
        {
            ushort value = Subsystem.Equals("Windows", StringComparison.OrdinalIgnoreCase) ? (ushort)2 : (ushort)3;
            using var stream = new FileStream(Path.GetFullPath(AppHostPath), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            using var reader = new BinaryReader(stream);
            if (reader.ReadUInt16() != 0x5A4D) throw new InvalidDataException("The apphost is not a PE file.");
            stream.Position = 0x3C;
            int peOffset = reader.ReadInt32();
            stream.Position = peOffset + 4 + 20 + 68;
            stream.Write(BitConverter.GetBytes(value), 0, 2);
            stream.Flush();
            return true;
        }
        catch (Exception ex)
        {
            Log.LogError("Unable to set the subsystem on '{0}': {1}", AppHostPath, ex.Message);
            return false;
        }
    }
}
