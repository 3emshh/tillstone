using System.Collections.Generic;
using System.Linq;
using BTCPayServer.Payments;
using Newtonsoft.Json.Linq;

namespace Tillstone.Payments;

public class StellarCheckoutModelExtension(StellarAsset asset, IEnumerable<IPaymentLinkExtension> paymentLinkExtensions)
    : ICheckoutModelExtension
{
    public const string CheckoutBodyComponentName = "TillstoneStellarCheckoutBody";

    private readonly IPaymentLinkExtension _paymentLink =
        paymentLinkExtensions.Single(p => p.PaymentMethodId == asset.PaymentMethodId);

    public PaymentMethodId PaymentMethodId { get; } = asset.PaymentMethodId;
    public string Image => "";
    public string Badge => "";

    public void ModifyCheckoutModel(CheckoutModelContext context)
    {
        if (context.Handler?.PaymentMethodId != PaymentMethodId)
            return;
        context.Model.CheckoutBodyComponentName = CheckoutBodyComponentName;
        context.Model.InvoiceBitcoinUrl = _paymentLink.GetPaymentLink(context.Prompt, context.UrlHelper) ?? "";
        context.Model.InvoiceBitcoinUrlQR = context.Model.InvoiceBitcoinUrl;
        context.Model.ShowPayInWalletButton = false;
        // AdditionalData is [JsonExtensionData]: this becomes model.stellarMemo in the checkout page.
        context.Model.AdditionalData["stellarMemo"] = context.Prompt.Details?.Value<string>("memo") ?? "";
    }
}
