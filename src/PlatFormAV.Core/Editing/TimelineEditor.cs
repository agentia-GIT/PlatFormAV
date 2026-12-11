using PlatFormAV.Core.Models;

namespace PlatFormAV.Core.Editing;

public enum TrimEdge { Start, End }

/// <summary>Opérations d'édition sur la timeline (non destructives : on ne touche jamais aux sources).</summary>
public static class TimelineEditor
{
    public const double MinClipLength = 0.04;
    private const double Eps = 1e-6;

    public static string Prefix(TrackKind kind) => kind switch { TrackKind.Video => "V", TrackKind.Subtitle => "S", _ => "A" };

    public static Track AddTrack(Project p, TrackKind kind)
    {
        var n = p.Tracks.Count(t => t.Kind == kind) + 1;
        var track = new Track { Kind = kind, Name = Prefix(kind) + n };
        if (kind == TrackKind.Video)
        {
            var lastVideo = p.Tracks.FindLastIndex(t => t.Kind == TrackKind.Video);
            p.Tracks.Insert(lastVideo + 1, track);
        }
        else p.Tracks.Add(track);
        return track;
    }

    /// <summary>La première piste de chaque type (V1, A1) est protégée.</summary>
    public static bool CanRemoveTrack(Project p, Track t) =>
        p.Tracks.Contains(t) && (t.Kind == TrackKind.Subtitle || p.Tracks.First(x => x.Kind == t.Kind) != t);

    /// <summary>Supprime une piste et ses clips, puis renumérote les pistes du même type. Retourne le nombre de clips supprimés (-1 si refusé).</summary>
    public static int RemoveTrack(Project p, Track t)
    {
        if (!CanRemoveTrack(p, t)) return -1;
        var n = t.Clips.Count;
        p.Tracks.Remove(t);
        var i = 1;
        foreach (var x in p.Tracks.Where(x => x.Kind == t.Kind)) x.Name = Prefix(t.Kind) + i++;
        return n;
    }

    public static Track NthTrack(Project p, TrackKind kind, int n)
    {
        while (p.Tracks.Count(t => t.Kind == kind) <= n) AddTrack(p, kind);
        return p.Tracks.Where(t => t.Kind == kind).ElementAt(n);
    }

    /// <summary>
    /// Ajoute une source : 1 clip vidéo + 1 clip par piste audio, tous liés (même GroupId).
    /// Les flux sont posés en bout de timeline si l'emplacement demandé est occupé.
    /// </summary>
    public static List<Clip> AddSource(Project p, MediaSource src, double at = 0, ISet<int>? streams = null)
    {
        if (p.Source(src.Id) == null) p.Sources.Add(src);
        var group = MediaSource.NewId();
        var targets = new List<(StreamInfo s, Track t)>();

        bool Wanted(StreamInfo s) => streams == null || streams.Contains(s.Index);
        var v = src.Streams.FirstOrDefault(s => s.Kind == TrackKind.Video);
        if (v != null && Wanted(v)) targets.Add((v, NthTrack(p, TrackKind.Video, 0)));
        var ai = 0;
        foreach (var a in src.Streams.Where(s => s.Kind == TrackKind.Audio && Wanted(s)))
            targets.Add((a, NthTrack(p, TrackKind.Audio, ai++)));
        // Sous-titres : jamais ajoutés automatiquement (streams == null) ; seulement ceux que l'utilisateur a choisis.
        var si = 0;
        if (streams != null)
            foreach (var st in src.Streams.Where(s => s.Kind == TrackKind.Subtitle && s.Index >= 0 && streams.Contains(s.Index)))
                targets.Add((st, NthTrack(p, TrackKind.Subtitle, si++)));

        var length = src.Duration > 0 ? src.Duration : targets.Select(t => t.s.Duration).DefaultIfEmpty(0).Max();
        if (length <= 0 || targets.Count == 0) return new List<Clip>();

        var start = Math.Max(0, at);
        bool moved;
        do
        {
            moved = false;
            foreach (var (_, t) in targets)
                foreach (var c in t.Clips)
                    if (c.TimelineStart < start + length - Eps && c.End > start + Eps)
                    {
                        start = c.End;
                        moved = true;
                    }
        } while (moved);

        var created = new List<Clip>();
        foreach (var (s, t) in targets)
        {
            var clip = new Clip
            {
                GroupId = group,
                SourceId = src.Id,
                StreamIndex = s.Index,
                SourceIn = 0,
                TimelineStart = start,
                Length = length,
                Name = src.FileName,
            };
            t.Clips.Add(clip);
            t.Sort();
            if (t.Kind != TrackKind.Video && t.Language.Length == 0) t.Language = s.Language;
            created.Add(clip);
        }
        return created;
    }

