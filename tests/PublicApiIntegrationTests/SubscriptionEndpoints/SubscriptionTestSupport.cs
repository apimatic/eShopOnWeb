using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

internal sealed record CapturedRequest(
    HttpMethod Method,
    string AbsoluteUri,
    string PathAndQuery,
    string? Body,
    string? Authorization,
    string? IdempotencyKey);

internal sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _responder;
    private readonly object _sync = new();

    public StubHttpMessageHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> responder)
    {
        _responder = responder;
    }

    public List<CapturedRequest> Requests { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var body = request.Content is null
            ? null
            : await request.Content.ReadAsStringAsync(cancellationToken);
        var captured = new CapturedRequest(
            request.Method,
            request.RequestUri?.ToString() ?? string.Empty,
            request.RequestUri?.PathAndQuery ?? string.Empty,
            body,
            request.Headers.Authorization?.ToString(),
            request.Headers.TryGetValues("Idempotency-Key", out var values) ? values.FirstOrDefault() : null);

        lock (_sync)
        {
            Requests.Add(captured);
        }

        var response = _responder(request, body);
        response.RequestMessage = request;
        return response;
    }
}

internal sealed class FakeMaxioServer
{
    private readonly object _sync = new();
    private int _nextSubscriptionId = 500;

    public string ProductFamilyHandle { get; set; } = "test-family";
    public List<(string Handle, string Name, long PriceInCents)> Products { get; } = new()
    {
        ("eshop-pro", "Pro Plan", 29900),
        ("basic-plan", "Basic Plan", 2900)
    };

    public Dictionary<string, int> CustomerIdsByReference { get; } = new();
    public Dictionary<int, FakeCustomer> CustomersById { get; } = new();
    public Dictionary<string, FakeSubscription> SubscriptionsByReference { get; } = new();
    public Dictionary<int, FakeSubscription> SubscriptionsById { get; } = new();

    public bool CreateCustomerConnectionFailureBeforeCreate { get; set; }
    public bool CreateCustomerConnectionFailureAfterCreate { get; set; }
    public bool CreateSubscriptionConnectionFailureBeforeCreate { get; set; }
    public bool CreateSubscriptionConnectionFailureAfterCreate { get; set; }
    public bool ReturnMalformedPlans { get; set; }
    public bool ReturnMalformedCustomerLookup { get; set; }
    public IReadOnlyList<string>? CustomerErrors { get; set; }
    public IReadOnlyList<string>? SubscriptionErrors { get; set; }
    public int SubscriptionIdToReturn { get; set; } = 500;

