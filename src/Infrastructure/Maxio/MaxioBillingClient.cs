using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Maxio;
using Microsoft.eShopWeb.Infrastructure.Maxio.Dto;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// HTTP transport for the Maxio Billing API (direct site access, HTTP Basic authentication
/// with the API key as username and "X" as password, over TLS).
/// </summary>
/// <remarks>
/// <para>
/// The base address is <c>Maxio:BaseUrl</c> verbatim when configured, otherwise it is derived
/// from the site subdomain as <c>https://{subdomain}.chargify.com</c>.
/// </para>
/// <para>
/// Maxio limits accounts to 4 concurrent API calls per subdomain and enforces a 120-second
/// server-side cut-off; the client timeout mirrors the latter. All list calls paginate with
/// <c>per_page=200</c> (the documented maximum) until the result set is exhausted.
/// </para>
/// <para>
/// The API key is only ever sent in the Authorization header; it is never logged.
/// </para>
/// </remarks>
public sealed class MaxioBillingClient : IMaxioBillingClient
{
    private const int MaxPageSize = 200;
    private const int MaxPages = 100; // safety valve for paginated loops
    private const string SiteCurrencyCacheKey = "Maxio:SiteCurrency";

    /// <summary>
    /// Invoice-based billing: an invoice is generated at each renewal and paid manually, so no
    /// payment profile is required at signup. Used for the card-less eShopOnWeb subscribe flow.
    /// </summary>
    private const string PaymentCollectionMethodRemittance = "remittance";
    private static readonly TimeSpan SiteCurrencyCacheDuration = TimeSpan.FromHours(1);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new LenientDateTimeOffsetConverter() },
    };

    private readonly HttpClient _http;
    private readonly MaxioOptions _options;
    private readonly IAppLogger<MaxioBillingClient> _logger;
    private readonly IMemoryCache _cache;

    public MaxioBillingClient(
        HttpClient httpClient,
        IOptions<MaxioOptions> options,
        IAppLogger<MaxioBillingClient> logger,
        IMemoryCache cache)
    {
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _http = httpClient ?? throw new ArgumentNullException(nameof(httpClient));

        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new InvalidOperationException(
                "Maxio billing is not configured: 'Maxio:ApiKey' is missing. " +
                "Provide it via .NET user-secrets, appsettings, or the MAXIO_API_KEY environment variable.");
        }

        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new InvalidOperationException(
                "Maxio billing is not configured: 'Maxio:ProductFamilyHandle' is missing. " +
                "Provide it via .NET user-secrets, appsettings, or the MAXIO_DEFAULT_PRODUCT_FAMILY environment variable.");
        }

        _http.BaseAddress = ResolveBaseAddress();
        _http.Timeout = TimeSpan.FromMinutes(2); // Maxio enforces a 120-second server-side cut-off.
        _http.DefaultRequestHeaders.Accept.ParseAdd("application/json");

        // Maxio direct API auth: API key as username, "X" as password, Basic over TLS.
        var credentials = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_options.ApiKey}:X"));
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    }

    private Uri ResolveBaseAddress()
    {
        if (!string.IsNullOrWhiteSpace(_options.BaseUrl))
        {
            if (Uri.TryCreate(_options.BaseUrl.Trim(), UriKind.Absolute, out var configured)
                && (configured.Scheme == Uri.UriSchemeHttp || configured.Scheme == Uri.UriSchemeHttps))
            {
                return configured;
            }

            throw new InvalidOperationException(
                $"Maxio billing is not configured: 'Maxio:BaseUrl' is not a valid absolute http(s) URL.");
        }

        if (string.IsNullOrWhiteSpace(_options.Subdomain))
        {
            throw new InvalidOperationException(
                "Maxio billing is not configured: neither 'Maxio:BaseUrl' nor 'Maxio:Subdomain' is set.");
        }

        return new Uri($"https://{_options.Subdomain.Trim().TrimEnd('.')}.chargify.com");
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaxioSubscriptionPlan>> GetSubscriptionPlansAsync(
        string productFamilyHandle,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(productFamilyHandle))
        {
            throw new ArgumentException("Product family handle is required.", nameof(productFamilyHandle));
        }

        var products = new List<MaxioProductDto>();

        // The family path parameter accepts the handle prefixed with "handle:".
        for (var page = 1; page <= MaxPages; page++)
        {
            var requestUri =
                $"product_families/handle:{Uri.EscapeDataString(productFamilyHandle)}/products.json" +
                $"?page={page}&per_page={MaxPageSize}";

            var response = await _http.GetAsync(requestUri, cancellationToken);
            await EnsureSuccessAsync(response, "list product family products", cancellationToken);

            var batch = await ReadJsonAsync<List<MaxioProductWrapperDto>>(response, cancellationToken);
            if (batch is null || batch.Count == 0)
            {
                break;
            }

            products.AddRange(batch.Where(item => item.Product is not null).Select(item => item.Product!));

            if (batch.Count < MaxPageSize)
            {
                break;
            }
        }

        var currency = await GetSiteCurrencyAsync(cancellationToken);

        return products
            .Where(product => product.ArchivedAt is null)
            .Select(product => MapPlan(product, currency))
            .OrderBy(plan => plan.PriceInCents)
            .ThenBy(plan => plan.Name, StringComparer.Ordinal)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            throw new ArgumentException("Customer reference is required.", nameof(reference));
        }

        var response = await _http.GetAsync($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            response.Dispose();
            return null;
        }

        await EnsureSuccessAsync(response, "lookup customer", cancellationToken);

        var body = await ReadJsonAsync<MaxioCustomerResponse>(response, cancellationToken);
        return body?.Customer is { } customer ? MapCustomer(customer) : null;
    }

    /// <inheritdoc />
    public async Task<MaxioCustomer> CreateCustomerAsync(MaxioCustomerInfo customer, CancellationToken cancellationToken = default)
    {
        if (customer is null)
        {
            throw new ArgumentNullException(nameof(customer));
        }

        var payload = new MaxioCreateCustomerRequest
        {
            Customer = new MaxioCustomerDto
            {
                Reference = customer.Reference,
                FirstName = customer.FirstName,
                LastName = customer.LastName,
                Email = customer.Email,
                Organization = customer.Organization,
            },
        };

        var response = await _http.PostAsJsonAsync("customers.json", payload, JsonOptions, cancellationToken);
        await EnsureSuccessAsync(response, "create customer", cancellationToken);

        var body = await ReadJsonAsync<MaxioCustomerResponse>(response, cancellationToken);
        var dto = body?.Customer
            ?? throw new MaxioApiException((int)response.StatusCode, new[] { "Maxio returned an empty customer response." }, "create customer");

        _logger.LogInformation("Created Maxio customer {CustomerId} for reference {Reference}.", dto.Id, dto.Reference);
        return MapCustomer(dto);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var response = await _http.GetAsync($"customers/{customerId}/subscriptions.json", cancellationToken);
        await EnsureSuccessAsync(response, "list customer subscriptions", cancellationToken);

        var body = await ReadJsonAsync<List<MaxioSubscriptionWrapperDto>>(response, cancellationToken);
        if (body is null)
        {
            return Array.Empty<MaxioSubscription>();
        }

        return body
            .Where(item => item.Subscription is not null)
            .Select(item => MapSubscription(item.Subscription!))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<MaxioSubscription> CreateSubscriptionAsync(
        string productHandle,
        long customerId,
        string uniquenessToken,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(productHandle))
        {
            throw new ArgumentException("Product handle is required.", nameof(productHandle));
        }

        var payload = new MaxioCreateSubscriptionRequest
        {
            Subscription = new MaxioCreateSubscriptionDto
            {
                ProductHandle = productHandle,
                CustomerId = customerId,
                // The eShopOnWeb subscription flow signs customers up without card capture
                // (the demo plans are configured with no payment method required). Maxio only
                // accepts that for paid products when billing is invoice-based: "remittance"
                // generates an invoice at each renewal instead of attempting an automatic
                // charge, which would fail at signup with "No payment method was on file"
                // under the site's default "automatic" collection method. See the Billing API
                // "Subscription Signups" / "Payment Methods" documentation.
                PaymentCollectionMethod = PaymentCollectionMethodRemittance,
            },
            UniquenessToken = uniquenessToken,
        };

        var response = await _http.PostAsJsonAsync("subscriptions.json", payload, JsonOptions, cancellationToken);
        await EnsureSuccessAsync(response, "create subscription", cancellationToken);

        var body = await ReadJsonAsync<MaxioSubscriptionWrapperDto>(response, cancellationToken);
        var dto = body?.Subscription
            ?? throw new MaxioApiException((int)response.StatusCode, new[] { "Maxio returned an empty subscription response." }, "create subscription");

        return MapSubscription(dto);
    }

    /// <summary>
    /// Reads the site currency (cached for an hour). Products do not carry a currency;
    /// the site does.
    /// </summary>
    private async Task<string> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(SiteCurrencyCacheKey, out string? cached) && !string.IsNullOrWhiteSpace(cached))
        {
            return cached!;
        }

        var response = await _http.GetAsync("site.json", cancellationToken);
        await EnsureSuccessAsync(response, "read site", cancellationToken);

        var body = await ReadJsonAsync<MaxioSiteResponse>(response, cancellationToken);
        var currency = body?.Site?.Currency;

        if (string.IsNullOrWhiteSpace(currency))
        {
            _logger.LogWarning("Maxio site response did not include a currency; defaulting to USD.");
            currency = "USD";
        }

        _cache.Set(SiteCurrencyCacheKey, currency, SiteCurrencyCacheDuration);
        return currency!;
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, string context, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var errors = await ReadErrorsAsync(response, context, cancellationToken);

        _logger.LogWarning(
            "Maxio API request failed. Context: {Context}, Status: {StatusCode}, Errors: {Errors}",
            context,
            (int)response.StatusCode,
            string.Join(" | ", errors));

        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            throw new MaxioDuplicateSubmissionException(errors, context);
        }

        throw new MaxioApiException((int)response.StatusCode, errors, context);
    }

    private static async Task<IReadOnlyList<string>> ReadErrorsAsync(HttpResponseMessage response, string context, CancellationToken cancellationToken)
    {
        MaxioErrorListResponse? errorBody;
        try
        {
            errorBody = await response.Content.ReadFromJsonAsync<MaxioErrorListResponse>(JsonOptions, cancellationToken);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            // The error body was not the expected JSON envelope; fall through with no parsed errors.
            errorBody = null;
        }

        var errors = ParseErrors(errorBody?.Errors);
        if (errors.Count == 0)
        {
            errors.Add($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}".Trim());
        }

        return errors;
    }

    private static List<string> ParseErrors(JsonElement? errorsElement)
    {
        var errors = new List<string>();
        if (errorsElement is not { } element)
        {
            return errors;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    switch (item.ValueKind)
                    {
                        case JsonValueKind.String:
                            AddIfPresent(errors, item.GetString());
                            break;
                        case JsonValueKind.Object:
                            errors.AddRange(ExtractObjectStrings(item));
                            break;
                        default:
                            errors.Add(item.ToString());
                            break;
                    }
                }
                break;
            case JsonValueKind.Object:
                errors.AddRange(ExtractObjectStrings(element));
                break;
            case JsonValueKind.String:
                AddIfPresent(errors, element.GetString());
                break;
        }

        return errors;
    }

    private static IEnumerable<string> ExtractObjectStrings(JsonElement obj)
    {
        foreach (var property in obj.EnumerateObject())
        {
            switch (property.Value.ValueKind)
            {
                case JsonValueKind.String:
                    yield return property.Value.GetString() ?? string.Empty;
                    break;
                case JsonValueKind.Array:
                    foreach (var item in property.Value.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            yield return item.GetString() ?? string.Empty;
                        }
                    }
                    break;
            }
        }
    }

    private static void AddIfPresent(List<string> errors, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            errors.Add(value!);
        }
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        where T : class
    {
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken);
    }

    private static MaxioSubscriptionPlan MapPlan(MaxioProductDto product, string currency) => new()
    {
        Id = product.Id,
        Handle = product.Handle ?? string.Empty,
        Name = product.Name ?? string.Empty,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit ?? string.Empty,
        Currency = currency,
        RequireCreditCard = product.RequireCreditCard,
        InitialChargeInCents = product.InitialChargeInCents,
        TrialPriceInCents = product.TrialPriceInCents,
    };

    private static MaxioCustomer MapCustomer(MaxioCustomerDto dto) => new()
    {
        Id = dto.Id,
        Reference = dto.Reference ?? string.Empty,
        FirstName = dto.FirstName ?? string.Empty,
        LastName = dto.LastName ?? string.Empty,
        Email = dto.Email ?? string.Empty,
    };

    private static MaxioSubscription MapSubscription(MaxioSubscriptionDto dto) => new()
    {
        Id = dto.Id,
        State = dto.State ?? string.Empty,
        Reference = dto.Reference,
        CustomerId = dto.Customer?.Id,
        ProductHandle = dto.Product?.Handle,
        ProductName = dto.Product?.Name,
        ProductPriceInCents = dto.ProductPriceInCents,
        ProductInterval = dto.Product?.Interval,
        ProductIntervalUnit = dto.Product?.IntervalUnit,
        Currency = dto.Currency,
        // next_assessment_at tracks the next scheduled payment attempt (it diverges from the
        // period end only when a renewal payment failed and must be retried).
        NextBillingAt = dto.NextAssessmentAt ?? dto.CurrentPeriodEndsAt,
        CurrentPeriodStartedAt = dto.CurrentPeriodStartedAt,
        CurrentPeriodEndsAt = dto.CurrentPeriodEndsAt,
        CreatedAt = dto.CreatedAt,
        ActivatedAt = dto.ActivatedAt,
        BalanceInCents = dto.BalanceInCents,
        CancelAtEndOfPeriod = dto.CancelAtEndOfPeriod,
        CancellationMessage = dto.CancellationMessage,
    };
}