    private static HashSet<string> ExpandGroups(Project p, IEnumerable<string> ids)
    {
        var set = new HashSet<string>(ids);
        var groups = p.AllClips.Where(c => set.Contains(c.Id)).Select(c => c.GroupId).ToHashSet();
        foreach (var c in p.AllClips.Where(c => groups.Contains(c.GroupId))) set.Add(c.Id);
        return set;
    }

    public static HashSet<string> WithLinked(Project p, IEnumerable<string> ids) => ExpandGroups(p, ids);

    /// <summary>
    /// Coupe à l'instant donné. Si des clips sont sélectionnés, seuls leurs groupes sont coupés ;
    /// sinon tous les clips traversant l'instant sont coupés. Retourne les ids des morceaux de droite.
    /// </summary>
    public static List<string> Split(Project p, double time, IEnumerable<string>? selected = null)
    {
        var sel = selected?.ToList() ?? new List<string>();
        var candidates = sel.Count > 0
            ? p.AllClips.Where(c => ExpandGroups(p, sel).Contains(c.Id))
            : p.AllClips;

        var toSplit = candidates
            .Where(c => time > c.TimelineStart + MinClipLength && time < c.End - MinClipLength)
            .ToList();

        var newGroups = new Dictionary<string, string>();
        var rights = new List<string>();
        foreach (var c in toSplit)
        {
            var track = p.TrackOf(c)!;
            if (!newGroups.TryGetValue(c.GroupId, out var ng)) newGroups[c.GroupId] = ng = MediaSource.NewId();
            var cut = time - c.TimelineStart;
            var right = c.Copy();
            right.Id = MediaSource.NewId();
            right.GroupId = ng;
            right.SourceIn = c.SourceIn + cut * c.Speed;
            right.TimelineStart = time;
            right.Length = c.Length - cut;
            c.Length = cut;
            track.Clips.Add(right);
            rights.Add(right.Id);
        }
        foreach (var t in p.Tracks) t.Sort();
        return rights;
    }

    public static int Delete(Project p, IEnumerable<string> ids, bool ripple)
    {
        var set = ExpandGroups(p, ids);
        var count = 0;
        foreach (var t in p.Tracks)
        {
            var removed = t.Clips.Where(c => set.Contains(c.Id)).OrderBy(c => c.TimelineStart).ToList();
            if (removed.Count == 0) continue;
            count += removed.Count;
            t.Clips.RemoveAll(c => set.Contains(c.Id));
            if (ripple)
            {
                foreach (var c in t.Clips)
                {
                    var shift = removed.Where(r => r.End <= c.TimelineStart + Eps).Sum(r => r.Length);
                    c.TimelineStart -= shift;
                }
            }
        }
        return count;
    }

    /// <summary>
    /// Déplace des clips (et leurs clips liés). Retourne false si le déplacement créerait un chevauchement.
    /// <paramref name="targetTrack"/> : piste d'arrivée du clip du même type que cette piste (un clip vidéo lié à
    /// son audio peut ainsi passer sur une autre piste vidéo, son audio restant en place). Ignoré s'il y a
    /// plusieurs clips de ce type dans le déplacement.
    /// </summary>
    public static bool Move(Project p, IEnumerable<string> ids, double delta, Track? targetTrack = null)
    {
        var set = ExpandGroups(p, ids);
        var moving = p.AllClips.Where(c => set.Contains(c.Id)).ToList();
        if (moving.Count == 0) return false;

        var minStart = moving.Min(c => c.TimelineStart);
        if (minStart + delta < 0) delta = -minStart;

        Clip? retarget = null;
        if (targetTrack != null)
        {
            var same = moving.Where(c => p.TrackOf(c)!.Kind == targetTrack.Kind).ToList();
            if (same.Count == 1 && p.TrackOf(same[0]) != targetTrack) retarget = same[0];
            else targetTrack = null;
        }

        foreach (var c in moving)
        {
            var dest = c == retarget ? targetTrack! : p.TrackOf(c)!;
            var ns = c.TimelineStart + delta;
            var ne = ns + c.Length;
            foreach (var o in dest.Clips)
            {
                if (set.Contains(o.Id)) continue;
                if (ns < o.End - Eps && ne > o.TimelineStart + Eps) return false;
            }
        }

        foreach (var c in moving)
        {
            var from = p.TrackOf(c)!;
            c.TimelineStart += delta;
            if (c == retarget)
            {
                from.Clips.Remove(c);
                targetTrack!.Clips.Add(c);
            }
        }
        foreach (var t in p.Tracks) t.Sort();
        return true;
    }

