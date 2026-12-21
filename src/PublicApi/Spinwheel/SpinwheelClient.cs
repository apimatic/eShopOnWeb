using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

/// <summary>
/// Calls Spinwheel's HTTP API directly (no SDK).
/// </summary>
public class SpinwheelClient
{
    private readonly HttpClient _http;
    private readonly IOptionsMonitor<SpinwheelSettings> _settings;

    public SpinwheelClient(HttpClient http, IOptionsMonitor<SpinwheelSettings> settings)
    {
        _http = http;
        _settings = settings;
    }

    private string BaseUrl => Pick(_settings.CurrentValue.BaseUrl, SpinwheelSettings.DEFAULT_BASE_URL);
    private string SecureBaseUrl => Pick(_settings.CurrentValue.SecureBaseUrl, SpinwheelSettings.DEFAULT_SECURE_BASE_URL);

    private static string Pick(string? configured, string fallback)
        => string.IsNullOrWhiteSpace(configured) ? fallback : configured.Trim();

    /// <summary>Retrieves the Spinwheel user and the debts it holds.</summary>
    public async Task<IReadOnlyList<Debt>> GetDebtsAsync(string userId, CancellationToken ct)
    {
        var root = await SendAsync(HttpMethod.Get, BaseUrl, $"/v1/users?userId={Uri.EscapeDataString(userId)}", null, ct);
        return ParseDebts(root?["data"]);
    }

    public async Task UpdateDebtAsync(string userId, Debt debt, DebtDetails details, CancellationToken ct)
    {
        var id = Uri.EscapeDataString(debt.DebtId);
        var user = Uri.EscapeDataString(userId);
        switch (debt.Kind)
        {
            case DebtKind.CreditCard:
            {
                var profile = new JsonObject();
                if (details.AccountNumber != null) profile["accountNumber"] = details.AccountNumber;
                if (details.CardExpiry != null)
                {
                    profile["expirationDate"] = new JsonObject
                    {
                        ["month"] = details.CardExpiry.Substring(0, 2),
                        ["year"] = details.CardExpiry.Substring(3)
                    };
                }
                // Sends the card number, so it goes to the secure host.
                await SendAsync(new HttpMethod("PATCH"), SecureBaseUrl, $"/v1/users/{user}/creditCards/{id}",
                    new JsonObject { ["cardProfile"] = profile }, ct);
                break;
            }
            case DebtKind.StudentLoan:
            {
                var body = new JsonObject();
                if (details.AccountNumber != null) body["accountNumber"] = details.AccountNumber;
                if (details.BillingAddress != null)
                {
                    var a = details.BillingAddress;
                    var address = new JsonObject
                    {
                        ["addressLine1"] = a.Line1,
                        ["city"] = a.City,
                        ["state"] = a.State,
                        ["zip"] = a.Zip
                    };
                    if (!string.IsNullOrWhiteSpace(a.Line2)) address["addressLine2"] = a.Line2;
                    body["creditor"] = new JsonObject { ["billingAddress"] = address };
                }
                await SendAsync(new HttpMethod("PATCH"), BaseUrl, $"/v1/users/{user}/studentLoans/{id}", body, ct);
                break;
            }
            default:
            {
                var segment = DebtKinds.All.First(k => k.Kind == debt.Kind).ListKey;
                await SendAsync(new HttpMethod("PATCH"), BaseUrl, $"/v1/users/{user}/{segment}/{id}",
                    new JsonObject { ["liabilityProfile"] = new JsonObject { ["accountNumber"] = details.AccountNumber } }, ct);
                break;
            }
        }
    }

    /// <summary>Asks for a real-time balance refresh of the given credit cards.</summary>
    public async Task RequestBalanceRefreshAsync(string userId, string extRequestId, IEnumerable<string> creditCardIds, CancellationToken ct)
    {
        var cards = new JsonArray();
        foreach (var id in creditCardIds)
        {
            cards.Add(new JsonObject { ["id"] = id, ["capabilities"] = new JsonArray("REALTIME_BALANCE") });
        }
        await SendAsync(HttpMethod.Post, BaseUrl, $"/v1/users/{Uri.EscapeDataString(userId)}/liabilities/refresh",
            new JsonObject { ["extRequestId"] = extRequestId, ["creditCards"] = cards }, ct);
    }