    public HttpResponseMessage Handle(HttpRequestMessage request, string? body)
    {
        lock (_sync)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            var query = request.RequestUri?.Query ?? string.Empty;

            if (request.Method == HttpMethod.Get &&
                path.StartsWith("/product_families/", StringComparison.Ordinal) &&
                path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                return HandleListProducts(path, query);
            }

            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                return HandleCustomerLookup(query);
            }

            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                return HandleCreateCustomer(body);
            }

            if (request.Method == HttpMethod.Get &&
                path.StartsWith("/customers/", StringComparison.Ordinal) &&
                path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                return HandleListCustomerSubscriptions(path);
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                return HandleCreateSubscription(body);
            }

            if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
            {
                return HandleFindSubscription(query);
            }

            if (request.Method == HttpMethod.Get &&
                path.StartsWith("/subscriptions/", StringComparison.Ordinal) &&
                path.EndsWith(".json", StringComparison.Ordinal) &&
                path != "/subscriptions/lookup.json")
            {
                return HandleReadSubscription(path);
            }

            return Json(HttpStatusCode.NotFound, new { errors = "unhandled route" });
        }
    }

    private HttpResponseMessage HandleListProducts(string path, string query)
    {
        if (ReturnMalformedPlans)
        {
            return Json(HttpStatusCode.OK, new { plans = "not-a-list" });
        }

        var decodedPath = Uri.UnescapeDataString(path);
        if (!decodedPath.Contains("/handle:" + ProductFamilyHandle + "/", StringComparison.Ordinal))
        {
            return Json(HttpStatusCode.NotFound, "product family not found");
        }

        var page = ParseQueryInt(query, "page", 1);
        var perPage = ParseQueryInt(query, "per_page", 20);
        var slice = Products.Skip((page - 1) * perPage).Take(perPage).ToList();
        var payload = slice.Select(product => new Dictionary<string, object?>
        {
            ["product"] = new Dictionary<string, object?>
            {
                ["id"] = product.Handle.GetHashCode(StringComparison.Ordinal) & int.MaxValue,
                ["name"] = product.Name,
                ["handle"] = product.Handle,
                ["price_in_cents"] = product.PriceInCents,
                ["interval"] = 1,
                ["interval_unit"] = "month",
                ["expiration_interval"] = null,
                ["expiration_interval_unit"] = "never",
                ["require_credit_card"] = false,
                ["archived_at"] = null
            }
        }).ToList();

        return Json(HttpStatusCode.OK, payload);
    }

    private HttpResponseMessage HandleCustomerLookup(string query)
    {
        if (ReturnMalformedCustomerLookup)
        {
            return Json(HttpStatusCode.OK, new { customer = "not-an-object" });
        }

        var reference = ParseQueryString(query, "reference");
        if (reference is null || !CustomerIdsByReference.TryGetValue(reference, out var customerId))
        {
            return Json(HttpStatusCode.NotFound, new { errors = "not found" });
        }

        var customer = CustomersById[customerId];
        return Json(HttpStatusCode.OK, new
        {
            customer = new Dictionary<string, object?>
            {
                ["id"] = customer.Id,
                ["reference"] = customer.Reference,
                ["email"] = customer.Email,
                ["first_name"] = customer.FirstName,
                ["last_name"] = customer.LastName
            }
        });
    }

    private HttpResponseMessage HandleCreateCustomer(string? body)
    {
        if (CustomerErrors is not null)
        {
            return Json(HttpStatusCode.UnprocessableEntity, new { errors = CustomerErrors });
        }

        if (CreateCustomerConnectionFailureBeforeCreate)
        {
            throw new HttpRequestException("connection reset");
        }

        var customerJson = ParseRoot(body, "customer");
        var reference = GetString(customerJson, "reference") ?? string.Empty;
        var email = GetString(customerJson, "email") ?? string.Empty;
        var firstName = GetString(customerJson, "first_name") ?? string.Empty;
        var lastName = GetString(customerJson, "last_name") ?? string.Empty;

        if (!CustomerIdsByReference.TryGetValue(reference, out var customerId))
        {
            customerId = CustomerIdsByReference.Count == 0 ? 100 : 100 + CustomerIdsByReference.Count;
            CustomerIdsByReference[reference] = customerId;
            CustomersById[customerId] = new FakeCustomer
            {
                Id = customerId,
                Reference = reference,
                Email = email,
                FirstName = firstName,
                LastName = lastName
            };
        }

        if (CreateCustomerConnectionFailureAfterCreate)
        {
            throw new HttpRequestException("connection reset after create");
        }

        return Json(HttpStatusCode.OK, new
        {
            customer = new Dictionary<string, object?>
            {
                ["id"] = customerId,
                ["reference"] = reference,
                ["email"] = email,
                ["first_name"] = firstName,
                ["last_name"] = lastName
            }
        });
    }

    private HttpResponseMessage HandleListCustomerSubscriptions(string path)
    {
        var segment = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segment.Length < 3 || !int.TryParse(segment[1], out var customerId))
        {
            return Json(HttpStatusCode.NotFound, new { errors = "customer not found" });
        }

        var subscriptions = SubscriptionsById.Values
            .Where(subscription => subscription.CustomerId == customerId)
            .Select(ToSubscriptionResponse)
            .ToList();
        return Json(HttpStatusCode.OK, subscriptions);
    }

    private HttpResponseMessage HandleCreateSubscription(string? body)
    {
        if (SubscriptionErrors is not null)
        {
            return Json(HttpStatusCode.UnprocessableEntity, new { errors = SubscriptionErrors });
        }

        if (CreateSubscriptionConnectionFailureBeforeCreate)
        {
            throw new HttpRequestException("connection reset");
        }

        var subscriptionJson = ParseRoot(body, "subscription");
        var productHandle = GetString(subscriptionJson, "product_handle") ?? string.Empty;
        var reference = GetString(subscriptionJson, "reference") ?? string.Empty;
        var customerId = GetInt(subscriptionJson, "customer_id") ?? 0;
        var product = Products.FirstOrDefault(item => item.Handle == productHandle);
        var id = SubscriptionsByReference.TryGetValue(reference, out var existing)
            ? existing.Id
            : _nextSubscriptionId++;

        var subscription = new FakeSubscription
        {
            Id = id,
            ProductHandle = productHandle,
            ProductName = product.Name ?? productHandle,
            PriceInCents = product.PriceInCents,
            CustomerId = customerId,
            Reference = reference,
            NextAssessmentAt = new DateTimeOffset(2027, 1, 17, 0, 0, 0, TimeSpan.Zero)
        };
        SubscriptionsByReference[reference] = subscription;
        SubscriptionsById[id] = subscription;

        if (CreateSubscriptionConnectionFailureAfterCreate)
        {
            throw new HttpRequestException("connection reset after create");
        }

        return Json(HttpStatusCode.OK, ToSubscriptionResponse(subscription));
    }

    private HttpResponseMessage HandleFindSubscription(string query)
    {
        var reference = ParseQueryString(query, "reference");
        if (reference is null || !SubscriptionsByReference.TryGetValue(reference, out var subscription))
        {
            return Json(HttpStatusCode.NotFound, new { errors = "not found" });
        }

        return Json(HttpStatusCode.OK, ToSubscriptionResponse(subscription));
    }

    private HttpResponseMessage HandleReadSubscription(string path)
    {
        var segment = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segment.Length < 2 || !int.TryParse(segment[1].Replace(".json", string.Empty, StringComparison.Ordinal), out var id))
        {
            return Json(HttpStatusCode.NotFound, new { errors = "not found" });
        }

        if (!SubscriptionsById.TryGetValue(id, out var subscription))
        {
            return Json(HttpStatusCode.NotFound, new { errors = "not found" });
        }

        return Json(HttpStatusCode.OK, ToSubscriptionResponse(subscription));
    }

    private static Dictionary<string, object?> ToSubscriptionResponse(FakeSubscription subscription)
    {
        return new Dictionary<string, object?>
        {
            ["subscription"] = new Dictionary<string, object?>
            {
                ["id"] = subscription.Id,
                ["state"] = subscription.State,
                ["product_price_in_cents"] = subscription.PriceInCents,
                ["next_assessment_at"] = subscription.NextAssessmentAt.ToString("O"),
                ["current_period_ends_at"] = subscription.NextAssessmentAt.ToString("O"),
                ["activated_at"] = subscription.ActivatedAt.ToString("O"),
                ["created_at"] = subscription.CreatedAt.ToString("O"),
                ["reference"] = subscription.Reference,
                ["product"] = new Dictionary<string, object?>
                {
                    ["id"] = 1,
                    ["name"] = subscription.ProductName,
                    ["handle"] = subscription.ProductHandle,
                    ["price_in_cents"] = subscription.PriceInCents
                },
                ["customer"] = new Dictionary<string, object?>
                {
                    ["id"] = subscription.CustomerId
                }
            }
        };
    }

    private static HttpResponseMessage Json(HttpStatusCode statusCode, object payload)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
    }

    private static JsonElement ParseRoot(string? body, string property)
    {
        using var document = JsonDocument.Parse(body ?? "{}");
        if (!document.RootElement.TryGetProperty(property, out var element))
        {
            throw new InvalidOperationException($"Missing '{property}' in request body.");
        }

        return element.Clone();
    }

    private static string? GetString(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static int? GetInt(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out var value) && value.TryGetInt32(out var result)
            ? result
            : null;
    }

    private static string? ParseQueryString(string query, string key)
    {
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            if (string.Equals(Uri.UnescapeDataString(parts[0]), key, StringComparison.Ordinal))
            {
                return parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : string.Empty;
            }
        }

        return null;
    }

    private static int ParseQueryInt(string query, string key, int defaultValue)
    {
        var value = ParseQueryString(query, key);
        return int.TryParse(value, out var parsed) ? parsed : defaultValue;
    }

    internal sealed class FakeCustomer
    {
        public int Id { get; set; }
        public string Reference { get; set; } = string.Empty;
        public string Email { get; set; } = string.Empty;
        public string FirstName { get; set; } = string.Empty;
        public string LastName { get; set; } = string.Empty;
    }

    internal sealed class FakeSubscription
    {
        public int Id { get; set; }
        public string ProductHandle { get; set; } = string.Empty;
        public string ProductName { get; set; } = string.Empty;
        public long PriceInCents { get; set; }
        public int CustomerId { get; set; }
        public string Reference { get; set; } = string.Empty;
        public string State { get; set; } = "active";
        public DateTimeOffset NextAssessmentAt { get; set; }
        public DateTimeOffset ActivatedAt { get; set; } = new DateTimeOffset(2026, 12, 17, 0, 0, 0, TimeSpan.Zero);
        public DateTimeOffset CreatedAt { get; set; } = new DateTimeOffset(2026, 12, 17, 0, 0, 0, TimeSpan.Zero);
    }
}

internal sealed class SubscriptionApiFactory : WebApplicationFactory<Program>
{
    private readonly HttpMessageHandler _handler;

    public SubscriptionApiFactory(HttpMessageHandler handler)
    {
        _handler = handler;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("Maxio:ApiKey", "test-api-key");
        builder.UseSetting("Maxio:Subdomain", "test-site");
        builder.UseSetting("Maxio:ProductFamilyHandle", "test-family");
        builder.UseSetting("Maxio:BaseUrl", "https://maxio.test");
        builder.ConfigureServices(services =>
        {
            var catalogDatabaseName = "Catalog-" + Guid.NewGuid().ToString("N");
            services.RemoveAll<DbContextOptions<CatalogContext>>();
            services.AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase(catalogDatabaseName));
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => _handler);
        });
    }
}
