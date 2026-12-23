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

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// A stand-in for a Maxio Advanced Billing site, plugged in underneath the real gateway. It implements the
/// five calls the integration makes, with Maxio's observable rules: one customer per reference, and a
/// uniqueness token that is refused (409) when presented twice.
/// </summary>
public sealed class FakeMaxioHandler : HttpMessageHandler
{
    public const string ProductFamilyHandle = "test-plans";

    private readonly object _sync = new();
    private readonly HashSet<string> _tokens = new();
    private long _nextId = 5000;

    public List<JsonObject> Products { get; } = new()
    {
        Product(101, "eshop-pro", "Pro Plan", 29900),
        Product(102, "basic-plan", "Basic Plan", 2900),
        Product(103, "needs-card", "Card Plan", 999, requireCreditCard: true)
    };

    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public List<(HttpMethod Method, string PathAndQuery, string Host, string? Authorization, string? Body)> Requests { get; } = new();

    /// <summary>When set, every call is answered with this status instead.</summary>
    public HttpStatusCode? FailWith { get; set; }

    /// <summary>Time taken to create a subscription, to widen race windows.</summary>
    public TimeSpan CreateSubscriptionDelay { get; set; } = TimeSpan.Zero;

    public void Reset()
    {
        lock (_sync)
        {
            Customers.Clear();
            Subscriptions.Clear();
            Requests.Clear();
            _tokens.Clear();
            FailWith = null;
            CreateSubscriptionDelay = TimeSpan.Zero;
        }
    }

    public int CountRequests(HttpMethod method, string path)
    {
        lock (_sync)
        {
            return Requests.Count(r => r.Method == method && r.PathAndQuery.Split('?')[0] == path);
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = request.RequestUri!.AbsolutePath;
        lock (_sync)
        {
            Requests.Add((request.Method, request.RequestUri.PathAndQuery, request.RequestUri.Host, request.Headers.Authorization?.ToString(), body));
        }

        if (FailWith is { } failure)
        {
            return new HttpResponseMessage(failure);
        }

        if (request.Method == HttpMethod.Get && path == $"/product_families/handle:{ProductFamilyHandle}/products.json")
        {
            return Json(HttpStatusCode.OK, new JsonArray(Products.Select(p => Wrap("product", p)).ToArray()));
        }

        if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            var reference = Uri.UnescapeDataString(request.RequestUri.Query.Replace("?reference=", string.Empty));
            lock (_sync)
            {
                var customer = Customers.FirstOrDefault(c => (string?)c["reference"] == reference);
                return customer is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(HttpStatusCode.OK, Wrap("customer", customer));
            }
        }

        if (request.Method == HttpMethod.Post && path == "/customers.json")
        {
            var input = JsonNode.Parse(body!)!["customer"]!;
            lock (_sync)
            {
                if (Customers.Any(c => (string?)c["reference"] == (string?)input["reference"]))
                {
                    return Errors(HttpStatusCode.UnprocessableEntity, "Reference: must be unique - that value has been taken.");
                }

                var customer = new JsonObject
                {
                    ["id"] = _nextId++,
                    ["first_name"] = (string?)input["first_name"],
                    ["last_name"] = (string?)input["last_name"],
                    ["email"] = (string?)input["email"],
                    ["reference"] = (string?)input["reference"]
                };
                Customers.Add(customer);
                return Json(HttpStatusCode.Created, Wrap("customer", customer));
            }
        }

        var segments = path.Trim('/').Split('/');
        if (request.Method == HttpMethod.Get && segments.Length == 3 && segments[0] == "customers" && segments[2] == "subscriptions.json")
        {
            var customerId = long.Parse(segments[1]);
            lock (_sync)
            {
                return Json(HttpStatusCode.OK, new JsonArray(Subscriptions
                    .Where(s => (long)s["customer"]!["id"]! == customerId)
                    .Select(s => Wrap("subscription", s)).ToArray()));
            }
        }

        if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            var root = JsonNode.Parse(body!)!;
            var input = root["subscription"]!;
            lock (_sync)
            {
                if (!_tokens.Add((string)root["uniqueness_token"]!))
                {
                    return Errors(HttpStatusCode.Conflict, "DuplicatePrevention::DuplicateSubmissionError");
                }
            }

            if (CreateSubscriptionDelay > TimeSpan.Zero)
            {
                await Task.Delay(CreateSubscriptionDelay, cancellationToken);
            }

            lock (_sync)
            {
                var product = Products.FirstOrDefault(p => (string?)p["handle"] == (string?)input["product_handle"]);
                var customer = Customers.FirstOrDefault(c => (long)c["id"]! == (long)input["customer_id"]!);
                if (product is null || customer is null)
                {
                    return Errors(HttpStatusCode.UnprocessableEntity, "A Customer must be specified for the subscription to be valid.");
                }

                var now = DateTimeOffset.UtcNow;
                var subscription = new JsonObject
                {
                    ["id"] = _nextId++,
                    ["state"] = "active",
                    ["product_price_in_cents"] = (long)product["price_in_cents"]!,
                    ["currency"] = "USD",
                    ["next_assessment_at"] = now.AddMonths(1).ToString("O"),
                    ["current_period_started_at"] = now.ToString("O"),
                    ["current_period_ends_at"] = now.AddMonths(1).ToString("O"),
                    ["activated_at"] = now.ToString("O"),
                    ["created_at"] = now.ToString("O"),
                    ["canceled_at"] = null,
                    ["payment_collection_method"] = (string?)input["payment_collection_method"],
                    ["customer"] = customer.DeepClone(),
                    ["product"] = product.DeepClone()
                };
                Subscriptions.Add(subscription);
                return Json(HttpStatusCode.Created, Wrap("subscription", subscription));
            }
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static JsonObject Product(long id, string handle, string name, long priceInCents, bool requireCreditCard = false) => new()
    {
        ["id"] = id,
        ["name"] = name,
        ["handle"] = handle,
        ["description"] = null,
        ["price_in_cents"] = priceInCents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["archived_at"] = null,
        ["require_credit_card"] = requireCreditCard,
        ["product_family"] = new JsonObject { ["id"] = 1, ["handle"] = ProductFamilyHandle }
    };

    private static JsonObject Wrap(string name, JsonObject value) => new() { [name] = value.DeepClone() };

    private static HttpResponseMessage Errors(HttpStatusCode statusCode, params string[] errors) =>
        Json(statusCode, new JsonObject { ["errors"] = new JsonArray(errors.Select(e => (JsonNode)JsonValue.Create(e)!).ToArray()) });

    private static HttpResponseMessage Json(HttpStatusCode statusCode, JsonNode body) =>
        new(statusCode) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
}
