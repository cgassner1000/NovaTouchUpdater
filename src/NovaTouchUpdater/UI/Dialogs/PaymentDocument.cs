using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace NovaTouchUpdater;

internal sealed class PaymentDocument
{
    internal string Hash { get; }
    internal string? TerminalLabel => TerminalType == null ? null : editable["terminalType"]!.ToString();
    internal string? TerminalType => editable["terminalType"] is JsonValue type &&
        (type.TryGetValue<int>(out _) || type.TryGetValue<string>(out string? text) && !string.IsNullOrWhiteSpace(text))
        ? type.ToJsonString(Format) : null;
    internal sealed record Change(byte[] Content);
    private static readonly JsonSerializerOptions Format = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private const string Mask = "••••••";
    private readonly Dictionary<string, (string Key, JsonNode Value)> secrets = [];
    private static readonly Regex Secret = new("password|passwort|passphrase|secret|token|keyidentifier|apikey|privatekey|credential",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal const string ProviderFile = "Nt.Payment.Provider.config.json";
    internal const string ServiceFile = "Nt.Payment.Service.config.json";
    private readonly JsonObject editable;
    private readonly byte[] prefix;
    private readonly byte[] suffix;

    internal PaymentDocument(byte[] data, string file)
    {
        int start = data.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
        int end = data.Length;
        var root = JsonNode.Parse(data.AsSpan(start)) as JsonObject
            ?? throw new JsonException("JSON-Objekt erwartet.");
        Validate(root);
        if (file == ProviderFile)
        {
            if (root["pepper"] is not JsonObject pepper)
                throw new InvalidDataException("Der Abschnitt „pepper“ fehlt oder ist kein JSON-Objekt. Keine Bearbeitung möglich.");
            editable = pepper;
            // Replace only the top-level pepper value, preserving all other bytes.
            var reader = new Utf8JsonReader(data.AsSpan(start));
            while (reader.Read() && !(reader.CurrentDepth == 1 && reader.TokenType == JsonTokenType.PropertyName
                && reader.ValueTextEquals("pepper"u8))) { }
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new JsonException();
            int offset = start;
            start = offset + (int)reader.TokenStartIndex;
            reader.Skip();
            end = offset + (int)reader.BytesConsumed;
        }
        else if (file == ServiceFile) editable = root;
        else throw new ArgumentException("Unbekannte Payment-Datei.");
        prefix = data[..start];
        suffix = data[end..];
        Hash = Convert.ToHexString(SHA256.HashData(data));
    }

    private static void Validate(JsonNode? node)
    {
        // Force materialization so duplicate keys cannot silently disappear on save.
        if (node is JsonObject obj)
            foreach (var pair in obj) Validate(pair.Value);
        if (node is JsonArray list)
            foreach (var item in list) Validate(item);
    }


    internal static JsonObject Parse(string text)
    {
        var node = JsonNode.Parse(text) as JsonObject ?? throw new JsonException("JSON-Objekt erwartet.");
        Validate(node);
        return node;
    }

    internal static JsonObject ParseEditor(ref string text)
    {
        // Only repair a missing separator immediately before a quoted property name.
        // Parse the whole corrected object before offering it for confirmation.
        string candidate = text;
        for (int attempts = 0; ; attempts++)
        {
            try
            {
                var result = Parse(candidate);
                text = candidate;
                return result;
            }
            catch (JsonException ex) when (attempts < 20 && ex.LineNumber.HasValue && ex.BytePositionInLine.HasValue)
            {
                byte[] utf8 = Encoding.UTF8.GetBytes(candidate);
                int offset = 0;
                for (long i = 0; i < ex.LineNumber.Value; i++)
                {
                    offset = Array.IndexOf(utf8, (byte)'\n', offset) + 1;
                    if (offset == 0) throw;
                }
                offset += (int)ex.BytePositionInLine.Value;
                if (offset >= utf8.Length || utf8[offset] != '"') throw;
                int pos = Encoding.UTF8.GetCharCount(utf8, 0, offset);
                if (!Regex.IsMatch(candidate[pos..], "^\"(?:[^\"\\\\]|\\\\.)*\"\\s*:", RegexOptions.NonBacktracking)) throw;
                while (pos > 0 && char.IsWhiteSpace(candidate[pos - 1])) pos--;
                if (pos == 0 || candidate[pos - 1] is '{' or '[' or ':' or ',') throw;
                candidate = candidate.Insert(pos, ",");
            }
        }
    }

    private const string Different = "«unterschiedlich»";
    private const string Missing = "«teilweise fehlend»";
    private const string Hidden = "«maskiert»";

    private static bool ContainsSecret(JsonNode? value) => value switch
    {
        JsonArray array => array.Any(ContainsSecret),
        JsonObject obj => obj.Any(pair => Secret.IsMatch(pair.Key) || ContainsSecret(pair.Value)),
        _ => false
    };

    internal sealed record MissingValue(string[] Path, JsonNode? Value, int Sources, int MissingCount)
    {
        public override string ToString() =>
            $"{string.Join(".", Path)} = {Value?.ToJsonString() ?? "null"} · Wert bei {Sources} · Fehlt bei {MissingCount}";
    }

    internal Change? FillMissing(MissingValue choice)
    {
        var parent = editable;
        var result = new JsonObject();
        var patch = result;
        foreach (string key in choice.Path[..^1])
        {
            if (parent[key] is not JsonObject child) throw new InvalidDataException("Parametergruppe fehlt.");
            parent = child;
            patch[key] = new JsonObject();
            patch = patch[key]!.AsObject();
        }
        string name = choice.Path[^1];
        // An explicit null is also an existing setting and must be preserved.
        if (parent.ContainsKey(name)) return null;
        patch[name] = choice.Value?.DeepClone();
        return Prepare(result, true);
    }

    internal static string Compare(PaymentDocument[] documents, string[] labels, List<string> differences,
        List<MissingValue>? choices = null)
    {
        var merged = Combine(documents.Select(d => d.editable).ToArray(), []);
        return merged.ToJsonString(Format).ReplaceLineEndings();

        JsonObject Combine(JsonObject[] objects, string[] prefix)
        {
            var result = new JsonObject();
            foreach (string key in objects.SelectMany(o => o.Select(p => p.Key)).Distinct(StringComparer.Ordinal))
            {
                string[] path = [.. prefix, key];
                var values = objects.Select(o => o[key]).ToArray();
                bool missing = objects.Any(o => !o.ContainsKey(key));
                if (values.All(v => v is JsonObject) && !Secret.IsMatch(key))
                {
                    result[key] = Combine(values.Cast<JsonObject>().ToArray(), path);
                    continue;
                }
                bool hidden = Secret.IsMatch(key) || values.Any(ContainsSecret);
                if (!missing && values.All(v => JsonNode.DeepEquals(v, values[0])))
                {
                    result[key] = hidden ? JsonValue.Create(Hidden) : values[0]?.DeepClone();
                    continue;
                }
                result[key] = missing ? Missing : Different;
                if (missing && !hidden && choices != null)
                {
                    var existing = objects.Where(o => o.ContainsKey(key)).Select(o => o[key]).ToList();
                    int count = objects.Length - existing.Count;
                    while (existing.Count > 0)
                    {
                        var value = existing[0];
                        int sources = existing.RemoveAll(node => JsonNode.DeepEquals(node, value));
                        choices.Add(new(path, value, sources, count));
                    }
                }
                var lines = new List<string> { string.Join(".", path) };
                for (int i = 0; i < objects.Length; i++)
                {
                    string value = !objects[i].ContainsKey(key) ? "(fehlt)" :
                        hidden && values[i] != null ? $"{Hidden} · Variante {Array.FindIndex(values, v => JsonNode.DeepEquals(v, values[i])) + 1}" :
                        values[i]?.ToJsonString(Format) ?? "null";
                    lines.Add($"    {labels[i]} · {value}");
                }
                differences.Add(string.Join(Environment.NewLine, lines));
            }
            return result;
        }
    }

    internal static JsonObject ModifiedFields(JsonObject baseline, JsonObject input)
    {
        var patch = new JsonObject();
        foreach (var (key, value) in input)
        {
            if (baseline.TryGetPropertyValue(key, out var before) && JsonNode.DeepEquals(before, value)) continue;
            if (value is JsonValue str && str.TryGetValue<string>(out var text) && text is Missing or Different or Hidden)
                throw new InvalidDataException($"Platzhalter bei „{key}“ kann nicht übernommen werden.");
            if (value is JsonObject obj)
            {
                var child = ModifiedFields(before as JsonObject ?? new(), obj);
                if (child.Count > 0 || before is not JsonObject) patch[key] = child;
            }
            else patch[key] = value?.DeepClone();
        }
        return patch;
    }

    internal string EditorText()
    {
        secrets.Clear();
        var copy = editable.DeepClone();
        HideSecrets(copy);
        return copy.ToJsonString(Format).ReplaceLineEndings();
    }

    private void HideSecrets(JsonNode? node)
    {
        if (node is JsonArray items)
            foreach (var item in items) HideSecrets(item);
        if (node is not JsonObject obj) return;
        foreach (var (name, value) in obj.ToArray())
        {
            if (Secret.IsMatch(name) && value is JsonValue)
            {
                string placeholder = Mask + (secrets.Count + 1);
                secrets.Add(placeholder, (name, value));
                obj[name] = placeholder;
            }
            else HideSecrets(value);
        }
    }

    private void RestoreSecrets(JsonNode? node)
    {
        if (node is JsonArray items)
            foreach (var item in items) RestoreSecrets(item);
        if (node is not JsonObject obj) return;
        foreach (var (name, value) in obj.ToArray())
        {
            if (value is JsonValue str && str.TryGetValue<string>(out var text) && text.StartsWith(Mask, StringComparison.Ordinal))
            {
                if (!secrets.TryGetValue(text, out var saved) || saved.Key != name)
                    throw new InvalidDataException($"Platzhalter für „{name}“ hat keinen vorhandenen Wert.");
                obj[name] = saved.Value.DeepClone();
            }
            else RestoreSecrets(value);
        }
    }

    internal Change? Prepare(JsonObject input, bool multiple)
    {
        var update = (JsonObject)input.DeepClone();
        RestoreSecrets(update);
        var result = multiple ? (JsonObject)editable.DeepClone() : update;
        if (multiple) Apply(result, update, "");
        if (JsonNode.DeepEquals(editable, result)) return null;
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(result, Format);
        if (prefix.Length + bytes.Length + suffix.Length > 1024 * 1024)
            throw new InvalidDataException("Die geänderte Datei ist größer als 1 MB.");
        byte[] content = [.. prefix, .. bytes, .. suffix];
        int start = content.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0;
        Validate(JsonNode.Parse(content.AsSpan(start)));
        return new(content);
    }

    // A multi-target edit is a partial object. Omitted keys stay local, including nested keys.
    private static void Apply(JsonObject target, JsonObject input, string path)
    {
        foreach (var (name, value) in input)
        {
            bool exists = target.TryGetPropertyValue(name, out var current);
            if (exists && JsonNode.DeepEquals(current, value)) continue;
            if (current is JsonObject child && value is JsonObject patch)
            {
                Apply(child, patch, path + name + ".");
                continue;
            }
            if (exists && (current is JsonObject || value is JsonObject))
                throw new InvalidDataException($"Abweichende Objektstruktur bei „{path}{name}“.");
            target[name] = value?.DeepClone();
        }
    }
}
