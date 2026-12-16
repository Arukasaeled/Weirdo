using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Weirdo.BrokerHost;

internal static class SourceMapContext
{
    private const int Limit = 2 * 1024 * 1024;
    private const string Marker = "sourceMappingURL=";

    public static JsonObject? Read(JsonElement payload)
    {
        var target = payload.GetProperty("target");
        if (target.GetProperty("source").GetString() is not ("file" or "editor")) return null;
        var path = target.GetProperty("path").GetString();
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
            Path.GetExtension(path).ToLowerInvariant() is not (".js" or ".mjs" or ".cjs" or ".jsx" or ".css")) return null;

        var fullPath = Path.GetFullPath(path);
        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal) || !File.Exists(fullPath)) return null;
        using var generated = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        var reference = FindMapReference(generated);
        if (reference == null) return null;
        var mapPath = ResolveMapPath(fullPath, reference);
        if (mapPath == null || !File.Exists(mapPath)) return null;

        using var input = new FileStream(mapPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > Limit) throw new InvalidDataException("Source map exceeds 2 MiB.");
        var map = new byte[input.Length];
        input.ReadExactly(map);
        JsonObject parsed;
        try
        {
            parsed = JsonNode.Parse(map) as JsonObject ??
                throw new InvalidDataException("Source map must be a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("Source map is not valid JSON.", ex);
        }
        return new JsonObject
        {
            ["mapPath"] = mapPath,
            ["map"] = LocationFields(parsed)
        };
    }

    private static string? FindMapReference(FileStream generated)
    {
        var tailLength = (int)Math.Min(generated.Length, Limit);
        var tail = new byte[tailLength];
        generated.Position = generated.Length - tailLength;
        generated.ReadExactly(tail);

        // Only comments can declare a map. Skip quoted text, including escaped
        // quotes and multiline template literals, without executing the bundle.
        var text = Encoding.UTF8.GetString(tail).AsSpan();
        string? candidate = null;
        for (int i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch is '\'' or '"' or '`')
            {
                while (++i < text.Length && text[i] != ch)
                {
                    if (text[i] == '\\') i++;
                    else if (ch != '`' && text[i] is '\r' or '\n') break;
                }
                continue;
            }
            if (ch != '/' || i + 1 >= text.Length || text[i + 1] is not ('/' or '*')) continue;
            var block = text[i + 1] == '*';
            var body = text[(i + 2)..];
            var end = block ? body.IndexOf("*/") : body.IndexOfAny('\r', '\n');
            if (end < 0 && block) break;
            if (end < 0) end = body.Length;
            i += 1 + end + (block ? 2 : 0);
            var comment = body[..end];
            if (comment.IsEmpty || comment[0] != '#') continue;
            var directive = comment[1..].Trim();
            if (!directive.StartsWith(Marker, StringComparison.Ordinal)) continue;
            var reference = directive[Marker.Length..].Trim();
            if (!reference.IsEmpty && !reference.ContainsAny('\r', '\n'))
                candidate = reference.ToString();
        }
        return candidate;
    }

    private static string? ResolveMapPath(string generatedPath, string reference)
    {
        if (reference.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
            reference.StartsWith("//", StringComparison.Ordinal) ||
            reference.Contains('#') || reference.Contains('?')) return null;
        string local;
        if (Uri.TryCreate(reference, UriKind.Absolute, out var uri))
        {
            if (!uri.IsFile || uri.IsUnc || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
                return null;
            local = uri.LocalPath;
        }
        else
        {
            for (var i = reference.IndexOf('%'); i >= 0; i = reference.IndexOf('%', i + 3))
                if (!Uri.IsHexEncoding(reference, i)) return null;
            local = Uri.UnescapeDataString(reference);
            // A relative URL must stay relative after decoding, including encoded UNC paths.
            if (Path.IsPathRooted(local) || local.Contains(':')) return null;
        }
        if (local.Any(char.IsControl) || local.StartsWith(@"\\", StringComparison.Ordinal)) return null;
        try
        {
            return Path.GetFullPath(local, Path.GetDirectoryName(generatedPath)!);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static JsonObject LocationFields(JsonObject source)
    {
        var result = new JsonObject { ["version"] = 3 };
        if (source["version"] is not JsonNode version || version.GetValueKind() != JsonValueKind.Number ||
            !version.AsValue().TryGetValue<int>(out var number) || number != 3)
            throw new InvalidDataException("Source map must have version 3.");

        if (source["sections"] is JsonNode sections)
        {
            if (source["mappings"] is not null || source["sources"] is not null)
                throw new InvalidDataException("Indexed source map cannot also contain mappings or sources.");
            CopyString(source, result, "file");
            if (sections is not JsonArray items)
                throw new InvalidDataException("Source map sections must be an array.");
            var output = new JsonArray();
            foreach (var item in items)
            {
                if (item is not JsonObject section || section["offset"] is not JsonObject offset ||
                    offset["line"] is not JsonNode line || line.GetValueKind() != JsonValueKind.Number ||
                    !line.AsValue().TryGetValue<int>(out var row) || row < 0 ||
                    offset["column"] is not JsonNode column || column.GetValueKind() != JsonValueKind.Number ||
                    !column.AsValue().TryGetValue<int>(out var col) || col < 0 ||
                    section["map"] is not JsonObject nested)
                    throw new InvalidDataException("Invalid indexed source map section.");
                output.Add((JsonNode)new JsonObject
                {
                    ["offset"] = new JsonObject { ["line"] = row, ["column"] = col },
                    ["map"] = LocationFields(nested)
                });
            }
            result["sections"] = output;
        }
        else
        {
            CopyString(source, result, "file");
            CopyString(source, result, "sourceRoot");
            if (source["sources"] is not JsonArray sources)
                throw new InvalidDataException("Source map sources must be an array.");
            var sourceList = new JsonArray();
            foreach (var item in sources)
            {
                if (item is null) { sourceList.Add((JsonNode?)null); continue; }
                if (item.GetValueKind() != JsonValueKind.String)
                    throw new InvalidDataException("Source map sources must contain strings or null.");
                sourceList.Add((JsonNode)item.GetValue<string>());
            }
            result["sources"] = sourceList;
            if (source["names"] is not JsonArray names)
                throw new InvalidDataException("Source map names must be an array.");
            var nameList = new JsonArray();
            foreach (var item in names)
            {
                if (item is null) { nameList.Add((JsonNode?)null); continue; }
                if (item.GetValueKind() != JsonValueKind.String)
                    throw new InvalidDataException("Source map names must contain strings or null.");
                nameList.Add((JsonNode)item.GetValue<string>());
            }
            result["names"] = nameList;
            if (source["mappings"] is not JsonNode mappings || mappings.GetValueKind() != JsonValueKind.String)
                throw new InvalidDataException("Source map mappings must be a string.");
            result["mappings"] = mappings.GetValue<string>();
        }
        return result;
    }

    private static void CopyString(JsonObject source, JsonObject result, string name)
    {
        if (source[name] is not JsonNode value) return;
        if (value.GetValueKind() != JsonValueKind.String)
            throw new InvalidDataException($"Source map {name} must be a string.");
        result[name] = value.GetValue<string>();
    }
}
