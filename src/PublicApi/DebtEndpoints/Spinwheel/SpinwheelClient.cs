using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints.Spinwheel;

internal class SpinwheelClient : ISpinwheelClient
{
    private readonly HttpClient _http;
    private readonly SpinwheelSettings _settings;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public SpinwheelClient(HttpClient http, IOptions<SpinwheelSettings> settings)
    {
        _http = http;
        _settings = settings.Value;
    }

    private string Standard => _settings.ResolvedBaseUrl;
    private string Secure => _settings.ResolvedSecureBaseUrl;

    public async Task<UserData> GetUserAsync(string userId, CancellationToken ct)
    {
        var url = $"{Standard}/v1/users?userId={Uri.EscapeDataString(userId)}";
        var envelope = await SendAsync<UserEnvelope>(HttpMethod.Get, url, body: null, ct);
        return envelope?.Data
            ?? throw new SpinwheelException("Spinwheel returned no user data.", null);
    }

    public Task PatchCreditCardAsync(string userId, string creditCardId, string? accountNumber,
        string? expiryMonth, string? expiryYear, CancellationToken ct)
    {
        object? expiration = (expiryMonth is not null && expiryYear is not null)
            ? new { month = expiryMonth, year = expiryYear }
            : null;
        var body = new { cardProfile = new { accountNumber, expirationDate = expiration } };
        var url = $"{Secure}/v1/users/{Uri.EscapeDataString(userId)}/creditCards/{Uri.EscapeDataString(creditCardId)}";
        return SendAsync<object>(HttpMethod.Patch, url, body, ct);
    }

    public Task PatchStudentLoanAsync(string userId, string studentLoanId, string? accountNumber,
        SpinwheelAddress? billingAddress, CancellationToken ct)
    {
        object? creditor = billingAddress is null
            ? null
            : new
            {
                billingAddress = new
                {
                    addressLine1 = billingAddress.AddressLine1,
                    addressLine2 = billingAddress.AddressLine2,
                    city = billingAddress.City,
                    state = billingAddress.State,
                    zip = billingAddress.Zip
                }
            };
        var body = new { accountNumber, creditor };
        var url = $"{Standard}/v1/users/{Uri.EscapeDataString(userId)}/studentLoans/{Uri.EscapeDataString(studentLoanId)}";
        return SendAsync<object>(HttpMethod.Patch, url, body, ct);
    }

    public Task PatchSimpleLoanAsync(string userId, DebtKind kind, string liabilityId, string accountNumber,
        CancellationToken ct)
    {
        var segment = kind.ToLiabilityPathSegment();
        var body = new { liabilityProfile = new { accountNumber } };
        var url = $"{Standard}/v1/users/{Uri.EscapeDataString(userId)}/{segment}/{Uri.EscapeDataString(liabilityId)}";
        return SendAsync<object>(HttpMethod.Patch, url, body, ct);
    }

    public async Task<IReadOnlyList<PaymentRailResult>> ResolvePaymentRailsAsync(string userId,
        IReadOnlyDictionary<DebtKind, List<string>> idsByKind, CancellationToken ct)
    {
        var body = new Dictionary<string, List<string>>();
        void Add(DebtKind kind, string field)
        {
            if (idsByKind.TryGetValue(kind, out var ids) && ids.Count > 0)
                body[field] = ids;
        }
        Add(DebtKind.CreditCard, "creditCardIds");
        Add(DebtKind.AutoLoan, "autoLoanIds");
        Add(DebtKind.HomeLoan, "homeLoanIds");
        Add(DebtKind.PersonalLoan, "personalLoanIds");
        Add(DebtKind.StudentLoan, "studentLoanIds");

        var url = $"{Standard}/v1/users/{Uri.EscapeDataString(userId)}/liabilities/paymentRails";
        var results = await SendAsync<List<PaymentRailResult>>(HttpMethod.Post, url, body, ct);
        return results ?? new List<PaymentRailResult>();
    }

    public async Task<IReadOnlyList<RefreshTransaction>> StartRefreshAsync(string userId, string extRequestId,
        IEnumerable<string> creditCardIds, CancellationToken ct)
    {
        var cards = new List<object>();
        foreach (var id in creditCardIds)
            cards.Add(new { id, capabilities = new[] { "REALTIME_BALANCE" } });

        var body = new { extRequestId, creditCards = cards };
        var url = $"{Standard}/v1/users/{Uri.EscapeDataString(userId)}/liabilities/refresh";
        var envelope = await SendAsync<RefreshEnvelope>(HttpMethod.Post, url, body, ct);
        return envelope?.Data ?? new List<RefreshTransaction>();
    }

    public async Task<IReadOnlyList<RefreshTransaction>> GetRefreshStatusAsync(string userId, string extRequestId,
        CancellationToken ct)
    {
        var url = $"{Standard}/v1/users/{Uri.EscapeDataString(userId)}/liabilities/refresh/{Uri.EscapeDataString(extRequestId)}";
        var envelope = await SendAsync<RefreshEnvelope>(HttpMethod.Get, url, body: null, ct);
        return envelope?.Data ?? new List<RefreshTransaction>();
    }

    /// <summary>
    /// Sends a request, attaching the bearer token, and deserializes a success body to
    /// <typeparamref name="T"/>. Throws <see cref="SpinwheelException"/> on any non-success
    /// response or transport failure.
    /// </summary>
    private async Task<T?> SendAsync<T>(HttpMethod method, string url, object? body, CancellationToken ct)
        where T : class
    {
        if (string.IsNullOrWhiteSpace(_settings.ApiKey))
            throw new SpinwheelException("Spinwheel API key is not configured.", null);

        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _settings.ApiKey);
        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, SerializerOptions);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new SpinwheelException("Spinwheel did not respond in time.", null, isTransport: true, ex);
        }
        catch (HttpRequestException ex)
        {
            throw new SpinwheelException("Could not reach Spinwheel.", null, isTransport: true, ex);
        }

        using (response)
        {
            var content = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                var reason = ErrorReader.ExtractReason(content, response.ReasonPhrase);
                throw new SpinwheelException(reason, (int)response.StatusCode);
            }

            if (typeof(T) == typeof(object) || string.IsNullOrWhiteSpace(content))
                return null;

            try
            {
                return JsonSerializer.Deserialize<T>(content, SerializerOptions);
            }
            catch (JsonException ex)
            {
                throw new SpinwheelException("Spinwheel returned an unreadable response.", (int)response.StatusCode, inner: ex);
            }
        }
    }
}
