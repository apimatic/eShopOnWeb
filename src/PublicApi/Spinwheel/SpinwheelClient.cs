using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Spinwheel;

public sealed class SpinwheelClient : ISpinwheelClient
{
    private const string RealtimeBalanceCapability = "REALTIME_BALANCE";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly HttpClient _httpClient;
    private readonly SpinwheelSettings _settings;
    private readonly ILogger<SpinwheelClient> _logger;

    public SpinwheelClient(HttpClient httpClient, IOptions<SpinwheelSettings> settings, ILogger<SpinwheelClient> logger)
    {
        _httpClient = httpClient;
        _settings = settings.Value;
        _logger = logger;
    }

    private string StandardHost => _settings.ResolvedBaseUrl;
    private string SecureHost => _settings.ResolvedSecureBaseUrl;

    public async Task<SpinwheelResult<IReadOnlyList<SpinwheelDebt>>> GetDebtsAsync(
        string spinwheelUserId, CancellationToken cancellationToken)
    {
        var url = $"{StandardHost}/v1/users?userId={Uri.EscapeDataString(spinwheelUserId)}";
        using var request = CreateRequest(HttpMethod.Get, url);
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await ReadBodyAsync(response, cancellationToken).ConfigureAwait(false);

        // 200 and 206 (partial profile) both carry usable liability data.
        if (response.IsSuccessStatusCode)
        {
            try
            {
                using var document = JsonDocument.Parse(body);
                var debts = document.RootElement.TryGetProperty("data", out var data)
                    ? SpinwheelDebtParser.ParseUserData(data)
                    : new List<SpinwheelDebt>();
                return SpinwheelResult<IReadOnlyList<SpinwheelDebt>>.Ok(debts);
            }
            catch (JsonException ex)
            {
                _logger.LogError(ex, "Failed to parse Spinwheel user profile response.");
                return SpinwheelResult<IReadOnlyList<SpinwheelDebt>>.Fail(
                    (int)HttpStatusCode.BadGateway, "Spinwheel returned an unreadable response.");
            }
        }

        return SpinwheelResult<IReadOnlyList<SpinwheelDebt>>.Fail(
            (int)response.StatusCode, ExtractReason(body, response.StatusCode, "Unable to read debts from Spinwheel."));
    }

    public async Task<SaveDetailsOutcome> SaveDetailsAsync(
        string spinwheelUserId, DebtType type, string debtId, DebtDetailsInput details, CancellationToken cancellationToken)
    {
        if (!DebtDetailsBodyBuilder.TryBuild(type, details, out var payload, out var validationError))
        {
            return SaveDetailsOutcome.Failure(validationError);
        }

        var host = type.UpdateUsesSecureHost() ? SecureHost : StandardHost;
        var url = $"{host}/v1/users/{Uri.EscapeDataString(spinwheelUserId)}/{type.UpdatePathSegment()}/{Uri.EscapeDataString(debtId)}";

        using var request = CreateRequest(HttpMethod.Patch, url, payload);
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (response.IsSuccessStatusCode)
        {
            return SaveDetailsOutcome.Success();
        }

        var body = await ReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
        return SaveDetailsOutcome.Failure(
            ExtractReason(body, response.StatusCode, "Spinwheel rejected the account details."),
            (int)response.StatusCode);
    }

    public async Task<SpinwheelResult<IReadOnlyList<PaymentRailOutcome>>> ResolvePaymentRailsAsync(
        string spinwheelUserId, IReadOnlyCollection<(string DebtId, DebtType Type)> debts, CancellationToken cancellationToken)
    {
        var payload = new Dictionary<string, object>();
        foreach (var (debtId, type) in debts)
        {
            var field = type.PaymentRailsIdField();
            if (!payload.TryGetValue(field, out var existing))
            {
                existing = new List<string>();
                payload[field] = existing;
            }
            ((List<string>)existing).Add(debtId);
        }

        var url = $"{StandardHost}/v1/users/{Uri.EscapeDataString(spinwheelUserId)}/liabilities/paymentRails";
        using var request = CreateRequest(HttpMethod.Post, url, payload);
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await ReadBodyAsync(response, cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            return SpinwheelResult<IReadOnlyList<PaymentRailOutcome>>.Fail(
                (int)response.StatusCode, ExtractReason(body, response.StatusCode, "Unable to resolve payment rails."));
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var outcomes = ParsePaymentRails(document.RootElement);
            return SpinwheelResult<IReadOnlyList<PaymentRailOutcome>>.Ok(outcomes);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Failed to parse Spinwheel payment rails response.");
            return SpinwheelResult<IReadOnlyList<PaymentRailOutcome>>.Fail(
                (int)HttpStatusCode.BadGateway, "Spinwheel returned an unreadable response.");
        }
    }

    public async Task<SpinwheelResult<bool>> StartRefreshAsync(
        string spinwheelUserId, string extRequestId, IReadOnlyCollection<string> creditCardIds, CancellationToken cancellationToken)
    {
        var cards = new List<object>();
        foreach (var id in creditCardIds)
        {
            cards.Add(new Dictionary<string, object>
            {
                ["id"] = id,
                ["capabilities"] = new[] { RealtimeBalanceCapability }
            });
        }

        var payload = new Dictionary<string, object>
        {
            ["extRequestId"] = extRequestId,
            ["creditCards"] = cards
        };

        var url = $"{StandardHost}/v1/users/{Uri.EscapeDataString(spinwheelUserId)}/liabilities/refresh";
        using var request = CreateRequest(HttpMethod.Post, url, payload);
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (response.IsSuccessStatusCode)
        {
            return SpinwheelResult<bool>.Ok(true);
        }

        var body = await ReadBodyAsync(response, cancellationToken).ConfigureAwait(false);
        return SpinwheelResult<bool>.Fail(
            (int)response.StatusCode, ExtractReason(body, response.StatusCode, "Unable to start a balance refresh."));
    }

