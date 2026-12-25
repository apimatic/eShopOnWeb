using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models.Enums;

namespace MaxioAdvancedBilling.Models;

public record Product
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("id")]
    public int? Id { get; init; }

    /// <summary>
    /// The product name
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    /// <summary>
    /// The product API handle
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("handle")]
    public string? Handle { get; init; }

    /// <summary>
    /// The product description
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("description")]
    public string? Description { get; init; }

    /// <summary>
    /// E.g., Internal ID or SKU Number
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("accounting_code")]
    public string? AccountingCode { get; init; }

    /// <summary>
    /// Deprecated value that can be ignored unless you have legacy hosted pages. For Public Signup Page users, read this attribute from under the signup page.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("request_credit_card")]
    public bool? RequestCreditCard { get; init; }

    /// <summary>
    /// A numerical interval for the length a subscription to this product will run before it expires. See the description of interval for a description of how this value is coupled with an interval unit to calculate the full interval.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("expiration_interval")]
    public int? ExpirationInterval { get; init; }

    /// <summary>
    /// A string representing the expiration interval unit for this product, either month, day or never
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("expiration_interval_unit")]
    public ExpirationIntervalUnit? ExpirationIntervalUnit { get; init; }

    /// <summary>
    /// Timestamp indicating when this product was created
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("created_at")]
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>
    /// Timestamp indicating when this product was last updated
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("updated_at")]
    public DateTimeOffset? UpdatedAt { get; init; }

    /// <summary>
    /// The product price, in integer cents
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("price_in_cents")]
    public long? PriceInCents { get; init; }

    /// <summary>
    /// The numerical interval. e.g., an interval of ‘30’ coupled with an interval_unit of day would mean this product would renew every 30 days.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("interval")]
    public int? Interval { get; init; }

    /// <summary>
    /// A string representing the interval unit for this product, either month or day
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("interval_unit")]
    public IntervalUnit? IntervalUnit { get; init; }

    /// <summary>
    /// The up front charge you have specified.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("initial_charge_in_cents")]
    public long? InitialChargeInCents { get; init; }

    /// <summary>
    /// The price of the trial period for a subscription to this product, in integer cents.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("trial_price_in_cents")]
    public long? TrialPriceInCents { get; init; }

    /// <summary>
    /// A numerical interval for the length of the trial period of a subscription to this product. See the description of interval for a description of how this value is coupled with an interval unit to calculate the full interval.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("trial_interval")]
    public int? TrialInterval { get; init; }

    /// <summary>
    /// A string representing the trial interval unit for this product, either month or day
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("trial_interval_unit")]
    public IntervalUnit? TrialIntervalUnit { get; init; }

    /// <summary>
    /// Timestamp indicating when this product was archived
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("archived_at")]
    public DateTimeOffset? ArchivedAt { get; init; }

    /// <summary>
    /// Boolean that controls whether a payment profile is required to be entered for customers wishing to sign up on this product.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("require_credit_card")]
    public bool? RequireCreditCard { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("return_params")]
    public string? ReturnParams { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("taxable")]
    public bool? Taxable { get; init; }

    /// <summary>
    /// The url to which a customer will be returned after a successful account update
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("update_return_url")]
    public string? UpdateReturnUrl { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("initial_charge_after_trial")]
    public bool? InitialChargeAfterTrial { get; init; }

    /// <summary>
    /// The version of the product
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("version_number")]
    public int? VersionNumber { get; init; }

    /// <summary>
    /// The parameters will append to the url after a successful account update. See <see href="https://help.chargify.com/products/product-editing.html#return-parameters-after-account-update">help documentation</see>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("update_return_params")]
    public string? UpdateReturnParams { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("product_family")]
    public ProductFamily? ProductFamily { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("public_signup_pages")]
    public IReadOnlyList<PublicSignupPage>? PublicSignupPages { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("product_price_point_name")]
    public string? ProductPricePointName { get; init; }

    /// <summary>
    /// A boolean indicating whether to request a billing address on any Self-Service Pages that are used by subscribers of this product.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("request_billing_address")]
    public bool? RequestBillingAddress { get; init; }

    /// <summary>
    /// A boolean indicating whether a billing address is required to add a payment profile, especially at signup.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("require_billing_address")]
    public bool? RequireBillingAddress { get; init; }

    /// <summary>
    /// A boolean indicating whether a shipping address is required for the customer, especially at signup.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("require_shipping_address")]
    public bool? RequireShippingAddress { get; init; }

    /// <summary>
    /// A string representing the tax code related to the product type. This is especially important when using AvaTax to tax based on locale. This attribute has a max length of 25 characters.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("tax_code")]
    public string? TaxCode { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("default_product_price_point_id")]
    public int? DefaultProductPricePointId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("use_site_exchange_rate")]
    public bool? UseSiteExchangeRate { get; init; }

    /// <summary>
    /// One of the following: Business Software, Consumer Software, Digital Services, Physical Goods, Other
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("item_category")]
    public string? ItemCategory { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("product_price_point_id")]
    public int? ProductPricePointId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("product_price_point_handle")]
    public string? ProductPricePointHandle { get; init; }

    /// <summary>
    /// (Optional) Custom UNSPSC commodity code for Level 3/CEDP payment data. When set, this value is sent as the commodity code on invoice line items for this product instead of the default derived from item_category.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("unspsc_code")]
    public string? UnspscCode { get; init; }

    /// <summary>
    /// The active feature catalog items attached to this product. Present only when the request includes <c>include_features=true</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("features")]
    public IReadOnlyList<FeatureCatalogItem>? Features { get; init; }

    [JsonExtensionData]
    public AdditionalProperties AdditionalProperties { get; init; } = [];

    public virtual bool Equals(Product? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return Id.ValueEquals(other.Id)
            && Name.ValueEquals(other.Name)
            && Handle.ValueEquals(other.Handle)
            && Description.ValueEquals(other.Description)
            && AccountingCode.ValueEquals(other.AccountingCode)
            && RequestCreditCard.ValueEquals(other.RequestCreditCard)
            && ExpirationInterval.ValueEquals(other.ExpirationInterval)
            && ExpirationIntervalUnit.ValueEquals(other.ExpirationIntervalUnit)
            && CreatedAt.ValueEquals(other.CreatedAt)
            && UpdatedAt.ValueEquals(other.UpdatedAt)
            && PriceInCents.ValueEquals(other.PriceInCents)
            && Interval.ValueEquals(other.Interval)
            && IntervalUnit.ValueEquals(other.IntervalUnit)
            && InitialChargeInCents.ValueEquals(other.InitialChargeInCents)
            && TrialPriceInCents.ValueEquals(other.TrialPriceInCents)
            && TrialInterval.ValueEquals(other.TrialInterval)
            && TrialIntervalUnit.ValueEquals(other.TrialIntervalUnit)
            && ArchivedAt.ValueEquals(other.ArchivedAt)
            && RequireCreditCard.ValueEquals(other.RequireCreditCard)
            && ReturnParams.ValueEquals(other.ReturnParams)
            && Taxable.ValueEquals(other.Taxable)
            && UpdateReturnUrl.ValueEquals(other.UpdateReturnUrl)
            && InitialChargeAfterTrial.ValueEquals(other.InitialChargeAfterTrial)
            && VersionNumber.ValueEquals(other.VersionNumber)
            && UpdateReturnParams.ValueEquals(other.UpdateReturnParams)
            && ProductFamily.ValueEquals(other.ProductFamily)
            && PublicSignupPages.ValueEquals(other.PublicSignupPages)
            && ProductPricePointName.ValueEquals(other.ProductPricePointName)
            && RequestBillingAddress.ValueEquals(other.RequestBillingAddress)
            && RequireBillingAddress.ValueEquals(other.RequireBillingAddress)
            && RequireShippingAddress.ValueEquals(other.RequireShippingAddress)
            && TaxCode.ValueEquals(other.TaxCode)
            && DefaultProductPricePointId.ValueEquals(other.DefaultProductPricePointId)
            && UseSiteExchangeRate.ValueEquals(other.UseSiteExchangeRate)
            && ItemCategory.ValueEquals(other.ItemCategory)
            && ProductPricePointId.ValueEquals(other.ProductPricePointId)
            && ProductPricePointHandle.ValueEquals(other.ProductPricePointHandle)
            && UnspscCode.ValueEquals(other.UnspscCode)
            && Features.ValueEquals(other.Features)
            && AdditionalProperties.ValueEquals(other.AdditionalProperties);
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);
        hash.AddValue(Id);
        hash.AddValue(Name);
        hash.AddValue(Handle);
        hash.AddValue(Description);
        hash.AddValue(AccountingCode);
        hash.AddValue(RequestCreditCard);
        hash.AddValue(ExpirationInterval);
        hash.AddValue(ExpirationIntervalUnit);
        hash.AddValue(CreatedAt);
        hash.AddValue(UpdatedAt);
        hash.AddValue(PriceInCents);
        hash.AddValue(Interval);
        hash.AddValue(IntervalUnit);
        hash.AddValue(InitialChargeInCents);
        hash.AddValue(TrialPriceInCents);
        hash.AddValue(TrialInterval);
        hash.AddValue(TrialIntervalUnit);
        hash.AddValue(ArchivedAt);
        hash.AddValue(RequireCreditCard);
        hash.AddValue(ReturnParams);
        hash.AddValue(Taxable);
        hash.AddValue(UpdateReturnUrl);
        hash.AddValue(InitialChargeAfterTrial);
        hash.AddValue(VersionNumber);
        hash.AddValue(UpdateReturnParams);
        hash.AddValue(ProductFamily);
        hash.AddValue(PublicSignupPages);
        hash.AddValue(ProductPricePointName);
        hash.AddValue(RequestBillingAddress);
        hash.AddValue(RequireBillingAddress);
        hash.AddValue(RequireShippingAddress);
        hash.AddValue(TaxCode);
        hash.AddValue(DefaultProductPricePointId);
        hash.AddValue(UseSiteExchangeRate);
        hash.AddValue(ItemCategory);
        hash.AddValue(ProductPricePointId);
        hash.AddValue(ProductPricePointHandle);
        hash.AddValue(UnspscCode);
        hash.AddValue(Features);
        hash.AddValue(AdditionalProperties);

        return hash.ToHashCode();
    }
}
