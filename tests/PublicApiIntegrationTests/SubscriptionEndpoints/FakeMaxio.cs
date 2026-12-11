using System;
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
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// An in-memory stand-in for the slice of Maxio Advanced Billing the subscription flow uses, plugged in
/// as the primary handler of the SDK's HttpClient. It keeps state like the provider does (one customer per
/// reference, subscriptions findable by reference) and can inject failures.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _sync = new();
    private readonly Dictionary<int, JsonObject> _customers = new();
    private readonly Dictionary<int, JsonObject> _subscriptions = new();
    private int _nextId = 1000;

    public List<(string Method, string Path, string? Body)> Requests { get; } = new();

    public List<(int Id, string Handle, string Name, long PriceInCents)> Products { get; } = new()
    {
        (11, "eshop-pro", "Pro Plan", 29900),
        (12, "basic-plan", "Basic Plan", 2900),
    };

    public bool RelationshipInvoicing { get; set; } = true;

    /// <summary>When set, POST subscriptions.json stores the record and then the connection "drops".</summary>
    public bool DropConnectionAfterCreatingSubscription { get; set; }

    /// <summary>When set, POST subscriptions.json answers 422 with these errors.</summary>
    public string[]? RejectSubscriptionWith { get; set; }

    /// <summary>Delay added to POST calls, to widen race windows.</summary>
    public TimeSpan WriteDelay { get; set; } = TimeSpan.FromMilliseconds(150);

    public int CustomerCount { get { lock (_sync) return _customers.Count; } }
    public int SubscriptionCount { get { lock (_sync) return _subscriptions.Count; } }
    public int CountRequests(string method, string pathPrefix) { lock (_sync) return Requests.Count(r => r.Method == method && r.Path.StartsWith(pathPrefix, StringComparison.Ordinal)); }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = request.RequestUri!.AbsolutePath;
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
        lock (_sync) Requests.Add((request.Method.Method, path, body));

        if (request.Method == HttpMethod.Post)
        {
            await Task.Delay(WriteDelay, cancellationToken);
        }

        lock (_sync)
        {
            if (request.Method == HttpMethod.Get && path == "/site.json")
            {
                return Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["id"] = 1, ["relationship_invoicing_enabled"] = RelationshipInvoicing } });
            }

            if (request.Method == HttpMethod.Get && path.StartsWith("/product_families/", StringComparison.Ordinal) && path.EndsWith("/products.json", StringComparison.Ordinal))
            {
                var page = int.Parse(query["page"] ?? "1");
                var items = page == 1
                    ? new JsonArray(Products.Select(p => (JsonNode)new JsonObject
                    {
                        ["product"] = new JsonObject
                        {
                            ["id"] = p.Id, ["handle"] = p.Handle, ["name"] = p.Name, ["price_in_cents"] = p.PriceInCents,
                            ["interval"] = 1, ["interval_unit"] = "month",
                        },
                    }).ToArray())
                    : new JsonArray();
                return Json(HttpStatusCode.OK, items);
            }

            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                var match = _customers.Values.FirstOrDefault(c => (string?)c["reference"] == query["reference"]);
                return match is null
                    ? Json(HttpStatusCode.NotFound, new JsonObject { ["errors"] = new JsonArray("Not Found") })
                    : Json(HttpStatusCode.OK, new JsonObject { ["customer"] = match.DeepClone() });
            }

            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                var customer = JsonNode.Parse(body!)!["customer"]!.AsObject();
                if (_customers.Values.Any(c => (string?)c["reference"] == (string?)customer["reference"]))
                {
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Reference must be unique") });
                }

                var id = ++_nextId;
                var stored = new JsonObject
                {
                    ["id"] = id, ["reference"] = (string?)customer["reference"], ["email"] = (string?)customer["email"],
                    ["first_name"] = (string?)customer["first_name"], ["last_name"] = (string?)customer["last_name"],
                };
                _customers[id] = stored;
                return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = stored.DeepClone() });
            }

            if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
            {
                var match = _subscriptions.Values.FirstOrDefault(s => (string?)s["reference"] == query["reference"]);
                return match is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = match.DeepClone() });
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                if (RejectSubscriptionWith is { } errors)
                {
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray(errors.Select(e => (JsonNode)e!).ToArray()) });
                }

                var sub = JsonNode.Parse(body!)!["subscription"]!.AsObject();
                var customerId = (int)sub["customer_id"]!;
                var product = Products.Single(p => p.Handle == (string?)sub["product_handle"]);
                var id = ++_nextId;
                var stored = new JsonObject
                {
                    ["id"] = id,
                    ["state"] = "active",
                    ["reference"] = (string?)sub["reference"],
                    ["currency"] = "USD",
                    ["product_price_in_cents"] = product.PriceInCents,
                    ["current_period_ends_at"] = "2027-01-12T00:00:00+00:00",
                    ["next_assessment_at"] = "2027-01-12T00:00:00+00:00",
                    ["activated_at"] = "2026-12-12T00:00:00+00:00",
                    ["payment_collection_method"] = (string?)sub["payment_collection_method"],
                    ["customer"] = _customers[customerId].DeepClone(),
                    ["product"] = new JsonObject
                    {
                        ["id"] = product.Id, ["handle"] = product.Handle, ["name"] = product.Name,
                        ["price_in_cents"] = product.PriceInCents, ["interval"] = 1, ["interval_unit"] = "month",
                    },
                };
                _subscriptions[id] = stored;

                if (DropConnectionAfterCreatingSubscription)
                {
                    throw new HttpRequestException("connection reset after the provider acted");
                }

                return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = stored.DeepClone() });
            }

            if (request.Method == HttpMethod.Get && path.StartsWith("/customers/", StringComparison.Ordinal) && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                var customerId = int.Parse(path.Split('/')[2]);
                var items = _subscriptions.Values
                    .Where(s => (int?)s["customer"]?["id"] == customerId)
                    .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() })
                    .ToArray();
                return Json(HttpStatusCode.OK, new JsonArray(items));
            }
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("unexpected route " + path) };
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) =>
        new(status) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };
}

/// <summary>A PublicApi host whose Maxio client talks to a <see cref="FakeMaxio"/>.</summary>
public sealed class FakeMaxioApplication : WebApplicationFactory<Program>
{
    public FakeMaxio Maxio { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "placeholder-not-a-real-key",
            ["Maxio:ProductFamilyHandle"] = "test-family",
            ["Maxio:BaseUrl"] = "https://maxio.invalid",
        }));
        builder.ConfigureTestServices(services =>
            services.AddHttpClient(MaxioBillingServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Maxio));
    }
}
