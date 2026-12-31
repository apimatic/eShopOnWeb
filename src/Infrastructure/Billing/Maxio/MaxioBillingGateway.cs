using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

/// <summary>
/// Maxio Advanced Billing client, built to the OpenAPI specification in maxio-spec.
/// </summary>
public class MaxioBillingGateway : IBillingGateway
{
    private const int PageSize = 200;
    private const string SiteCurrencyCacheKey = "maxio-site-currency";

    private static readonly TimeSpan _siteCurrencyLifetime = TimeSpan.FromHours(1);

    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly HttpClient _httpClient;
    private readonly IOptions<MaxioOptions> _options;
    private readonly IMemoryCache _cache;
    private readonly ILogger<MaxioBillingGateway> _logger;

    public MaxioBillingGateway(HttpClient httpClient, IOptions<MaxioOptions> options, IMemoryCache cache, ILogger<MaxioBillingGateway> logger)
    {
        _httpClient = httpClient;
        _options = options;
        _cache = cache;
        _logger = logger;
    }

    // listProductsForProductFamily
    public async Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
    {
        var family = Uri.EscapeDataString(GetOptions().ProductFamilyHandle!.Trim());
        var currencyTask = GetSiteCurrencyAsync(cancellationToken);
        var products = new List<MaxioProduct>();

        for (var page = 1; ; page++)
        {
            var path = $"product_families/handle:{family}/products.json?page={page}&per_page={PageSize}";
            var items = await GetAsync<List<MaxioProductResponse>>(path, cancellationToken);
            if (items is null)
            {
                _logger.LogError("Maxio has no product family with handle {ProductFamilyHandle}", family);
                throw new BillingUnavailableException();
            }

            products.AddRange(items.Select(i => i.Product).OfType<MaxioProduct>());
            if (items.Count < PageSize)
            {
                break;
            }
        }

        var currency = await currencyTask;
        var plans = new List<SubscriptionPlan>();
        foreach (var product in products.Where(p => p.ArchivedAt is null))
        {
            if (string.IsNullOrEmpty(product.Handle))
            {
                _logger.LogWarning("Maxio product {ProductName} has no API handle and is not offered as a plan", product.Name);
                continue;
            }

            plans.Add(new SubscriptionPlan
            {
                Handle = product.Handle,
                Name = product.Name ?? product.Handle,
                Description = product.Description,
                PriceInCents = product.PriceInCents ?? throw InvalidResponse("a product without a price"),
                Currency = currency,
                Interval = product.Interval ?? 1,
                IntervalUnit = product.IntervalUnit,
                SetupFeeInCents = product.InitialChargeInCents,
                TrialPriceInCents = product.TrialPriceInCents,
                TrialInterval = product.TrialInterval,
                TrialIntervalUnit = product.TrialIntervalUnit,
                RequiresPaymentMethod = product.RequireCreditCard ?? false
            });
        }

        return plans;
    }

    // readCustomerByReference
    public async Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<MaxioCustomerResponse>($"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return response is null ? null : ToCustomer(response, reference);
    }

    // createCustomer
    public async Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
    {
        // Maxio insists on a first and last name, which eShopOnWeb does not collect.
        var request = new MaxioCreateCustomerRequest(new MaxioCreateCustomer(
            FirstName: subscriber.Email.Split('@')[0],
            LastName: "Shopper",
            Email: subscriber.Email,
            Reference: subscriber.BillingReference));

        var response = await PostAsync<MaxioCreateCustomerRequest, MaxioCustomerResponse>("customers.json", request, cancellationToken);
        return ToCustomer(response, subscriber.BillingReference);
    }

