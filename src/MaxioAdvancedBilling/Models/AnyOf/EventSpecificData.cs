using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Models.AnyOf;

/// <summary>
/// The schema varies based on the event key. The key-to-event data mapping is as follows:
/// <para>
/// * <c>subscription_product_change</c>, <c>subscription_product_change_scheduled</c> - SubscriptionProductChange
/// * <c>subscription_state_change</c> - SubscriptionStateChange
/// * <c>signup_success</c>, <c>delayed_signup_creation_success</c>, <c>payment_success</c>, <c>payment_failure</c>, <c>renewal_success</c>, <c>renewal_failure</c>, <c>chargeback_lost</c>, <c>chargeback_accepted</c>, <c>chargeback_closed</c> - PaymentRelatedEvents
/// * <c>refund_success</c> - RefundSuccess
/// * <c>component_allocation_change</c> - ComponentAllocationChange
/// * <c>metered_usage</c> - MeteredUsage
/// * <c>prepaid_usage</c> - PrepaidUsage
/// * <c>dunning_step_reached</c> - DunningStepReached
/// * <c>invoice_issued</c> - InvoiceIssued
/// * <c>pending_cancellation_change</c> - PendingCancellationChange
/// * <c>prepaid_subscription_balance_changed</c> - PrepaidSubscriptionBalanceChanged
/// * <c>subscription_group_signup_success</c> and <c>subscription_group_signup_failure</c> - SubscriptionGroupSignupEventData
/// * <c>proforma_invoice_issued</c> - ProformaInvoiceIssued
/// * <c>subscription_prepayment_account_balance_changed</c> - PrepaymentAccountBalanceChanged
/// * <c>payment_collection_method_changed</c> - PaymentCollectionMethodChanged
/// * <c>subscription_service_credit_account_balance_changed</c> - CreditAccountBalanceChanged
/// * <c>item_price_point_changed</c> - ItemPricePointChanged
/// * <c>custom_field_value_change</c> - CustomFieldValueChange
/// * <c>chjs_tokenization_success</c> - ChjsTokenizationSuccess
/// * <c>chjs_tokenization_failure</c> - ChjsTokenizationFailure
/// * The rest, that is <c>delayed_signup_creation_failure</c>, <c>billing_date_change</c>, <c>expiration_date_change</c>, <c>expiring_card</c>,
/// <c>customer_update</c>, <c>customer_create</c>, <c>customer_delete</c>, <c>upgrade_downgrade_success</c>, <c>upgrade_downgrade_failure</c>,
/// <c>statement_closed</c>, <c>statement_settled</c>, <c>subscription_card_update</c>, <c>subscription_group_card_update</c>,
/// <c>subscription_bank_account_update</c>, <c>refund_failure</c>, <c>upcoming_renewal_notice</c>, <c>trial_end_notice</c>,
/// <c>direct_debit_payment_paid_out</c>, <c>direct_debit_payment_rejected</c>, <c>direct_debit_payment_pending</c>, <c>pending_payment_created</c>,
/// <c>pending_payment_failed</c>, <c>pending_payment_completed</c>,  don't have event_specific_data defined,
/// <c>renewal_success_recreated</c>, <c>renewal_failure_recreated</c>, <c>payment_success_recreated</c>, <c>payment_failure_recreated</c>,
/// <c>subscription_deletion</c>, <c>subscription_group_bank_account_update</c>, <c>subscription_paypal_account_update</c>, <c>subscription_group_paypal_account_update</c>,
/// <c>subscription_customer_change</c>, <c>account_transaction_changed</c>, <c>go_cardless_payment_paid_out</c>, <c>go_cardless_payment_rejected</c>,
/// <c>go_cardless_payment_pending</c>, <c>stripe_direct_debit_payment_paid_out</c>, <c>stripe_direct_debit_payment_rejected</c>, <c>stripe_direct_debit_payment_pending</c>,
/// <c>maxio_payments_direct_debit_payment_paid_out</c>, <c>maxio_payments_direct_debit_payment_rejected</c>, <c>maxio_payments_direct_debit_payment_pending</c>,
/// <c>invoice_in_collections_canceled</c>, <c>subscription_added_to_group</c>, <c>subscription_removed_from_group</c>, <c>chargeback_opened</c>, <c>chargeback_lost</c>,
/// <c>chargeback_accepted</c>, <c>chargeback_closed</c>, <c>chargeback_won</c>, <c>payment_collection_method_changed</c>, <c>component_billing_date_changed</c>,
/// <c>subscription_term_renewal_scheduled</c>, <c>subscription_term_renewal_pending</c>, <c>subscription_term_renewal_activated</c>, <c>subscription_term_renewal_removed</c>
/// they map to <c>null</c> instead.
/// </para>
/// </summary>
[JsonConverter(typeof(EventSpecificDataConverter))]
public record EventSpecificData
{
    private readonly Optional<InvoiceIssued> _invoiceIssuedValue;

    private readonly Optional<ProformaInvoiceIssued> _proformaInvoiceIssuedValue;

    private readonly Optional<PrepaidUsage> _prepaidUsageValue;

    private readonly Optional<CustomFieldValueChange> _customFieldValueChangeValue;

    private readonly Optional<ComponentAllocationChange> _componentAllocationChangeValue;

    private readonly Optional<MeteredUsage> _meteredUsageValue;

    private readonly Optional<ItemPricePointChanged> _itemPricePointChangedValue;

    private readonly Optional<CreditAccountBalanceChanged> _creditAccountBalanceChangedValue;

    private readonly Optional<PrepaidSubscriptionBalanceChanged> _prepaidSubscriptionBalanceChangedValue;

    private readonly Optional<PrepaymentAccountBalanceChanged> _prepaymentAccountBalanceChangedValue;

