using System;
using BTCPayServer.JsonConverters;
using NBitcoin.JsonConverters;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Serialization;

namespace Tillstone.Payments;

// Pending is the default, so a refund with an unreadable outcome keeps counting as refunded.
public enum StellarRefundStatus
{
    Pending,
    Completed,
    Failed
}

// One refund of a Stellar payment, stored with that payment in StellarPaymentData.
public class StellarRefund
{
    public string TransactionHash { get; set; } = "";

    // What leaves the store's wallet, in the asset of the payment.
    [JsonConverter(typeof(NumericStringJsonConverter))]
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "";
    public string Address { get; set; } = "";

    // The public address of the wallet that paid the refund, and the id of the BTCPay user who sent it.
    // Both are empty for refunds that were stored before this was kept.
    public string From { get; set; } = "";
    public string UserId { get; set; } = "";

    // Set when the customer gets another asset than the store sends, for example "at least 8.8663365 XLM".
    // Saved like that in every language, because the next person to open the page can have another one.
    public string Receives { get; set; } = "";

    // The amount in Receives, for example "8.8663365 XLM".
    [JsonIgnore]
    public string MinimumReceived => Receives.StartsWith(AtLeast, StringComparison.Ordinal) ? Receives[AtLeast.Length..] : Receives;
    internal const string AtLeast = "at least ";

    // Unix time: BTCPay writes the dates in a payment that way and could not read them back without this converter.
    [JsonConverter(typeof(DateTimeToUnixTimeConverter))]
    public DateTimeOffset CreatedAt { get; set; }

    // Stellar refuses the transaction after this moment.
    [JsonConverter(typeof(DateTimeToUnixTimeConverter))]
    public DateTimeOffset ValidUntil { get; set; }

    // BTCPay's serializer leaves out default values, so without Include a pending refund would have no status.
    [JsonProperty(DefaultValueHandling = DefaultValueHandling.Include)]
    [JsonConverter(typeof(StringEnumConverter), typeof(CamelCaseNamingStrategy))]
    public StellarRefundStatus Status { get; set; }
}
