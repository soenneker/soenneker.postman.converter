using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Soenneker.Postman.Converter.Internal;

internal sealed partial class CollectionConverter
{
    private (string Path, JsonObject? Server)? ReadUrl(JsonNode? node, Dictionary<string, Variable> variables, JsonObject operation)
    {
        JsonObject? obj = node as JsonObject;
        string? raw = obj == null ? Text(node) : Text(obj["raw"]);
        string? host = obj == null ? null : JoinUrlPart(obj["host"], ".");
        string? protocol = obj == null ? null : Text(obj["protocol"]);
        string? structuredPath = obj == null ? null : JoinUrlPart(obj["path"], "/");
        if (string.IsNullOrWhiteSpace(raw) && string.IsNullOrWhiteSpace(host) && string.IsNullOrWhiteSpace(structuredPath))
        {
            Warn(operation, "Request is missing a URL. No endpoint was generated; the source item is preserved in x-postman-unmapped-requests.");
            return null;
        }

        string url = raw ?? "";
        if (!string.IsNullOrEmpty(host) && (structuredPath != null || string.IsNullOrWhiteSpace(raw)))
            url = (string.IsNullOrEmpty(protocol) ? "" : protocol + "://") + host +
                  (Text(obj!["port"]) is { Length: > 0 } port ? ":" + port : "") +
                  (structuredPath == null ? "" : "/" + structuredPath.TrimStart('/'));
        int suffix = url.IndexOfAny(['?', '#']);
        if (suffix >= 0)
            url = url[..suffix];

        string server = "";
        string path;
        Match prefixVariable = Regex.Match(url, @"^\{\{\s*([^{}]+?)\s*\}\}(?=/|$)");
        if (prefixVariable.Success)
        {
            server = ResolveVariables(prefixVariable.Value, variables);
            path = url[prefixVariable.Length..];
        }
        else
        {
            int scheme = url.IndexOf("://", StringComparison.Ordinal);
            if (scheme >= 0 || url.StartsWith("//", StringComparison.Ordinal))
            {
                int authorityStart = scheme >= 0 ? scheme + 3 : 2;
                int slash = url.IndexOf('/', authorityStart);
                server = slash < 0 ? url : url[..slash];
                path = slash < 0 ? "/" : url[slash..];
                server = ResolveVariables(server, variables);
            }
            else if (!string.IsNullOrEmpty(host))
            {
                server = ResolveVariables(host, variables);
                path = structuredPath ?? "/";
                Warn(operation, "The URL host has no protocol; supply a complete base URL to establish the server scheme.");
            }
            else
                path = url;
        }
        if (structuredPath != null)
            path = structuredPath;
        if (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal))
            path = "/" + path.TrimStart('/');
        if (path.Contains("{{", StringComparison.Ordinal))
            path = Variables.Replace(path, match => "{" + match.Groups[1].Value.Trim() + "}");
        if (path.Contains(':'))
            path = Regex.Replace(path, @"(^|/):([^/]+)", "$1{$2}");
        // Some collections use documentation-style placeholders instead of Postman variables.
        // Leave existing templates and percent-encoded literals intact.
        if (path.Contains('<'))
            path = Regex.Replace(path, @"\{[^{}]+\}|<([^<>/{}]+)>", match =>
            {
                if (!match.Groups[1].Success || string.IsNullOrWhiteSpace(match.Groups[1].Value))
                    return match.Value;
                Warn(operation, $"Angle-bracket placeholder '{match.Value}' was converted to a required path parameter; verify its meaning against the API documentation.");
                return "{" + match.Groups[1].Value.Trim() + "}";
            });
        JsonObject? serverObject = null;
        if (server.Length > 0)
        {
            if (Regex.IsMatch(server, @"^\{\{[^{}]+\}\}[^/:.{}]+"))
                Warn(operation, "A base URL variable is concatenated with literal text without a slash. The source URL is preserved; verify its environment value and separator.");
            // Keep unresolved origins as server variables instead of inventing a production host.
            server = Variables.Replace(server, match => "{" + match.Groups[1].Value.Trim() + "}");
            serverObject = new JsonObject { ["url"] = server.TrimEnd('/') };
            if (!server.Contains('{')) return (path, serverObject);
            var serverVariables = new JsonObject();
            foreach (Match match in Templates.Matches(server))
            {
                string key = match.Groups[1].Value;
                if (serverVariables.ContainsKey(key))
                    continue;
                serverVariables[key] = new JsonObject { ["default"] = "", ["description"] = $"Unresolved Postman variable '{key}'. Supply its environment value before calling this API." };
                Warn(operation, $"Server variable '{key}' is unresolved. Supply it through PostmanConversionOptions.Variables.");
            }
            if (serverVariables.Count > 0)
                serverObject["variables"] = serverVariables;
        }
        else
            Warn(operation, "The request has a relative URL; the collection does not establish a server origin.");
        return (path, serverObject);
    }

    private string ResolveVariables(string input, Dictionary<string, Variable> variables)
    {
        if (!input.Contains("{{", StringComparison.Ordinal))
            return input;
        return Resolve(input, new HashSet<string>(StringComparer.Ordinal));

        string Resolve(string value, HashSet<string> resolving) => Variables.Replace(value, match =>
        {
            string key = match.Groups[1].Value.Trim();
            string? replacement = _variableOverrides.TryGetValue(key, out string? supplied) ? supplied : variables.GetValueOrDefault(key)?.Value;
            if (string.IsNullOrEmpty(replacement) || !resolving.Add(key))
                return match.Value;
            string result = Resolve(replacement, resolving);
            resolving.Remove(key);
            return result;
        });
    }

    private static string? JoinUrlPart(JsonNode? node, string separator) => node is JsonArray array
        ? string.Join(separator, array.Select(value => value is JsonObject obj ? Text(obj["value"]) : Text(value))) : Text(node);

    private void AddParameters(JsonObject operation, JsonObject request, string path, Dictionary<string, Variable> variables,
        Dictionary<string, string>? parameterNames)
    {
        var parameters = (JsonArray)operation["parameters"]!;
        JsonObject? url = request["url"] as JsonObject;
        if (path.Contains('{'))
        {
            Dictionary<string, Variable>? pathVariables = url?["variable"] is JsonArray array ? ReadVariables(array) : null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (Match match = Templates.Match(path); match.Success; match = match.NextMatch())
            {
                string key = match.Groups[1].Value;
                if (!seen.Add(key)) continue;
                string original = parameterNames?.GetValueOrDefault(key) ?? key;
                Variable? variable = pathVariables?.GetValueOrDefault(original) ?? variables.GetValueOrDefault(original);
                var parameter = StringParameter(key, "path", variable?.Description);
                parameter["required"] = true;
                string? example = _variableOverrides.GetValueOrDefault(original) ?? variable?.Value;
                if (!string.IsNullOrEmpty(example))
                    AddExample(parameter, JsonValue.Create(example));
                parameters.Add((JsonNode?)parameter);
            }
        }

        if (url?["query"] is JsonArray queries)
        {
            foreach (JsonNode? node in queries)
                if (node is JsonObject query && !Disabled(query) && Text(query["key"]) is { Length: > 0 } key)
                    AddQuery(parameters, variables, key, Text(query["value"]), Description(query["description"]));
        }
        else
            AddRawQuery(parameters, variables, url == null ? Text(request["url"]) : Text(url["raw"]));

        foreach (JsonObject header in Headers(request["header"]))
        {
            string? key = Text(header["key"]);
            if (string.IsNullOrWhiteSpace(key) || key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("Accept", StringComparison.OrdinalIgnoreCase) || key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("Host", StringComparison.OrdinalIgnoreCase))
                continue;
            string value = Text(header["value"]) ?? "";
            if (key.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
            {
                foreach (Range range in value.AsSpan().Split(';'))
                {
                    ReadOnlySpan<char> cookie = value.AsSpan(range).Trim();
                    if (cookie.IsEmpty)
                        continue;

                    int separator = cookie.IndexOf('=');
                    string name = (separator < 0 ? cookie : cookie[..separator]).ToString();
                    var parameter = StringParameter(name, "cookie", Description(header["description"]));
                    AddExample(parameter, JsonValue.Create(separator < 0 ? "" : cookie[(separator + 1)..].ToString()));
                    AddWireParameter(parameters, parameter, repeated: false);
                }
                continue;
            }
            var headerParameter = StringParameter(key, "header", Description(header["description"]));
            AddExample(headerParameter, JsonValue.Create(value));
            AddWireParameter(parameters, headerParameter, repeated: true);
        }
    }

    private static JsonObject StringParameter(string name, string location, string? description)
    {
        var result = new JsonObject { ["name"] = name, ["in"] = location, ["required"] = false, ["schema"] = new JsonObject { ["type"] = "string" } };
        if (description != null)
            result["description"] = description;
        return result;
    }

    private static void AddWireParameter(JsonArray parameters, JsonObject parameter, bool repeated)
    {
        JsonObject? existing = FindParameter(parameters, parameter);
        if (existing == null)
        {
            parameters.Add((JsonNode?)parameter);
            return;
        }
        if (repeated)
        {
            if (Text(existing["schema"]?["type"]) != "array")
            {
                existing["schema"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } };
                existing["style"] = Text(existing["in"]) == "header" ? "simple" : "form";
                existing["explode"] = Text(existing["in"]) != "header";
                JsonNode? first = existing["examples"]?["example1"]?["value"]?.DeepClone();
                existing["examples"] = new JsonObject { ["example1"] = new JsonObject { ["value"] = new JsonArray(first) } };
            }
            ((JsonArray)existing["examples"]!["example1"]!["value"]!).Add(parameter["examples"]!["example1"]!["value"]?.DeepClone());
        }
        else
            MergeExamples(existing, parameter);
        MergeDescription(existing, parameter);
    }

    private static void AddQuery(JsonArray parameters, Dictionary<string, Variable> variables, string key, string? value, string? description)
    {
        var parameter = StringParameter(key, "query", description);
        if (Text(parameter["description"]) == null && value != null && value.Contains("{{", StringComparison.Ordinal))
        {
            Match match = Variables.Match(value);
            if (match.Success && variables.GetValueOrDefault(match.Groups[1].Value.Trim())?.Description is { } resolved)
                parameter["description"] = resolved;
        }
        AddExample(parameter, JsonValue.Create(value ?? ""));
        AddWireParameter(parameters, parameter, repeated: true);
    }

    private static void AddRawQuery(JsonArray parameters, Dictionary<string, Variable> variables, string? raw)
    {
        int start = raw?.IndexOf('?') ?? -1;
        if (start < 0)
            return;

        ReadOnlySpan<char> query = raw.AsSpan(start + 1);
        int fragment = query.IndexOf('#');
        if (fragment >= 0)
            query = query[..fragment];

        foreach (Range range in query.Split('&'))
        {
            ReadOnlySpan<char> part = query[range];
            if (part.IsEmpty)
                continue;

            int separator = part.IndexOf('=');
            string key = DecodeQuery(separator < 0 ? part : part[..separator]);
            string value = separator < 0 ? "" : DecodeQuery(part[(separator + 1)..]);
            if (key.Length != 0)
                AddQuery(parameters, variables, key, value, null);
        }
    }

    private static string DecodeQuery(ReadOnlySpan<char> value) =>
        value.Contains('+') ? Uri.UnescapeDataString(value.ToString().Replace('+', ' ')) : Uri.UnescapeDataString(value);

    private static IEnumerable<JsonObject> Headers(JsonNode? node)
    {
        if (node is JsonArray array)
            return array.OfType<JsonObject>().Where(value => !Disabled(value));
        if (Text(node) is not { } raw)
            return [];
        return raw.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split(':', 2)).Where(parts => parts.Length == 2)
            .Select(parts => new JsonObject { ["key"] = parts[0].Trim(), ["value"] = parts[1].Trim() });
    }
    private static string? HeaderValue(JsonNode? headers, string name)
    {
        if (headers is JsonArray array)
        {
            foreach (JsonNode? node in array)
                if (node is JsonObject header && !Disabled(header) && string.Equals(Text(header["key"]), name, StringComparison.OrdinalIgnoreCase))
                    return Text(header["value"]);
        }
        else if (Text(headers) is string raw)
        {
            foreach (Range range in raw.AsSpan().Split('\n'))
            {
                ReadOnlySpan<char> line = raw.AsSpan(range);
                int colon = line.IndexOf(':');
                if (colon >= 0 && line[..colon].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                    return line[(colon + 1)..].Trim().ToString();
            }
        }
        return null;
    }
}
