using projectFrameCut.Drawing.Base.Picture;

namespace projectFrameCut.Render.HwAccelEngine.VectorRasterizer.Windows
{
    internal sealed class RasterizedPictureCache
    {
        private readonly record struct CacheKey(
            ulong UniqueId, int Width, int Height, bool TransparentBackground, bool Antialias, int ScaleFactor);

        private sealed record CacheEntry(CacheKey Key, PictureFP16 Picture, long Size);

        private const long MaxSize = 512L * 1024 * 1024;
        private readonly object _lock = new();
        private readonly Dictionary<CacheKey, LinkedListNode<CacheEntry>> _entries = new();
        private readonly LinkedList<CacheEntry> _lru = new();
        private long _size;

        public bool TryGet(ulong uniqueId, int width, int height, bool transparentBackground,
            bool antialias, int scaleFactor, out PictureFP16? picture)
        {
            var key = new CacheKey(uniqueId, width, height, transparentBackground, antialias, scaleFactor);
            CacheEntry entry;
            lock (_lock)
            {
                if (!_entries.TryGetValue(key, out var node))
                {
                    picture = null;
                    return false;
                }

                _lru.Remove(node);
                _lru.AddFirst(node);
                entry = node.Value;
            }

            picture = Copy(entry.Picture, width, height);
            return true;
        }

        public void Add(ulong uniqueId, int width, int height, bool transparentBackground,
            bool antialias, int scaleFactor, PictureFP16 picture)
        {
            long size = ((long)picture.r.Length + picture.g.Length + picture.b.Length + (picture.a?.Length ?? 0)) * sizeof(ushort);
            if (size > MaxSize) return;

            var key = new CacheKey(uniqueId, width, height, transparentBackground, antialias, scaleFactor);
            var entry = new CacheEntry(key, Copy(picture, width, height), size);
            lock (_lock)
            {
                if (_entries.Remove(key, out var existing))
                {
                    _lru.Remove(existing);
                    _size -= existing.Value.Size;
                }

                while (_size + size > MaxSize)
                {
                    var last = _lru.Last!;
                    _entries.Remove(last.Value.Key);
                    _size -= last.Value.Size;
                    _lru.RemoveLast();
                }

                _entries.Add(key, _lru.AddFirst(entry));
                _size += size;
            }
        }

        private static PictureFP16 Copy(PictureFP16 source, int width, int height)
            => new(width, height)
            {
                r = source.r.ToArray(),
                g = source.g.ToArray(),
                b = source.b.ToArray(),
                a = source.a?.ToArray(),
                HasAlphaChannel = source.HasAlphaChannel,
            };
    }
}
