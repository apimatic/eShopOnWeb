using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// <see cref="ISubscriptionService"/> backed by Maxio Advanced Billing.
/// </summary>
/// <remarks>
/// Maxio is the system of record: plans, customers and subscriptions are all read from and
/// written to Maxio, and nothing is mirrored into the app database.
/// <para>
/// Enrolment is idempotent. A shopper maps to exactly one Maxio customer through a reference
/// derived from their app identity, the customer is looked up before it is created, and an
/// existing enrolment in the requested plan is returned instead of creating a second one.
/// </para>
/// </remarks>
public class MaxioBillingService : ISubscriptionService
{
    /// <summary>
    /// Maxio authenticates with HTTP basic auth using the API key as the username. The password
    /// is unused but must be present; "X" is the value documented by Maxio.
    /// </summary>
    private const string ApiKeyPassword = "X";

    private const int MaxPageSize = 200;

    private const int RequestTimeoutSeconds = 30;

    private const int StatusNotFound = 404;

    private const int StatusConflict = 409;

    private const int StatusUnprocessableEntity = 422;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// Serialises enrolment per customer within this process, so that a double-submitted request
    /// cannot slip past the "already subscribed?" check and create a second subscription.
    /// </summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> CustomerLocks = new();

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IAppLogger<MaxioBillingService> _logger;
    private readonly MaxioOptions _options;

