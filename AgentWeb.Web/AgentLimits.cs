using AgentWeb.Shared.Agents;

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

    public long TokenBudgetFor(string agent) =>
        settings.Get().FindLocal(agent)?.TokenBudget is > 0 and var b ? b : Math.Max(0, config.GetValue("Agents:TokenBudget", 0L));
}
