using System.Text.Json;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints.Spinwheel;

/// <summary>
/// Extracts a human-readable reason from Spinwheel's several error shapes:
/// the status envelope ({ status: { desc, messages:[{desc}] } }), the flat secure-host form
/// ({ status: 403, error: "..." }), and the error-code form ({ error: { code } }).
/// </summary>
internal static class ErrorReader
{
    internal static string ExtractReason(string? content, string? fallback)
    {
        var safeFallback = string.IsNullOrWhiteSpace(fallback)
            ? "Spinwheel rejected the request."
            : fallback!;

        if (string.IsNullOrWhiteSpace(content))
            return safeFallback;

        try
        {
            using var doc = JsonDocument.Parse(content);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return safeFallback;

            // Status envelope: { status: { desc, messages: [{ desc }] } }
            if (root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object)
            {
                if (status.TryGetProperty("messages", out var messages) &&
                    messages.ValueKind == JsonValueKind.Array)
                {
                    foreach (var msg in messages.EnumerateArray())
                    {
                        if (msg.TryGetProperty("desc", out var mdesc) &&
                            mdesc.ValueKind == JsonValueKind.String)
                        {
                            var text = mdesc.GetString();
                            if (!string.IsNullOrWhiteSpace(text))
                                return text!;
                        }
                    }
                }

                if (status.TryGetProperty("desc", out var sdesc) &&
                    sdesc.ValueKind == JsonValueKind.String)
                {
                    var text = sdesc.GetString();
                    if (!string.IsNullOrWhiteSpace(text))
                        return text!;
                }
            }

            // Flat form: { status: 403, error: "..." }
            if (root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String)
                {
                    var text = error.GetString();
                    if (!string.IsNullOrWhiteSpace(text))
                        return text!;
                }
                // Error-code form: { error: { code } }
                else if (error.ValueKind == JsonValueKind.Object &&
                         error.TryGetProperty("code", out var code) &&
                         code.ValueKind == JsonValueKind.String)
                {
                    var text = code.GetString();
                    if (!string.IsNullOrWhiteSpace(text))
                        return text!;
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON — fall through.
        }

        return safeFallback;
    }
}