    private readonly Optional<RefundSuccess> _refundSuccessValue;

    private readonly Optional<DunningStepReached> _dunningStepReachedValue;

    private readonly Optional<SubscriptionProductChange> _subscriptionProductChangeValue;

    private readonly Optional<SubscriptionStateChange> _subscriptionStateChangeValue;

    private readonly Optional<PaymentRelatedEvents> _paymentRelatedEventsValue;

    private readonly Optional<PendingCancellationChange> _pendingCancellationChangeValue;

    private readonly Optional<SubscriptionGroupSignupEventData> _subscriptionGroupSignupEventDataValue;

    private readonly Optional<PaymentCollectionMethodChanged> _paymentCollectionMethodChangedValue;

    private readonly Optional<ChjsTokenizationSuccess> _chjsTokenizationSuccessValue;

    private readonly Optional<ChjsTokenizationFailure> _chjsTokenizationFailureValue;

    private readonly Optional<UnknownArm> _unknownValue;

    private EventSpecificData(Optional<InvoiceIssued> invoiceIssuedValue,
        Optional<ProformaInvoiceIssued> proformaInvoiceIssuedValue,
        Optional<PrepaidUsage> prepaidUsageValue,
        Optional<CustomFieldValueChange> customFieldValueChangeValue,
        Optional<ComponentAllocationChange> componentAllocationChangeValue,
        Optional<MeteredUsage> meteredUsageValue,
        Optional<ItemPricePointChanged> itemPricePointChangedValue,
        Optional<CreditAccountBalanceChanged> creditAccountBalanceChangedValue,
        Optional<PrepaidSubscriptionBalanceChanged> prepaidSubscriptionBalanceChangedValue,
        Optional<PrepaymentAccountBalanceChanged> prepaymentAccountBalanceChangedValue,
        Optional<RefundSuccess> refundSuccessValue,
        Optional<DunningStepReached> dunningStepReachedValue,
        Optional<SubscriptionProductChange> subscriptionProductChangeValue,
        Optional<SubscriptionStateChange> subscriptionStateChangeValue,
        Optional<PaymentRelatedEvents> paymentRelatedEventsValue,
        Optional<PendingCancellationChange> pendingCancellationChangeValue,
        Optional<SubscriptionGroupSignupEventData> subscriptionGroupSignupEventDataValue,
        Optional<PaymentCollectionMethodChanged> paymentCollectionMethodChangedValue,
        Optional<ChjsTokenizationSuccess> chjsTokenizationSuccessValue,
        Optional<ChjsTokenizationFailure> chjsTokenizationFailureValue,
        Optional<UnknownArm> unknownValue)
    {
        _invoiceIssuedValue = invoiceIssuedValue;
        _proformaInvoiceIssuedValue = proformaInvoiceIssuedValue;
        _prepaidUsageValue = prepaidUsageValue;
        _customFieldValueChangeValue = customFieldValueChangeValue;
        _componentAllocationChangeValue = componentAllocationChangeValue;
        _meteredUsageValue = meteredUsageValue;
        _itemPricePointChangedValue = itemPricePointChangedValue;
        _creditAccountBalanceChangedValue = creditAccountBalanceChangedValue;
        _prepaidSubscriptionBalanceChangedValue = prepaidSubscriptionBalanceChangedValue;
        _prepaymentAccountBalanceChangedValue = prepaymentAccountBalanceChangedValue;
        _refundSuccessValue = refundSuccessValue;
        _dunningStepReachedValue = dunningStepReachedValue;
        _subscriptionProductChangeValue = subscriptionProductChangeValue;
        _subscriptionStateChangeValue = subscriptionStateChangeValue;
        _paymentRelatedEventsValue = paymentRelatedEventsValue;
        _pendingCancellationChangeValue = pendingCancellationChangeValue;
        _subscriptionGroupSignupEventDataValue = subscriptionGroupSignupEventDataValue;
        _paymentCollectionMethodChangedValue = paymentCollectionMethodChangedValue;
        _chjsTokenizationSuccessValue = chjsTokenizationSuccessValue;
        _chjsTokenizationFailureValue = chjsTokenizationFailureValue;
        _unknownValue = unknownValue;
    }

    public static EventSpecificData InvoiceIssued(InvoiceIssued value) =>
        new(
            Optional<InvoiceIssued>.Some(value),
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default);

    public static EventSpecificData ProformaInvoiceIssued(ProformaInvoiceIssued value) =>
        new(
            default,
            Optional<ProformaInvoiceIssued>.Some(value),
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default);

    public static EventSpecificData PrepaidUsage(PrepaidUsage value) =>
        new(
            default,
            default,
            Optional<PrepaidUsage>.Some(value),
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default);

    public static EventSpecificData CustomFieldValueChange(CustomFieldValueChange value) =>
        new(
            default,
            default,
            default,
            Optional<CustomFieldValueChange>.Some(value),
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default);

    public static EventSpecificData ComponentAllocationChange(ComponentAllocationChange value) =>
        new(
            default,
            default,
            default,
            default,
            Optional<ComponentAllocationChange>.Some(value),
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default);

    public static EventSpecificData MeteredUsage(MeteredUsage value) =>
        new(
            default,
            default,
            default,
            default,
            default,
            Optional<MeteredUsage>.Some(value),
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default);

    public static EventSpecificData ItemPricePointChanged(ItemPricePointChanged value) =>
        new(
            default,
            default,
            default,
            default,
            default,
            default,
            Optional<ItemPricePointChanged>.Some(value),
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default);

    public static EventSpecificData CreditAccountBalanceChanged(CreditAccountBalanceChanged value) =>
        new(
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            Optional<CreditAccountBalanceChanged>.Some(value),
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default);