    // listCustomerSubscriptions
    public async Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<List<MaxioSubscriptionResponse>>($"customers/{customerId}/subscriptions.json", cancellationToken);
        return response?.Select(ToSubscription).ToList() ?? new List<CustomerSubscription>();
    }

    // findSubscription
    public async Task<CustomerSubscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default)
    {
        var response = await GetAsync<MaxioSubscriptionResponse>($"subscriptions/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);
        return response is null ? null : ToSubscription(response);
    }

    // createSubscription
    public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference, CancellationToken cancellationToken = default)
    {
        // No payment method is captured here, so the shopper is invoiced. With "automatic", Maxio refuses
        // any plan that has a price: "No payment method was on file for the $29.00 balance".
        var request = new MaxioCreateSubscriptionRequest(new MaxioCreateSubscription(
            customerId, planHandle, reference, PaymentCollectionMethod: "remittance"));

        var response = await PostAsync<MaxioCreateSubscriptionRequest, MaxioSubscriptionResponse>("subscriptions.json", request, cancellationToken);
        return ToSubscription(response);
    }

    // readSite. Products carry no currency; they are priced in the currency of the site.
    private async Task<string?> GetSiteCurrencyAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(SiteCurrencyCacheKey, out string? currency))
        {
            return currency;
        }

        try
        {
            currency = (await GetAsync<MaxioSiteResponse>("site.json", cancellationToken))?.Site?.Currency;
        }
        catch (Exception ex) when (ex is BillingUnavailableException or BillingRequestRejectedException)
        {
            // Plans remain usable without it.
            _logger.LogWarning("Could not determine the currency of the Maxio site");
            return null;
        }

        if (currency is not null)
        {
            _cache.Set(SiteCurrencyCacheKey, currency, _siteCurrencyLifetime);
        }
        return currency;
    }

    /// <returns>The deserialized response, or null when Maxio answers 404.</returns>
    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        using var response = await SendAsync(HttpMethod.Get, path, content: null, cancellationToken);
        return response.StatusCode == HttpStatusCode.NotFound ? null : await ReadAsync<T>(response, cancellationToken);
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string path, TRequest body, CancellationToken cancellationToken) where TResponse : class
    {
        using var content = JsonContent.Create(body, options: _jsonOptions);
        using var response = await SendAsync(HttpMethod.Post, path, content, cancellationToken);
        return await ReadAsync<TResponse>(response, cancellationToken);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken)
    {
        var options = GetOptions();
        using var request = new HttpRequestMessage(method, new Uri(options.GetBaseAddress(), path)) { Content = content };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        // BasicAuth scheme: the API key is the user name, the password is a literal "x".
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.ApiKey!.Trim()}:x")));

        try
        {
            return await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException ||
            (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogError(ex, "Maxio request {Method} {Path} failed", method, path);
            throw new BillingUnavailableException(innerException: ex);
        }
    }

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken) where T : class
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (response.IsSuccessStatusCode)
        {
            return Deserialize<T>(body) ?? throw InvalidResponse("an unexpected body");
        }

        var request = response.RequestMessage;
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var errors = GetErrors(body);
            _logger.LogWarning("Maxio rejected {Method} {Path}: {Errors}", request?.Method, request?.RequestUri?.AbsolutePath, string.Join("; ", errors));
            throw new BillingRequestRejectedException(
                errors.Count > 0 ? string.Join(" ", errors) : "The billing system rejected the request.",
                isReferenceTaken: errors.Any(IsReferenceTaken));
        }

        _logger.LogError("Maxio answered {Method} {Path} with status {StatusCode}{Hint}",
            request?.Method, request?.RequestUri?.AbsolutePath, (int)response.StatusCode,
            response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? "; check Maxio:ApiKey" : "");
        throw new BillingUnavailableException();
    }

    // "Reference: must be unique - that value has been taken."
    private static bool IsReferenceTaken(string error) =>
        error.StartsWith("Reference:", StringComparison.OrdinalIgnoreCase) &&
        error.Contains("taken", StringComparison.OrdinalIgnoreCase);

    private static List<string> GetErrors(string body)
    {
        var errors = Deserialize<MaxioErrorResponse>(body)?.Errors ?? default;
        return errors.ValueKind switch
        {
            JsonValueKind.Array => errors.EnumerateArray().Select(e => e.ToString()).ToList(),
            JsonValueKind.Object => errors.EnumerateObject().Select(e => $"{e.Name}: {e.Value}").ToList(),
            JsonValueKind.String => new List<string> { errors.GetString()! },
            _ => new List<string>()
        };
    }

    private static T? Deserialize<T>(string body) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(body, _jsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private MaxioOptions GetOptions()
    {
        try
        {
            return _options.Value;
        }
        catch (OptionsValidationException ex)
        {
            _logger.LogError("Maxio billing is not configured correctly: {Failures}", string.Join(" ", ex.Failures));
            throw new BillingUnavailableException("Subscription billing is not configured.", ex);
        }
    }

    private BillingCustomer ToCustomer(MaxioCustomerResponse response, string reference) =>
        response.Customer is { Id: > 0 } customer
            ? new BillingCustomer(customer.Id, reference)
            : throw InvalidResponse("no customer");

    private CustomerSubscription ToSubscription(MaxioSubscriptionResponse response)
    {
        if (response.Subscription is not { Id: > 0, State: not null } subscription)
        {
            throw InvalidResponse("no subscription");
        }

        return new CustomerSubscription
        {
            Id = subscription.Id,
            State = subscription.State,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            // The price this subscription is on, which may differ from the plan's current price.
            PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
            Currency = subscription.Currency,
            Interval = subscription.Product?.Interval,
            IntervalUnit = subscription.Product?.IntervalUnit,
            CreatedAt = subscription.CreatedAt,
            CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            NextAssessmentAt = subscription.NextAssessmentAt,
            CanceledAt = subscription.CanceledAt,
            CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false
        };
    }

    private BillingUnavailableException InvalidResponse(string what)
    {
        _logger.LogError("Maxio returned {What}", what);
        return new BillingUnavailableException();
    }
}
