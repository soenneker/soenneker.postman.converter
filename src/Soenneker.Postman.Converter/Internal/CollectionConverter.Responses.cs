using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Soenneker.Postman.Converter.Internal;

internal sealed partial class CollectionConverter
{
    private string ResolveResponseCode(JsonObject example, JsonObject operation, out string? inference)
    {
        inference = Text(example["x-postman-response-inference"]);
        if (Text(example["code"]) is { } explicitCode)
        {
            if (IsStatusCode(explicitCode) || explicitCode is "default" or "1XX" or "2XX" or "3XX" or "4XX" or "5XX")
                return explicitCode;
            Warn(operation, $"Saved response status '{explicitCode}' is not an HTTP status; preserved as a default response.");
            return "default";
        }

        string? status = StatusFromText(Text(example["status"]), allowReasonPhrase: true) ??
                         StatusFromText(Text(example["name"]), allowReasonPhrase: true);
        if (status != null)
        {
            inference = "response-status-or-name";
            Warn(operation, $"Response status {status} was inferred from the saved response status or name.");
            return status;
        }

        string? raw = Text(example["body"]);
        JsonNode? body;
        try { body = raw == null ? null : JsonNode.Parse(raw, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }); }
        catch (JsonException) { return "default"; }
        if (body is not (JsonObject or JsonArray))
            return "default";
        bool error = Regex.IsMatch((Text(example["name"]) ?? "") + " " + (Text(example["status"]) ?? ""),
            @"\b(error|fail(?:ed|ure)?|invalid|denied|unauthori[sz]ed|forbidden|not found)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (body is JsonObject obj)
        {
            error |= obj.Any(pair => pair.Key.Equals("error", StringComparison.OrdinalIgnoreCase) && pair.Value != null && pair.Value.ToJsonString() is not "false" and not "null" and not "\"\"");
            error |= obj["success"]?.ToJsonString() == "false";
            foreach (string field in new[] { "status", "statusCode" })
                if (int.TryParse(Text(obj[field]), out int code) && code >= 400 && code <= 599)
                    error = true;
            if (obj["errors"] is JsonArray errors && errors.Count > 0 || obj["errors"] is JsonObject errorsObject && errorsObject.Count > 0)
                error = true;
        }
        if (error)
            return "default";

        if (Text(example["x-postman-documented-success-status"]) is string documentedStatus)
        {
            inference = "description-status";
            Warn(operation, $"Response status {documentedStatus} was inferred from the documented success status.");
            return documentedStatus;
        }
        if (!options.InferSuccessResponsesFromBodies)
            return "default";

        inference = "unclassified-json-body";
        Warn(operation, "A saved JSON response has no HTTP status or error indicators. Its payload is exposed as an inferred 2XX response; the default response and original example are retained.");
        return "2XX";
    }

    private static bool IsStatusCode(string value) => value.Length == 3 && int.TryParse(value, out int status) && status >= 100 && status <= 599;

