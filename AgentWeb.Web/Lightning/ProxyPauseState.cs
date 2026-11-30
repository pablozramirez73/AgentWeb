namespace AgentWeb.Web.Lightning;

// Pausa del proxy prima di un update dei pesi (come l'originale): POST /proxy/pause blocca subito i nuovi
// model_request (429 + Retry-After) e restituisce gli in-flight; il trainer interroga GET /proxy/state finché
// inflight arriva a 0, poi aggiorna i pesi e chiama /proxy/resume.
public sealed class ProxyPauseState
{
    readonly Lock _gate = new();
    bool _paused;
    int _retryAfterSeconds = 5;
    string? _reason;
    int _inflight;

    public sealed record Rejection(int RetryAfterSeconds, string? Reason);

    // null = slot preso (chiamare Exit alla fine); altrimenti il gateway è in pausa.
    public Rejection? TryEnter()
    {
        lock (_gate)
        {
            if (_paused) return new Rejection(_retryAfterSeconds, _reason);
            _inflight++;
            return null;
        }
    }

    public void Exit()
    {
        lock (_gate) _inflight = Math.Max(0, _inflight - 1);
    }

    public PauseStateResponse Pause(PauseRequest request)
    {
        lock (_gate)
        {
            _paused = true;
            _retryAfterSeconds = request.RetryAfterSeconds;
            _reason = request.Reason;
            return Snapshot();
        }
    }

    public PauseStateResponse Resume()
    {
        lock (_gate)
        {
            _paused = false;
            _reason = null;
            return Snapshot();
        }
    }

    public PauseStateResponse State
    {
        get { lock (_gate) return Snapshot(); }
    }

    PauseStateResponse Snapshot() => new(_paused, _retryAfterSeconds, _reason, _inflight);
}
