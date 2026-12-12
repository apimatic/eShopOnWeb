using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// An in-memory stand-in for the Maxio Advanced Billing endpoints the integration uses, plugged in under the SDK's
/// HttpClient. It keeps state like the real site (customers and subscriptions found by reference) and can be told to
/// refuse a write, or to act and then drop the connection.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    public const string FamilyHandle = "test-family";

    private readonly object _sync = new();
    private readonly Dictionary<string, JsonObject> _customersByReference = new();
    private readonly Dictionary<string, JsonObject> _subscriptionsByReference = new();
    private int _nextId = 1000;

    public ConcurrentQueue<(HttpMethod Method, string Path, string? Body)> Requests { get; } = new();

    public List<(string Handle, string Name, long PriceInCents, bool Archived)> Products { get; } = new()
    {
        ("basic-plan", "Basic Plan", 2900, false),
        ("eshop-pro", "Pro Plan", 29900, false),
        ("retired-plan", "Retired Plan", 900, true),
    };

    /// <summary>Delay applied to every create, so concurrent requests overlap.</summary>
    public TimeSpan CreateDelay { get; set; } = TimeSpan.FromMilliseconds(200);

    /// <summary>When set, the next subscription create is stored and then the connection drops (outcome unknown).</summary>
    public bool DropNextSubscriptionCreateAfterActing { get; set; }

    /// <summary>When set, subscription creates are refused with 422 and these messages.</summary>
    public string[]? RefuseSubscriptionCreatesWith { get; set; }

    public int CustomerCreates => Requests.Count(r => r.Method == HttpMethod.Post && r.Path == "/customers.json");
    public int SubscriptionCreates => Requests.Count(r => r.Method == HttpMethod.Post && r.Path == "/subscriptions.json");
    public int SubscriptionCount { get { lock (_sync) { return _subscriptionsByReference.Count; } } }
    public int CustomerCount { get { lock (_sync) { return _customersByReference.Count; } } }
    public string? LastSubscriptionCreateBody => Requests.LastOrDefault(r => r.Method == HttpMethod.Post && r.Path == "/subscriptions.json").Body;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Enqueue((request.Method, path, body));

        if (request.Method == HttpMethod.Get && path == "/site.json")
        {
            return Json(HttpStatusCode.OK, new JsonObject
            {
                ["site"] = new JsonObject { ["id"] = 1, ["currency"] = "USD", ["relationship_invoicing_enabled"] = true },
            });
        }

        if (request.Method == HttpMethod.Get && path == $"/product_families/handle:{FamilyHandle}/products.json")
        {
            var page = int.Parse(query["page"] ?? "1");
            var perPage = int.Parse(query["per_page"] ?? "20");
            var items = new JsonArray();
            foreach (var p in Products.Skip((page - 1) * perPage).Take(perPage))
            {
                items.Add(new JsonObject { ["product"] = Product(p.Handle, p.Name, p.PriceInCents, p.Archived) });
            }

            return Json(HttpStatusCode.OK, items);
        }

        if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            lock (_sync)
            {
                return _customersByReference.TryGetValue(query["reference"]!, out var customer)
                    ? Json(HttpStatusCode.OK, new JsonObject { ["customer"] = customer.DeepClone() })
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        if (request.Method == HttpMethod.Post && path == "/customers.json")
        {
            await Task.Delay(CreateDelay, cancellationToken);
            var input = JsonNode.Parse(body!)!["customer"]!;
            var reference = (string)input["reference"]!;
            lock (_sync)
            {
                if (_customersByReference.ContainsKey(reference))
                {
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });
                }

                var customer = new JsonObject
                {
                    ["id"] = ++_nextId,
                    ["first_name"] = (string?)input["first_name"],
                    ["last_name"] = (string?)input["last_name"],
                    ["email"] = (string?)input["email"],
                    ["reference"] = reference,
                };
                _customersByReference[reference] = customer;
                return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = customer.DeepClone() });
            }
        }

        if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
        {
            lock (_sync)
            {
                return _subscriptionsByReference.TryGetValue(query["reference"]!, out var subscription)
                    ? Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = subscription.DeepClone() })
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            await Task.Delay(CreateDelay, cancellationToken);
            if (RefuseSubscriptionCreatesWith is { } messages)
            {
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray(messages.Select(m => (JsonNode?)JsonValue.Create(m)).ToArray()) });
            }

            var input = JsonNode.Parse(body!)!["subscription"]!;
            var reference = (string)input["reference"]!;
            var handle = (string)input["product_handle"]!;
            var customerId = (int)input["customer_id"]!;
            bool drop;
            lock (_sync)
            {
                var customer = _customersByReference.Values.Single(c => (int)c["id"]! == customerId);
                var product = Products.Single(p => p.Handle == handle);
                var subscription = new JsonObject
                {
                    ["id"] = ++_nextId,
                    ["state"] = "active",
                    ["reference"] = reference,
                    ["product_price_in_cents"] = product.PriceInCents,
                    ["currency"] = "USD",
                    ["current_period_started_at"] = "2026-12-12T10:00:00-05:00",
                    ["current_period_ends_at"] = "2027-01-12T10:00:00-05:00",
                    ["created_at"] = "2026-12-12T10:00:00-05:00",
                    ["customer"] = customer.DeepClone(),
                    ["product"] = Product(product.Handle, product.Name, product.PriceInCents, product.Archived),
                };
                _subscriptionsByReference[reference] = subscription;
                drop = DropNextSubscriptionCreateAfterActing;
                DropNextSubscriptionCreateAfterActing = false;
                if (!drop)
                {
                    return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = subscription.DeepClone() });
                }
            }

            throw new HttpRequestException("connection reset after the provider acted");
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/customers/", StringComparison.Ordinal)
            && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
        {
            var customerId = int.Parse(path.Split('/')[2]);
            lock (_sync)
            {
                var list = new JsonArray(_subscriptionsByReference.Values
                    .Where(s => (int)s["customer"]!["id"]! == customerId)
                    .Select(s => (JsonNode?)new JsonObject { ["subscription"] = s.DeepClone() })
                    .ToArray());
                return Json(HttpStatusCode.OK, list);
            }
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static JsonObject Product(string handle, string name, long priceInCents, bool archived) => new()
    {
        ["id"] = Math.Abs(handle.GetHashCode()) % 100000,
        ["handle"] = handle,
        ["name"] = name,
        ["price_in_cents"] = priceInCents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["archived_at"] = archived ? "2026-01-01T00:00:00-05:00" : null,
    };

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) => new(status)
    {
        Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json"),
    };
}

/// <summary>PublicApi with Maxio replaced by <see cref="FakeMaxio"/>; no real Maxio settings or traffic.</summary>
public sealed class FakeMaxioApplication : WebApplicationFactory<Program>
{
    public FakeMaxio Maxio { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<MaxioOptions>(o =>
            {
                o.ApiKey = "test-api-key";
                o.Subdomain = "test-site";
                o.BaseUrl = "https://maxio.test";
                o.ProductFamilyHandle = FakeMaxio.FamilyHandle;
            });
            services.AddHttpClient(MaxioBillingServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Maxio);
        });
    }
}
