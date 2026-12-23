using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Soenneker.UsaSpending.Runners.OpenApiClient.Utils.OpenApi;

namespace Soenneker.UsaSpending.Runners.OpenApiClient.Utils;

internal sealed class BlueprintCatalog
{
    private readonly JsonObject _paths = new();
    private readonly JsonObject _schemas = new();
    private readonly Dictionary<string, (string Kind, string Body)> _types = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _references = new(StringComparer.OrdinalIgnoreCase);

    internal void AddReference(string file, string markdown)
    {
        foreach (Match section in Regex.Matches(markdown.ReplaceLineEndings("\n"), @"(?m)^## +([^\n]+)\n([\s\S]*?)(?=^## |\z)"))
            _references[file + "#" + Regex.Replace(section.Groups[1].Value.Trim(), @"\s+", "-")] = section.Groups[2].Value;
    }

    private readonly Dictionary<string, string> _aliases = new();
    private string _directory = "";
    private string _prefix = "";

    private static string Name(string input) => string.Concat(Regex.Matches(input, "[a-zA-Z0-9]+").Select(m => char.ToUpperInvariant(m.Value[0]) + m.Value[1..]));

    internal void Add(string file, string markdown)
    {
        string content = markdown.ReplaceLineEndings("\n").Replace("\t", "    ");
        _prefix = Name(file[..^3]);
        _directory = Name(Path.GetDirectoryName(file) ?? "");
        _types.Clear();
        content = Regex.Replace(content, @"(?im)^### +Sample *$", "");
        AddReference(Path.GetFileName(file), content);
        foreach (Match definition in Regex.Matches(content, @"(?im)^#{2,}\s+([\w.-]+) +\(([^)]+)\)[^\n]*\n([\s\S]*?)(?=^#|\z)"))
            _types[definition.Groups[1].Value] = (definition.Groups[2].Value, definition.Groups[3].Value);

        string operation = Regex.Split(content, @"(?im)^# +Data Structures")[0];
        var header = Regex.Match(operation, @"(?im)^#+[^\n]*\[(?:(?:GET|POST) +)?(/api/v2/[^\]\n]*)\]");
        string template = header.Success ? header.Groups[1].Value.Trim() : "/api/v2/" + file[..^3] + "/";
        int question = template.IndexOf('?');
        if (question > 0 && template[question - 1] != '{')
            template = template[..question] + "{" + template[question..] + "}";
        var method = Regex.Match(operation, @"(?im)^#{2,} +(?:[^\n]*\[)?(GET|POST)\b");
        if (!method.Success)
            throw new InvalidDataException($"Missing HTTP method in {file}.");
        string verb = method.Groups[1].Value.ToLowerInvariant();
        var query = Regex.Matches(template, @"\{\?([^}]+)\}").SelectMany(m => m.Groups[1].Value.Split(',')).Select(s => s.Trim());
        string path = Regex.Replace(template, @"\{\?[^}]+\}", "");
        path = Regex.Replace(path, "/{2,}", "/");
        if (!path.EndsWith('/'))
            path += "/";
        var route = Regex.Matches(path, @"\{(\w+)\}").Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        var parameters = new JsonArray();
        var declared = Fields(Part(operation, @"Parameters"), false);
        foreach (string key in route.Concat(query).Concat(declared.Select(p => p.Key)).Distinct(StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(key))
                continue;
            var type = declared[key]?.DeepClone().AsObject() ?? Type("string");
            if (type["type"]?.ToString() == "object" || type["$ref"] != null)
                type = Type("string");
            parameters.Add((JsonNode)Parameter(key, route.Contains(key) ? "path" : "query", type));
        }
        var methods = (_paths[path] ??= new JsonObject()).AsObject();
        if (methods[verb] is JsonObject existing)
        {
            // Some contracts describe an optional filter as a separate resource.
            if (verb != "get" || existing["parameters"] is not JsonArray prior)
                throw new InvalidDataException($"Duplicate operation {path} in {file}.");
            foreach (JsonNode? item in parameters)
                if (!prior.Any(p => p!["name"]!.ToString() == item!["name"]!.ToString()))
                    prior.Add(item!.DeepClone());
            return;
        }
        string response = Part(operation, @"Response +2\d\d");
        JsonObject? request = verb == "post" ? Body(Part(operation, "Request"), "Request") : null;
        var op = Operation(verb + _prefix, Body(response, "Response"), parameters, request);
        if (response.Contains("application/x-ndjson", StringComparison.OrdinalIgnoreCase))
            op["responses"]!["200"] = new JsonObject { ["description"] = "Newline-delimited JSON", ["content"] = new JsonObject { ["application/x-ndjson"] = new JsonObject { ["schema"] = new JsonObject { ["type"] = "string", ["format"] = "binary" } } } };
        if (response.StartsWith("+ Response 204", StringComparison.OrdinalIgnoreCase))
            op["responses"] = new JsonObject { ["204"] = new JsonObject { ["description"] = "No content" } };
        methods[verb] = op;
    }