    public MaxioBillingService(
        IHttpClientFactory httpClientFactory,
        IOptions<MaxioOptions> options,
        IAppLogger<MaxioBillingService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken = default)
    {
        ValidateConfiguration();

        var products = await ListProductsAsync(cancellationToken);

        return products
            .Where(product => product.ArchivedAt is null && !string.IsNullOrWhiteSpace(product.Handle))
            .Select(ToPlan)
            .OrderBy(plan => plan.Handle, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<Subscription> SubscribeAsync(
        BillingCustomer customer,
        string? planHandle,
        CancellationToken cancellationToken = default)
    {
        ValidateConfiguration();

        var plan = await ResolvePlanAsync(planHandle, cancellationToken);
        var maxioCustomer = await EnsureCustomerAsync(customer, cancellationToken);

        var gate = CustomerLocks.GetOrAdd(customer.Reference, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            var existing = (await ListCustomerSubscriptionsAsync(maxioCustomer.Id, cancellationToken))
                .Select(ToSubscription)
                .FirstOrDefault(subscription =>
                    subscription.IsActive &&
                    string.Equals(subscription.PlanHandle, plan.Handle, StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                _logger.LogInformation(
                    "Customer '{Reference}' is already subscribed to plan '{PlanHandle}'; returning existing subscription {SubscriptionId}.",
                    customer.Reference,
                    plan.Handle,
                    existing.Id);

                return existing;
            }

            var created = await CreateSubscriptionAsync(maxioCustomer, plan, cancellationToken);

            _logger.LogInformation(
                "Customer '{Reference}' enrolled in plan '{PlanHandle}' as subscription {SubscriptionId} (state {State}).",
                customer.Reference,
                plan.Handle,
                created.Id,
                created.State);

            return created;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<IReadOnlyList<Subscription>> GetSubscriptionsAsync(
        BillingCustomer customer,
        CancellationToken cancellationToken = default)
    {
        ValidateConfiguration();

        var maxioCustomer = await TryGetCustomerByReferenceAsync(customer.Reference, cancellationToken);
        if (maxioCustomer is null)
        {
            // The shopper has never subscribed, so Maxio has no customer for them yet.
            return Array.Empty<Subscription>();
        }

        var subscriptions = await ListCustomerSubscriptionsAsync(maxioCustomer.Id, cancellationToken);

        return subscriptions
            .Select(ToSubscription)
            .OrderByDescending(subscription => subscription.CreatedAt ?? DateTimeOffset.MinValue)
            .ToList();
    }

    private async Task<IReadOnlyList<MaxioProduct>> ListProductsAsync(CancellationToken cancellationToken)
    {
        var familyHandle = RequireProductFamilyHandle();

        var products = new List<MaxioProduct>();
        var page = 1;

        while (true)
        {
            var path = $"product_families/handle:{Uri.EscapeDataString(familyHandle)}/products.json" +
                       $"?page={page}&per_page={MaxPageSize}";

            var batch = await GetAsync<List<MaxioProductWrapper>>(path, cancellationToken);
            if (batch is null || batch.Count == 0)
            {
                break;
            }

            products.AddRange(batch.Where(wrapper => wrapper.Product is not null).Select(wrapper => wrapper.Product!));

            if (batch.Count < MaxPageSize)
            {
                break;
            }

            page++;
        }

        return products;
    }

    private async Task<SubscriptionPlan> ResolvePlanAsync(string? planHandle, CancellationToken cancellationToken)
    {
        var plans = await GetPlansAsync(cancellationToken);

        if (plans.Count == 0)
        {
            throw new BillingException(
                $"The billing catalog for product family '{RequireProductFamilyHandle()}' contains no subscription plans.");
        }

        if (string.IsNullOrWhiteSpace(planHandle))
        {
            return plans[0];
        }

        var plan = plans.FirstOrDefault(candidate =>
            string.Equals(candidate.Handle, planHandle, StringComparison.OrdinalIgnoreCase));

        return plan ?? throw new SubscriptionPlanNotFoundException(planHandle.Trim());
    }

    private async Task<MaxioCustomer> EnsureCustomerAsync(BillingCustomer customer, CancellationToken cancellationToken)
    {
        var existing = await TryGetCustomerByReferenceAsync(customer.Reference, cancellationToken);
        if (existing is not null)
        {
            return existing;
        }

        try
        {
            return await CreateCustomerAsync(customer, cancellationToken);
        }
        catch (MaxioApiException exception) when (exception.StatusCode == StatusConflict || exception.StatusCode == StatusUnprocessableEntity)
        {
            // Maxio enforces uniqueness on the customer reference and on duplicate-submission
            // tokens, so a rejection here normally means a concurrent request already created the
            // customer. Re-read it instead of failing; if it genuinely is not there, rethrow.
            var created = await TryGetCustomerByReferenceAsync(customer.Reference, cancellationToken);
            if (created is not null)
            {
                _logger.LogInformation(
                    "Customer '{Reference}' already existed in the billing system; using customer {CustomerId}.",
                    customer.Reference,
                    created.Id);

                return created;
            }

            throw;
        }
    }

    private async Task<MaxioCustomer> CreateCustomerAsync(BillingCustomer customer, CancellationToken cancellationToken)
    {
        var request = new MaxioCreateCustomerRequest
        {
            Body = new MaxioCreateCustomer
            {
                Reference = customer.Reference,
                Email = customer.Email,
                FirstName = customer.FirstName,
                LastName = customer.LastName
            }
        };

        var response = await PostAsync<MaxioCustomerWrapper>("customers.json", request, cancellationToken);

        return response?.Customer ?? throw new BillingException(
            "The billing system accepted the customer request but returned no customer.");
    }

    private async Task<Subscription> CreateSubscriptionAsync(
        MaxioCustomer maxioCustomer,
        SubscriptionPlan plan,
        CancellationToken cancellationToken)
    {
        var request = new MaxioCreateSubscriptionRequest
        {
            Body = new MaxioCreateSubscription
            {
                CustomerId = maxioCustomer.Id,
                ProductHandle = plan.Handle,
                PaymentCollectionMethod = ResolvePaymentCollectionMethod()
            }
        };

        var response = await PostAsync<MaxioSubscriptionWrapper>("subscriptions.json", request, cancellationToken);

        var created = response?.Subscription ?? throw new BillingException(
            "The billing system accepted the subscription request but returned no subscription.");

        return ToSubscription(created);
    }

    private async Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(
        long customerId,
        CancellationToken cancellationToken)
    {
        var response = await GetAsync<List<MaxioSubscriptionWrapper>>(
            $"customers/{customerId}/subscriptions.json", cancellationToken);

        return response
            ?.Where(wrapper => wrapper.Subscription is not null)
            .Select(wrapper => wrapper.Subscription!)
            .ToList()
            ?? (IReadOnlyList<MaxioSubscription>)Array.Empty<MaxioSubscription>();
    }

    private async Task<MaxioCustomer?> TryGetCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await GetAsync<MaxioCustomerWrapper>(
                $"customers/lookup.json?reference={Uri.EscapeDataString(reference)}", cancellationToken);

            return response?.Customer;
        }
        catch (MaxioApiException exception) when (exception.StatusCode == StatusNotFound)
        {
            // Maxio answers an unknown reference with a bare 404 and an empty body.
            return null;
        }
    }

    private string ResolvePaymentCollectionMethod()
    {
        return string.IsNullOrWhiteSpace(_options.PaymentCollectionMethod)
            ? MaxioOptions.DefaultPaymentCollectionMethod
            : _options.PaymentCollectionMethod.Trim();
    }

    private string RequireProductFamilyHandle()
    {
        if (string.IsNullOrWhiteSpace(_options.ProductFamilyHandle))
        {
            throw new BillingException(
                "Maxio is not configured: 'Maxio:ProductFamilyHandle' is missing.");
        }

        return _options.ProductFamilyHandle.Trim();
    }

    private void ValidateConfiguration()
    {
        if (string.IsNullOrWhiteSpace(_options.ApiKey))
        {
            throw new BillingException("Maxio is not configured: 'Maxio:ApiKey' is missing.");
        }

        ResolveBaseUrl();
    }

    private string ResolveBaseUrl()
    {
        if (!string.IsNullOrWhiteSpace(_options.BaseUrl))
        {
            return _options.BaseUrl.Trim().TrimEnd('/');
        }

        if (string.IsNullOrWhiteSpace(_options.Subdomain))
        {
            throw new BillingException(
                "Maxio is not configured: set 'Maxio:BaseUrl', or 'Maxio:Subdomain' to derive the API address from.");
        }

        return $"https://{_options.Subdomain.Trim().TrimEnd('.')}.chargify.com";
    }

    private HttpClient CreateClient()
    {
        var client = _httpClientFactory.CreateClient(MaxioOptions.HttpClientName);
        client.Timeout = TimeSpan.FromSeconds(RequestTimeoutSeconds);
        client.BaseAddress = new Uri(ResolveBaseUrl());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic",
            Convert.ToBase64String(Encoding.ASCII.GetBytes($"{_options.ApiKey}:{ApiKeyPassword}")));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        return client;
    }

    private async Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class
    {
        using var client = CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await client.SendAsync(request, cancellationToken);

        await EnsureSuccessAsync(response, cancellationToken);

        return await ReadAsync<T>(response, cancellationToken);
    }

    private async Task<T?> PostAsync<T>(string path, object body, CancellationToken cancellationToken) where T : class
    {
        using var client = CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(body, JsonOptions),
                Encoding.UTF8,
                "application/json")
        };

        using var response = await client.SendAsync(request, cancellationToken);

        await EnsureSuccessAsync(response, cancellationToken);

        return await ReadAsync<T>(response, cancellationToken);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var payload = await SafeReadContentAsync(response, cancellationToken);
        var errors = MaxioErrorReader.Read(payload);

        var detail = errors.Count > 0 ? $" {string.Join(" ", errors)}" : string.Empty;

        throw new MaxioApiException(
            (int)response.StatusCode,
            $"The billing system responded with {(int)response.StatusCode} {response.ReasonPhrase}.{detail}",
            errors);
    }

