using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentWeb.Shared.Debate;

// JSON Patch (RFC 6902) minimale per gli eventi AG-UI STATE_DELTA: add, remove, replace, move, copy, test.
// Lavora su una copia del documento: se un'operazione fallisce il chiamante tiene lo stato precedente.
public static class JsonPatch
{
    public static JsonNode? Apply(JsonNode? document, JsonElement patch)
    {
        if (patch.ValueKind != JsonValueKind.Array) throw new JsonPatchException("La patch deve essere un array di operazioni.");
        var root = document?.DeepClone();
        foreach (var op in patch.EnumerateArray())
        {
            if (op.ValueKind != JsonValueKind.Object) throw new JsonPatchException("Operazione non valida.");
            var kind = Str(op, "op");
            var path = Str(op, "path");
            switch (kind)
            {
                case "add": root = Add(root, path, Value(op)); break;
                case "remove": root = Remove(root, path, out _); break;
                case "replace": root = Add(Remove(root, path, out _), path, Value(op)); break;
                case "move":
                    var from = Str(op, "from");
                    if (path.StartsWith(from + "/", StringComparison.Ordinal)) throw new JsonPatchException($"move: {path} è dentro {from}.");
                    root = Remove(root, from, out var moved);
                    root = Add(root, path, moved);
                    break;
                case "copy": root = Add(root, path, Get(root, Str(op, "from"))?.DeepClone()); break;
                case "test":
                    if (!JsonNode.DeepEquals(Get(root, path), Value(op))) throw new JsonPatchException($"test fallito su {path}.");
                    break;
                default: throw new JsonPatchException($"Operazione sconosciuta: {kind}.");
            }
        }
        return root;
    }

    static string Str(JsonElement op, string name) =>
        op.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : throw new JsonPatchException($"Manca \"{name}\".");

    static JsonNode? Value(JsonElement op) =>
        op.TryGetProperty("value", out var v) ? JsonNode.Parse(v.GetRawText()) : throw new JsonPatchException("Manca \"value\".");

    static List<string> Tokens(string pointer)
    {
        if (pointer.Length == 0) return [];
        if (pointer[0] != '/') throw new JsonPatchException($"Puntatore non valido: {pointer}.");
        return [.. pointer[1..].Split('/').Select(t => t.Replace("~1", "/").Replace("~0", "~"))];
    }

    static int Index(string token, int count, bool allowEnd)
    {
        if (allowEnd && token == "-") return count;
        if (token.Length == 0 || (token.Length > 1 && token[0] == '0') || !token.All(char.IsAsciiDigit) || !int.TryParse(token, out var i))
            throw new JsonPatchException($"Indice non valido: {token}.");
        if (i > count || (!allowEnd && i == count)) throw new JsonPatchException($"Indice fuori intervallo: {token}.");
        return i;
    }

    static JsonNode? Get(JsonNode? root, string pointer)
    {
        var node = root;
        foreach (var t in Tokens(pointer))
        {
            node = node switch
            {
                JsonObject o when o.TryGetPropertyValue(t, out var child) => child,
                JsonArray a => a[Index(t, a.Count, allowEnd: false)],
                _ => throw new JsonPatchException($"Percorso inesistente: {pointer}."),
            };
        }
        return node;
    }

    static JsonNode? Add(JsonNode? root, string pointer, JsonNode? value)
    {
        var tokens = Tokens(pointer);
        if (tokens.Count == 0) return value;
        var parent = Get(root, pointer[..pointer.LastIndexOf('/')]);
        var last = tokens[^1];
        switch (parent)
        {
            case JsonObject o: o[last] = value; break;
            case JsonArray a: a.Insert(Index(last, a.Count, allowEnd: true), value); break;
            default: throw new JsonPatchException($"Percorso inesistente: {pointer}.");
        }
        return root;
    }

    static JsonNode? Remove(JsonNode? root, string pointer, out JsonNode? removed)
    {
        var tokens = Tokens(pointer);
        if (tokens.Count == 0) { removed = root; return null; }
        var parent = Get(root, pointer[..pointer.LastIndexOf('/')]);
        var last = tokens[^1];
        switch (parent)
        {
            case JsonObject o when o.TryGetPropertyValue(last, out removed):
                o.Remove(last);
                break;
            case JsonArray a:
                var i = Index(last, a.Count, allowEnd: false);
                removed = a[i];
                a.RemoveAt(i);
                break;
            default: throw new JsonPatchException($"Percorso inesistente: {pointer}.");
        }
        return root;
    }
}

public sealed class JsonPatchException(string message) : Exception(message);
