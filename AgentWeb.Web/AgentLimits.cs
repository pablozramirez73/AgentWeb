using AgentWeb.Shared.Agents;

using static AgentWeb.Shared.Lang;

namespace AgentWeb.Web;

// Limiti di un lavoro di un agente: tempo massimo e token massimi (deleghe comprese). Dalla scheda dell'agente
// (TimeoutMinutes, TokenBudget); 0 = il default del server, Agents:TimeoutMinutes (30) e Agents:TokenBudget (0 = nessun limite).
// Gli agenti A2A non hanno scheda locale: valgono i default.
public sealed class AgentLimits(AgentSettingsStore settings, IConfiguration config)
{
    public TimeSpan TimeoutFor(string agent)
    {
        var minutes = settings.Get().FindLocal(agent)?.TimeoutMinutes is > 0 and var m ? m : config.GetValue("Agents:TimeoutMinutes", 30.0);
        return minutes > 0 ? TimeSpan.FromMinutes(minutes) : Timeout.InfiniteTimeSpan;
    }

    // Il lavoro di un agente entro il suo tempo massimo. Oltre: TimeoutException (non una cancellazione, che vorrebbe dire
    // "server che si spegne"), così il task diventa Fallito, la delega risponde con il motivo e nel canale lo si legge.
    public async Task<TResult> WithinTimeLimitAsync<TResult>(string agent, Func<CancellationToken, Task<TResult>> work, CancellationToken ct)
    {
        var timeout = TimeoutFor(agent);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        try { return await work(limit.Token); }
        catch (Exception) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException(T("agent.timeout", agent, Math.Round(timeout.TotalMinutes, 2)));
        }
    }

    public long TokenBudgetFor(string agent) =>
        settings.Get().FindLocal(agent)?.TokenBudget is > 0 and var b ? b : Math.Max(0, config.GetValue("Agents:TokenBudget", 0L));
}