    public static EventSpecificData PrepaidSubscriptionBalanceChanged(PrepaidSubscriptionBalanceChanged value) =>
        new(
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            Optional<PrepaidSubscriptionBalanceChanged>.Some(value),
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default);

    public static EventSpecificData PrepaymentAccountBalanceChanged(PrepaymentAccountBalanceChanged value) =>
        new(
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            Optional<PrepaymentAccountBalanceChanged>.Some(value),
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default);

    public static EventSpecificData RefundSuccess(RefundSuccess value) =>
        new(
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            Optional<RefundSuccess>.Some(value),
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default);

    public static EventSpecificData DunningStepReached(DunningStepReached value) =>
        new(
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            Optional<DunningStepReached>.Some(value),
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default);

    public static EventSpecificData SubscriptionProductChange(SubscriptionProductChange value) =>
        new(
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            Optional<SubscriptionProductChange>.Some(value),
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default);

    public static EventSpecificData SubscriptionStateChange(SubscriptionStateChange value) =>
        new(
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            Optional<SubscriptionStateChange>.Some(value),
            default,
            default,
            default,
            default,
            default,
            default,
            default);

    public static EventSpecificData PaymentRelatedEvents(PaymentRelatedEvents value) =>
        new(
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            Optional<PaymentRelatedEvents>.Some(value),
            default,
            default,
            default,
            default,
            default,
            default);

    public static EventSpecificData PendingCancellationChange(PendingCancellationChange value) =>
        new(
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            Optional<PendingCancellationChange>.Some(value),
            default,
            default,
            default,
            default,
            default);

    public static EventSpecificData SubscriptionGroupSignupEventData(SubscriptionGroupSignupEventData value) =>
        new(
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            Optional<SubscriptionGroupSignupEventData>.Some(value),
            default,
            default,
            default,
            default);

    public static EventSpecificData PaymentCollectionMethodChanged(PaymentCollectionMethodChanged value) =>
        new(
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            Optional<PaymentCollectionMethodChanged>.Some(value),
            default,
            default,
            default);

    public static EventSpecificData ChjsTokenizationSuccess(ChjsTokenizationSuccess value) =>
        new(
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            Optional<ChjsTokenizationSuccess>.Some(value),
            default,
            default);

    public static EventSpecificData ChjsTokenizationFailure(ChjsTokenizationFailure value) =>
        new(
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            Optional<ChjsTokenizationFailure>.Some(value),
            default);

    internal static EventSpecificData Unknown(JsonElement value) =>
        new(
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            default,
            Optional<UnknownArm>.Some(new UnknownArm(value)));

    public bool TryGetInvoiceIssued([NotNullWhen(true)] out InvoiceIssued? value) =>
        _invoiceIssuedValue.TryGetValue(out value);

    public bool TryGetProformaInvoiceIssued([NotNullWhen(true)] out ProformaInvoiceIssued? value) =>
        _proformaInvoiceIssuedValue.TryGetValue(out value);

    public bool TryGetPrepaidUsage([NotNullWhen(true)] out PrepaidUsage? value) =>
        _prepaidUsageValue.TryGetValue(out value);

    public bool TryGetCustomFieldValueChange([NotNullWhen(true)] out CustomFieldValueChange? value) =>
        _customFieldValueChangeValue.TryGetValue(out value);

    public bool TryGetComponentAllocationChange([NotNullWhen(true)] out ComponentAllocationChange? value) =>
        _componentAllocationChangeValue.TryGetValue(out value);

    public bool TryGetMeteredUsage([NotNullWhen(true)] out MeteredUsage? value) =>
        _meteredUsageValue.TryGetValue(out value);

    public bool TryGetItemPricePointChanged([NotNullWhen(true)] out ItemPricePointChanged? value) =>
        _itemPricePointChangedValue.TryGetValue(out value);

    public bool TryGetCreditAccountBalanceChanged([NotNullWhen(true)] out CreditAccountBalanceChanged? value) =>
        _creditAccountBalanceChangedValue.TryGetValue(out value);

    public bool TryGetPrepaidSubscriptionBalanceChanged([NotNullWhen(true)] out PrepaidSubscriptionBalanceChanged? value) =>
        _prepaidSubscriptionBalanceChangedValue.TryGetValue(out value);

    public bool TryGetPrepaymentAccountBalanceChanged([NotNullWhen(true)] out PrepaymentAccountBalanceChanged? value) =>
        _prepaymentAccountBalanceChangedValue.TryGetValue(out value);

    public bool TryGetRefundSuccess([NotNullWhen(true)] out RefundSuccess? value) =>
        _refundSuccessValue.TryGetValue(out value);

    public bool TryGetDunningStepReached([NotNullWhen(true)] out DunningStepReached? value) =>
        _dunningStepReachedValue.TryGetValue(out value);

    public bool TryGetSubscriptionProductChange([NotNullWhen(true)] out SubscriptionProductChange? value) =>
        _subscriptionProductChangeValue.TryGetValue(out value);

    public bool TryGetSubscriptionStateChange([NotNullWhen(true)] out SubscriptionStateChange? value) =>
        _subscriptionStateChangeValue.TryGetValue(out value);

    public bool TryGetPaymentRelatedEvents([NotNullWhen(true)] out PaymentRelatedEvents? value) =>
        _paymentRelatedEventsValue.TryGetValue(out value);

    public bool TryGetPendingCancellationChange([NotNullWhen(true)] out PendingCancellationChange? value) =>
        _pendingCancellationChangeValue.TryGetValue(out value);

    public bool TryGetSubscriptionGroupSignupEventData([NotNullWhen(true)] out SubscriptionGroupSignupEventData? value) =>
        _subscriptionGroupSignupEventDataValue.TryGetValue(out value);

    public bool TryGetPaymentCollectionMethodChanged([NotNullWhen(true)] out PaymentCollectionMethodChanged? value) =>
        _paymentCollectionMethodChangedValue.TryGetValue(out value);