    public enum TimingResult { Changed, Unchanged, Refused }

    public const double MinSpeed = 0.1, MaxSpeed = 10;

    /// <summary>
    /// Fixe le début et/ou la durée d'un clip (et de ses clips liés). Changer la durée ne coupe rien : la partie de source utilisée
    /// reste entière et la vitesse s'ajuste (ralenti si plus long, accélération si plus court). Les clips suivants des pistes concernées
    /// sont décalés d'autant. Le déplacement est refusé s'il chevauche un autre clip.
    /// </summary>
    public static TimingResult SetClipTiming(Project p, Clip clip, double? start, double? length, out string message)
    {
        message = "";
        var changed = false;
        if (start.HasValue && Math.Abs(start.Value - clip.TimelineStart) > 1e-4)
        {
            if (!Move(p, new[] { clip.Id }, Math.Max(0, start.Value) - clip.TimelineStart))
            { message = "Déplacement impossible : il chevaucherait un autre clip."; return TimingResult.Refused; }
            changed = true;
        }
        if (length.HasValue && Math.Abs(length.Value - clip.Length) > 1e-4)
        {
            var members = p.AllClips.Where(c => ExpandGroups(p, new[] { clip.Id }).Contains(c.Id)).ToList();
            var want = Math.Max(MinClipLength, length.Value);
            // vitesse imposée par la durée voulue, bornée
            var speed = Math.Clamp(clip.SourceLength / want, MinSpeed, MaxSpeed);
            if (Math.Abs(speed - 1) < 0.0005) speed = 1;
            var newLen = clip.SourceLength / speed;
            var delta = newLen - clip.Length;
            if (Math.Abs(delta) > 1e-6)
            {
                // décale les clips suivants des pistes du groupe
                var oldEnds = members.ToDictionary(m => m.Id, m => m.End);
                foreach (var m in members)
                {
                    var track = p.TrackOf(m)!;
                    foreach (var o in track.Clips.Where(o => !members.Contains(o) && o.TimelineStart >= oldEnds[m.Id] - Eps)) o.TimelineStart += delta;
                }
                foreach (var m in members)
                {
                    var srcLen = m.SourceLength;
                    m.Speed = srcLen / newLen;
                    if (Math.Abs(m.Speed - 1) < 0.0005) m.Speed = 1;
                    m.Length = newLen;
                }
                foreach (var t in p.Tracks) t.Sort();
                changed = true;
            }
            if (Math.Abs(newLen - want) > 1e-3) message = $"Vitesse limitée à ×{speed:0.##} (de ×{MinSpeed} à ×{MaxSpeed}) : durée {newLen:0.###} s.";
        }
        return changed ? TimingResult.Changed : TimingResult.Unchanged;
    }

    /// <summary>Vitesse (multiplicateur) : ajuste la durée du clip et des clips liés, en gardant toute la partie de source.</summary>
    public static TimingResult SetClipSpeed(Project p, Clip clip, double speed, out string message) =>
        SetClipTiming(p, clip, null, clip.SourceLength / Math.Clamp(speed, MinSpeed, MaxSpeed), out message);

    /// <summary>Retire une source du projet et tous les clips qui en dépendent. Retourne le nombre de clips supprimés.</summary>
    public static int RemoveSource(Project p, string sourceId)
    {
        var n = 0;
        foreach (var t in p.Tracks) n += t.Clips.RemoveAll(c => c.SourceId == sourceId);
        p.Sources.RemoveAll(s => s.Id == sourceId);
        return n;
    }

