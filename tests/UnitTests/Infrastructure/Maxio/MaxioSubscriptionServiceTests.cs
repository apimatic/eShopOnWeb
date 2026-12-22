using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

/// <summary>
/// Unit tests for the Maxio subscription integration. The SDK is stubbed at its
/// <see cref="HttpMessageHandler"/> seam (no live calls); the claim store is a real
/// EF Core InMemory database, so the duplicate-claim refusal under test is the same
/// primary-key refusal the production code relies on.
/// </summary>
public class MaxioSubscriptionServiceTests
{
    private const string Username = "demouser@microsoft.com";

    // Synthetic fixture handle — the stub stands in for the configured product family;
    // the real family handle is deployment config (Maxio:ProductFamilyHandle), never a fixture value.
    private const string FamilyHandle = "test-family";

    // ------------------------------------------------------------------
    // Happy path
    // ------------------------------------------------------------------

    [Fact]
    public async Task Subscribe_CreatesCustomerAndSubscription_ConfirmingPlanPriceStateAndNextBillingDate()
    {
        var stub = new StubMaxioApi();
        var service = NewService(stub);

        var result = await service.SubscribeAsync(Username, "eshop-pro", null);

        Assert.Equal(500, result.Id);
        Assert.Equal("active", result.State);
        Assert.Equal("eshop-pro", result.PlanHandle);
        Assert.Equal("Pro Plan", result.PlanName);
        Assert.Equal(29900, result.PriceInCents);
        Assert.Equal(new DateTimeOffset(2027, 1, 23, 0, 0, 0, TimeSpan.Zero), result.NextBillingAt);
        Assert.Equal(1, stub.CreateCustomerPosts);
        Assert.Equal(1, stub.CreateSubscriptionPosts);

        // The create-subscription request carries the plan handle, the resolved customer id
        // and the app-generated reference.
        var body = JsonDocument.Parse(stub.LastCreateSubscriptionBody!);
        var subscription = body.RootElement.GetProperty("subscription");
        Assert.Equal("eshop-pro", subscription.GetProperty("product_handle").GetString());
        Assert.Equal(77, subscription.GetProperty("customer_id").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(subscription.GetProperty("reference").GetString()));
    }

    [Fact]
    public async Task Subscribe_WithComponents_SendsComponentHandlesOnTheFamily()
    {
        var stub = new StubMaxioApi();
        var service = NewService(stub);

        var result = await service.SubscribeAsync(
            Username, "eshop-pro",
            new List<MaxioComponentSelection> { new() { Handle = "api-call", Quantity = 2 } });

        Assert.Equal(500, result.Id);
        var body = JsonDocument.Parse(stub.LastCreateSubscriptionBody!);
        var components = body.RootElement.GetProperty("subscription").GetProperty("components");
        Assert.Equal(1, components.GetArrayLength());
        Assert.Equal("api-call", components[0].GetProperty("component_id").GetString());
        Assert.Equal(2, components[0].GetProperty("quantity").GetInt32());
    }

    // ------------------------------------------------------------------
    // Idempotency / duplicate prevention
    // ------------------------------------------------------------------

    [Fact]
    public async Task Subscribe_Twice_SecondCallReturnsTheExistingSubscription_NoSecondProviderWrite()
    {
        var stub = new StubMaxioApi();
        var dbName = "claims-sequential-" + Guid.NewGuid();
        var service = NewService(stub, dbName);

        var first = await service.SubscribeAsync(Username, "eshop-pro", null);
        // A fresh context over the same store — the claim row outlives the request.
        var service2 = NewService(stub, dbName);
        var second = await service2.SubscribeAsync(Username, "eshop-pro", null);

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(1, stub.CreateCustomerPosts);
        Assert.Equal(1, stub.CreateSubscriptionPosts);
    }

