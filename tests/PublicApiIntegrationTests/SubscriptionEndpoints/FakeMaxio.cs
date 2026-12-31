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
using System.Web;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// An in-memory stand-in for the Maxio API, reproducing the behavior observed on a real sandbox site:
/// unique references that outlive cancellation, bodiless 404s, and card enforcement on signup.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _sync = new();

    public string ProductFamilyHandle { get; init; } = "test-family";
    public List<JsonObject> Products { get; } = new();
    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();

    /// <summary>Every request received, and the body of every subscription signup.</summary>
    public List<HttpRequestMessage> Requests { get; } = new();
    public List<JsonObject> Signups { get; } = new();

    public bool IsDown { get; set; }

    /// <summary>When set, that many reads of a customer's subscriptions pass before all of them become active.</summary>
    public int PendingReads { get; set; }

    /// <summary>Process the next signup, but answer 500 as if the response had been lost.</summary>
    public bool LoseNextSignupResponse { get; set; }

    /// <summary>Hold signups back until this many have arrived, so that they truly race.</summary>
    public Barrier? SignupBarrier { get; set; }

    public FakeMaxio AddProduct(string handle, long priceInCents, bool requireCreditCard = false)
    {
        Products.Add(new JsonObject
        {
            ["id"] = Products.Count + 1,
            ["handle"] = handle,
            ["name"] = $"Name of {handle}",
            ["description"] = null,
            ["price_in_cents"] = priceInCents,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["require_credit_card"] = requireCreditCard
        });
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken))!.AsObject();
        var path = request.RequestUri!.AbsolutePath;

        if (path.EndsWith("/subscriptions.json") && request.Method == HttpMethod.Post && SignupBarrier is not null)
        {
            await Task.Run(() => SignupBarrier.SignalAndWait(TimeSpan.FromSeconds(10)), cancellationToken);
        }

        lock (_sync)
        {
            Requests.Add(request);
            return IsDown ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : Handle(request, path, body);
        }
    }

    private HttpResponseMessage Handle(HttpRequestMessage request, string path, JsonObject? body)
    {
        var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
        var resource = Uri.UnescapeDataString(path[(path.LastIndexOf("/api-root/", StringComparison.Ordinal) is var i and >= 0 ? i + 10 : 1)..]);

        if (request.Method == HttpMethod.Get)
        {
            if (resource == "site.json")
            {
                return Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["currency"] = "EUR" } });
            }

            if (resource == $"product_families/handle:{ProductFamilyHandle}/products.json")
            {
                return Page(Products, "product", query);
            }

            if (resource == "customers/lookup.json")
            {
                var customer = Customers.FirstOrDefault(c => (string?)c["reference"] == query["reference"]);
                return customer is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Json(HttpStatusCode.OK, new JsonObject { ["customer"] = customer.DeepClone() });
            }

            if (resource.StartsWith("customers/") && resource.EndsWith("/subscriptions.json"))
            {
                var customerId = long.Parse(resource.Split('/')[1]);
                if (PendingReads > 0 && --PendingReads == 0)
                {
                    Subscriptions.ForEach(s => s["state"] = "active");
                }
                return Page(Subscriptions.Where(s => (long)s["customer"]!["id"]! == customerId), "subscription", query);
            }
        }
        else if (resource == "customers.json")
        {
            return CreateCustomer(body!["customer"]!.AsObject());
        }
        else if (resource == "subscriptions.json")
        {
            var response = CreateSubscription(body!["subscription"]!.AsObject());
            if (LoseNextSignupResponse)
            {
                LoseNextSignupResponse = false;
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }
            return response;
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private HttpResponseMessage CreateCustomer(JsonObject customer)
    {
        if (Customers.Any(c => (string?)c["reference"] == (string?)customer["reference"]))
        {
            return Rejected("Reference: must be unique - that value has been taken.");
        }

        var created = customer.DeepClone().AsObject();
        created["id"] = 1000L + Customers.Count;
        Customers.Add(created);
        return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = created.DeepClone() });
    }

    private HttpResponseMessage CreateSubscription(JsonObject signup)
    {
        Signups.Add(signup);

        if (Subscriptions.Any(s => (string?)s["reference"] == (string?)signup["reference"]))
        {
            return Rejected("Reference: must be unique - that value has been taken.");
        }

        var product = Products.Single(p => (string?)p["handle"] == (string?)signup["product_handle"]);
        if ((string?)signup["payment_collection_method"] != "remittance")
        {
            return Rejected((bool)product["require_credit_card"]!
                ? "Payment profile: cannot be blank."
                : "No payment method was on file for the balance");
        }

        var created = new JsonObject
        {
            ["id"] = 5000L + Subscriptions.Count,
            ["state"] = "active",
            ["reference"] = (string?)signup["reference"],
            ["product_price_in_cents"] = (long)product["price_in_cents"]!,
            ["currency"] = "EUR",
            ["next_assessment_at"] = "2027-01-31T16:04:44+05:00",
            ["current_period_ends_at"] = "2027-01-31T16:04:44+05:00",
            ["created_at"] = DateTimeOffset.UtcNow.AddSeconds(Subscriptions.Count).ToString("O"),
            ["cancel_at_end_of_period"] = false,
            ["product"] = product.DeepClone(),
            ["customer"] = Customers.Single(c => (string?)c["reference"] == (string?)signup["customer_reference"]).DeepClone()
        };
        Subscriptions.Add(created);
        return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = created.DeepClone() });
    }

    private static HttpResponseMessage Page(IEnumerable<JsonObject> items, string envelope, System.Collections.Specialized.NameValueCollection query)
    {
        var page = int.Parse(query["page"] ?? "1");
        var perPage = Math.Min(int.Parse(query["per_page"] ?? "20"), 200);
        var nodes = items.Skip((page - 1) * perPage).Take(perPage).Select(n => (JsonNode)new JsonObject { [envelope] = n.DeepClone() });
        return Json(HttpStatusCode.OK, new JsonArray(nodes.ToArray()));
    }

    private static HttpResponseMessage Rejected(string error)
        => Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray(error) });

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body)
        => new(status) { Content = new StringContent(body.ToJsonString(new JsonSerializerOptions()), Encoding.UTF8, "application/json") };
}
