using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>What PayPal said about the most recent failed call (error name, issue codes, debug id). No request data.</summary>
public sealed class PayPalFailureInfo
{
    public int Status { get; set; }
    public string? Name { get; set; }
    public string? Message { get; set; }
    public List<string> Issues { get; } = new();
    public string? DebugId { get; set; }
}

/// <summary>Ambient box the handler fills, so the typed error body (which differs per operation) is readable in one place.</summary>
public sealed class PayPalCallScope
{
    private static readonly AsyncLocal<PayPalCallScope?> Current = new();
    public PayPalFailureInfo? LastFailure { get; set; }

    public static PayPalCallScope Begin()
    {
        var scope = new PayPalCallScope();
        Current.Value = scope;
        return scope;
    }

    internal static PayPalCallScope? Active => Current.Value;
}

/// <summary>
/// Observes PayPal responses (never requests: those carry card data). A non-2xx response is logged with PayPal's
/// debug id and parked in the active <see cref="PayPalCallScope"/>.
/// </summary>
public sealed class PayPalDiagnosticsHandler : DelegatingHandler
{
    private readonly ILogger<PayPalDiagnosticsHandler> _logger;

    public PayPalDiagnosticsHandler(ILogger<PayPalDiagnosticsHandler> logger) => _logger = logger;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if (response.IsSuccessStatusCode) return response;

        var info = new PayPalFailureInfo { Status = (int)response.StatusCode };
        if (response.Headers.TryGetValues("PayPal-Debug-Id", out var ids)) info.DebugId = ids.FirstOrDefault();
        try
        {
            await response.Content.LoadIntoBufferAsync();
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String) info.Name = n.GetString();
                if (root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String) info.Name ??= e.GetString();
                if (root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) info.Message = m.GetString();
                if (root.TryGetProperty("error_description", out var d) && d.ValueKind == JsonValueKind.String) info.Message ??= d.GetString();
                if (root.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in details.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("issue", out var issue) && issue.ValueKind == JsonValueKind.String)
                            info.Issues.Add(issue.GetString()!);
                    }
                }
            }
        }
        catch (Exception) { /* a non-JSON or unreadable error body: status and debug id still stand */ }

        _logger.LogWarning("PayPal {Method} {Path} answered {Status} {Name} [{Issues}] debug-id={DebugId}",
            request.Method, request.RequestUri?.AbsolutePath, info.Status, info.Name, string.Join(",", info.Issues), info.DebugId);

        var scope = PayPalCallScope.Active;
        if (scope != null) scope.LastFailure = info;
        return response;
    }
}
