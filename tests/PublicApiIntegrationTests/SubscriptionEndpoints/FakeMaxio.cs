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
/// In-memory stand-in for the Maxio API that reproduces the behavior observed on a real site, notably that
/// references are unique, also among canceled subscriptions and records still being created.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    public const string ApiKey = "test-key";
    public const string BaseUrl = "https://billing.test/some/prefix";
    public const string Family = "test-family";

    private readonly object _lock = new();
    private readonly HashSet<string> _references = new();
    private long _nextId = 1000;

    public List<JsonObject> Products { get; } = new();
    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public List<HttpRequestMessage> Requests { get; } = new();

    /// <summary>Statuses to answer upcoming requests with instead of handling them.</summary>
    public Queue<HttpStatusCode> Failures { get; } = new();

    /// <summary>Processes the next subscription create, but answers with 502.</summary>
    public bool LoseNextCreateResponse { get; set; }

    public FakeMaxio()
    {
        AddProduct("gold", 29900);
        AddProduct("silver", 2900);
        AddProduct("card-only", 500, requireCreditCard: true);
        AddProduct("retired", 100, archivedAt: "2026-01-01T00:00:00-05:00");
    }

    public void AddProduct(string handle, long priceInCents, bool requireCreditCard = false, string? archivedAt = null) =>
        Products.Add(new JsonObject
        {
            ["id"] = _nextId++,
            ["name"] = $"The {handle} plan",
            ["handle"] = handle,
            ["description"] = null,
            ["price_in_cents"] = priceInCents,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["require_credit_card"] = requireCreditCard,
            ["archived_at"] = archivedAt
        });

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        lock (_lock)
        {
            Requests.Add(request);
            if (Failures.TryDequeue(out var failure))
            {
                return new HttpResponseMessage(failure) { RequestMessage = request };
            }
        }

        var expectedAuthorization = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{ApiKey}:x"));
        if (request.Headers.Authorization is not { Scheme: "Basic" } header || header.Parameter != expectedAuthorization)
        {
            return Respond(request, HttpStatusCode.Unauthorized, null);
        }

        var uri = request.RequestUri!;
        Assert(uri.AbsoluteUri.StartsWith(BaseUrl + "/"), $"unexpected address {uri}");
        var path = uri.AbsoluteUri[(BaseUrl.Length + 1)..].Split('?')[0];
        var query = HttpUtility.ParseQueryString(uri.Query);

        switch (request.Method.Method, path)
        {
            case ("GET", "site.json"):
                return Respond(request, HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["currency"] = "EUR" } });

            case ("GET", $"product_families/handle:{Family}/products.json"):
                var page = int.Parse(query["page"]!);
                var perPage = int.Parse(query["per_page"]!);
                return RespondWithList(request, "product", Products.Skip((page - 1) * perPage).Take(perPage));

            case ("GET", "customers/lookup.json"):
                return RespondWithMatch(request, "customer", Customers, query["reference"]);

            case ("GET", "subscriptions/lookup.json"):
                return RespondWithMatch(request, "subscription", Subscriptions, query["reference"]);

            case ("GET", _) when path.StartsWith("customers/") && path.EndsWith("/subscriptions.json"):
                var customerId = long.Parse(path.Split('/')[1]);
                lock (_lock)
                {
                    return RespondWithList(request, "subscription", Subscriptions.Where(s => (long)s["customer"]!["id"]! == customerId));
                }

            case ("POST", "customers.json"):
                return await CreateAsync(request, "customer", Customers, (JsonObject)body!["customer"]!);

            case ("POST", "subscriptions.json"):
                return await CreateSubscriptionAsync(request, (JsonObject)body!["subscription"]!);

            default:
                return Respond(request, HttpStatusCode.NotFound, null);
        }
    }

    private async Task<HttpResponseMessage> CreateSubscriptionAsync(HttpRequestMessage request, JsonObject input)
    {
        var product = Products.Single(p => (string?)p["handle"] == (string?)input["product_handle"]);
        if ((string?)input["payment_collection_method"] != "remittance")
        {
            return Reject(request, "No payment method was on file for the balance");
        }

        var response = await CreateAsync(request, "subscription", Subscriptions, new JsonObject
        {
            ["reference"] = (string?)input["reference"],
            ["state"] = "active",
            ["currency"] = "EUR",
            ["product_price_in_cents"] = (long)product["price_in_cents"]!,
            ["created_at"] = "2026-12-31T12:40:18+05:00",
            ["current_period_ends_at"] = "2027-01-31T12:40:18+05:00",
            ["next_assessment_at"] = "2027-01-31T12:40:18+05:00",
            ["cancel_at_end_of_period"] = false,
            ["product"] = product.DeepClone(),
            ["customer"] = new JsonObject { ["id"] = (long)input["customer_id"]! }
        });

        if (LoseNextCreateResponse)
        {
            LoseNextCreateResponse = false;
            return Respond(request, HttpStatusCode.BadGateway, null);
        }
        return response;
    }

    private async Task<HttpResponseMessage> CreateAsync(HttpRequestMessage request, string type, List<JsonObject> records, JsonObject record)
    {
        lock (_lock)
        {
            if (!_references.Add($"{type}/{record["reference"]}"))
            {
                return Reject(request, "Reference: must be unique - that value has been taken.");
            }
        }

        await Task.Delay(50); // the reference is taken before the record can be read
        lock (_lock)
        {
            record = (JsonObject)record.DeepClone();
            record["id"] = _nextId++;
            records.Add(record);
            return Respond(request, HttpStatusCode.Created, new JsonObject { [type] = record.DeepClone() });
        }
    }

    private HttpResponseMessage RespondWithMatch(HttpRequestMessage request, string type, List<JsonObject> records, string? reference)
    {
        lock (_lock)
        {
            var match = records.SingleOrDefault(r => (string?)r["reference"] == reference);
            return match is null
                ? Respond(request, HttpStatusCode.NotFound, null)
                : Respond(request, HttpStatusCode.OK, new JsonObject { [type] = match.DeepClone() });
        }
    }

    private static HttpResponseMessage RespondWithList(HttpRequestMessage request, string type, IEnumerable<JsonObject> records) =>
        Respond(request, HttpStatusCode.OK, new JsonArray(records.Select(r => (JsonNode)new JsonObject { [type] = r.DeepClone() }).ToArray()));

    private static HttpResponseMessage Reject(HttpRequestMessage request, string error) =>
        Respond(request, HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray(error) });

    private static HttpResponseMessage Respond(HttpRequestMessage request, HttpStatusCode status, JsonNode? body) =>
        new(status) { RequestMessage = request, Content = new StringContent(body?.ToJsonString() ?? "", Encoding.UTF8, "application/json") };

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
