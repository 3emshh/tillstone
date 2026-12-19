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
        var amount = prompt.Calculate().Due.ToString("0.#######", CultureInfo.InvariantCulture);
        var link = $"web+stellar:pay?destination={prompt.Destination}&amount={amount}";
        if (!string.IsNullOrEmpty(asset.Issuer))
            link += $"&asset_code={Uri.EscapeDataString(asset.Code)}&asset_issuer={asset.Issuer}";
        if (memo.Length > 0)
            link += $"&memo={Uri.EscapeDataString(memo)}&memo_type=MEMO_TEXT";
        return link;
    }
}