    public bool TryGetChjsTokenizationSuccess([NotNullWhen(true)] out ChjsTokenizationSuccess? value) =>
        _chjsTokenizationSuccessValue.TryGetValue(out value);

    public bool TryGetChjsTokenizationFailure([NotNullWhen(true)] out ChjsTokenizationFailure? value) =>
        _chjsTokenizationFailureValue.TryGetValue(out value);

    public bool TryGetUnknown(out JsonElement value) => _unknownValue.TryGetValue(out value);

    public static implicit operator EventSpecificData(InvoiceIssued value) => InvoiceIssued(value);

    public static implicit operator EventSpecificData(ProformaInvoiceIssued value) => ProformaInvoiceIssued(value);

    public static implicit operator EventSpecificData(PrepaidUsage value) => PrepaidUsage(value);

    public static implicit operator EventSpecificData(CustomFieldValueChange value) => CustomFieldValueChange(value);

    public static implicit operator EventSpecificData(ComponentAllocationChange value) =>
        ComponentAllocationChange(value);

    public static implicit operator EventSpecificData(MeteredUsage value) => MeteredUsage(value);

    public static implicit operator EventSpecificData(ItemPricePointChanged value) => ItemPricePointChanged(value);

    public static implicit operator EventSpecificData(CreditAccountBalanceChanged value) =>
        CreditAccountBalanceChanged(value);

    public static implicit operator EventSpecificData(PrepaidSubscriptionBalanceChanged value) =>
        PrepaidSubscriptionBalanceChanged(value);

    public static implicit operator EventSpecificData(PrepaymentAccountBalanceChanged value) =>
        PrepaymentAccountBalanceChanged(value);

    public static implicit operator EventSpecificData(RefundSuccess value) => RefundSuccess(value);

    public static implicit operator EventSpecificData(DunningStepReached value) => DunningStepReached(value);

    public static implicit operator EventSpecificData(SubscriptionProductChange value) =>
        SubscriptionProductChange(value);

    public static implicit operator EventSpecificData(SubscriptionStateChange value) => SubscriptionStateChange(value);

    public static implicit operator EventSpecificData(PaymentRelatedEvents value) => PaymentRelatedEvents(value);

    public static implicit operator EventSpecificData(PendingCancellationChange value) =>
        PendingCancellationChange(value);

    public static implicit operator EventSpecificData(SubscriptionGroupSignupEventData value) =>
        SubscriptionGroupSignupEventData(value);

    public static implicit operator EventSpecificData(PaymentCollectionMethodChanged value) =>
        PaymentCollectionMethodChanged(value);

    public static implicit operator EventSpecificData(ChjsTokenizationSuccess value) => ChjsTokenizationSuccess(value);

    public static implicit operator EventSpecificData(ChjsTokenizationFailure value) => ChjsTokenizationFailure(value);

    public TResult Match<TResult>(Func<InvoiceIssued, TResult> onInvoiceIssued,
        Func<ProformaInvoiceIssued, TResult> onProformaInvoiceIssued,
        Func<PrepaidUsage, TResult> onPrepaidUsage,
        Func<CustomFieldValueChange, TResult> onCustomFieldValueChange,
        Func<ComponentAllocationChange, TResult> onComponentAllocationChange,
        Func<MeteredUsage, TResult> onMeteredUsage,
        Func<ItemPricePointChanged, TResult> onItemPricePointChanged,
        Func<CreditAccountBalanceChanged, TResult> onCreditAccountBalanceChanged,
        Func<PrepaidSubscriptionBalanceChanged, TResult> onPrepaidSubscriptionBalanceChanged,
        Func<PrepaymentAccountBalanceChanged, TResult> onPrepaymentAccountBalanceChanged,
        Func<RefundSuccess, TResult> onRefundSuccess,
        Func<DunningStepReached, TResult> onDunningStepReached,
        Func<SubscriptionProductChange, TResult> onSubscriptionProductChange,
        Func<SubscriptionStateChange, TResult> onSubscriptionStateChange,
        Func<PaymentRelatedEvents, TResult> onPaymentRelatedEvents,
        Func<PendingCancellationChange, TResult> onPendingCancellationChange,
        Func<SubscriptionGroupSignupEventData, TResult> onSubscriptionGroupSignupEventData,
        Func<PaymentCollectionMethodChanged, TResult> onPaymentCollectionMethodChanged,
        Func<ChjsTokenizationSuccess, TResult> onChjsTokenizationSuccess,
        Func<ChjsTokenizationFailure, TResult> onChjsTokenizationFailure,
        Func<JsonElement, TResult> otherwise) =>
        this switch
        {
            _ when TryGetInvoiceIssued(out var invoiceIssuedValue) => onInvoiceIssued(invoiceIssuedValue),
            _ when TryGetProformaInvoiceIssued(out var proformaInvoiceIssuedValue) => onProformaInvoiceIssued(
                proformaInvoiceIssuedValue),
            _ when TryGetPrepaidUsage(out var prepaidUsageValue) => onPrepaidUsage(prepaidUsageValue),
            _ when TryGetCustomFieldValueChange(out var customFieldValueChangeValue) => onCustomFieldValueChange(
                customFieldValueChangeValue),
            _ when TryGetComponentAllocationChange(
                out var componentAllocationChangeValue) => onComponentAllocationChange(componentAllocationChangeValue),
            _ when TryGetMeteredUsage(out var meteredUsageValue) => onMeteredUsage(meteredUsageValue),
            _ when TryGetItemPricePointChanged(out var itemPricePointChangedValue) => onItemPricePointChanged(
                itemPricePointChangedValue),
            _ when TryGetCreditAccountBalanceChanged(
                out var creditAccountBalanceChangedValue) => onCreditAccountBalanceChanged(
                creditAccountBalanceChangedValue),
            _ when TryGetPrepaidSubscriptionBalanceChanged(
                out var prepaidSubscriptionBalanceChangedValue) => onPrepaidSubscriptionBalanceChanged(
                prepaidSubscriptionBalanceChangedValue),
            _ when TryGetPrepaymentAccountBalanceChanged(
                out var prepaymentAccountBalanceChangedValue) => onPrepaymentAccountBalanceChanged(
                prepaymentAccountBalanceChangedValue),
            _ when TryGetRefundSuccess(out var refundSuccessValue) => onRefundSuccess(refundSuccessValue),
            _ when TryGetDunningStepReached(out var dunningStepReachedValue) => onDunningStepReached(
                dunningStepReachedValue),
            _ when TryGetSubscriptionProductChange(
                out var subscriptionProductChangeValue) => onSubscriptionProductChange(subscriptionProductChangeValue),
            _ when TryGetSubscriptionStateChange(out var subscriptionStateChangeValue) => onSubscriptionStateChange(
                subscriptionStateChangeValue),
            _ when TryGetPaymentRelatedEvents(out var paymentRelatedEventsValue) => onPaymentRelatedEvents(
                paymentRelatedEventsValue),
            _ when TryGetPendingCancellationChange(
                out var pendingCancellationChangeValue) => onPendingCancellationChange(pendingCancellationChangeValue),
            _ when TryGetSubscriptionGroupSignupEventData(
                out var subscriptionGroupSignupEventDataValue) => onSubscriptionGroupSignupEventData(
                subscriptionGroupSignupEventDataValue),
            _ when TryGetPaymentCollectionMethodChanged(
                out var paymentCollectionMethodChangedValue) => onPaymentCollectionMethodChanged(
                paymentCollectionMethodChangedValue),
            _ when TryGetChjsTokenizationSuccess(out var chjsTokenizationSuccessValue) => onChjsTokenizationSuccess(
                chjsTokenizationSuccessValue),
            _ when TryGetChjsTokenizationFailure(out var chjsTokenizationFailureValue) => onChjsTokenizationFailure(
                chjsTokenizationFailureValue),
            _ when TryGetUnknown(out var unknownValue) => otherwise(unknownValue),
            _ => throw new InvalidOperationException($"{nameof(EventSpecificData)} holds no value.")
        };

