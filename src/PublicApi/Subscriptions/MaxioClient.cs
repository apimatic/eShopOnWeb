using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Maxio Advanced Billing client. When injecting an HttpClient, disable automatic
/// redirects and write retries, and disable or redact request-URI logging: customer
/// searches contain a reference in the query string.
/// </summary>
public sealed class MaxioClient : IMaxioClient
{
    private const int PageSize = 200;
    private const int MaxPages = 10000;
    private static readonly HttpClient DefaultHttpClient = new(new SocketsHttpHandler { AllowAutoRedirect = false });
    private readonly HttpClient _httpClient;
    private readonly string _baseUrl;
    private readonly string _authorization;
    private readonly string _familyHandle;

    public MaxioClient(IOptions<MaxioOptions> options) : this(DefaultHttpClient, options) { }

    public MaxioClient(HttpClient httpClient, IOptions<MaxioOptions> options)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        var settings = options?.Value ?? throw new ArgumentNullException(nameof(options));
        if (string.IsNullOrWhiteSpace(settings.ApiKey) || settings.ApiKey.Contains(':') ||
            settings.ApiKey.Contains('\r') || settings.ApiKey.Contains('\n'))
        {
            throw new ArgumentException("A valid Maxio API key is required.", nameof(options));
        }
        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
        {
            throw new ArgumentException("A Maxio product family handle is required.", nameof(options));
        }
        _familyHandle = settings.ProductFamilyHandle;
        _baseUrl = ValidateBaseUrl(settings.BaseUrl, settings.Subdomain);
        _authorization = Convert.ToBase64String(Encoding.UTF8.GetBytes(settings.ApiKey + ":x"));
    }

    public async Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        using var json = await GetAsync("site.json", cancellationToken);
        var site = Wrapped(json.RootElement, "site");
        var relationshipInvoicing = Property(site, "relationship_invoicing_enabled", required: true);
        if (relationshipInvoicing.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw InvalidResponse();
        return new MaxioSite
        {
            Id = RequiredId(site, "id"),
            RelationshipInvoicingEnabled = relationshipInvoicing.GetBoolean(),
            Currency = OptionalString(site, "currency")
        };
    }

    public async Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken)
    {
        var site = await GetSiteAsync(cancellationToken);
        var plans = new List<SubscriptionPlan>();
        var ids = new HashSet<long>();
        string path = "product_families/handle:" + Escape(_familyHandle) + "/products.json?include_archived=false";
        for (int page = 1; page <= MaxPages; page++)
        {
            using var json = await GetAsync(Page(path, page), cancellationToken);
            var array = AsArray(json.RootElement);
            if (array.GetArrayLength() == 0) return plans;
            foreach (var item in array.EnumerateArray())
            {
                var product = Wrapped(item, "product");
                long id = RequiredId(product, "id");
                if (!ids.Add(id)) throw InvalidResponse();
                // archived_at is needed to distinguish active products from archived ones.
                var archived = Property(product, "archived_at", required: true);
                if (archived.ValueKind != JsonValueKind.Null)
                {
                    _ = Date(archived);
                    continue;
                }
                string? handle = String(Property(product, "handle", required: true));
                if (string.IsNullOrWhiteSpace(handle)) continue; // A product without a handle cannot be subscribed to by this client.
                plans.Add(new SubscriptionPlan
                {
                    Id = id,
                    Handle = handle,
                    Name = RequiredString(product, "name"),
                    Description = OptionalString(product, "description"),
                    PriceInCents = OptionalLong(product, "price_in_cents"),
                    InitialChargeInCents = OptionalLong(product, "initial_charge_in_cents"),
                    TrialPriceInCents = OptionalLong(product, "trial_price_in_cents"),
                    TrialInterval = OptionalInt(product, "trial_interval"),
                    TrialIntervalUnit = OptionalString(product, "trial_interval_unit"),
                    Taxable = OptionalBool(product, "taxable"),
                    Currency = site.Currency,
                    Interval = OptionalInt(product, "interval"),
                    IntervalUnit = OptionalString(product, "interval_unit")
                });
            }
        }
        throw InvalidResponse();
    }

    public async Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        RequireValue(reference, nameof(reference));
        string path = "customers.json?q=" + Escape(reference);
        var ids = new HashSet<long>();
        MaxioCustomer? match = null;
        for (int page = 1; page <= MaxPages; page++)
        {
            using var json = await GetAsync(Page(path, page), cancellationToken);
            var array = AsArray(json.RootElement);
            if (array.GetArrayLength() == 0) return match;
            foreach (var item in array.EnumerateArray())
            {
                var customer = Wrapped(item, "customer");
                long id = RequiredId(customer, "id");
                if (!ids.Add(id)) throw InvalidResponse();
                // A missing reference is not evidence of a non-match.
                string? candidate = String(Property(customer, "reference", required: true));
                var parsed = ParseCustomer(customer, id, candidate ?? string.Empty);
                if (!string.Equals(candidate, reference, StringComparison.Ordinal)) continue;
                if (match != null) throw InvalidResponse();
                match = parsed;
            }
        }
        throw InvalidResponse();
    }

    public async Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, string firstName, string lastName, CancellationToken cancellationToken)
    {
        RequireValue(reference, nameof(reference));
        RequireValue(email, nameof(email));
        RequireValue(firstName, nameof(firstName));
        RequireValue(lastName, nameof(lastName));
        var body = new { customer = new { reference, email, first_name = firstName, last_name = lastName } };
        using var json = await PostAsync("customers.json", body, cancellationToken);
        var customer = Wrapped(json.RootElement, "customer");
        string? returnedReference = String(Property(customer, "reference", required: true));
        if (!string.Equals(returnedReference, reference, StringComparison.Ordinal)) throw InvalidResponse();
        return ParseCustomer(customer, RequiredId(customer, "id"), returnedReference!);
    }

    public async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string productHandle, string reference, MaxioSite site, CancellationToken cancellationToken)
    {
        RequireId(customerId, nameof(customerId));
        RequireValue(productHandle, nameof(productHandle));
        RequireValue(reference, nameof(reference));
        ArgumentNullException.ThrowIfNull(site);
        RequireId(site.Id, nameof(site));
        // Without a captured payment method, use the site's documented invoice method.
        var collectionMethod = site.RelationshipInvoicingEnabled ? "remittance" : "invoice";
        // The sample Identity app does not verify email ownership. Do not send
        // invoice emails to an unverified address; shoppers see state in-app.
        var body = new { subscription = new { customer_id = customerId, product_handle = productHandle, reference, payment_collection_method = collectionMethod, receives_invoice_emails = "false" } };
        using var json = await PostAsync("subscriptions.json", body, cancellationToken);
        var subscription = ParseSubscription(Wrapped(json.RootElement, "subscription"));
        if (subscription.CustomerId != customerId || !string.Equals(subscription.Reference, reference, StringComparison.Ordinal)) throw InvalidResponse();
        return subscription;
    }

    public async Task<MaxioSubscription> GetSubscriptionAsync(long id, CancellationToken cancellationToken)
    {
        RequireId(id, nameof(id));
        using var json = await GetAsync("subscriptions/" + id.ToString(CultureInfo.InvariantCulture) + ".json", cancellationToken);
        var subscription = ParseSubscription(Wrapped(json.RootElement, "subscription"));
        if (subscription.Id != id) throw InvalidResponse();
        return subscription;
    }

    public async Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken)
    {
        RequireId(customerId, nameof(customerId));
        string path = "subscriptions.json?customer_id=" + customerId.ToString(CultureInfo.InvariantCulture);
        var subscriptions = new List<MaxioSubscription>();
        var ids = new HashSet<long>();
        for (int page = 1; page <= MaxPages; page++)
        {
            using var json = await GetAsync(Page(path, page), cancellationToken);
            var array = AsArray(json.RootElement);
            if (array.GetArrayLength() == 0) return subscriptions;
            foreach (var item in array.EnumerateArray())
            {
                var subscription = ParseSubscription(Wrapped(item, "subscription"));
                if (subscription.CustomerId != customerId || !ids.Add(subscription.Id)) throw InvalidResponse();
                subscriptions.Add(subscription);
            }
        }
        throw InvalidResponse();
    }

    private static MaxioCustomer ParseCustomer(JsonElement customer, long id, string reference) => new()
    {
        Id = id,
        Reference = reference,
        Email = OptionalString(customer, "email"),
        FirstName = OptionalString(customer, "first_name"),
        LastName = OptionalString(customer, "last_name")
    };

    private static MaxioSubscription ParseSubscription(JsonElement subscription)
    {
        var customer = Property(subscription, "customer", required: true);
        if (customer.ValueKind != JsonValueKind.Object) throw InvalidResponse();
        var product = Property(subscription, "product", required: false);
        if (product.ValueKind != JsonValueKind.Object && product.ValueKind != JsonValueKind.Null && product.ValueKind != JsonValueKind.Undefined) throw InvalidResponse();
        return new MaxioSubscription
        {
            Id = RequiredId(subscription, "id"),
            CustomerId = RequiredId(customer, "id"),
            State = RequiredString(subscription, "state"),
            Reference = OptionalString(subscription, "reference"),
            PlanHandle = product.ValueKind == JsonValueKind.Object ? OptionalString(product, "handle") : null,
            PlanName = product.ValueKind == JsonValueKind.Object ? OptionalString(product, "name") : null,
            ProductPriceInCents = OptionalLong(subscription, "product_price_in_cents"),
            Currency = OptionalString(subscription, "currency"),
            ReceivesInvoiceEmails = OptionalBool(subscription, "receives_invoice_emails"),
            Interval = product.ValueKind == JsonValueKind.Object ? OptionalInt(product, "interval") : null,
            IntervalUnit = product.ValueKind == JsonValueKind.Object ? OptionalString(product, "interval_unit") : null,
            NextBillingDate = OptionalDate(subscription, "current_period_ends_at"),
            NextAssessmentAt = OptionalDate(subscription, "next_assessment_at")
        };
    }

    private Task<JsonDocument> GetAsync(string path, CancellationToken cancellationToken) => SendAsync(HttpMethod.Get, path, null, cancellationToken);
    private Task<JsonDocument> PostAsync(string path, object body, CancellationToken cancellationToken) => SendAsync(HttpMethod.Post, path, body, cancellationToken);

    private async Task<JsonDocument> SendAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, _baseUrl + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", _authorization);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        try
        {
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.RequestMessage?.RequestUri != null && response.RequestMessage.RequestUri != request.RequestUri)
                throw new MaxioException("Maxio returned an unexpected redirect.", response.StatusCode);
            bool accepted = method == HttpMethod.Get ? response.StatusCode == HttpStatusCode.OK :
                response.StatusCode == HttpStatusCode.OK || response.StatusCode == HttpStatusCode.Created;
            if (!accepted) throw new MaxioException("The Maxio request failed.", response.StatusCode);
            try
            {
                using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            }
            catch (JsonException)
            {
                throw InvalidResponse(response.StatusCode);
            }
        }
        catch (HttpRequestException)
        {
            throw new MaxioException("The Maxio request could not be completed.");
        }
        catch (IOException)
        {
            throw new MaxioException("The Maxio response could not be read.");
        }
    }

    private static string ValidateBaseUrl(string? baseUrl, string subdomain)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            if (string.IsNullOrEmpty(subdomain) || subdomain.Length > 63 || subdomain[0] == '-' || subdomain[^1] == '-')
                throw new ArgumentException("A valid Maxio subdomain is required.");
            foreach (char c in subdomain)
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-'))
                    throw new ArgumentException("A valid Maxio subdomain is required.");
            baseUrl = "https://" + subdomain + ".chargify.com";
        }
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || !uri.IsWellFormedOriginalString() ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)) ||
            string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            throw new ArgumentException("The Maxio base URL must be an absolute HTTPS URL without credentials, a query, or a fragment.");
        return uri.AbsoluteUri.EndsWith('/') ? uri.AbsoluteUri : uri.AbsoluteUri + "/";
    }

    private static string Escape(string value)
    {
        try { return Uri.EscapeDataString(value); }
        catch (UriFormatException) { throw new ArgumentException("Invalid value for a Maxio request."); }
    }

    private static string Page(string path, int page) => path + "&per_page=" + PageSize.ToString(CultureInfo.InvariantCulture) + "&page=" + page.ToString(CultureInfo.InvariantCulture);
    private static void RequireValue(string value, string name) { if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("A non-empty value is required.", name); }
    private static void RequireId(long value, string name) { if (value <= 0) throw new ArgumentOutOfRangeException(name); }
    private static MaxioException InvalidResponse(HttpStatusCode? status = null) => new("Maxio returned an invalid response.", status);

    private static JsonElement AsArray(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > PageSize) throw InvalidResponse();
        return value;
    }

    private static JsonElement Wrapped(JsonElement value, string name)
    {
        var result = Property(value, name, required: true);
        if (result.ValueKind != JsonValueKind.Object) throw InvalidResponse();
        return result;
    }

    private static JsonElement Property(JsonElement value, string name, bool required)
    {
        if (value.ValueKind != JsonValueKind.Object) throw InvalidResponse();
        JsonElement result = default;
        bool found = false;
        foreach (var property in value.EnumerateObject())
        {
            if (!property.NameEquals(name)) continue;
            if (found) throw InvalidResponse();
            found = true;
            result = property.Value;
        }
        if (!found && required) throw InvalidResponse();
        return result;
    }

    private static string? String(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Undefined || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) throw InvalidResponse();
        return value.GetString();
    }

    private static string RequiredString(JsonElement value, string name)
    {
        string? result = String(Property(value, name, required: true));
        if (string.IsNullOrWhiteSpace(result)) throw InvalidResponse();
        return result;
    }

    private static string? OptionalString(JsonElement value, string name) => String(Property(value, name, required: false));
    private static long RequiredId(JsonElement value, string name)
    {
        long? id = OptionalLong(value, name);
        if (id == null || id <= 0) throw InvalidResponse();
        return id.Value;
    }

    private static long? OptionalLong(JsonElement value, string name)
    {
        var element = Property(value, name, required: false);
        if (element.ValueKind == JsonValueKind.Null || element.ValueKind == JsonValueKind.Undefined) return null;
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt64(out long result)) throw InvalidResponse();
        return result;
    }

    private static bool? OptionalBool(JsonElement value, string name)
    {
        var element = Property(value, name, required: false);
        if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw InvalidResponse();
        return element.GetBoolean();
    }

    private static int? OptionalInt(JsonElement value, string name)
    {
        long? result = OptionalLong(value, name);
        if (result < int.MinValue || result > int.MaxValue) throw InvalidResponse();
        return (int?)result;
    }

    private static DateTimeOffset? OptionalDate(JsonElement value, string name)
    {
        var element = Property(value, name, required: false);
        return element.ValueKind == JsonValueKind.Undefined || element.ValueKind == JsonValueKind.Null ? null : Date(element);
    }

    private static DateTimeOffset Date(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String || !value.TryGetDateTimeOffset(out var result)) throw InvalidResponse();
        return result;
    }
}