    /// <summary>Rogne un bord du clip (et de ses clips liés) ; la valeur est ramenée dans les limites valides.</summary>
    public static bool Trim(Project p, string clipId, TrimEdge edge, double newTime)
    {
        var primary = p.FindClip(clipId);
        if (primary == null) return false;
        var set = ExpandGroups(p, new[] { clipId });
        var members = p.AllClips.Where(c => set.Contains(c.Id)).ToList();

        double delta = edge == TrimEdge.Start ? newTime - primary.TimelineStart : newTime - primary.End;
        double lo = double.NegativeInfinity, hi = double.PositiveInfinity;

        foreach (var c in members)
        {
            var track = p.TrackOf(c)!;
            var src = p.Source(c.SourceId);
            var maxSrc = src?.Duration ?? double.PositiveInfinity;
            if (edge == TrimEdge.Start)
            {
                var prevEnd = track.Clips.Where(o => !set.Contains(o.Id) && o.End <= c.TimelineStart + Eps)
                    .Select(o => o.End).DefaultIfEmpty(0).Max();
                lo = Math.Max(lo, Math.Max(-c.SourceIn / c.Speed, prevEnd - c.TimelineStart));
                hi = Math.Min(hi, c.Length - MinClipLength);
            }
            else
            {
                var nextStart = track.Clips.Where(o => !set.Contains(o.Id) && o.TimelineStart >= c.End - Eps)
                    .Select(o => o.TimelineStart).DefaultIfEmpty(double.PositiveInfinity).Min();
                lo = Math.Max(lo, MinClipLength - c.Length);
                hi = Math.Min(hi, Math.Min((maxSrc - c.SourceOut) / c.Speed, nextStart - c.End));
            }
        }
        if (lo > hi) return false;
        delta = Math.Clamp(delta, lo, hi);
        if (Math.Abs(delta) < Eps) return false;

        foreach (var c in members)
        {
            if (edge == TrimEdge.Start)
            {
                c.SourceIn += delta * c.Speed;
                c.TimelineStart += delta;
                c.Length -= delta;
            }
            else c.Length += delta;
        }
        return true;
    }

    public static void Unlink(Project p, IEnumerable<string> ids)
    {
        foreach (var c in p.AllClips.Where(c => ids.Contains(c.Id))) c.GroupId = MediaSource.NewId();
    }

    public static void Link(Project p, IEnumerable<string> ids)
    {
        var g = MediaSource.NewId();
        foreach (var c in p.AllClips.Where(c => ids.Contains(c.Id))) c.GroupId = g;
    }

    public static List<double> SnapPoints(Project p, IEnumerable<string>? exclude, double playhead)
    {
        var ex = exclude != null ? ExpandGroups(p, exclude) : new HashSet<string>();
        var pts = new List<double> { 0, playhead };
        foreach (var c in p.AllClips.Where(c => !ex.Contains(c.Id)))
        {
            pts.Add(c.TimelineStart);
            pts.Add(c.End);
        }
        return pts;
    }

    public static double Snap(double t, IReadOnlyCollection<double> points, double threshold)
    {
        var best = t;
        var bestD = threshold;
        foreach (var x in points)
        {
            var d = Math.Abs(x - t);
            if (d <= bestD) { bestD = d; best = x; }
        }
        return best;
    }
}

/// <summary>Annuler / rétablir par instantanés du projet (compressés en gzip, profondeur réglable).</summary>
public sealed class UndoStack
{
    private readonly LinkedList<byte[]> _undo = new();
    private readonly Stack<byte[]> _redo = new();

    /// <summary>Nombre maximal d'instantanés conservés (10 à 500).</summary>
    public int MaxDepth { get; set; } = 100;

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public int Count => _undo.Count;
    public long Bytes => _undo.Sum(b => (long)b.Length) + _redo.Sum(b => (long)b.Length);

    private static byte[] Pack(Project p)
    {
        using var ms = new MemoryStream();
        using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest, true))
        {
            var raw = System.Text.Encoding.UTF8.GetBytes(p.ToJson());
            gz.Write(raw, 0, raw.Length);
        }
        return ms.ToArray();
    }

    private static Project Unpack(byte[] data)
    {
        using var gz = new System.IO.Compression.GZipStream(new MemoryStream(data), System.IO.Compression.CompressionMode.Decompress);
        using var sr = new StreamReader(gz, System.Text.Encoding.UTF8);
        return Project.FromJson(sr.ReadToEnd());
    }

    /// <summary>À appeler AVANT chaque modification.</summary>
    public void Capture(Project p)
    {
        _undo.AddLast(Pack(p));
        _redo.Clear();
        var max = Math.Clamp(MaxDepth, 10, 500);
        while (_undo.Count > max) _undo.RemoveFirst();
    }

    public bool Undo(Project p)
    {
        if (_undo.Count == 0) return false;
        _redo.Push(Pack(p));
        var last = _undo.Last!.Value;
        _undo.RemoveLast();
        p.CopyFrom(Unpack(last));
        return true;
    }

    public bool Redo(Project p)
    {
        if (_redo.Count == 0) return false;
        _undo.AddLast(Pack(p));
        p.CopyFrom(Unpack(_redo.Pop()));
        return true;
    }

    /// <summary>Retire le dernier instantané (action annulée avant toute modification).</summary>
    public void DropLast() { if (_undo.Count > 0) _undo.RemoveLast(); }

    public void Clear() { _undo.Clear(); _redo.Clear(); }
}
