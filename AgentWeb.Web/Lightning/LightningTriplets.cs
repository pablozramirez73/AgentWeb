using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentWeb.Web.Lightning;

// Trasformazioni degli eventi per il trainer (server/routes/events.py dell'originale):
// - format=triplet: model_request ridotto a token id di prompt/risposta + logprobs, reward ridotto allo scalare;
// - dedupe dei model_request con lo stesso prompt (vince l'ultimo);
// - routed_experts (MoE) tenuto solo sull'ultima richiesta di ogni traiettoria accorpabile.
// Funzioni pure su JSON: gli eventi salvati non vengono mai modificati in place.
public static class LightningTriplets
{
    public const string ModelRequest = "model_request";
    public const string Reward = "reward";
    const string RoutedExperts = "routed_experts";

    public static RolloutEvent ToTriplet(RolloutEvent e) => e.EventType switch
    {
        ModelRequest => e with { Data = Element(TrimModelRequest(e.Data)) },
        Reward => e with { Data = Element(TrimReward(e.Data)) },
        _ => e,
    };

    public static RolloutEvent WithoutRoutedExperts(RolloutEvent e)
    {
        if (e.EventType != ModelRequest || !e.Data.TryGetProperty(RoutedExperts, out _)) return e;
        var data = JsonNode.Parse(e.Data.GetRawText())!.AsObject();
        data.Remove(RoutedExperts);
        return e with { Data = Element(data) };
    }

    public static JsonObject TrimModelRequest(JsonElement data)
    {
        JsonNode? promptIds = new JsonArray();
        JsonNode? responseIds = new JsonArray();
        JsonNode? logProbs = null;
        var resp = Prop(data, "response");

        if (resp is { ValueKind: JsonValueKind.Object } r)
        {
            promptIds = Node(Prop(r, "prompt_token_ids")) ?? new JsonArray();
            if (Prop(r, "choices") is { ValueKind: JsonValueKind.Array } choices && choices.GetArrayLength() > 0)
            {
                var first = choices[0];
                if (!Truthy(promptIds)) promptIds = Node(Prop(first, "prompt_token_ids")) ?? new JsonArray();
                responseIds = first.ValueKind == JsonValueKind.Object && first.TryGetProperty("token_ids", out var t) ? Node(t) : new JsonArray();
                logProbs = ChoiceLogProbs(first) is { } lp ? new JsonArray(lp.Select(v => (JsonNode)JsonValue.Create(v)).ToArray()) : null;
            }
        }
        else if (resp is { ValueKind: JsonValueKind.Array } chunks)
        {
            // Formato legacy: chunk SSE grezzi.
            var acc = new JsonArray();
            foreach (var chunk in chunks.EnumerateArray())
            {
                if (!Truthy(promptIds) && Prop(chunk, "prompt_token_ids") is { } p && Truthy(Node(p))) promptIds = Node(p);
                if (Prop(chunk, "choices") is { ValueKind: JsonValueKind.Array } cs && cs.GetArrayLength() > 0
                    && Prop(cs[0], "token_ids") is { ValueKind: JsonValueKind.Array } tids)
                    foreach (var id in tids.EnumerateArray()) acc.Add(Node(id));
            }
            responseIds = acc;
        }

        var srv = Prop(data, "server");
        var trimmed = new JsonObject
        {
            ["prompt_token_ids"] = promptIds,
            ["response_token_ids"] = responseIds,
            ["response_log_probs"] = logProbs,
            ["server"] = new JsonObject
            {
                ["model"] = srv is { } s ? Node(Prop(s, "model")) : null,
                ["version"] = srv is { } s2 ? Node(Prop(s2, "version")) : null,
            },
        };
        if (Prop(data, RoutedExperts) is { ValueKind: not JsonValueKind.Null } re) trimmed[RoutedExperts] = Node(re);
        if (resp is { ValueKind: JsonValueKind.Object } r2 && Prop(r2, "choices") is { ValueKind: JsonValueKind.Array } cs2 && cs2.GetArrayLength() > 0)
            foreach (var key in (ReadOnlySpan<string>)["score_centering_token_ids", "score_centering_log_probs"])
                if (cs2[0].ValueKind == JsonValueKind.Object && cs2[0].TryGetProperty(key, out var v)) trimmed[key] = Node(v);
        foreach (var key in (ReadOnlySpan<string>)["http_status", "status"])
            if (data.TryGetProperty(key, out var v)) trimmed[key] = Node(v);
        if (resp is { ValueKind: JsonValueKind.Object } r3 && r3.TryGetProperty("error", out var err)) trimmed["error"] = Node(err);
        return trimmed;
    }

