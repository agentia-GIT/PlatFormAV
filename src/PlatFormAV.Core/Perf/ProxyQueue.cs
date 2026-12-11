using PlatFormAV.Core.Hardware;
using PlatFormAV.Core.Media;
using PlatFormAV.Core.Models;

namespace PlatFormAV.Core.Perf;

public enum ProxyState { None, Queued, Building, Ready, Failed }

/// <summary>File d'attente de création des proxys : arrière-plan, priorité basse, en pause pendant un export.</summary>
public sealed class ProxyQueue
{
    private readonly Func<Project> _project;
    private readonly Func<FfTools?> _tools;
    private readonly Func<HardwareProfile?> _hw;
    private readonly object _lock = new();
    private readonly Dictionary<string, (ProxyState State, double Progress, string Error)> _status = new();
    private readonly Queue<string> _pending = new();
    private readonly Dictionary<string, CancellationTokenSource> _running = new();
    private bool _paused;
    private int _workers;

    /// <summary>Déclenché (sur un thread quelconque) à chaque changement d'état ou de progression d'un proxy.</summary>
    public event Action<string>? Changed;

    public ProxyQueue(Func<Project> project, Func<FfTools?> tools, Func<HardwareProfile?> hw)
    {
        _project = project; _tools = tools; _hw = hw;
    }

    public (ProxyState State, double Progress, string Error) StatusOf(MediaSource s)
    {
        lock (_lock) if (_status.TryGetValue(s.Id, out var st)) return st;
        var p = _project().Perf;
        return ProxyBuilder.IsValid(p, s, p[s.Id], out _) ? (ProxyState.Ready, 1, "") : (ProxyState.None, 0, "");
    }

    public int Active { get { lock (_lock) return _pending.Count + _running.Count; } }

    public bool Paused
    {
        get => _paused;
        set { _paused = value; if (!value) Pump(); }
    }

    public void Enqueue(MediaSource s)
    {
        lock (_lock)
        {
            if (_status.TryGetValue(s.Id, out var st) && st.State is ProxyState.Queued or ProxyState.Building) return;
            if (s.FirstVideo == null) return;
            _status[s.Id] = (ProxyState.Queued, 0, "");
            _pending.Enqueue(s.Id);
        }
        Changed?.Invoke(s.Id);
        Pump();
    }

    public void Cancel(string sourceId)
    {
        lock (_lock)
        {
            if (_running.TryGetValue(sourceId, out var cts)) cts.Cancel();
            _status.Remove(sourceId);
        }
        Changed?.Invoke(sourceId);
    }

    public void CancelAll()
    {
        List<string> ids;
        lock (_lock)
        {
            ids = _pending.ToList();
            _pending.Clear();
            foreach (var c in _running.Values) c.Cancel();
            ids.AddRange(_running.Keys);
            foreach (var id in ids) _status.Remove(id);
        }
        foreach (var id in ids) Changed?.Invoke(id);
    }

    private void Pump()
    {
        while (true)
        {
            string? id;
            lock (_lock)
            {
                if (_paused || _pending.Count == 0) return;
                var max = Math.Clamp(_project().Perf.ProxyJobs, 1, 3);
                if (_workers >= max) return;
                id = _pending.Dequeue();
                _workers++;
                _running[id] = new CancellationTokenSource();
            }
            _ = Task.Run(() => RunOne(id));
        }
    }

    private async Task RunOne(string id)
    {
        var project = _project();
        var src = project.Source(id);
        CancellationTokenSource cts;
        lock (_lock) cts = _running[id];
        try
        {
            var ff = _tools();
            if (src == null || ff == null) throw new InvalidOperationException("Source ou FFmpeg introuvable.");
            lock (_lock) _status[id] = (ProxyState.Building, 0, "");
            Changed?.Invoke(id);
            var entry = await ProxyBuilder.CreateAsync(ff, _hw(), project.Perf, src, p =>
            {
                lock (_lock) _status[id] = (ProxyState.Building, p, "");
                Changed?.Invoke(id);
            }, cts.Token).ConfigureAwait(false);
            lock (_lock)
            {
                project.Perf.Proxies.RemoveAll(e => e.SourceId == id);
                project.Perf.Proxies.Add(entry);
                _status[id] = (ProxyState.Ready, 1, "");
            }
        }
        catch (OperationCanceledException) { lock (_lock) _status.Remove(id); }
        catch (Exception e) { lock (_lock) _status[id] = (ProxyState.Failed, 0, e.Message); }
        finally
        {
            lock (_lock) { _running.Remove(id); _workers--; }
            cts.Dispose();
            Changed?.Invoke(id);
            Pump();
        }
    }
}
