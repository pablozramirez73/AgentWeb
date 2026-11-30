using System.Diagnostics;

namespace AgentWeb.Web.Lightning;

// Pausa del proxy prima di un update dei pesi: niente nuovi model_request, attesa che quelli in volo finiscano.
public sealed class ProxyPauseState
{
    readonly Lock _gate = new();
    bool _paused;
    int _inflight;
    TaskCompletionSource? _drained;

    // false = gateway in pausa: il chiamante risponde 503 ritentabile.
    public bool TryEnter()
    {
        lock (_gate)
        {
            if (_paused) return false;
            _inflight++;
            return true;
        }
    }

    public void Exit()
    {
        lock (_gate)
        {
            _inflight--;
            if (_inflight == 0) _drained?.TrySetResult();
        }
    }

    public async Task<PauseResult> PauseAsync(TimeSpan timeout, CancellationToken ct)
    {
        Task wait;
        int atPause;
        lock (_gate)
        {
            _paused = true;
            atPause = _inflight;
            if (_inflight == 0) return new PauseResult(true, 0, 0, true);
            _drained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            wait = _drained.Task;
        }
        var sw = Stopwatch.StartNew();
        try
        {
            await wait.WaitAsync(timeout, ct);
            return new PauseResult(true, atPause, sw.Elapsed.TotalSeconds, true);
        }
        catch (TimeoutException)
        {
            // Resta in pausa: il trainer decide se aspettare ancora (nuova /pause) o procedere.
            return new PauseResult(true, atPause, sw.Elapsed.TotalSeconds, false);
        }
    }

    public void Resume()
    {
        lock (_gate)
        {
            _paused = false;
            _drained = null;
        }
    }

    public ProxyState State
    {
        get { lock (_gate) return new ProxyState(_paused, _inflight); }
    }
}