    /// <summary>Returns the status of each transaction of a refresh request.</summary>
    public async Task<IReadOnlyList<string>> GetRefreshStatusesAsync(string userId, string extRequestId, CancellationToken ct)
    {
        var root = await SendAsync(HttpMethod.Get, BaseUrl,
            $"/v1/users/{Uri.EscapeDataString(userId)}/liabilities/refresh/{Uri.EscapeDataString(extRequestId)}", null, ct);
        var data = root?["data"] as JsonArray;
        if (data == null) return Array.Empty<string>();
        return data.Select(t => (t?["refreshTransactionStatus"]?.GetValue<string>() ?? "IN_PROGRESS").ToUpperInvariant()).ToList();
    }

    private async Task<JsonNode?> SendAsync(HttpMethod method, string baseUrl, string path, JsonNode? body, CancellationToken ct)
    {
        var apiKey = _settings.CurrentValue.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new DebtApiException(503, "The Spinwheel integration is not configured.");
        }

        using var request = new HttpRequestMessage(method, baseUrl.TrimEnd('/') + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body != null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new DebtApiException(502, $"Spinwheel could not be reached: {ex.Message}");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new DebtApiException(504, "Spinwheel did not answer in time.");
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            JsonNode? root = null;
            if (!string.IsNullOrWhiteSpace(text))
            {
                try { root = JsonNode.Parse(text); } catch (System.Text.Json.JsonException) { }
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new SpinwheelException((int)response.StatusCode, DescribeError(root, (int)response.StatusCode));
            }
            return root;
        }
    }

    private static string DescribeError(JsonNode? root, int status)
    {
        try
        {
            var messages = (root?["status"]?["messages"] as JsonArray)?
                .Select(m => m?["desc"]?.GetValue<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
            if (messages is { Count: > 0 }) return string.Join("; ", messages);
            var desc = root?["status"]?["desc"];
            if (desc is JsonValue dv && dv.TryGetValue<string>(out var d) && !string.IsNullOrWhiteSpace(d)) return d;
            var err = root?["error"];
            if (err is JsonValue ev && ev.TryGetValue<string>(out var e)) return e;
            if (err?["code"] is JsonValue cv && cv.TryGetValue<string>(out var c)) return c;
        }
        catch (InvalidOperationException) { }
        return $"Spinwheel answered with status {status}.";
    }

    public static IReadOnlyList<Debt> ParseDebts(JsonNode? data)
    {
        var debts = new List<Debt>();
        if (data == null) return debts;
        foreach (var info in DebtKinds.All)
        {
            if (data[info.ListKey] is not JsonArray items) continue;
            foreach (var item in items)
            {
                var id = StringOf(item?[info.IdKey]);
                if (item == null || string.IsNullOrEmpty(id)) continue;

                var bill = item["capabilities"]?["payments"]?["billPayment"];
                var missing = new List<string>();
                if (Availability(bill) == "FIELD_ERROR" && bill?["fieldErrors"] is JsonArray errors)
                {
                    foreach (var fe in errors)
                    {
                        var name = MissingName(StringOf(fe?["field"]));
                        if (name != null && !missing.Contains(name)) missing.Add(name);
                    }
                }

                var balance = DecimalOf(item["balanceDetails"]?["outstandingBalance"])
                    ?? DecimalOf(item["statementSummary"]?["statementBalance"]) ?? 0m;

                debts.Add(new Debt
                {
                    DebtId = id,
                    Kind = info.Kind,
                    Type = info.ApiType,
                    Balance = balance,
                    CanBePaid = Availability(bill) == "SUPPORTED",
                    Missing = missing,
                    SupportsBalanceRefresh = info.Kind == DebtKind.CreditCard
                        && Availability(item["capabilities"]?["data"]?["realtimeBalance"]) == "SUPPORTED"
                });
            }
        }
        return debts;
    }

    private static string? Availability(JsonNode? capability) => StringOf(capability?["availability"])?.ToUpperInvariant();

    private static string? MissingName(string? field)
    {
        var f = (field ?? "").ToUpperInvariant();
        if (f.Contains("ADDRESS")) return "billingAddress";
        if (f.Contains("EXPIR")) return "cardExpiry";
        if (f.Contains("NUMBER")) return "accountNumber";
        return null;
    }

    private static string? StringOf(JsonNode? node)
        => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static decimal? DecimalOf(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<decimal>(out var d)) return d;
        if (v.TryGetValue<double>(out var f)) return (decimal)f;
        return null;
    }
}
