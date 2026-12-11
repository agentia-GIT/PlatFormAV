namespace PlatFormAV.Core.Perf;

/// <summary>Cache d'images d'aperçu en mémoire, borné en octets (éviction du moins récemment utilisé).</summary>
public sealed class FrameCache
{
    private readonly object _lock = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, byte[] Data)>> _map = new();
    private readonly LinkedList<(string Key, byte[] Data)> _lru = new();
    private long _bytes;

    public long BudgetBytes { get; set; } = 256L << 20;
    public long Bytes { get { lock (_lock) return _bytes; } }
    public int Count { get { lock (_lock) return _map.Count; } }
    public long Hits { get; private set; }
    public long Misses { get; private set; }

    public static string Key(string path, double time, int height, double fps)
    {
        // Les instants sont arrondis à l'image : deux positions de la tête de lecture dans la même image partagent l'entrée.
        var frame = fps > 0 ? Math.Round(time * fps) : Math.Round(time * 25);
        return $"{path}|{frame:0}|{height}";
    }

    public byte[]? TryGet(string key)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(key, out var n))
            {
                _lru.Remove(n); _lru.AddFirst(n); Hits++;
                return n.Value.Data;
            }
            Misses++;
            return null;
        }
    }

    public void Put(string key, byte[] data)
    {
        lock (_lock)
        {
            if (BudgetBytes <= 0 || data.Length > BudgetBytes) return;
            if (_map.TryGetValue(key, out var old)) { _bytes -= old.Value.Data.Length; _lru.Remove(old); _map.Remove(key); }
            var node = new LinkedListNode<(string, byte[])>((key, data));
            _lru.AddFirst(node); _map[key] = node; _bytes += data.Length;
            while (_bytes > BudgetBytes && _lru.Last != null)
            {
                var last = _lru.Last;
                _bytes -= last.Value.Data.Length;
                _map.Remove(last.Value.Key);
                _lru.RemoveLast();
            }
        }
    }

    public void Clear() { lock (_lock) { _map.Clear(); _lru.Clear(); _bytes = 0; Hits = Misses = 0; } }
}