    public async Task<SpinwheelResult<RefreshStatus>> GetRefreshStatusAsync(
        string spinwheelUserId, string extRequestId, CancellationToken cancellationToken)
    {
        var url = $"{StandardHost}/v1/users/{Uri.EscapeDataString(spinwheelUserId)}/liabilities/refresh/{Uri.EscapeDataString(extRequestId)}";
        using var request = CreateRequest(HttpMethod.Get, url);
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await ReadBodyAsync(response, cancellationToken).ConfigureAwait(false);

        // A not-yet-known request id can briefly 404; treat it as "still running".
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return SpinwheelResult<RefreshStatus>.Ok(new RefreshStatus { AllDone = false, IsEmpty = true });
        }

        if (!response.IsSuccessStatusCode)
        {
            return SpinwheelResult<RefreshStatus>.Fail(
                (int)response.StatusCode, ExtractReason(body, response.StatusCode, "Unable to check the refresh status."));
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var status = ParseRefreshStatus(document.RootElement);
            return SpinwheelResult<RefreshStatus>.Ok(status);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Failed to parse Spinwheel refresh status response.");
            return SpinwheelResult<RefreshStatus>.Fail(
                (int)HttpStatusCode.BadGateway, "Spinwheel returned an unreadable response.");
        }
    }

    private static IReadOnlyList<PaymentRailOutcome> ParsePaymentRails(JsonElement root)
    {
        var outcomes = new List<PaymentRailOutcome>();
        if (root.ValueKind != JsonValueKind.Array)
        {
            return outcomes;
        }

        var idFields = new[]
        {
            "creditCardId", "autoLoanId", "homeLoanId", "personalLoanId", "studentLoanId", "miscellaneousLiabilityId"
        };

        foreach (var element in root.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            string? debtId = null;
            foreach (var field in idFields)
            {
                if (element.TryGetProperty(field, out var idProp) && idProp.ValueKind == JsonValueKind.String)
                {
                    debtId = idProp.GetString();
                    break;
                }
            }
            if (string.IsNullOrWhiteSpace(debtId))
            {
                continue;
            }

            var status = element.TryGetProperty("status", out var statusProp) && statusProp.ValueKind == JsonValueKind.String
                ? statusProp.GetString()
                : null;

            outcomes.Add(new PaymentRailOutcome
            {
                DebtId = debtId!,
                Status = status,
                CanBePaid = string.Equals(status, "SUPPORTED", StringComparison.OrdinalIgnoreCase)
            });
        }

        return outcomes;
    }

    private static RefreshStatus ParseRefreshStatus(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return new RefreshStatus { AllDone = false, IsEmpty = true };
        }

        var any = false;
        var allDone = true;
        foreach (var transaction in data.EnumerateArray())
        {
            any = true;
            var status = transaction.TryGetProperty("refreshTransactionStatus", out var statusProp) &&
                         statusProp.ValueKind == JsonValueKind.String
                ? statusProp.GetString()
                : null;

            var done = string.Equals(status, "COMPLETED", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(status, "FAILED", StringComparison.OrdinalIgnoreCase);
            if (!done)
            {
                allDone = false;
            }
        }

        if (!any)
        {
            return new RefreshStatus { AllDone = false, IsEmpty = true };
        }

        return new RefreshStatus { AllDone = allDone, IsEmpty = false };
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string url, object? body = null)
    {
        var apiKey = _settings.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("Spinwheel API key is not configured (Spinwheel:ApiKey).");
        }

        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, JsonOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        return request;
    }

    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

    private static async Task<string> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken) =>
        await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Pulls a human-readable reason out of Spinwheel's various error envelopes
    /// (status.desc + status.messages[].desc, flat error strings, or error.code).
    /// </summary>
    public static string ExtractReason(string body, HttpStatusCode statusCode, string fallback)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return fallback;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            if (root.TryGetProperty("status", out var status))
            {
                if (status.ValueKind == JsonValueKind.Object)
                {
                    var desc = status.TryGetProperty("desc", out var descProp) && descProp.ValueKind == JsonValueKind.String
                        ? descProp.GetString()
                        : null;

                    var detail = FirstMessage(status);
                    if (!string.IsNullOrWhiteSpace(detail) && !string.IsNullOrWhiteSpace(desc))
                    {
                        return $"{desc}: {detail}";
                    }
                    if (!string.IsNullOrWhiteSpace(desc))
                    {
                        return desc!;
                    }
                }
            }

            // Flat shape: { "status": 403, "error": "..." }
            if (root.TryGetProperty("error", out var error))
            {
                if (error.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(error.GetString()))
                {
                    return error.GetString()!;
                }
                if (error.ValueKind == JsonValueKind.Object &&
                    error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String)
                {
                    return code.GetString()!;
                }
            }
        }
        catch (JsonException)
        {
            // Non-JSON body; fall through to the fallback.
        }

        return fallback;
    }

    private static string? FirstMessage(JsonElement status)
    {
        if (status.TryGetProperty("messages", out var messages) && messages.ValueKind == JsonValueKind.Array)
        {
            foreach (var message in messages.EnumerateArray())
            {
                if (message.ValueKind == JsonValueKind.Object &&
                    message.TryGetProperty("desc", out var descProp) &&
                    descProp.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(descProp.GetString()))
                {
                    return descProp.GetString();
                }
            }
        }
        return null;
    }
}
