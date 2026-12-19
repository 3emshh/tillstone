using System.Collections.Generic;
using System.Linq;
using BTCPayServer.Payments;
using BTCPayServer.Payments.Bitcoin;

namespace Tillstone.Payments;

public class StellarCheckoutModelExtension(StellarAsset asset, IEnumerable<IPaymentLinkExtension> paymentLinkExtensions)
    : ICheckoutModelExtension
{
    private readonly IPaymentLinkExtension _paymentLink =
        paymentLinkExtensions.Single(p => p.PaymentMethodId == asset.PaymentMethodId);

    public PaymentMethodId PaymentMethodId { get; } = asset.PaymentMethodId;
    public string Image => "";
    public string Badge => "";

    public void ModifyCheckoutModel(CheckoutModelContext context)
    {
        if (context.Handler?.PaymentMethodId != PaymentMethodId)
            return;
        // Temporary: reuse the core Bitcoin checkout body (address + QR). A Stellar body that
        // also shows the memo comes next.
        context.Model.CheckoutBodyComponentName = BitcoinCheckoutModelExtension.CheckoutBodyComponentName;
        context.Model.InvoiceBitcoinUrl = _paymentLink.GetPaymentLink(context.Prompt, context.UrlHelper) ?? "";
        context.Model.InvoiceBitcoinUrlQR = context.Model.InvoiceBitcoinUrl;
        context.Model.ShowPayInWalletButton = false;
    }
}
