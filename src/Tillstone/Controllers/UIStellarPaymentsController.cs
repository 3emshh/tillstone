using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Client;
using BTCPayServer.Client.Models;
using BTCPayServer.Security;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Tillstone.Payments;
using Tillstone.Services;

namespace Tillstone.Controllers;

// Shows the Stellar payments that are on no invoice, and lets the merchant link one to an invoice.
[Area(Plugin.Area)]
[Route("stores/{storeId}/tillstone/stellar/payments")]
[Authorize(Policy = Policies.CanViewInvoices, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
[AutoValidateAntiforgeryToken]
public class UIStellarPaymentsController(StellarPaymentLinkService links, NicolasDorier.RateLimits.IRateLimitService rateLimits,
    IAuthorizationService authorization, IStringLocalizer localizer) : Controller
{
    private LocalizedString TooManyRequests => localizer["Too many requests to Stellar in a short time. Wait a minute and try again."];

    // Address and before come from the "Older" button: one address of this store, and where its next page starts.
    [HttpGet("")]
    public async Task<IActionResult> Payments(string storeId, string address, long? before, CancellationToken cancellationToken)
    {
        var addresses = links.GetAddresses(HttpContext.GetStoreData());
        if (address != null)
            addresses = addresses.Where(a => a.Address == address).ToList();
        if (!ModelState.IsValid || before < 0 || (before != null && address is null) || (address != null && addresses.Count == 0))
            return NotFound();

        var vm = new StellarPaymentsViewModel { StoreId = storeId, IsOlder = before != null };
        foreach (var (storeAddress, assets) in addresses)
        {
            StellarPaymentsPage page = null;
            string error = null;
            if (await IsRateLimited())
            {
                error = TooManyRequests;
                Response.StatusCode = 429;
            }
            else
            {
                try
                {
                    page = await links.GetPayments(storeId, storeAddress, assets, before, MayModifyInvoices, cancellationToken);
                }
                catch (StellarLinkException e)
                {
                    error = e.Message;
                }
            }
            vm.Addresses.Add(new StellarPaymentsViewModel.AddressList(storeAddress, JoinCodes(assets), page, error));
        }
        return View("StellarUnlinkedPayments", vm);
    }

    [HttpGet("{paymentMethodId}/{operationId}")]
    [Authorize(Policy = Policies.CanModifyInvoices, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
    public async Task<IActionResult> ChooseInvoice(string storeId, string paymentMethodId, string operationId, CancellationToken cancellationToken)
    {
        var asset = links.FindAsset(paymentMethodId);
        var address = links.GetAddresses(HttpContext.GetStoreData()).FirstOrDefault(a => a.Assets.Contains(asset)).Address;
        if (address is null)
            return NotFound();
        var vm = new StellarLinkPaymentViewModel { StoreId = storeId, PaymentMethodId = paymentMethodId, OperationId = operationId };
        if (await IsRateLimited())
            return Refused(vm, TooManyRequests, 429);
        try
        {
            (vm.Payment, vm.Suggestions) = await links.GetSuggestions(storeId, address, asset, operationId, MayModifyInvoices, cancellationToken);
            vm.InvoiceId = vm.Payment.InvoiceId;
        }
        catch (StellarLinkException e)
        {
            return Refused(vm, e.Message);
        }
        return View("StellarLinkPayment", vm);
    }

    [HttpGet("{paymentMethodId}/{operationId}/link")]
    [Authorize(Policy = Policies.CanModifyInvoices, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
    public Task<IActionResult> ConfirmLink(string storeId, string paymentMethodId, string operationId, string invoiceId, CancellationToken cancellationToken) =>
        CheckOrLink(storeId, paymentMethodId, operationId, invoiceId, false, cancellationToken);

    // Only the ids come from the form. Everything else is read from Horizon and the database again.
    [HttpPost("{paymentMethodId}/{operationId}/link")]
    [Authorize(Policy = Policies.CanModifyInvoices, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
    public Task<IActionResult> Link(string storeId, string paymentMethodId, string operationId, string invoiceId, CancellationToken cancellationToken) =>
        CheckOrLink(storeId, paymentMethodId, operationId, invoiceId, true, cancellationToken);

    private async Task<IActionResult> CheckOrLink(string storeId, string paymentMethodId, string operationId, string invoiceId, bool link, CancellationToken cancellationToken)
    {
        var asset = links.FindAsset(paymentMethodId);
        if (asset is null)
            return NotFound();
        invoiceId = invoiceId?.Trim();
        var vm = new StellarLinkPaymentViewModel { StoreId = storeId, PaymentMethodId = paymentMethodId, OperationId = operationId, InvoiceId = invoiceId };
        if (await IsRateLimited())
            return Refused(vm, TooManyRequests, 429);
        try
        {
            if (!link)
            {
                (vm.Payment, vm.Target) = await links.Check(storeId, asset, operationId, invoiceId, MayModifyInvoices, cancellationToken);
                return View("StellarLinkPayment", vm);
            }
            var (linked, state, changed) = await links.Link(storeId, asset, operationId, invoiceId, User.GetId(), MayModifyInvoices, cancellationToken);
            return ToInvoice(storeId, linked.Target.Invoice.Id, state.Status == InvoiceStatus.Settled ? StatusMessageModel.StatusSeverity.Success : StatusMessageModel.StatusSeverity.Warning,
                Describe(asset, linked.Payment.Received.Payment.Amount, state, changed));
        }
        catch (StellarLinkException e) when (link && e.AlreadyOnInvoiceId != null && e.AlreadyOnInvoiceId == invoiceId)
        {
            // A double click, or the listener was first. The payment is where the merchant wanted it.
            return ToInvoice(storeId, invoiceId, StatusMessageModel.StatusSeverity.Info, localizer["This payment is already recorded on this invoice. It was not recorded again."]);
        }
        catch (StellarLinkException e)
        {
            return Refused(vm, e.Message);
        }
    }

    // For another store than the one of this page. BTCPay's check gives a server admin this permission only in the
    // stores where they have a role, so that is a question of its own.
    private async Task<bool> MayModifyInvoices(string storeId)
    {
        if (User.IsInRole(Roles.ServerAdmin))
            return true;
        // BTCPay remembers the store it checked last as the store of the page and the menu.
        var storeOfThePage = HttpContext.Items[BuiltInPermissionHandler.StoreKey];
        try
        {
            return (await authorization.AuthorizeAsync(User, storeId, Policies.CanModifyInvoices)).Succeeded;
        }
        finally
        {
            HttpContext.Items[BuiltInPermissionHandler.StoreKey] = storeOfThePage;
        }
    }

    // "XLM", "XLM and USDC" or "XLM, USDC and EURC".
    private string JoinCodes(List<StellarAsset> assets)
    {
        var codes = assets.Select(a => a.Code).ToArray();
        return codes.Length switch
        {
            1 => codes[0],
            2 => localizer["{0} and {1}", codes[0], codes[1]],
            _ => localizer["{0}, {1} and {2}", string.Join(", ", codes[..^2]), codes[^2], codes[^1]]
        };
    }

    // BTCPay shows the status of an invoice in English in every language, so it is the same word here.
    private LocalizedString Describe(StellarAsset asset, decimal amount, InvoiceState state, bool changed)
    {
        var paid = $"{StellarTransactions.Format(amount)} {asset.Code}";
        if (!changed)
            return localizer["{0} is now linked to this invoice. The status of the invoice is still {1}. If you expected another status, reload this page in a minute.", paid, state];
        return state switch
        {
            // The last value is the text on BTCPay's own button.
            { Status: InvoiceStatus.Expired, ExceptionStatus: InvoiceExceptionStatus.PaidLate } =>
                localizer["{0} is now linked to this invoice. BTCPay Server changed the status of the invoice to {1}. That is because the invoice had expired before the payment was recorded. If you accept the payment, click the status below and choose \"{2}\".", paid, state, localizer["Mark as settled"]],
            { ExceptionStatus: InvoiceExceptionStatus.PaidPartial } =>
                localizer["{0} is now linked to this invoice. BTCPay Server changed the status of the invoice to {1}. The payment is less than the invoice asks for.", paid, state],
            _ => localizer["{0} is now linked to this invoice. BTCPay Server changed the status of the invoice to {1}.", paid, state]
        };
    }

    private IActionResult ToInvoice(string storeId, string invoiceId, StatusMessageModel.StatusSeverity severity, string message)
    {
        TempData.SetStatusMessageModel(new StatusMessageModel { Severity = severity, Message = message });
        return RedirectToAction("Invoice", "UIInvoice", new { area = "", storeId, invoiceId });
    }

    private ViewResult Refused(StellarLinkPaymentViewModel vm, string error, int status = 400)
    {
        vm.Error = error;
        Response.StatusCode = status;
        return View("StellarLinkPayment", vm);
    }

    // One call for each request to Horizon, at the same rate per user as the refund screen.
    private async Task<bool> IsRateLimited() =>
        !await rateLimits.Throttle(UIStellarWalletController.RateLimitZone, $"payments-{User.GetId()}", HttpContext.RequestAborted);
}
