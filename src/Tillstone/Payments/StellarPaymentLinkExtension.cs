using System;
using System.Globalization;
using BTCPayServer.Payments;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Mvc;

namespace Tillstone.Payments;

// SEP-0007 pay URI: web+stellar:pay?destination=...&amount=...&memo=...&memo_type=MEMO_TEXT
public class StellarPaymentLinkExtension(StellarAsset asset) : IPaymentLinkExtension
{
    public PaymentMethodId PaymentMethodId { get; } = asset.PaymentMethodId;

    public string GetPaymentLink(PaymentPrompt prompt, IUrlHelper urlHelper)
    {
        if (string.IsNullOrEmpty(prompt.Destination))
            return "";
        var memo = prompt.Details?.Value<string>("memo") ?? "";
        return BuildLink(asset, prompt.Destination, prompt.Calculate().Due, memo);
    }

    internal static string BuildLink(StellarAsset stellarAsset, string destination, decimal amount, string memo)
    {
        var link = $"web+stellar:pay?destination={destination}&amount={amount.ToString("0.#######", CultureInfo.InvariantCulture)}";
        if (!string.IsNullOrEmpty(stellarAsset.Issuer))
            link += $"&asset_code={Uri.EscapeDataString(stellarAsset.Code)}&asset_issuer={stellarAsset.Issuer}";
        if (!string.IsNullOrEmpty(memo))
            link += $"&memo={Uri.EscapeDataString(memo)}&memo_type=MEMO_TEXT";
        return link;
    }
}