    private static string Part(string text, string heading) =>
        Regex.Match(text, @"(?im)^\+ +" + heading + @"\b[\s\S]*?(?=^\+ +(?:Request|Response|Parameters)\b|^#|\z)").Value;

    private JsonObject Body(string section, string suffix)
    {
        var attributes = Regex.Match(section, @"(?im)^ *\+ +Attributes(?: +\(([^),]+)[^)]*\))? *\n([\s\S]*?)(?=^ *\+ +(?:Body|Schema)\b|\z)");
        string kind = attributes.Groups[1].Value.Trim();
        if (kind.Length > 0 && !kind.Equals("object", StringComparison.OrdinalIgnoreCase))
            return Schema(kind);
        var props = Fields(attributes.Groups[2].Value, true);
        string name = _prefix + suffix;
        _schemas[name] = Model(props);
        return Ref(name);
    }

    private JsonObject Fields(string body, bool nested)
    {
        var result = new JsonObject();
        var lines = Regex.Matches(body, @"(?m)^( *)\+ +(?:\x60([^\x60\n]+)\x60|([\w.-]+)) *(?::[^\n]*?)? *\(([^)\n]+)\)").ToArray();
        if (lines.Length == 0)
            return result;
        int indent = lines.Min(line => line.Groups[1].Length);
        foreach (Match line in lines.Where(m => m.Groups[1].Length == indent))
        {
            string key = line.Groups[2].Success ? line.Groups[2].Value : line.Groups[3].Value;
            string? kind = line.Groups[4].Value.Split(',').Select(s => s.Trim()).FirstOrDefault(s =>
                s.ToLowerInvariant() is not ("optional" or "required" or "fixed-type" or "nullable" or "fixed"));
            result[key] = Schema(kind ?? "string", nested);
        }
        return result;
    }

    private JsonObject Schema(string kind, bool nested = true)
    {
        string lower = kind.ToLowerInvariant();
        if (lower.StartsWith("array[", StringComparison.Ordinal) && kind.EndsWith(']'))
            return ArrayOf(Schema(kind[6..^1], nested));
        if (lower.StartsWith("enum", StringComparison.Ordinal))
            return Type(lower.Contains("number", StringComparison.Ordinal) ? "number" : "string");
        if (lower is "number" or "boolean" or "integer" or "string" or "object")
            return Type(lower);
        if (lower == "array")
            return ArrayOf(new JsonObject());
        if (!_types.TryGetValue(kind, out var definition))
            return nested ? new JsonObject() : Type("string");
        if (definition.Kind.StartsWith("array", StringComparison.OrdinalIgnoreCase))
            return ArrayOf(Type("string"));
        if (definition.Kind.StartsWith("enum", StringComparison.OrdinalIgnoreCase) || !nested)
            return Type("string");
        string name = _prefix + "Type" + Name(kind);
        if (!_schemas.ContainsKey(name))
        {
            _schemas[name] = Type("object");
            var fields = Fields(definition.Body, true);
            if (fields.Count == 0)
            {
                foreach (Match link in Regex.Matches(definition.Body, @"([\w-]+\.md)#([\w-]+)"))
                {
                    if (!_references.TryGetValue(link.Value, out string? section))
                    {
                        string anchor = link.Groups[2].Value.Replace("-", "");
                        if (anchor.Equals(kind, StringComparison.OrdinalIgnoreCase))
                            _aliases[name] = _directory + Name(Path.GetFileNameWithoutExtension(link.Groups[1].Value)) + "Type" + Name(kind);
                        continue;
                    }
                    foreach (var (key, value) in Fields(section, true))
                        fields[key] = value?.DeepClone();
                    foreach (Match bullet in Regex.Matches(section, @"(?m)^\* +\*\*(\w+)(?: +\(required\))?\*\*"))
                        fields[bullet.Groups[1].Value] = Type("string");
                }
            }
            _schemas[name] = Model(fields);
        }
        return Ref(name);
    }

    internal JsonObject Build()
    {
        // Resolve cross-file links after all sibling contracts have been parsed.
        foreach (var (key, target) in _aliases)
            if (_schemas[target]?["properties"] is JsonObject shared && _schemas[key]?["properties"] is JsonObject { Count: 0 })
                _schemas[key]!["properties"] = shared.DeepClone();
        return Document(_paths, _schemas);
    }
}