    public void Match(Action<InvoiceIssued> onInvoiceIssued,
        Action<ProformaInvoiceIssued> onProformaInvoiceIssued,
        Action<PrepaidUsage> onPrepaidUsage,
        Action<CustomFieldValueChange> onCustomFieldValueChange,
        Action<ComponentAllocationChange> onComponentAllocationChange,
        Action<MeteredUsage> onMeteredUsage,
        Action<ItemPricePointChanged> onItemPricePointChanged,
        Action<CreditAccountBalanceChanged> onCreditAccountBalanceChanged,
        Action<PrepaidSubscriptionBalanceChanged> onPrepaidSubscriptionBalanceChanged,
        Action<PrepaymentAccountBalanceChanged> onPrepaymentAccountBalanceChanged,
        Action<RefundSuccess> onRefundSuccess,
        Action<DunningStepReached> onDunningStepReached,
        Action<SubscriptionProductChange> onSubscriptionProductChange,
        Action<SubscriptionStateChange> onSubscriptionStateChange,
        Action<PaymentRelatedEvents> onPaymentRelatedEvents,
        Action<PendingCancellationChange> onPendingCancellationChange,
        Action<SubscriptionGroupSignupEventData> onSubscriptionGroupSignupEventData,
        Action<PaymentCollectionMethodChanged> onPaymentCollectionMethodChanged,
        Action<ChjsTokenizationSuccess> onChjsTokenizationSuccess,
        Action<ChjsTokenizationFailure> onChjsTokenizationFailure,
        Action<JsonElement> otherwise)
    {
        if (TryGetInvoiceIssued(out var invoiceIssuedValue)) onInvoiceIssued(invoiceIssuedValue);
        else if (TryGetProformaInvoiceIssued(out var proformaInvoiceIssuedValue)) onProformaInvoiceIssued(
            proformaInvoiceIssuedValue);
        else if (TryGetPrepaidUsage(out var prepaidUsageValue)) onPrepaidUsage(prepaidUsageValue);
        else if (TryGetCustomFieldValueChange(out var customFieldValueChangeValue)) onCustomFieldValueChange(
            customFieldValueChangeValue);
        else if (TryGetComponentAllocationChange(out var componentAllocationChangeValue)) onComponentAllocationChange(
            componentAllocationChangeValue);
        else if (TryGetMeteredUsage(out var meteredUsageValue)) onMeteredUsage(meteredUsageValue);
        else if (TryGetItemPricePointChanged(out var itemPricePointChangedValue)) onItemPricePointChanged(
            itemPricePointChangedValue);
        else if (TryGetCreditAccountBalanceChanged(
            out var creditAccountBalanceChangedValue)) onCreditAccountBalanceChanged(creditAccountBalanceChangedValue);
        else if (TryGetPrepaidSubscriptionBalanceChanged(
            out var prepaidSubscriptionBalanceChangedValue)) onPrepaidSubscriptionBalanceChanged(
            prepaidSubscriptionBalanceChangedValue);
        else if (TryGetPrepaymentAccountBalanceChanged(
            out var prepaymentAccountBalanceChangedValue)) onPrepaymentAccountBalanceChanged(
            prepaymentAccountBalanceChangedValue);
        else if (TryGetRefundSuccess(out var refundSuccessValue)) onRefundSuccess(refundSuccessValue);
        else if (TryGetDunningStepReached(out var dunningStepReachedValue)) onDunningStepReached(
            dunningStepReachedValue);
        else if (TryGetSubscriptionProductChange(out var subscriptionProductChangeValue)) onSubscriptionProductChange(
            subscriptionProductChangeValue);
        else if (TryGetSubscriptionStateChange(out var subscriptionStateChangeValue)) onSubscriptionStateChange(
            subscriptionStateChangeValue);
        else if (TryGetPaymentRelatedEvents(out var paymentRelatedEventsValue)) onPaymentRelatedEvents(
            paymentRelatedEventsValue);
        else if (TryGetPendingCancellationChange(out var pendingCancellationChangeValue)) onPendingCancellationChange(
            pendingCancellationChangeValue);
        else if (TryGetSubscriptionGroupSignupEventData(
            out var subscriptionGroupSignupEventDataValue)) onSubscriptionGroupSignupEventData(
            subscriptionGroupSignupEventDataValue);
        else if (TryGetPaymentCollectionMethodChanged(
            out var paymentCollectionMethodChangedValue)) onPaymentCollectionMethodChanged(
            paymentCollectionMethodChangedValue);
        else if (TryGetChjsTokenizationSuccess(out var chjsTokenizationSuccessValue)) onChjsTokenizationSuccess(
            chjsTokenizationSuccessValue);
        else if (TryGetChjsTokenizationFailure(out var chjsTokenizationFailureValue)) onChjsTokenizationFailure(
            chjsTokenizationFailureValue);
        else if (TryGetUnknown(out var unknownValue)) otherwise(unknownValue);
        else throw new InvalidOperationException($"{nameof(EventSpecificData)} holds no value.");
    }

