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
/// An in-memory stand-in for the Maxio API, reproducing the behaviour observed on a real site: unique
/// references (kept after cancellation), pagination, and rejection of paid plans with no card on file.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _lock = new();
    private long _nextId = 1000;

    public List<JsonObject> Products { get; } = new();
    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public List<string> Requests { get; } = new();
    public string? LastAuthorization { get; private set; }

    /// <summary>Lets a test answer a request itself, e.g. with an outage. Return null to proceed.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?> Intercept { get; set; } = _ => null;

    /// <summary>When set, the next subscription is created but its response is lost in transit.</summary>
    public bool LoseNextSubscriptionResponse { get; set; }

    public void AddProduct(string handle, string name, long priceInCents, bool requireCreditCard = false, bool archived = false) =>
        Products.Add(new JsonObject
        {
            ["handle"] = handle,
            ["name"] = name,
            ["price_in_cents"] = priceInCents,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["require_credit_card"] = requireCreditCard,
            ["archived_at"] = archived ? "2026-01-01T00:00:00+05:00" : null
        });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        await Task.Yield();

        lock (_lock)
        {
            Requests.Add($"{request.Method} {request.RequestUri}");
            LastAuthorization = request.Headers.Authorization?.ToString();

            var response = Intercept(request) ?? Handle(request, body);
            response.RequestMessage = request;
            return response;
        }
    }

    private HttpResponseMessage Handle(HttpRequestMessage request, JsonNode? body)
    {
        var path = request.RequestUri!.AbsolutePath.Replace("/maxio/", "/");
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);

        if (request.Method == HttpMethod.Post)
        {
            return path switch
            {
                "/customers.json" => CreateCustomer(body!["customer"]!.AsObject()),
                "/subscriptions.json" => CreateSubscription(body!["subscription"]!.AsObject()),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            };
        }

        if (path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
        {
            var customerId = long.Parse(path.Split('/')[2]);
            return Page("subscription", Subscriptions.Where(s => (long)s["customer_id"]! == customerId), query);
        }

        return path switch
        {
            "/site.json" => Reply(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["currency"] = "USD" } }),
            "/product_families/handle:test-family/products.json" => Page("product", Products, query),
            "/customers/lookup.json" => Lookup("customer", Customers, query["reference"]),
            "/subscriptions/lookup.json" => Lookup("subscription", Subscriptions, query["reference"]),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        };
    }

    private HttpResponseMessage CreateCustomer(JsonObject customer)
    {
        if (Customers.Any(c => (string)c["reference"]! == (string)customer["reference"]!))
        {
            return ReferenceTaken();
        }

        var created = (JsonObject)customer.DeepClone();
        created["id"] = _nextId++;
        Customers.Add(created);
        return Reply(HttpStatusCode.Created, new JsonObject { ["customer"] = created.DeepClone() });
    }

    private HttpResponseMessage CreateSubscription(JsonObject subscription)
    {
        if (Subscriptions.Any(s => (string)s["reference"]! == (string)subscription["reference"]!))
        {
            return ReferenceTaken();
        }

        var product = Products.Single(p => (string)p["handle"]! == (string)subscription["product_handle"]!);
        if ((string?)subscription["payment_collection_method"] != "remittance")
        {
            return Errors("No payment method was on file for the balance");
        }

        var created = AddSubscription((long)subscription["customer_id"]!, product, (string)subscription["reference"]!, "active");
        if (LoseNextSubscriptionResponse)
        {
            LoseNextSubscriptionResponse = false;
            throw new HttpRequestException("Connection reset");
        }

        return Reply(HttpStatusCode.Created, new JsonObject { ["subscription"] = created.DeepClone() });
    }

    public JsonObject AddSubscription(long customerId, JsonObject product, string reference, string state)
    {
        var created = new JsonObject
        {
            ["id"] = _nextId++,
            ["customer_id"] = customerId,
            ["reference"] = reference,
            ["state"] = state,
            ["currency"] = "USD",
            ["product_price_in_cents"] = (long)product["price_in_cents"]!,
            ["activated_at"] = "2026-12-31T13:05:31+05:00",
            ["current_period_ends_at"] = "2027-01-31T13:05:30+05:00",
            ["next_assessment_at"] = "2027-01-31T13:05:30+05:00",
            ["cancel_at_end_of_period"] = false,
            ["product"] = product.DeepClone()
        };
        Subscriptions.Add(created);
        return created;
    }

    private static HttpResponseMessage Page(string name, IEnumerable<JsonObject> items, System.Collections.Specialized.NameValueCollection query)
    {
        var page = int.Parse(query["page"] ?? "1");
        var perPage = int.Parse(query["per_page"] ?? "20");
        var results = items.Skip((page - 1) * perPage).Take(perPage).Select(i => (JsonNode)new JsonObject { [name] = i.DeepClone() });
        return Reply(HttpStatusCode.OK, new JsonArray(results.ToArray()));
    }

    private static HttpResponseMessage Lookup(string name, IEnumerable<JsonObject> items, string? reference)
    {
        var match = items.FirstOrDefault(i => (string)i["reference"]! == reference);
        return match is null
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : Reply(HttpStatusCode.OK, new JsonObject { [name] = match.DeepClone() });
    }

    private static HttpResponseMessage ReferenceTaken() => Errors("Reference: must be unique - that value has been taken.");

    public static HttpResponseMessage Errors(string message) =>
        Reply(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray(message) });

    private static HttpResponseMessage Reply(HttpStatusCode status, JsonNode body) =>
        new(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
}
