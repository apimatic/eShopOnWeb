using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// A stateful stand-in for the Maxio API behind the SDK's own HttpClient: customers are unique per reference,
/// subscriptions are created and listed per customer. Knobs inject the failures the integration must survive.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private int _nextCustomerId = 1000;
    private int _nextSubscriptionId = 5000;

    public string FamilyHandle { get; set; } = "test-family";
    public bool? RelationshipInvoicingEnabled { get; set; } = true;
    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();

    // Observations
    public List<string> Requests { get; } = new();
    public List<Uri> RequestUris { get; } = new();
    public List<JsonObject> CustomerCreateBodies { get; } = new();
    public List<JsonObject> SubscriptionCreateBodies { get; } = new();

    // Failure knobs
    /// <summary>Delay before a subscription create is answered — widens the race window.</summary>
    public TimeSpan SubscriptionCreateDelay { get; set; } = TimeSpan.Zero;
    /// <summary>Create the subscription, then drop the connection instead of answering (this many times).</summary>
    public int DropConnectionAfterSubscriptionCreate { get; set; }
    /// <summary>Answer this many customer lookups with 404 even when the customer exists (another instance raced us).</summary>
    public int HideCustomerOnLookups { get; set; }
    /// <summary>Refuse every subscription create with 422 and these messages.</summary>
    public string[]? RejectSubscriptionCreateWith { get; set; }
    /// <summary>Answer subscription creates with this status (no record created).</summary>
    public HttpStatusCode? SubscriptionCreateStatus { get; set; }

    public int CountRequests(string prefix)
    {
        lock (_gate)
        {
            return Requests.Count(r => r.StartsWith(prefix, StringComparison.Ordinal));
        }
    }

    public JsonObject SeedCustomer(string reference)
    {
        lock (_gate)
        {
            var customer = new JsonObject { ["id"] = _nextCustomerId++, ["reference"] = reference, ["email"] = "seed@example.com", ["first_name"] = "Seed", ["last_name"] = "User" };
            Customers.Add(customer);
            return customer;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_gate)
        {
            Requests.Add($"{request.Method} {path}");
            RequestUris.Add(request.RequestUri);
        }

        if (request.Method == HttpMethod.Get && path == "/site.json")
        {
            return Json(HttpStatusCode.OK, new JsonObject
            {
                ["site"] = new JsonObject { ["id"] = 1, ["subdomain"] = "test-site", ["currency"] = "USD", ["relationship_invoicing_enabled"] = RelationshipInvoicingEnabled },
            });
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/product_families/", StringComparison.Ordinal) && path.EndsWith("/products.json", StringComparison.Ordinal))
        {
            var familyId = Uri.UnescapeDataString(path["/product_families/".Length..^"/products.json".Length]);
            if (familyId != "handle:" + FamilyHandle)
            {
                return Text(HttpStatusCode.NotFound, "\"Not Found\"");
            }

            var page = int.Parse(HttpUtility.ParseQueryString(request.RequestUri.Query)["page"] ?? "1");
            var products = page > 1 ? new JsonArray() : new JsonArray(
                Product(1, "basic-plan", "Basic Plan", 2900, archived: false),
                Product(2, "eshop-pro", "Pro Plan", 29900, archived: false),
                Product(3, "old-plan", "Old Plan", 999, archived: true));
            return Json(HttpStatusCode.OK, products);
        }

        if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            var reference = HttpUtility.ParseQueryString(request.RequestUri.Query)["reference"];
            lock (_gate)
            {
                var found = Customers.FirstOrDefault(c => (string?)c["reference"] == reference);
                if (found is not null && HideCustomerOnLookups > 0)
                {
                    HideCustomerOnLookups--;
                    found = null;
                }

                return found is null
                    ? Text(HttpStatusCode.NotFound, "")
                    : Json(HttpStatusCode.OK, new JsonObject { ["customer"] = found.DeepClone() });
            }
        }

        if (request.Method == HttpMethod.Post && path == "/customers.json")
        {
            var input = JsonNode.Parse(body!)!["customer"]!.AsObject();
            lock (_gate)
            {
                CustomerCreateBodies.Add(input);
                var reference = (string?)input["reference"];
                if (reference is not null && Customers.Any(c => (string?)c["reference"] == reference))
                {
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });
                }

                var customer = new JsonObject
                {
                    ["id"] = _nextCustomerId++,
                    ["reference"] = reference,
                    ["email"] = (string?)input["email"],
                    ["first_name"] = (string?)input["first_name"],
                    ["last_name"] = (string?)input["last_name"],
                };
                Customers.Add(customer);
                return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = customer.DeepClone() });
            }
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/customers/", StringComparison.Ordinal) && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
        {
            var customerId = int.Parse(path["/customers/".Length..^"/subscriptions.json".Length]);
            lock (_gate)
            {
                var rows = new JsonArray(Subscriptions
                    .Where(s => (int)s["customer"]!["id"]! == customerId)
                    .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() })
                    .ToArray());
                return Json(HttpStatusCode.OK, rows);
            }
        }

        if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            var input = JsonNode.Parse(body!)!["subscription"]!.AsObject();
            lock (_gate)
            {
                SubscriptionCreateBodies.Add(input);
            }

            if (SubscriptionCreateDelay > TimeSpan.Zero)
            {
                await Task.Delay(SubscriptionCreateDelay, cancellationToken);
            }

            if (RejectSubscriptionCreateWith is { } messages)
            {
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray(messages.Select(m => (JsonNode)JsonValue.Create(m)!).ToArray()) });
            }

            if (SubscriptionCreateStatus is { } status)
            {
                return Text(status, "{\"errors\":[\"Internal error\"]}");
            }

            JsonObject subscription;
            bool drop;
            lock (_gate)
            {
                var handle = (string)input["product_handle"]!;
                var customerId = (int)input["customer_id"]!;
                var customer = Customers.Single(c => (int)c["id"]! == customerId);
                var product = Product(handle == "eshop-pro" ? 2 : 1, handle, handle == "eshop-pro" ? "Pro Plan" : "Basic Plan", handle == "eshop-pro" ? 29900 : 2900, archived: false)["product"]!.DeepClone();
                subscription = new JsonObject
                {
                    ["id"] = _nextSubscriptionId++,
                    ["state"] = "active",
                    ["product_price_in_cents"] = (long)product["price_in_cents"]!,
                    ["currency"] = "USD",
                    ["current_period_started_at"] = "2026-12-12T10:00:00-05:00",
                    ["current_period_ends_at"] = "2027-01-12T10:00:00-05:00",
                    ["next_assessment_at"] = "2027-01-12T10:00:00-05:00",
                    ["created_at"] = DateTimeOffset.UtcNow.ToString("O"),
                    ["product"] = product,
                    ["customer"] = customer.DeepClone(),
                };
                Subscriptions.Add(subscription);
                drop = DropConnectionAfterSubscriptionCreate > 0;
                if (drop)
                {
                    DropConnectionAfterSubscriptionCreate--;
                }
            }

            if (drop)
            {
                throw new HttpRequestException("The connection was reset after the request was sent.");
            }

            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = subscription.DeepClone() });
        }

        return Text(HttpStatusCode.NotFound, "");
    }

    private JsonObject Product(int id, string handle, string name, long priceInCents, bool archived) => new()
    {
        ["product"] = new JsonObject
        {
            ["id"] = id,
            ["handle"] = handle,
            ["name"] = name,
            ["price_in_cents"] = priceInCents,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["archived_at"] = archived ? "2026-01-01T00:00:00-05:00" : null,
            ["product_family"] = new JsonObject { ["id"] = 77, ["handle"] = FamilyHandle, ["name"] = "Family" },
        },
    };

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) => new(status)
    {
        Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Text(HttpStatusCode status, string text) => new(status)
    {
        Content = new StringContent(text, Encoding.UTF8, "application/json"),
    };
}
