using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Build.Framework;

public sealed class SetAppHostDescription : Microsoft.Build.Utilities.Task
{
    private static readonly IntPtr VersionResource = new IntPtr(16);
    private static readonly IntPtr VersionId = new IntPtr(1);

    [Required]
    public string AppHostPath { get; set; }

    [Required]
    public string Description { get; set; }

    public override bool Execute()
    {
        try
        {
            var path = Path.GetFullPath(AppHostPath);
            var versions = ReadVersions(path);
            var description = Encoding.Unicode.GetBytes(Description + "\0");
            var update = LoadHandle(BeginUpdateResourceW(path, false));
            bool commit = false;
            try
            {
                foreach (var version in versions)
                {
                    bool foundDescription = false;
                    bool foundProductName = false;
                    var data = Rewrite(version.Value, 0, 0, description, ref foundDescription, ref foundProductName);
                    if (!foundDescription || !foundProductName)
                        throw new InvalidDataException("The apphost is missing a FileDescription or ProductName version string.");
                    Check(UpdateResourceW(update, VersionResource, VersionId, version.Key, data, data.Length));
                }
                commit = true;
            }
            finally { Check(EndUpdateResourceW(update, !commit)); }
            return true;
        }
        catch (Exception ex)
        {
            Log.LogError("Unable to set FileDescription and ProductName on '{0}': {1}", AppHostPath, ex.Message);
            return false;
        }
    }

    private static Dictionary<ushort, byte[]> ReadVersions(string path)
    {
        var module = LoadHandle(LoadLibraryExW(path, IntPtr.Zero, 0x02)); // LOAD_LIBRARY_AS_DATAFILE
        try
        {
            var languages = new List<ushort>();
            Check(EnumResourceLanguagesW(module, VersionResource, VersionId, (m, t, n, language, p) =>
            {
                languages.Add(language);
                return true;
            }, IntPtr.Zero));
            var versions = new Dictionary<ushort, byte[]>();
            foreach (var language in languages)
            {
                var resource = LoadHandle(FindResourceExW(module, VersionResource, VersionId, language));
                var bytes = new byte[SizeofResource(module, resource)];
                var address = LoadHandle(LockResource(LoadHandle(LoadResource(module, resource))));
                Marshal.Copy(address, bytes, 0, bytes.Length);
                versions.Add(language, bytes);
            }
            return versions;
        }
        finally { FreeLibrary(module); }
    }

    private static byte[] Rewrite(byte[] data, int start, int depth, byte[] description, ref bool foundDescription, ref bool foundProductName)
    {
        int end = start + BitConverter.ToUInt16(data, start);
        int keyEnd = start + 6;
        while (BitConverter.ToUInt16(data, keyEnd) != 0) keyEnd += 2;
        string key = Encoding.Unicode.GetString(data, start + 6, keyEnd - start - 6);
        bool isDescription = depth == 3 && key == "FileDescription";
        bool isProductName = depth == 3 && key == "ProductName";
        bool replace = isDescription || isProductName;
        bool visitChildren = depth == 0 || (depth == 1 && key == "StringFileInfo") || depth == 2;
        if (!replace && !visitChildren)
        {
            var original = new byte[end - start];
            Buffer.BlockCopy(data, start, original, 0, original.Length);
            return original;
        }

        int valueStart = Align(keyEnd + 2);
        int valueLength = BitConverter.ToUInt16(data, start + 2);
        int valueEnd = valueStart + (BitConverter.ToUInt16(data, start + 4) == 1 ? valueLength * 2 : valueLength);
        using (var output = new MemoryStream())
        {
            output.Write(data, start, (replace ? valueStart : Math.Min(valueEnd, end)) - start);
            if (replace)
            {
                output.Write(description, 0, description.Length);
                foundDescription |= isDescription;
                foundProductName |= isProductName;
            }
            else
            {
                for (int offset = Align(valueEnd); offset + 6 <= end;)
                {
                    int length = BitConverter.ToUInt16(data, offset);
                    if (length < 6 || offset + length > end) throw new InvalidDataException("Invalid VERSIONINFO block.");
                    while (output.Length % 4 != 0) output.WriteByte(0);
                    var child = Rewrite(data, offset, depth + 1, description, ref foundDescription, ref foundProductName);
                    output.Write(child, 0, child.Length);
                    offset = Align(offset + length);
                }
            }
            var result = output.ToArray();
            BitConverter.GetBytes(checked((ushort)result.Length)).CopyTo(result, 0);
            if (replace) BitConverter.GetBytes(checked((ushort)(description.Length / 2))).CopyTo(result, 2);
            return result;
        }
    }

    private static int Align(int offset) => (offset + 3) & ~3;
    private static void Check(bool result) { if (!result) throw new Win32Exception(Marshal.GetLastWin32Error()); }
    private static IntPtr LoadHandle(IntPtr handle) { Check(handle != IntPtr.Zero); return handle; }

    private delegate bool ResourceLanguageCallback(IntPtr module, IntPtr type, IntPtr name, ushort language, IntPtr parameter);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeLibrary(IntPtr module);
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool EnumResourceLanguagesW(IntPtr module, IntPtr type, IntPtr name, ResourceLanguageCallback callback, IntPtr parameter);
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr FindResourceExW(IntPtr module, IntPtr type, IntPtr name, ushort language);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int SizeofResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LoadResource(IntPtr module, IntPtr resource);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LockResource(IntPtr resource);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern IntPtr BeginUpdateResourceW(string path, bool deleteExistingResources);
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool UpdateResourceW(IntPtr update, IntPtr type, IntPtr name, ushort language, byte[] data, int size);
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool EndUpdateResourceW(IntPtr update, bool discard);
}
