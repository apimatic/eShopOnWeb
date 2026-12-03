using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using MaxioAdvancedBilling.Core.Hooks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Captures the body of a non-success Maxio response so the endpoint can give the caller Maxio's reason,
/// whichever typed error the SDK produced.
/// </summary>
public static class BillingErrorCapture
{
    private static readonly AsyncLocal<Holder?> Current = new();

    public sealed class Holder
    {
        public string? Body { get; set; }
    }

    public static Holder Begin()
    {
        var h = new Holder();
        Current.Value = h;
        return h;
    }

    public static SdkHook Hook { get; } = SdkHook.OnResponse((response, _) =>
    {
        var holder = Current.Value;
        if (holder == null || response.IsSuccessStatusCode) return;
        try
        {
            holder.Body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
        }
        catch
        {
            // the reason is best effort
        }
    });

    public static string Describe(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "no detail given";
        try
        {
            using var doc = JsonDocument.Parse(body);
            var messages = new List<string>();
            Collect(doc.RootElement, messages);
            if (messages.Count > 0) return string.Join("; ", messages.Take(5));
        }
        catch (JsonException)
        {
        }
        return body.Length > 300 ? body[..300] : body;
    }

    private static void Collect(JsonElement e, List<string> messages)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.String:
                messages.Add(e.GetString()!);
                break;
            case JsonValueKind.Array:
                foreach (var i in e.EnumerateArray()) Collect(i, messages);
                break;
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject())
                {
                    if (p.Value.ValueKind == JsonValueKind.String) messages.Add($"{p.Name}: {p.Value.GetString()}");
                    else Collect(p.Value, messages);
                }
                break;
        }
    }
}
