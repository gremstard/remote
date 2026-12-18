using System.Collections.Concurrent;
namespace CardputerRemote;

/// A single background thread that runs posted work in order (the engine's "DispatchQueue").
/// All Engine and ClaudeBridge state is only touched on this thread.
public sealed class SerialQueue : IDisposable
{
    private readonly BlockingCollection<Action> _work = new();
    private readonly Thread _thread;
    public SerialQueue(string name)
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = name, Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }
    public bool IsCurrent => Thread.CurrentThread == _thread;
    public void Post(Action a) { try { _work.Add(a); } catch (InvalidOperationException) { } }
    /// Runs `a` on the queue and waits (runs inline if already on the queue).
    public T Invoke<T>(Func<T> f)
    {
        if (IsCurrent) return f();
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Post(() => { try { tcs.SetResult(f()); } catch (Exception e) { tcs.SetException(e); } });
        return tcs.Task.GetAwaiter().GetResult();
    }
    public void Invoke(Action a) => Invoke(() => { a(); return 0; });
    /// Repeating timer that posts `a` to the queue every `period`.
    public IDisposable Every(TimeSpan first, TimeSpan period, Action a)
    {
        int busy = 0;
        return new Timer(_ => { if (Interlocked.Exchange(ref busy, 1) == 0) Post(() => { try { a(); } finally { busy = 0; } }); }, null, first, period);
    }
    private void Loop()
    {
        foreach (var a in _work.GetConsumingEnumerable())
        {
            try { a(); } catch (Exception e) { Console.Error.WriteLine("queue: " + e); }
        }
    }
    public void Dispose() => _work.CompleteAdding();
}
