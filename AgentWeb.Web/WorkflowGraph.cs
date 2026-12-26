using AgentWeb.Shared.Workspace;
using Microsoft.Agents.AI.Workflows;

namespace AgentWeb.Web;

// Il grafo di un workflow MAF per la pagina Orchestrazioni, letto dal Workflow costruito con le API di riflessione di MAF
// (StartExecutorId, ReflectExecutors, ReflectPorts, ReflectEdges): se TaskWorkflow cambia, il disegno segue da solo.
// La disposizione è a strati: un nodo sta un passo dopo il più lontano dei suoi predecessori; gli archi che chiudono un
// ciclo (resume → approval) sono "Back" e non contano per gli strati.
public static class WorkflowGraph
{
    // Il workflow dei task senza flusso ha sempre la stessa forma: si costruisce una volta (i flussi: ForStages), con passi che non vengono mai eseguiti.
    static readonly TaskWorkflowSteps NeverRun = new(
        _ => throw new NotSupportedException(),
        (_, _) => throw new NotSupportedException(),
        (_, _) => throw new NotSupportedException());
    static readonly Lazy<WorkflowGraphDto> TaskGraph = new(() => From(TaskWorkflow.Build(NeverRun)));

    public static WorkflowGraphDto ForTasks => TaskGraph.Value;

    // Il workflow di un flusso: la forma dipende da quanti passi ha ogni fase.
    public static WorkflowGraphDto ForStages(IReadOnlyList<int> stages) => From(TaskWorkflow.Build(NeverRun with { Stages = stages }));

    public static WorkflowGraphDto From(Workflow workflow)
    {
        var ports = workflow.ReflectPorts().Keys.ToHashSet(StringComparer.Ordinal);
        List<WorkflowEdgeDto> edges = [];
        foreach (var info in workflow.ReflectEdges().Values.SelectMany(s => s))
        {
            var kind = info.Kind switch
            {
                EdgeKind.FanOut => WorkflowGraphKinds.FanOut,
                EdgeKind.FanIn => WorkflowGraphKinds.FanIn,
                _ => WorkflowGraphKinds.Direct,
            };
            foreach (var from in info.Connection.SourceIds)
                foreach (var to in info.Connection.SinkIds)
                    if (!edges.Any(e => e.From == from && e.To == to)) // un fan-in compare sotto ognuna delle sue sorgenti
                        edges.Add(new(from, to, kind));
        }

        // Ordine di visita dall'inizio (in ampiezza, archi nell'ordine in cui il workflow li dichiara) e archi all'indietro.
        var start = workflow.StartExecutorId;
        var ids = workflow.ReflectExecutors().Keys.ToList();
        var back = BackEdges(start, edges);
        edges = [.. edges.Select(e => back.Contains((e.From, e.To)) ? e with { Back = true } : e)];

        // Strati: cammino più lungo dall'inizio sul grafo senza ritorni (aciclico). I nodi irraggiungibili vanno in coda.
        Dictionary<string, int> layer = new(StringComparer.Ordinal) { [start] = 0 };
        foreach (var id in TopologicalOrder(start, edges.Where(x => !x.Back).ToList()))
            foreach (var e in edges.Where(x => !x.Back && x.From == id && layer.ContainsKey(id)))
                layer[e.To] = Math.Max(layer.GetValueOrDefault(e.To), layer[id] + 1);
        var last = layer.Values.Max();
        foreach (var id in ids.Where(k => !layer.ContainsKey(k))) layer[id] = ++last;

        List<WorkflowNodeDto> nodes = [];
        foreach (var group in layer.Keys.GroupBy(k => layer[k]).OrderBy(g => g.Key))
        {
            var row = 0;
            foreach (var id in group.OrderBy(k => ids.IndexOf(k)))
                nodes.Add(new(id, ports.Contains(id) ? WorkflowGraphKinds.Port : WorkflowGraphKinds.Executor, group.Key, row++));
        }
        return new(workflow.Name ?? "", start, nodes, edges);
    }

    // Archi che tornano su un nodo ancora aperto nella visita in profondità dall'inizio: chiudono un ciclo.
    static HashSet<(string, string)> BackEdges(string start, List<WorkflowEdgeDto> edges)
    {
        HashSet<(string, string)> back = [];
        HashSet<string> open = new(StringComparer.Ordinal), seen = new(StringComparer.Ordinal);
        void Visit(string id)
        {
            open.Add(id);
            seen.Add(id);
            foreach (var e in edges.Where(x => x.From == id))
            {
                if (open.Contains(e.To)) back.Add((e.From, e.To));
                else if (!seen.Contains(e.To)) Visit(e.To);
            }
            open.Remove(id);
        }
        Visit(start);
        return back;
    }

    static List<string> TopologicalOrder(string start, List<WorkflowEdgeDto> edges)
    {
        List<string> order = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        void Visit(string id)
        {
            if (!seen.Add(id)) return;
            foreach (var e in edges.Where(x => x.From == id)) Visit(e.To);
            order.Add(id);
        }
        Visit(start);
        order.Reverse();
        return order;
    }
}
