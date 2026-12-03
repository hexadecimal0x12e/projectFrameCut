using System.Security.Cryptography;
using System.Text;

namespace projectFrameCut.Editing;

public sealed class ProjectInUseException() : IOException("This project is already open.");

public sealed class ProjectOpenLock : IDisposable
{
    internal const string DirectoryName = ".projectFrameCut-locks";
    private FileStream? _stream;
    public string Root { get; }

    private ProjectOpenLock(string root, FileStream stream)
    {
        Root = root;
        _stream = stream;
    }

    public static ProjectOpenLock Acquire(string root)
    {
        root = Canonicalize(root);
        var parent = Path.GetDirectoryName(root) ?? throw new ArgumentException("A project must have a parent directory.");
        var directory = Path.Combine(parent, DirectoryName);
        Directory.CreateDirectory(directory);
        if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("The project lock directory is a link.");
        string key = Path.GetFileName(root);
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) key = key.ToUpperInvariant();
        var path = Path.Combine(directory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".lock");
        if (new FileInfo(path).LinkTarget is not null) throw new IOException("The project lock file is a link.");
        try { return new(root, new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)); }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 11 or 32 or 33 or 35) { throw new ProjectInUseException(); }
    }

    public bool Protects(string root) => _stream is not null && string.Equals(Root, Canonicalize(root), PathComparison);
    internal static StringComparison PathComparison => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static string Canonicalize(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var parent = Path.GetDirectoryName(full);
        if (parent is null) return full;
        var directory = new DirectoryInfo(full);
        if (directory.Exists && directory.LinkTarget is not null && directory.ResolveLinkTarget(true) is { } target)
            return Canonicalize(target.FullName);
        var resolvedParent = Canonicalize(parent);
        if (directory.Exists && OperatingSystem.IsWindows())
        {
            // Enumeration uses the directory's long name even when accessed through a DOS short name.
            var name = Path.GetFileName(full);
            if (name.Contains('~'))
                name = Directory.EnumerateDirectories(resolvedParent, name).Select(Path.GetFileName).FirstOrDefault() ?? name;
            return Path.Combine(resolvedParent, name);
        }
        return Path.Combine(resolvedParent, Path.GetFileName(full));
    }

    public void Dispose() => Interlocked.Exchange(ref _stream, null)?.Dispose();
}
