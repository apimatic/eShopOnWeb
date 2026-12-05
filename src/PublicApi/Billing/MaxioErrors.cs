using System;
using System.Collections.Generic;
using System.Net;
using System.Text.Json;
using System.Threading;
using MaxioAdvancedBilling.Core.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Holds the body of the last non-success Maxio response of the current call (filled by an SDK response hook)
/// so Maxio's own reason can be handed back whichever typed error the operation declares.
/// </summary>
public class ErrorCapture
{
    public static readonly AsyncLocal<ErrorCapture?> Current = new();
    public string? Body { get; set; }
}

public static class MaxioErrors
{
    public static BillingException Map(ApiException ex, ErrorCapture capture)
    {
        var status = (int)ex.StatusCode;
        var reason = Reason(capture.Body) ?? $"Maxio answered HTTP {status}.";

        if (ex is ResponseDeserializationException || status is >= 200 and < 300)
            return new BillingException(502, "The billing provider returned a response that could not be processed.", ex);
        return status switch
        {
            404 => new BillingException(404, reason, ex),
            401 or 403 => new BillingException(502, "The billing provider is not available to the shop right now.", ex),
            429 => new BillingException(503, "The billing provider is busy, try again shortly.", ex),
            >= 500 => new BillingException(502, "The billing provider failed to answer the request.", ex),
            _ => new BillingException(422, reason, ex),
        };
    }

    /// <summary>First readable message out of a Maxio error body ({"errors":[...]} or {"errors":{"field":[...]}}).</summary>
    public static string? Reason(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            var messages = new List<string>();
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("errors", out var errors))
                Collect(errors, messages);
            else
                Collect(root, messages);
            if (messages.Count > 0) return string.Join("; ", messages);
        }
        catch (JsonException)
        {
        }
        var text = body.Trim();
        return text.Length > 300 ? text[..300] : text;
    }

    private static void Collect(JsonElement e, List<string> into)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.String:
                into.Add(e.GetString()!);
                break;
            case JsonValueKind.Array:
                foreach (var item in e.EnumerateArray()) Collect(item, into);
                break;
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject())
                {
                    var before = into.Count;
                    Collect(p.Value, into);
                    for (var i = before; i < into.Count; i++) into[i] = $"{p.Name}: {into[i]}";
                }
                break;
        }
    }
}
