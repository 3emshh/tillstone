using System;
using System.Globalization;
using BTCPayServer.Payments;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Mvc;

namespace Tillstone.Payments;

// SEP-0007 pay URI: web+stellar:pay?destination=...&amount=...&memo=...&memo_type=MEMO_TEXT
public class StellarPaymentLinkExtension(StellarNetwork network, StellarAsset asset) : IPaymentLinkExtension
{
    public PaymentMethodId PaymentMethodId { get; } = asset.PaymentMethodId;

    public string GetPaymentLink(PaymentPrompt prompt, IUrlHelper urlHelper)
    {
        if (string.IsNullOrEmpty(prompt.Destination))
            return "";
        var memo = prompt.Details?.Value<string>("memo") ?? "";
        // The customer chooses the amount of a top-up invoice. SEP-0007 then wants no amount in the link.
        decimal? amount = prompt.ParentEntity.IsUnsetTopUp() ? null : prompt.Calculate().Due;
        return BuildLink(network, asset, prompt.Destination, amount, memo);
    }

    internal static string BuildLink(StellarNetwork network, StellarAsset stellarAsset, string destination, decimal? amount, string memo)
    {
        var link = $"web+stellar:pay?destination={destination}";
        if (amount != null)
            link += $"&amount={amount.Value.ToString("0.#######", CultureInfo.InvariantCulture)}";
        if (!string.IsNullOrEmpty(stellarAsset.Issuer))
            link += $"&asset_code={Uri.EscapeDataString(stellarAsset.Code)}&asset_issuer={stellarAsset.Issuer}";
        if (!string.IsNullOrEmpty(memo))
            link += $"&memo={Uri.EscapeDataString(memo)}&memo_type=MEMO_TEXT";
        // Without this a wallet reads the link as a payment on mainnet, with real money.
        if (network != StellarNetwork.Mainnet)
            link += $"&network_passphrase={Uri.EscapeDataString(network.Passphrase)}";
        return link;
    }
}