    [Fact]
    public async Task Subscribe_ConcurrentCallers_CreateSubscriptionReachesTheProviderExactlyOnce()
    {
        var stub = new StubMaxioApi
        {
            CreateSubscriptionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
            CreateSubscriptionGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var dbName = "claims-concurrent-" + Guid.NewGuid();
        var service1 = NewService(stub, dbName);
        var service2 = NewService(stub, dbName);

        // First caller claims, then blocks inside the provider call.
        var first = service1.SubscribeAsync(Username, "eshop-pro", null);
        await stub.CreateSubscriptionStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Second caller arrives while the first is in flight: its claim insert is refused by
        // the store's primary key before any provider call is made.
        var second = service2.SubscribeAsync(Username, "eshop-pro", null);

        // Let the first provider call finish; the second caller's reconciliation read then
        // finds the subscription the first one created.
        stub.CreateSubscriptionGate.TrySetResult();

        var results = await Task.WhenAll(first, second);

        Assert.Equal(results[0].Id, results[1].Id);
        Assert.Equal(500, results[0].Id);
        Assert.Equal(1, stub.CreateSubscriptionPosts);
        Assert.Equal(1, stub.CreateCustomerPosts);
    }

    [Fact]
    public async Task Subscribe_ProviderRejection_ReleasesTheClaim_AndAllowsARetry()
    {
        var stub = new StubMaxioApi
        {
            CreateSubscriptionStatus = HttpStatusCode.UnprocessableEntity,
            CreateSubscriptionBody = """{"errors":["product is not active"]}""",
        };
        var dbName = "claims-release-" + Guid.NewGuid();
        var service = NewService(stub, dbName);

        var ex = await Assert.ThrowsAsync<MaxioBillingException>(
            () => service.SubscribeAsync(Username, "eshop-pro", null));
        Assert.Equal(422, ex.ProviderStatusCode);
        Assert.Contains("product is not active", ex.Message);

        // The refused call released the claim: a later attempt reaches the provider again.
        stub.CreateSubscriptionStatus = HttpStatusCode.Created;
        var retry = await NewService(stub, dbName).SubscribeAsync(Username, "eshop-pro", null);

        Assert.Equal(500, retry.Id);
        Assert.Equal(2, stub.CreateSubscriptionPosts);
    }

    // ------------------------------------------------------------------
    // Unknown outcomes (ambiguous writes settled by re-read)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Subscribe_ConnectionFailedAfterSend_ReReadSettlesTheOutcomeAsSuccess()
    {
        var stub = new StubMaxioApi
        {
            // The provider acts on the write, then the connection drops before the response.
            CreateSubscriptionFault = new HttpRequestException("connection reset"),
        };
        var service = NewService(stub);

        var result = await service.SubscribeAsync(Username, "eshop-pro", null);

        Assert.Equal(500, result.Id);
        Assert.Equal("active", result.State);
        Assert.Equal(1, stub.CreateSubscriptionPosts);
        Assert.Equal(1, stub.FindSubscriptionGets);
    }

    [Fact]
    public async Task Subscribe_CustomerCreateConnectionFailed_ReReadSettlesAndSubscribeContinues()
    {
        var stub = new StubMaxioApi
        {
            CreateCustomerFault = new HttpRequestException("connection reset"),
        };
        var service = NewService(stub);

        var result = await service.SubscribeAsync(Username, "eshop-pro", null);

        Assert.Equal(500, result.Id);
        Assert.Equal(1, stub.CreateCustomerPosts);
        Assert.Equal(1, stub.CreateSubscriptionPosts);
    }

    // ------------------------------------------------------------------
    // Cross-operation invariants (validation before writes)
    // ------------------------------------------------------------------

    [Fact]
    public async Task Subscribe_UnknownPlanHandle_IsRejectedBeforeAnyWrite()
    {
        var stub = new StubMaxioApi();
        var service = NewService(stub);

        var ex = await Assert.ThrowsAsync<MaxioBillingException>(
            () => service.SubscribeAsync(Username, "no-such-plan", null));

        Assert.Equal(400, ex.ProviderStatusCode);
        Assert.Equal(0, stub.CreateCustomerPosts);
        Assert.Equal(0, stub.CreateSubscriptionPosts);
    }

    [Fact]
    public async Task Subscribe_UnknownComponentHandle_IsRejectedBeforeAnyWrite()
    {
        var stub = new StubMaxioApi();
        var service = NewService(stub);

        var ex = await Assert.ThrowsAsync<MaxioBillingException>(
            () => service.SubscribeAsync(Username, "eshop-pro",
                new List<MaxioComponentSelection> { new() { Handle = "no-such-component" } }));

        Assert.Equal(400, ex.ProviderStatusCode);
        Assert.Equal(0, stub.CreateCustomerPosts);
        Assert.Equal(0, stub.CreateSubscriptionPosts);
    }

    [Fact]
    public async Task Subscribe_SignupPaymentRejection_RetriesOnceWithTheInitialChargeDeferred()
    {
        var stub = new StubMaxioApi { RejectSubscriptionPostsWithPaymentError = 1 };
        var service = NewService(stub);

        var result = await service.SubscribeAsync(Username, "eshop-pro", null);

        Assert.Equal(500, result.Id);
        Assert.Equal(2, stub.CreateSubscriptionPosts);

        // First attempt carries no deferral; the retry carries a future next_billing_at.
        var first = JsonDocument.Parse(stub.CreateSubscriptionBodies[0]);
        Assert.False(first.RootElement.GetProperty("subscription").TryGetProperty("next_billing_at", out _));
        var second = JsonDocument.Parse(stub.CreateSubscriptionBodies[1]);
        Assert.True(second.RootElement.GetProperty("subscription").TryGetProperty("next_billing_at", out var nextBilling));
        Assert.True(DateTimeOffset.Parse(nextBilling.GetString()!) > DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task Subscribe_NoPlanHandle_DefaultsToTheFirstPlanOfTheFamily()
    {
        var stub = new StubMaxioApi();
        var service = NewService(stub);

        var result = await service.SubscribeAsync(Username, null, null);

        var body = JsonDocument.Parse(stub.LastCreateSubscriptionBody!);
        // The stub's first plan is "eshop-pro".
        Assert.Equal("eshop-pro", body.RootElement.GetProperty("subscription").GetProperty("product_handle").GetString());
        Assert.Equal(500, result.Id);
    }

    // ------------------------------------------------------------------
    // Reads
    // ------------------------------------------------------------------

    [Fact]
    public async Task GetPlans_ListsFamilyPlansAndComponents_ResolvedFresh()
    {
        var stub = new StubMaxioApi();
        var service = NewService(stub);

        var plans = await service.GetPlansAsync();

        Assert.Equal(FamilyHandle, plans.ProductFamilyHandle);
        Assert.Contains(plans.Plans, p => p.Handle == "eshop-pro" && p.PriceInCents == 29900 && p.IntervalUnit == "month");
        Assert.Contains(plans.Plans, p => p.Handle == "basic-plan" && p.PriceInCents == 2900);
        Assert.Contains(plans.Components, c => c.Handle == "api-call" && c.Kind == "metered_component" && c.PricePerUnitInCents == 1);
    }

    [Fact]
    public async Task GetPlans_LoopsPagesUntilAShortPage_ReturnsTheCompleteList()
    {
        var stub = new StubMaxioApi { TotalPlans = 201 };
        var service = NewService(stub);

        var plans = await service.GetPlansAsync();

        Assert.Equal(201, plans.Plans.Count);
        Assert.Equal(2, stub.ProductListGets);
    }

    [Fact]
    public async Task GetMySubscriptions_NoCustomerYet_ReturnsEmptyWithoutError()
    {
        var stub = new StubMaxioApi();
        var service = NewService(stub);

        var subscriptions = await service.GetMySubscriptionsAsync(Username);

        Assert.Empty(subscriptions);
    }

    [Fact]
    public async Task GetMySubscriptions_WithSubscription_ReturnsItFromTheProvider()
    {
        var stub = new StubMaxioApi();
        var dbName = "my-subs-" + Guid.NewGuid();
        var service = NewService(stub, dbName);
        await service.SubscribeAsync(Username, "eshop-pro", null);

        var subscriptions = await NewService(stub, dbName).GetMySubscriptionsAsync(Username);

        var subscription = Assert.Single(subscriptions);
        Assert.Equal(500, subscription.Id);
        Assert.Equal("active", subscription.State);
    }

    // ------------------------------------------------------------------
    // Harness
    // ------------------------------------------------------------------

    private static MaxioSubscriptionService NewService(StubMaxioApi stub, string? dbName = null)
    {
        var client = new MaxioAdvancedBillingClient(
            new HttpClient(stub.Handler),
            new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
                Timeout = TimeSpan.FromSeconds(5),
                Retry = RetryOptions.Disabled(),
            });

        var context = new CatalogContext(
            new DbContextOptionsBuilder<CatalogContext>()
                .UseInMemoryDatabase(dbName ?? "claims-" + Guid.NewGuid())
                .Options);

        return new MaxioSubscriptionService(
            client,
            context,
            NullLogger<MaxioSubscriptionService>.Instance,
            Options.Create(new MaxioSettings
            {
                ApiKey = "test-key",
                Subdomain = "test-site",
                ProductFamilyHandle = FamilyHandle,
            }));
    }

    /// <summary>
    /// Stateful fake of the Maxio endpoints the integration uses, routed by the SDK's wire
    /// routes: /product_families.json, /product_families/{id}/products.json,
    /// /product_families/{id}/components.json, /customers.json (create),
    /// /customers/lookup.json (read by ?reference=), /customers/{id}/subscriptions.json,
    /// /subscriptions.json (create) and /subscriptions/lookup.json (find by ?reference=).
    /// </summary>
    private sealed class StubMaxioApi
    {
        public int CreateCustomerPosts;
        public int CreateSubscriptionPosts;
        public int FindSubscriptionGets;
        public int ProductListGets;

        public string? LastCreateSubscriptionBody;
        public readonly List<string> CreateSubscriptionBodies = new();

        /// <summary>Number of leading create-subscription POSTs answered with the provider's
        /// "no payment method on file" 422 (signup-payment rejection).</summary>
        public int RejectSubscriptionPostsWithPaymentError;

        public readonly HashSet<string> CustomerRefs = new();
        public readonly Dictionary<string, string> SubscriptionsByReference = new();

        public List<(string Handle, string Name, long PriceInCents)> Plans { get; init; } =
        [
            ("eshop-pro", "Pro Plan", 29900),
            ("basic-plan", "Basic Plan", 2900),
        ];

        public int TotalPlans { get; init; } // overrides Plans when > 0 (paging test)

        public HttpStatusCode CreateSubscriptionStatus { get; set; } = HttpStatusCode.Created;
        public string CreateSubscriptionBody { get; set; } = """{"errors":["provider refused"]}""";
        public Exception? CreateSubscriptionFault;
        public Exception? CreateCustomerFault;

        /// <summary>Completed on entry to the create-subscription POST; the POST then waits on the gate.</summary>
        public TaskCompletionSource? CreateSubscriptionStarted;
        public TaskCompletionSource? CreateSubscriptionGate;

        public StubHandler Handler => new(SendAsync);

        private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = request.RequestUri.Query;
            var method = request.Method;

            // Create subscription: POST /subscriptions.json
            if (method == HttpMethod.Post && path.Contains("/subscriptions.json"))
            {
                CreateSubscriptionPosts++;
                var body = await ReadBodyAsync(request, ct);
                LastCreateSubscriptionBody = body;
                CreateSubscriptionBodies.Add(body);

                // Signup-payment rejection: the provider refused — nothing was created.
                if (CreateSubscriptionPosts <= RejectSubscriptionPostsWithPaymentError)
                {
                    return Json(HttpStatusCode.UnprocessableEntity,
                        """{"errors":["No payment method was on file for the $299.00 balance."]}""");
                }

                // Record what the write carries BEFORE any gating/fault, so a reconciliation
                // read released by the gate always finds it.
                RecordCreatedSubscription(body);

                CreateSubscriptionStarted?.TrySetResult();
                if (CreateSubscriptionGate != null)
                {
                    await CreateSubscriptionGate.Task;
                }

                if (CreateSubscriptionFault != null)
                {
                    // The provider may have acted before the connection dropped.
                    throw CreateSubscriptionFault;
                }

                var reference = JsonValue(body, "subscription", "reference");
                var productHandle = JsonValue(body, "subscription", "product_handle");
                return Json(CreateSubscriptionStatus,
                    CreateSubscriptionStatus == HttpStatusCode.Created
                        ? SubscriptionJson(reference ?? "unknown", productHandle ?? "eshop-pro")
                        : CreateSubscriptionBody);
            }

            // Find subscription by reference: GET /subscriptions/lookup.json?reference=
            if (method == HttpMethod.Get && path.Contains("/subscriptions/lookup.json"))
            {
                FindSubscriptionGets++;
                if (CreateSubscriptionGate != null)
                {
                    await CreateSubscriptionGate.Task;
                }

                var reference = QueryValue(query, "reference");
                if (reference != null && SubscriptionsByReference.TryGetValue(reference, out var stored))
                {
                    return Json(HttpStatusCode.OK, stored);
                }

                return Json(HttpStatusCode.NotFound, """{"errors":"not found"}""");
            }

            // Customer subscriptions: GET /customers/{id}/subscriptions.json
            if (method == HttpMethod.Get && path.Contains("/customers/") && path.Contains("/subscriptions.json"))
            {
                return Json(HttpStatusCode.OK,
                    "[" + string.Join(",", SubscriptionsByReference.Values) + "]");
            }

            // Read customer by reference: GET /customers/lookup.json?reference=
            if (method == HttpMethod.Get && path.Contains("/customers/lookup.json"))
            {
                var reference = QueryValue(query, "reference");
                if (reference != null && CustomerRefs.Contains(reference))
                {
                    return Json(HttpStatusCode.OK, CustomerJson(reference));
                }

                return Json(HttpStatusCode.NotFound, """{"errors":"customer not found"}""");
            }

            // Create customer: POST /customers.json
            if (method == HttpMethod.Post && path.Contains("/customers.json"))
            {
                CreateCustomerPosts++;
                var body = await ReadBodyAsync(request, ct);
                var reference = JsonValue(body, "customer", "reference");
                if (reference != null)
                {
                    // Record before the fault so the reconciliation read can settle as success.
                    CustomerRefs.Add(reference);
                }

                if (CreateCustomerFault != null)
                {
                    // The provider may have created the customer before the connection dropped.
                    throw CreateCustomerFault;
                }

                return Json(HttpStatusCode.Created, CustomerJson(reference ?? "unknown"));
            }

            // Product families: GET /product_families.json
            if (method == HttpMethod.Get && path.Contains("/product_families.json"))
            {
                return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new object[]
                {
                    new
                    {
                        product_family = new
                        {
                            id = 3023074,
                            handle = FamilyHandle,
                            name = "eShop Subscribe",
                        },
                    },
                }));
            }

            // Plans: GET /product_families/{id}/products.json
            if (method == HttpMethod.Get && path.Contains("/products.json"))
            {
                ProductListGets++;
                var page = int.Parse(QueryValue(query, "page") ?? "1");
                var perPage = int.Parse(QueryValue(query, "per_page") ?? "20");
                var total = TotalPlans > 0 ? TotalPlans : Plans.Count;
                var skip = (page - 1) * perPage;
                var take = Math.Min(perPage, Math.Max(0, total - skip));

                var items = new List<object>();
                for (var i = skip; i < skip + take; i++)
                {
                    var (handle, name, price) = TotalPlans > 0
                        ? ($"plan-{i}", $"Plan {i}", 1000)
                        : Plans[i];
                    items.Add(new
                    {
                        product = new
                        {
                            id = 10 + i,
                            name,
                            handle,
                            price_in_cents = price,
                            interval = 1,
                            interval_unit = "month",
                            require_credit_card = false,
                            taxable = false,
                        },
                    });
                }

                return Json(HttpStatusCode.OK, JsonSerializer.Serialize(items));
            }

            // Components: GET /product_families/{id}/components.json
            if (method == HttpMethod.Get && path.Contains("/components.json"))
            {
                return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new object[]
                {
                    new
                    {
                        component = new
                        {
                            id = 3057195,
                            name = "API Calls",
                            handle = "api-call",
                            kind = "metered_component",
                            price_per_unit_in_cents = 1,
                            unit_name = "call",
                            archived = false,
                        },
                    },
                }));
            }

            return Json(HttpStatusCode.NotFound, """{"errors":"unexpected route in stub"}""");
        }

        private void RecordCreatedSubscription(string body)
        {
            var reference = JsonValue(body, "subscription", "reference");
            if (reference == null)
            {
                return;
            }

            SubscriptionsByReference[reference] =
                SubscriptionJson(reference, JsonValue(body, "subscription", "product_handle") ?? "eshop-pro");
        }

        private static string SubscriptionJson(string reference, string planHandle) =>
            JsonSerializer.Serialize(new
            {
                subscription = new
                {
                    id = 500,
                    state = "active",
                    reference,
                    product = new
                    {
                        id = 10,
                        name = "Pro Plan",
                        handle = planHandle,
                        price_in_cents = 29900,
                    },
                    product_price_in_cents = 29900,
                    currency = "USD",
                    current_period_ends_at = "2027-01-23T00:00:00+00:00",
                    next_assessment_at = "2027-01-23T00:00:00+00:00",
                    created_at = "2026-12-23T00:00:00+00:00",
                    activated_at = "2026-12-23T00:00:00+00:00",
                },
            });

        private static string CustomerJson(string reference) =>
            JsonSerializer.Serialize(new
            {
                customer = new
                {
                    id = 77,
                    reference,
                    email = Username,
                    first_name = "demouser",
                    last_name = "microsoft-com",
                },
            });

        private static async Task<string> ReadBodyAsync(HttpRequestMessage request, CancellationToken ct)
        {
            return request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(ct);
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };

        private static string? QueryValue(string query, string key)
        {
            var pairs = query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
            foreach (var pair in pairs)
            {
                var parts = pair.Split('=', 2);
                if (Uri.UnescapeDataString(parts[0]) == key)
                {
                    return parts.Length == 2 ? Uri.UnescapeDataString(parts[1]) : string.Empty;
                }
            }

            return null;
        }

        private static string? JsonValue(string json, params string[] path)
        {
            using var document = JsonDocument.Parse(json);
            JsonElement current = document.RootElement;
            foreach (var segment in path)
            {
                if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segment, out current))
                {
                    return null;
                }
            }

            return current.ValueKind == JsonValueKind.String ? current.GetString() : current.ToString();
        }
    }

    /// <summary>
    /// Standard stub-handler seam: delegates each request to the responder.
    /// </summary>
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _responder;

        public StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder)
        {
            _responder = responder;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await _responder(request, cancellationToken);
            response.RequestMessage = request;
            return response;
        }
    }
}