    private static async Task<T?> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        where T : class
    {
        var payload = await SafeReadContentAsync(response, cancellationToken);
        if (string.IsNullOrWhiteSpace(payload))
        {
            return null;
        }

        return JsonSerializer.Deserialize<T>(payload, JsonOptions);
    }

    /// <summary>
    /// Reads a response body without ever throwing: Maxio returns empty bodies for some errors
    /// (notably 404), so the body must never be assumed to be JSON.
    /// </summary>
    private static async Task<string> SafeReadContentAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            return string.Empty;
        }
    }

    private static SubscriptionPlan ToPlan(MaxioProduct product) => new()
    {
        Handle = product.Handle ?? string.Empty,
        Name = product.Name ?? string.Empty,
        Description = product.Description,
        PriceInCents = product.PriceInCents ?? 0,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        RequiresCreditCard = product.RequireCreditCard ?? false,
        Taxable = product.Taxable ?? false
    };

    private static Subscription ToSubscription(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        Reference = subscription.Reference,
        State = subscription.State ?? string.Empty,
        PlanHandle = subscription.Product?.Handle ?? string.Empty,
        PlanName = subscription.Product?.Name ?? string.Empty,
        PriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents ?? 0,
        Currency = subscription.Currency,
        Interval = subscription.Product?.Interval,
        IntervalUnit = subscription.Product?.IntervalUnit,
        CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        NextAssessmentAt = subscription.NextAssessmentAt,
        CreatedAt = subscription.CreatedAt,
        CancelAtEndOfPeriod = subscription.CancelAtEndOfPeriod ?? false,
        CustomerReference = subscription.Customer?.Reference
    };
}