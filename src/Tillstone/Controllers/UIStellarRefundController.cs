using System.Linq;
using System.Threading.Tasks;
using BTCPayServer;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Client;
using BTCPayServer.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Tillstone.Payments;
using Tillstone.Services;

namespace Tillstone.Controllers;

// Lets the merchant refund a Stellar payment from their own browser wallet.
[Area(Plugin.Area)]
[Route("stores/{storeId}/tillstone/stellar/refund/{invoiceId}/{paymentId}")]
[Authorize(Policy = Policies.CanModifyInvoices, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
[AutoValidateAntiforgeryToken]
public class UIStellarRefundController(StellarRefundService refunds, TransactionLinkProviders transactionLinks,
    NicolasDorier.RateLimits.IRateLimitService rateLimits, IStringLocalizer localizer) : Controller
{
    public class SubmitRequest
    {
        public string Xdr { get; set; }
    }

    [HttpGet("")]
    public async Task<IActionResult> Refund(string storeId, string invoiceId, string paymentId)
    {
        var target = new StellarRefundTarget(storeId, invoiceId, paymentId);
        var payment = await refunds.Find(target);
        if (payment is null)
            return NotFound();
        if (payment.Details.Refunds.Any(r => r.Status == StellarRefundStatus.Pending) && !await IsRateLimited())
            payment = await refunds.CheckPending(target);

        var currency = payment.Asset.Code;
        var details = payment.Details;
        var isShared = !string.IsNullOrEmpty(details.FromMuxed);
        return View("StellarRefund", new StellarRefundViewModel
        {
            StoreId = storeId,
            InvoiceId = invoiceId,
            PaymentId = paymentId,
            Currency = currency,
            Paid = StellarTransactions.Format(payment.Payment.Value),
            Refundable = StellarTransactions.Format(payment.Refundable),
            CanRefund = payment.Refundable > 0,
            // A contract cannot be paid back this way, so the merchant has to ask the customer for an address.
            // The same for a shared account, because only its owner knows which of the users paid.
            From = !isShared && StellarDotnetSdk.StrKey.IsValidEd25519PublicKey(details.From) ? details.From : "",
            FromSharedAccount = isShared,
            Refunds = details.Refunds
                .Select(r => (r, transactionLinks.GetTransactionLink(payment.Asset.PaymentMethodId, r.TransactionHash)))
                .ToList()
        });
    }

    [HttpPost("build")]
    public async Task<IActionResult> Build(string storeId, string invoiceId, string paymentId, [FromBody] StellarRefundRequest request)
    {
        var target = new StellarRefundTarget(storeId, invoiceId, paymentId);
        if (await refunds.Find(target) is null)
            return NotFound();
        if (await IsRateLimited())
            return StatusCode(429, new { error = UIStellarWalletController.TooManyAttempts(localizer).Value });
        try
        {
            return Ok(await refunds.Build(target, request ?? new StellarRefundRequest()));
        }
        catch (StellarRefundException e)
        {
            return BadRequest(new { error = e.Message });
        }
    }

    [HttpPost("submit")]
    public async Task<IActionResult> Submit(string storeId, string invoiceId, string paymentId, [FromBody] SubmitRequest request)
    {
        var target = new StellarRefundTarget(storeId, invoiceId, paymentId);
        if (await refunds.Find(target) is null)
            return NotFound();
        if (await IsRateLimited())
            return StatusCode(429, new { error = UIStellarWalletController.TooManyAttempts(localizer).Value });
        try
        {
            var (status, message) = await refunds.Submit(target, request?.Xdr, User.GetId());
            // The page reloads after this and shows the message above the list of refunds.
            TempData.SetStatusMessageModel(new StatusMessageModel
            {
                Severity = status switch
                {
                    StellarRefundStatus.Completed => StatusMessageModel.StatusSeverity.Success,
                    StellarRefundStatus.Failed => StatusMessageModel.StatusSeverity.Error,
                    _ => StatusMessageModel.StatusSeverity.Warning
                },
                Message = message
            });
            return Ok(new { status = status.ToString().ToLowerInvariant() });
        }
        catch (StellarRefundException e)
        {
            return BadRequest(new { error = e.Message });
        }
    }

    // The same limit as the checkout's wallet button, but per user: every call here asks Horizon too.
    private async Task<bool> IsRateLimited() =>
        !await rateLimits.Throttle(UIStellarWalletController.RateLimitZone, $"refund-{User.GetId()}", HttpContext.RequestAborted);
}
