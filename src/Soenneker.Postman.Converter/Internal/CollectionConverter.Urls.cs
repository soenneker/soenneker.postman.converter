using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Soenneker.Utils.PooledStringBuilders;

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
        int prefixLength = GetVariablePrefixLength(url);
        if (prefixLength > 0)
        {
            server = ResolveVariables(url[..prefixLength], variables);
            path = url[prefixLength..];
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
        path = NormalizeTemplates(path);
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
            if (server.StartsWith("{{", StringComparison.Ordinal) && Regex.IsMatch(server, @"^\{\{[^{}]+\}\}[^/:.{}]+"))
                Warn(operation, "A base URL variable is concatenated with literal text without a slash. The source URL is preserved; verify its environment value and separator.");
            // Keep unresolved origins as server variables instead of inventing a production host.
            server = NormalizeTemplates(server);
            serverObject = new JsonObject { ["url"] = server.TrimEnd('/') };
            if (!server.Contains('{')) return (path, serverObject);
            var serverVariables = new JsonObject();
            foreach (ValueMatch match in Templates.EnumerateMatches(server))
            {
                string key = server.Substring(match.Index + 1, match.Length - 2);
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

    private static int GetVariablePrefixLength(string url)
    {
        if (!url.StartsWith("{{", StringComparison.Ordinal))
            return 0;

        var matches = Variables.EnumerateMatches(url);
        if (!matches.MoveNext() || matches.Current.Index != 0)
            return 0;

        int end = matches.Current.Length;
        return end == url.Length || url[end] == '/' || (end == url.Length - 1 && url[end] == '\n') ? end : 0;
    }

    private static ReadOnlySpan<char> VariableName(string input, ValueMatch match) =>
        input.AsSpan(match.Index + 2, match.Length - 4).Trim();

    private static string NormalizeTemplates(string input)
    {
        if (!input.Contains("{{", StringComparison.Ordinal))
            return input;

        using var output = new PooledStringBuilder(stackalloc char[256]);
        int copied = 0;
        foreach (ValueMatch match in Variables.EnumerateMatches(input))
        {
            output.Append(input.AsSpan(copied, match.Index - copied));
            output.Append('{');
            output.Append(VariableName(input, match));
            output.Append('}');
            copied = match.Index + match.Length;
        }

        if (copied == 0)
            return input;

        output.Append(input.AsSpan(copied));
        return output.ToString();
    }

    private string ResolveVariables(string input, Dictionary<string, Variable> variables, HashSet<string>? resolving = null)
    {
        if (!input.Contains("{{", StringComparison.Ordinal))
            return input;

        var output = new PooledStringBuilder(Span<char>.Empty);
        try
        {
            int copied = 0;
            foreach (ValueMatch match in Variables.EnumerateMatches(input))
            {
                string key = VariableName(input, match).ToString();
                string? replacement = _variableOverrides.TryGetValue(key, out string? supplied) ? supplied : variables.GetValueOrDefault(key)?.Value;
                if (string.IsNullOrEmpty(replacement))
                    continue;

                if (replacement.Contains("{{", StringComparison.Ordinal))
                {
                    resolving ??= new HashSet<string>(StringComparer.Ordinal);
                    if (!resolving.Add(key))
                        continue;
                    replacement = ResolveVariables(replacement, variables, resolving);
                    resolving.Remove(key);
                }

                if (match.Length == input.Length)
                    return replacement;

                output.Append(input.AsSpan(copied, match.Index - copied));
                output.Append(replacement);
                copied = match.Index + match.Length;
            }

            if (copied == 0)
                return input;

            output.Append(input.AsSpan(copied));
            return output.ToString();
        }
        finally
        {
            output.Dispose(clear: true);
        }
    }

    private static string? JoinUrlPart(JsonNode? node, string separator)
    {
        if (node is not JsonArray array)
            return Text(node);
        if (array.Count == 0)
            return string.Empty;
        if (array.Count == 1)
            return Part(array[0]) ?? string.Empty;

        using var output = new PooledStringBuilder(stackalloc char[128]);
        output.Append(Part(array[0]));
        for (int i = 1; i < array.Count; i++)
        {
            output.Append(separator);
            output.Append(Part(array[i]));
        }
        return output.ToString();

        static string? Part(JsonNode? value) => value is JsonObject obj ? Text(obj["value"]) : Text(value);
    }

    private void AddParameters(JsonObject operation, JsonObject request, string path, Dictionary<string, Variable> variables,
        Dictionary<string, string>? parameterNames)
    {
        var parameters = (JsonArray)operation["parameters"]!;
        JsonObject? url = request["url"] as JsonObject;
        if (path.Contains('{'))
        {
            Dictionary<string, Variable>? pathVariables = url?["variable"] is JsonArray array ? ReadVariables(array) : null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (ValueMatch match in Templates.EnumerateMatches(path))
            {
                string key = path.Substring(match.Index + 1, match.Length - 2);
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

        foreach ((string? key, string? rawValue, JsonObject? header) in Headers(request["header"]))
        {
            if (string.IsNullOrWhiteSpace(key) || key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("Accept", StringComparison.OrdinalIgnoreCase) || key.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("Host", StringComparison.OrdinalIgnoreCase))
                continue;
            string value = rawValue ?? Text(header?["value"]) ?? "";
            if (key.Equals("Cookie", StringComparison.OrdinalIgnoreCase))
            {
                foreach (Range range in value.AsSpan().Split(';'))
                {
                    ReadOnlySpan<char> cookie = value.AsSpan(range).Trim();
                    if (cookie.IsEmpty)
                        continue;

                    int separator = cookie.IndexOf('=');
                    string name = (separator < 0 ? cookie : cookie[..separator]).ToString();
                    var parameter = StringParameter(name, "cookie", Description(header?["description"]));
                    AddExample(parameter, JsonValue.Create(separator < 0 ? "" : cookie[(separator + 1)..].ToString()));
                    AddWireParameter(parameters, parameter, repeated: false);
                }
                continue;
            }
            var headerParameter = StringParameter(key, "header", Description(header?["description"]));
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
            var matches = Variables.EnumerateMatches(value);
            if (matches.MoveNext() && variables.GetValueOrDefault(VariableName(value, matches.Current).ToString())?.Description is { } resolved)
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
        value.Contains('+') ? DecodeQueryWithSpaces(value) : Uri.UnescapeDataString(value);

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
    private static string DecodeQueryWithSpaces(ReadOnlySpan<char> value)
    {
        // Replace only literal plus signs before decoding percent escapes such as %2B.
        if (!value.Contains('%'))
            return ReplacePlus(value);

        if (value.Length <= 256)
        {
            Span<char> normalized = stackalloc char[value.Length];
            value.Replace(normalized, '+', ' ');
            return Uri.UnescapeDataString(normalized);
        }

        return Uri.UnescapeDataString(ReplacePlus(value));
    }

    private static string ReplacePlus(ReadOnlySpan<char> value) =>
        string.Create(value.Length, value, static (destination, source) => source.Replace(destination, '+', ' '));

    private static HeaderEnumerator Headers(JsonNode? node) => new(node);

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