    public static JsonObject TrimReward(JsonElement data)
    {
        var trimmed = new JsonObject { ["value"] = Node(Prop(data, "value")) };
        foreach (var key in (ReadOnlySpan<string>)["source", "reason"])
            if (data.TryGetProperty(key, out var v)) trimmed[key] = Node(v);
        return trimmed;
    }

    // Logprobs dei token scelti; null se mancano o non sono usabili (il trainer scarta il campione, nessun errore HTTP).
    public static List<double>? ChoiceLogProbs(JsonElement choice)
    {
        if (choice.ValueKind != JsonValueKind.Object || Prop(choice, "logprobs") is not { ValueKind: JsonValueKind.Object } lp) return null;
        var raw = new List<JsonElement>();
        if (Prop(lp, "content") is { ValueKind: JsonValueKind.Array } content)
        {
            foreach (var item in content.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("logprob", out var v)) return null;
                raw.Add(v);
            }
        }
        else if (Prop(lp, "token_logprobs") is { ValueKind: JsonValueKind.Array } tl) raw.AddRange(tl.EnumerateArray());
        else return null;

        var output = new List<double>(raw.Count);
        foreach (var v in raw)
        {
            double f;
            if (v.ValueKind == JsonValueKind.Number) f = v.GetDouble();
            else if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) f = parsed;
            else return null;
            if (!double.IsFinite(f)) return null;
            output.Add(f);
        }
        return output;
    }

    // Su eventi già in formato triplet: per ogni prompt_token_ids valido (lista non vuota di interi) resta l'ultima richiesta.
    public static List<RolloutEvent> DedupeModelRequestsByPrompt(IReadOnlyList<RolloutEvent> events)
    {
        var lastByPrompt = new Dictionary<string, int>();
        var kept = new HashSet<int>();
        for (var i = 0; i < events.Count; i++)
        {
            if (events[i].EventType != ModelRequest) continue;
            if (PromptKey(Prop(events[i].Data, "prompt_token_ids")) is { } key) lastByPrompt[key] = i;
            else kept.Add(i); // senza chiave valida non si deduplica, ma la richiesta resta
        }
        kept.UnionWith(lastByPrompt.Values);
        return events.Where((e, i) => e.EventType != ModelRequest || kept.Contains(i)).ToList();
    }

    // Chiamata dallo store prima di accodare un model_request con routed_experts: lo toglie dall'ultima richiesta
    // precedente se la nuova ne ripete il prompt o ne estende il contesto (prompt + risposta).
    internal static void DropSupersededRoutedExperts(List<RolloutEvent> events, string eventType, JsonElement data)
    {
        if (eventType != ModelRequest || Prop(data, RoutedExperts) is null or { ValueKind: JsonValueKind.Null }) return;
        var prompt = Ints(TrimModelRequest(data)["prompt_token_ids"]);
        if (prompt.Count == 0) return; // prompt sconosciuto (upstream senza token id): nessun confronto possibile
        for (var i = events.Count - 1; i >= 0; i--)
        {
            if (events[i].EventType != ModelRequest) continue;
            var previous = TrimModelRequest(events[i].Data);
            var prevPrompt = Ints(previous["prompt_token_ids"]);
            if (prevPrompt.Count == 0) return;
            var context = prevPrompt.Concat(Ints(previous["response_token_ids"])).ToList();
            var samePrompt = prompt.SequenceEqual(prevPrompt);
            var extends = prompt.Take(context.Count).SequenceEqual(context);
            if ((samePrompt || extends) && events[i].Data.TryGetProperty(RoutedExperts, out _))
                events[i] = WithoutRoutedExperts(events[i]);
            return;
        }
    }

    static string? PromptKey(JsonElement? ids)
    {
        if (ids is not { ValueKind: JsonValueKind.Array } a || a.GetArrayLength() == 0) return null;
        var parts = new List<long>(a.GetArrayLength());
        foreach (var v in a.EnumerateArray())
        {
            if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt64(out var n)) return null; // 1.0 non è un int
            parts.Add(n);
        }
        return string.Join(',', parts);
    }

    static List<string> Ints(JsonNode? node) =>
        node is JsonArray a ? a.Select(n => n?.ToJsonString() ?? "null").ToList() : [];

    static JsonElement? Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : null;

    static JsonNode? Node(JsonElement? e) => e is { } v && v.ValueKind != JsonValueKind.Null ? JsonNode.Parse(v.GetRawText()) : null;

    // Verità "alla Python" per le liste: vuota o null = falso.
    static bool Truthy(JsonNode? n) => n is JsonArray a ? a.Count > 0 : n is not null;

    static JsonElement Element(JsonObject o) => JsonSerializer.SerializeToElement(o);
}