    private static string? StatusFromText(ReadOnlySpan<char> text, bool allowReasonPhrase)
    {
        text = text.Trim();
        if (text.IsEmpty)
            return null;

        ReadOnlySpan<char> code = default;
        for (int i = 0; i <= text.Length - 3; i++)
        {
            int next = text[i..^2].IndexOfAnyInRange('1', '5');
            if (next < 0)
                break;
            i += next;

            if ((i != 0 && char.IsAsciiLetterOrDigit(text[i - 1])) ||
                !char.IsAsciiDigit(text[i + 1]) || !char.IsAsciiDigit(text[i + 2]) ||
                (i + 3 < text.Length && char.IsAsciiLetterOrDigit(text[i + 3])))
                continue;

            ReadOnlySpan<char> candidate = text.Slice(i, 3);
            if (!code.IsEmpty && !code.SequenceEqual(candidate))
                return null;
            code = candidate;
            i += 2;
        }
        if (!code.IsEmpty)
            return code.ToString();
        if (!allowReasonPhrase)
            return null;

        char[]? rented = null;
        Span<char> buffer = text.Length <= 256 ? stackalloc char[text.Length] : (rented = ArrayPool<char>.Shared.Rent(text.Length));
        try
        {
            int count = 0;
            foreach (char c in text)
                if (c is not ('_' or '-') && !char.IsWhiteSpace(c))
                    buffer[count++] = c;

            return Enum.TryParse(buffer[..count], ignoreCase: true, out HttpStatusCode status) && Enum.IsDefined(status)
                ? ((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        }
        finally
        {
            if (rented != null)
                ArrayPool<char>.Shared.Return(rented, clearArray: true);
        }
    }

    private static List<string>? DocumentedSuccessCodes(string description)
    {
        List<string>? codes = null;
        Span<bool> seen = stackalloc bool[100];
        seen.Clear();
        foreach (var match in Regex.EnumerateMatches(description, @"(?i)\bsuccessful\s+response\s+returns?[^\r\n.]{0,70}?\b2[0-9]{2}\b"))
        {
            ReadOnlySpan<char> code = description.AsSpan(match.Index + match.Length - 3, 3);
            int index = (code[1] - '0') * 10 + code[2] - '0';
            if (seen[index])
                continue;
            seen[index] = true;
            (codes ??= []).Add(code.ToString());
        }
        return codes;
    }

    private JsonArray ReadResponseExamples(JsonObject item, JsonObject request, JsonObject operation)
    {
        var result = item["response"] is JsonArray saved ? (JsonArray)saved.DeepClone() : new JsonArray();
        string? description = Description(request["description"] ?? item["description"]);
        if (!string.IsNullOrWhiteSpace(description))
        {
            List<string>? documentedSuccessCodes = DocumentedSuccessCodes(description);
            string? success = documentedSuccessCodes is { Count: 1 } ? documentedSuccessCodes[0] : null;
            if (success != null)
                foreach (JsonNode? node in result)
                    if (node is JsonObject example)
                        example["x-postman-documented-success-status"] = success;

            if (!description.Contains('`'))
                return AddDocumentedResponses(result, documentedSuccessCodes);

            // Restrict JSON extraction to explicitly labelled response sections, never request examples.
            bool responseSection = false;
            string? sectionCode = null;
            ReadOnlySpan<char> content = description.Replace("\r", "", StringComparison.Ordinal);
            int bodyStart = -1;
            foreach (Range range in content.Split('\n'))
            {
                ReadOnlySpan<char> line = content[range].Trim();
                if (line.StartsWith("```", StringComparison.Ordinal))
                {
                    if (bodyStart < 0)
                        bodyStart = range.End.Value + 1;
                    else
                    {
                        if (responseSection)
                        {
                            int end = Math.Max(bodyStart, range.Start.Value - 1);
                            AddDocumentedExample(content[bodyStart..end].ToString(), sectionCode, success, result, operation);
                        }
                        bodyStart = -1;
                    }
                    continue;
                }
                if (bodyStart >= 0)
                    continue;

                // The shortest non-Markdown heading is "request".
                if ((!line.IsEmpty && line[0] == '#') || line.Length >= 7 && Regex.IsMatch(line, @"^(?:\*\*)?(?:sample\s+)?(?:success(?:ful)?\s+|error\s+)?(?:response|request)\b", RegexOptions.IgnoreCase))
                {
                    responseSection = Regex.IsMatch(line, @"\bresponse\b", RegexOptions.IgnoreCase) && !Regex.IsMatch(line, @"\brequest\b", RegexOptions.IgnoreCase);
                    sectionCode = responseSection ? StatusFromText(line, false) : null;
                    if (responseSection && Regex.IsMatch(line, @"\berror\b", RegexOptions.IgnoreCase) && sectionCode == null)
                        sectionCode = "default";
                }
            }
            return AddDocumentedResponses(result, documentedSuccessCodes);
        }
        return result;
    }

    private void AddDocumentedExample(string body, string? sectionCode, string? success, JsonArray result, JsonObject operation)
    {
        try { JsonNode.Parse(body, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }); }
        catch (JsonException) { return; }
        var example = new JsonObject { ["name"] = "Documented response", ["body"] = body, ["x-postman-response-inference"] = "description-response-example" };
        if (sectionCode != null) example["code"] = sectionCode;
        else if (success != null) example["x-postman-documented-success-status"] = success;
        result.Add((JsonNode?)example);
        Warn(operation, "A JSON example from a documented response section was included in the response contract.");
    }

    private static JsonArray AddDocumentedResponses(JsonArray result, List<string>? codes)
    {
        if (codes == null)
            return result;

        foreach (string code in codes)
        {
            bool found = false;
            foreach (JsonNode? node in result)
            {
                if (node is JsonObject example && Text(example["code"]) == code)
                {
                    found = true;
                    break;
                }
            }
            if (!found)
                result.Add((JsonNode?)new JsonObject { ["code"] = code, ["name"] = "Documented success response", ["x-postman-response-inference"] = "description-status" });
        }
        return result;
    }
}