    public virtual bool Equals(EventSpecificData? other)
    {
        if (ReferenceEquals(this, other))
            return true;

        if (other is null || EqualityContract != other.EqualityContract)
            return false;

        return this switch
        {
            _ when TryGetInvoiceIssued(out var value) => other.TryGetInvoiceIssued(out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetProformaInvoiceIssued(out var value) => other.TryGetProformaInvoiceIssued(out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetPrepaidUsage(out var value) => other.TryGetPrepaidUsage(out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetCustomFieldValueChange(out var value) => other.TryGetCustomFieldValueChange(out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetComponentAllocationChange(out var value) => other.TryGetComponentAllocationChange(
                    out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetMeteredUsage(out var value) => other.TryGetMeteredUsage(out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetItemPricePointChanged(out var value) => other.TryGetItemPricePointChanged(out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetCreditAccountBalanceChanged(out var value) => other.TryGetCreditAccountBalanceChanged(
                    out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetPrepaidSubscriptionBalanceChanged(
                out var value) => other.TryGetPrepaidSubscriptionBalanceChanged(out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetPrepaymentAccountBalanceChanged(out var value) => other.TryGetPrepaymentAccountBalanceChanged(
                    out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetRefundSuccess(out var value) => other.TryGetRefundSuccess(out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetDunningStepReached(out var value) => other.TryGetDunningStepReached(out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetSubscriptionProductChange(out var value) => other.TryGetSubscriptionProductChange(
                    out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetSubscriptionStateChange(out var value) => other.TryGetSubscriptionStateChange(
                    out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetPaymentRelatedEvents(out var value) => other.TryGetPaymentRelatedEvents(out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetPendingCancellationChange(out var value) => other.TryGetPendingCancellationChange(
                    out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetSubscriptionGroupSignupEventData(
                out var value) => other.TryGetSubscriptionGroupSignupEventData(out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetPaymentCollectionMethodChanged(out var value) => other.TryGetPaymentCollectionMethodChanged(
                    out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetChjsTokenizationSuccess(out var value) => other.TryGetChjsTokenizationSuccess(
                    out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetChjsTokenizationFailure(out var value) => other.TryGetChjsTokenizationFailure(
                    out var otherValue)
                && value.ValueEquals(otherValue),
            _ when TryGetUnknown(out var value) => other.TryGetUnknown(out var otherValue)
                && value.ValueEquals(otherValue),
            _ => false
        };
    }

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EqualityContract);

        if (TryGetInvoiceIssued(out var invoiceIssuedValue))
        {
            hash.Add(0);
            hash.AddValue(invoiceIssuedValue);
        }
        else if (TryGetProformaInvoiceIssued(out var proformaInvoiceIssuedValue))
        {
            hash.Add(1);
            hash.AddValue(proformaInvoiceIssuedValue);
        }
        else if (TryGetPrepaidUsage(out var prepaidUsageValue))
        {
            hash.Add(2);
            hash.AddValue(prepaidUsageValue);
        }
        else if (TryGetCustomFieldValueChange(out var customFieldValueChangeValue))
        {
            hash.Add(3);
            hash.AddValue(customFieldValueChangeValue);
        }
        else if (TryGetComponentAllocationChange(out var componentAllocationChangeValue))
        {
            hash.Add(4);
            hash.AddValue(componentAllocationChangeValue);
        }
        else if (TryGetMeteredUsage(out var meteredUsageValue))
        {
            hash.Add(5);
            hash.AddValue(meteredUsageValue);
        }
        else if (TryGetItemPricePointChanged(out var itemPricePointChangedValue))
        {
            hash.Add(6);
            hash.AddValue(itemPricePointChangedValue);
        }
        else if (TryGetCreditAccountBalanceChanged(out var creditAccountBalanceChangedValue))
        {
            hash.Add(7);
            hash.AddValue(creditAccountBalanceChangedValue);
        }
        else if (TryGetPrepaidSubscriptionBalanceChanged(out var prepaidSubscriptionBalanceChangedValue))
        {
            hash.Add(8);
            hash.AddValue(prepaidSubscriptionBalanceChangedValue);
        }
        else if (TryGetPrepaymentAccountBalanceChanged(out var prepaymentAccountBalanceChangedValue))
        {
            hash.Add(9);
            hash.AddValue(prepaymentAccountBalanceChangedValue);
        }
        else if (TryGetRefundSuccess(out var refundSuccessValue))
        {
            hash.Add(10);
            hash.AddValue(refundSuccessValue);
        }
        else if (TryGetDunningStepReached(out var dunningStepReachedValue))
        {
            hash.Add(11);
            hash.AddValue(dunningStepReachedValue);
        }
        else if (TryGetSubscriptionProductChange(out var subscriptionProductChangeValue))
        {
            hash.Add(12);
            hash.AddValue(subscriptionProductChangeValue);
        }
        else if (TryGetSubscriptionStateChange(out var subscriptionStateChangeValue))
        {
            hash.Add(13);
            hash.AddValue(subscriptionStateChangeValue);
        }
        else if (TryGetPaymentRelatedEvents(out var paymentRelatedEventsValue))
        {
            hash.Add(14);
            hash.AddValue(paymentRelatedEventsValue);
        }
        else if (TryGetPendingCancellationChange(out var pendingCancellationChangeValue))
        {
            hash.Add(15);
            hash.AddValue(pendingCancellationChangeValue);
        }
        else if (TryGetSubscriptionGroupSignupEventData(out var subscriptionGroupSignupEventDataValue))
        {
            hash.Add(16);
            hash.AddValue(subscriptionGroupSignupEventDataValue);
        }
        else if (TryGetPaymentCollectionMethodChanged(out var paymentCollectionMethodChangedValue))
        {
            hash.Add(17);
            hash.AddValue(paymentCollectionMethodChangedValue);
        }
        else if (TryGetChjsTokenizationSuccess(out var chjsTokenizationSuccessValue))
        {
            hash.Add(18);
            hash.AddValue(chjsTokenizationSuccessValue);
        }
        else if (TryGetChjsTokenizationFailure(out var chjsTokenizationFailureValue))
        {
            hash.Add(19);
            hash.AddValue(chjsTokenizationFailureValue);
        }
        else if (TryGetUnknown(out var unknownValue))
        {
            hash.Add(20);
            hash.AddValue(unknownValue);
        }

        return hash.ToHashCode();
    }
}

file sealed class EventSpecificDataConverter : JsonConverter<EventSpecificData>
{
    public override EventSpecificData Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var root = doc.RootElement;
        if (JsonSerializer.TryDeserialize<InvoiceIssued>(root, options, out var invoiceIssuedValue))
        {
            return EventSpecificData.InvoiceIssued(invoiceIssuedValue);
        }
        if (JsonSerializer.TryDeserialize<ProformaInvoiceIssued>(root, options, out var proformaInvoiceIssuedValue))
        {
            return EventSpecificData.ProformaInvoiceIssued(proformaInvoiceIssuedValue);
        }
        if (JsonSerializer.TryDeserialize<PrepaidUsage>(root, options, out var prepaidUsageValue))
        {
            return EventSpecificData.PrepaidUsage(prepaidUsageValue);
        }
        if (JsonSerializer.TryDeserialize<CustomFieldValueChange>(root, options, out var customFieldValueChangeValue))
        {
            return EventSpecificData.CustomFieldValueChange(customFieldValueChangeValue);
        }
        if (JsonSerializer.TryDeserialize<ComponentAllocationChange>(
            root,
            options,
            out var componentAllocationChangeValue))
        {
            return EventSpecificData.ComponentAllocationChange(componentAllocationChangeValue);
        }
        if (JsonSerializer.TryDeserialize<MeteredUsage>(root, options, out var meteredUsageValue))
        {
            return EventSpecificData.MeteredUsage(meteredUsageValue);
        }
        if (JsonSerializer.TryDeserialize<ItemPricePointChanged>(root, options, out var itemPricePointChangedValue))
        {
            return EventSpecificData.ItemPricePointChanged(itemPricePointChangedValue);
        }
        if (JsonSerializer.TryDeserialize<CreditAccountBalanceChanged>(
            root,
            options,
            out var creditAccountBalanceChangedValue))
        {
            return EventSpecificData.CreditAccountBalanceChanged(creditAccountBalanceChangedValue);
        }
        if (JsonSerializer.TryDeserialize<PrepaidSubscriptionBalanceChanged>(
            root,
            options,
            out var prepaidSubscriptionBalanceChangedValue))
        {
            return EventSpecificData.PrepaidSubscriptionBalanceChanged(prepaidSubscriptionBalanceChangedValue);
        }
        if (JsonSerializer.TryDeserialize<PrepaymentAccountBalanceChanged>(
            root,
            options,
            out var prepaymentAccountBalanceChangedValue))
        {
            return EventSpecificData.PrepaymentAccountBalanceChanged(prepaymentAccountBalanceChangedValue);
        }
        if (JsonSerializer.TryDeserialize<RefundSuccess>(root, options, out var refundSuccessValue))
        {
            return EventSpecificData.RefundSuccess(refundSuccessValue);
        }
        if (JsonSerializer.TryDeserialize<DunningStepReached>(root, options, out var dunningStepReachedValue))
        {
            return EventSpecificData.DunningStepReached(dunningStepReachedValue);
        }
        if (JsonSerializer.TryDeserialize<SubscriptionProductChange>(
            root,
            options,
            out var subscriptionProductChangeValue))
        {
            return EventSpecificData.SubscriptionProductChange(subscriptionProductChangeValue);
        }
        if (JsonSerializer.TryDeserialize<SubscriptionStateChange>(root, options, out var subscriptionStateChangeValue))
        {
            return EventSpecificData.SubscriptionStateChange(subscriptionStateChangeValue);
        }
        if (JsonSerializer.TryDeserialize<PaymentRelatedEvents>(root, options, out var paymentRelatedEventsValue))
        {
            return EventSpecificData.PaymentRelatedEvents(paymentRelatedEventsValue);
        }
        if (JsonSerializer.TryDeserialize<PendingCancellationChange>(
            root,
            options,
            out var pendingCancellationChangeValue))
        {
            return EventSpecificData.PendingCancellationChange(pendingCancellationChangeValue);
        }
        if (JsonSerializer.TryDeserialize<SubscriptionGroupSignupEventData>(
            root,
            options,
            out var subscriptionGroupSignupEventDataValue))
        {
            return EventSpecificData.SubscriptionGroupSignupEventData(subscriptionGroupSignupEventDataValue);
        }
        if (JsonSerializer.TryDeserialize<PaymentCollectionMethodChanged>(
            root,
            options,
            out var paymentCollectionMethodChangedValue))
        {
            return EventSpecificData.PaymentCollectionMethodChanged(paymentCollectionMethodChangedValue);
        }
        if (JsonSerializer.TryDeserialize<ChjsTokenizationSuccess>(root, options, out var chjsTokenizationSuccessValue))
        {
            return EventSpecificData.ChjsTokenizationSuccess(chjsTokenizationSuccessValue);
        }
        if (JsonSerializer.TryDeserialize<ChjsTokenizationFailure>(root, options, out var chjsTokenizationFailureValue))
        {
            return EventSpecificData.ChjsTokenizationFailure(chjsTokenizationFailureValue);
        }
        return EventSpecificData.Unknown(root);
    }

    public override void Write(Utf8JsonWriter writer, EventSpecificData value, JsonSerializerOptions options)
    {
        if (value.TryGetInvoiceIssued(out var invoiceIssuedValue))
        {
            JsonSerializer.Serialize(writer, invoiceIssuedValue, options);
        }
        else if (value.TryGetProformaInvoiceIssued(out var proformaInvoiceIssuedValue))
        {
            JsonSerializer.Serialize(writer, proformaInvoiceIssuedValue, options);
        }
        else if (value.TryGetPrepaidUsage(out var prepaidUsageValue))
        {
            JsonSerializer.Serialize(writer, prepaidUsageValue, options);
        }
        else if (value.TryGetCustomFieldValueChange(out var customFieldValueChangeValue))
        {
            JsonSerializer.Serialize(writer, customFieldValueChangeValue, options);
        }
        else if (value.TryGetComponentAllocationChange(out var componentAllocationChangeValue))
        {
            JsonSerializer.Serialize(writer, componentAllocationChangeValue, options);
        }
        else if (value.TryGetMeteredUsage(out var meteredUsageValue))
        {
            JsonSerializer.Serialize(writer, meteredUsageValue, options);
        }
        else if (value.TryGetItemPricePointChanged(out var itemPricePointChangedValue))
        {
            JsonSerializer.Serialize(writer, itemPricePointChangedValue, options);
        }
        else if (value.TryGetCreditAccountBalanceChanged(out var creditAccountBalanceChangedValue))
        {
            JsonSerializer.Serialize(writer, creditAccountBalanceChangedValue, options);
        }
        else if (value.TryGetPrepaidSubscriptionBalanceChanged(out var prepaidSubscriptionBalanceChangedValue))
        {
            JsonSerializer.Serialize(writer, prepaidSubscriptionBalanceChangedValue, options);
        }
        else if (value.TryGetPrepaymentAccountBalanceChanged(out var prepaymentAccountBalanceChangedValue))
        {
            JsonSerializer.Serialize(writer, prepaymentAccountBalanceChangedValue, options);
        }
        else if (value.TryGetRefundSuccess(out var refundSuccessValue))
        {
            JsonSerializer.Serialize(writer, refundSuccessValue, options);
        }
        else if (value.TryGetDunningStepReached(out var dunningStepReachedValue))
        {
            JsonSerializer.Serialize(writer, dunningStepReachedValue, options);
        }
        else if (value.TryGetSubscriptionProductChange(out var subscriptionProductChangeValue))
        {
            JsonSerializer.Serialize(writer, subscriptionProductChangeValue, options);
        }
        else if (value.TryGetSubscriptionStateChange(out var subscriptionStateChangeValue))
        {
            JsonSerializer.Serialize(writer, subscriptionStateChangeValue, options);
        }
        else if (value.TryGetPaymentRelatedEvents(out var paymentRelatedEventsValue))
        {
            JsonSerializer.Serialize(writer, paymentRelatedEventsValue, options);
        }
        else if (value.TryGetPendingCancellationChange(out var pendingCancellationChangeValue))
        {
            JsonSerializer.Serialize(writer, pendingCancellationChangeValue, options);
        }
        else if (value.TryGetSubscriptionGroupSignupEventData(out var subscriptionGroupSignupEventDataValue))
        {
            JsonSerializer.Serialize(writer, subscriptionGroupSignupEventDataValue, options);
        }
        else if (value.TryGetPaymentCollectionMethodChanged(out var paymentCollectionMethodChangedValue))
        {
            JsonSerializer.Serialize(writer, paymentCollectionMethodChangedValue, options);
        }
        else if (value.TryGetChjsTokenizationSuccess(out var chjsTokenizationSuccessValue))
        {
            JsonSerializer.Serialize(writer, chjsTokenizationSuccessValue, options);
        }
        else if (value.TryGetChjsTokenizationFailure(out var chjsTokenizationFailureValue))
        {
            JsonSerializer.Serialize(writer, chjsTokenizationFailureValue, options);
        }
        else if (value.TryGetUnknown(out var unknownValue))
        {
            unknownValue.WriteTo(writer);
        }
        else
        {
            throw new JsonException($"{nameof(EventSpecificData)} contains no valid value to serialize.");
        }
    }
}
