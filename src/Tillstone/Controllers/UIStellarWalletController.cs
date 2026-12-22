using System;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using BTCPayServer.Filters;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;
using Newtonsoft.Json.Linq;
using StellarDotnetSdk.Accounts;
using StellarDotnetSdk.Assets;
using StellarDotnetSdk.Memos;
using StellarDotnetSdk.Operations;
using StellarDotnetSdk.Requests;
using StellarDotnetSdk.Responses;
using StellarDotnetSdk.Transactions;
using Tillstone.Payments;
using Tillstone.Services;
using TimeBounds = StellarDotnetSdk.Transactions.TimeBounds;

namespace Tillstone.Controllers;

// Lets the checkout pay through a browser wallet such as Varial (formerly Freighter). The server builds
// the unsigned transaction, the wallet signs it in the customer's browser, and the server submits it.
// Tillstone never sees a secret key.
[Area(Plugin.Area)]
[AllowAnonymous]
// Public checkout endpoints without a login, like BTCPay's own invoice status endpoint.
[IgnoreAntiforgeryToken]
// Answers in the language of the store, like the checkout page. BTCPay finds the store through the invoice id in the route.
[Storefront]
[Route("tillstone/stellar/i/{invoiceId}")]
public class UIStellarWalletController(InvoiceRepository invoiceRepository, StellarNetwork network, StellarDotnetSdk.Server server,
    NicolasDorier.RateLimits.IRateLimitService rateLimits, IStringLocalizer localizer) : Controller
{
    // The most the customer can pay as network fee, in stroops (0.02 XLM). Stellar charges only what is
    // needed at that moment; the SDK default of 100 can be refused when the network is busy.
    internal const uint MaxFee = 200_000;

    // Limit build and submit, per visitor and for the whole server. See Plugin.Execute for the rates.
    internal const string RateLimitZone = "tillstone-wallet";
    internal const string ServerRateLimitZone = "tillstone-wallet-server";

    internal static LocalizedString TooManyAttempts(IStringLocalizer localizer) => localizer["Too many attempts, so nothing was sent. Wait a minute and try again."];

    public class BuildRequest
    {
        public string PaymentMethodId { get; set; }
        public string From { get; set; }
    }

    public class SubmitRequest
    {
        public string PaymentMethodId { get; set; }
        public string Xdr { get; set; }
    }

    [HttpPost("build")]
    public async Task<IActionResult> Build(string invoiceId, [FromBody] BuildRequest request)
    {
        if (await IsRateLimited())
            return Refuse(TooManyAttempts(localizer), 429);

        var (asset, prompt, memo, error) = await GetOpenPrompt(invoiceId, request?.PaymentMethodId);
        if (error != null)
            return Refuse(error);
        var from = (request.From ?? "").Trim();
        if (!StellarDotnetSdk.StrKey.IsValidEd25519PublicKey(from))
            return Refuse(localizer["The wallet did not give a valid Stellar address."]);
        var due = prompt.Calculate().Due;
        if (due <= 0)
            return Refuse(localizer["Nothing is due on this invoice."]);

        AccountResponse account;
        try
        {
            account = await server.Accounts.Account(from);
        }
        catch (HttpResponseException e) when (e.StatusCode == 404)
        {
            return Refuse(localizer["This wallet account does not exist on Stellar {0}.", network.Name]);
        }
        catch (Exception)
        {
            return Refuse(localizer["Could not reach Stellar to prepare the payment. Try again."]);
        }

        var amount = Format(due);
        var destination = KeyPair.FromAccountId(prompt.Destination);
        var destAsset = ToSdkAsset(asset);
        Operation operation;
        LocalizedString approve;
        if (asset.Issuer.Length == 0 || HoldsEnough(account, asset, due))
        {
            operation = new PaymentOperation(destination, destAsset, amount);
            approve = localizer["Approve the payment in your wallet: {0}.", $"{amount} {asset.Code}"];
        }
        else
        {
            // The customer has no (or not enough) of the asset: pay with XLM, converted on the Stellar DEX.
            Page<PathResponse> paths;
            try
            {
                paths = await server.PathStrictReceive
                    .SourceAssets(new Asset[] { new AssetTypeNative() })
                    .DestinationAsset(destAsset)
                    .DestinationAmount(amount)
                    .Execute();
            }
            catch (Exception)
            {
                return Refuse(localizer["Could not reach Stellar to find an XLM price. Try again."]);
            }
            var best = paths.Records
                .OrderBy(p => decimal.Parse(p.SourceAmount, CultureInfo.InvariantCulture))
                .FirstOrDefault();
            if (best is null)
                return Refuse(localizer["To pay this invoice you need {0}. Your wallet has less, and Stellar cannot convert XLM to {1} right now.", $"{amount} {asset.Code}", asset.Code]);
            // Allow 2% price movement between now and the moment the customer signs.
            var sendMax = Format(RoundUp(decimal.Parse(best.SourceAmount, CultureInfo.InvariantCulture) * 1.02m));
            operation = new PathPaymentStrictReceiveOperation(new AssetTypeNative(), sendMax, destination, destAsset, amount, best.Path.ToArray());
            approve = localizer["Approve the payment in your wallet: at most {0}.", $"{sendMax} XLM"];
        }

        var transaction = new TransactionBuilder(account)
            .SetFee(MaxFee)
            .AddOperation(operation)
            .AddMemo(Memo.Text(memo))
            .AddTimeBounds(new TimeBounds(0, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 300))
            .Build();
        return Ok(new { xdr = transaction.ToUnsignedEnvelopeXdrBase64(), networkPassphrase = network.Passphrase, approve = approve.Value });
    }

    [HttpPost("submit")]
    public async Task<IActionResult> Submit(string invoiceId, [FromBody] SubmitRequest request)
    {
        if (await IsRateLimited())
            return Refuse(TooManyAttempts(localizer), 429);

        var (asset, prompt, memo, error) = await GetOpenPrompt(invoiceId, request?.PaymentMethodId);
        if (error != null)
            return Refuse(error);
        Transaction transaction;
        try
        {
            transaction = Transaction.FromEnvelopeXdr(request.Xdr ?? "");
        }
        catch (Exception)
        {
            return Refuse(localizer["The signed transaction could not be read."]);
        }
        if (!IsPaymentFor(transaction, prompt.Destination, ToSdkAsset(asset), memo))
            return Refuse(localizer["This transaction is not the payment for this invoice."]);

        SubmitTransactionResponse result = null;
        try
        {
            result = await server.SubmitTransaction(transaction);
        }
        catch (Exception)
        {
            // Stellar may have the payment, so this counts as an answer that says nothing.
        }
        return StellarRefundRules.StatusAfterSubmit(result) switch
        {
            StellarRefundStatus.Completed => Ok(new { hash = result.Hash }),
            StellarRefundStatus.Failed => Refuse(localizer["Stellar refused the payment ({0}).", RefusalCodes(result)]),
            // Uncertain tells the checkout to keep its button off.
            _ => StatusCode(400, new { error = localizer["Stellar did not confirm the payment in time. It may still arrive, so do not pay again yet. If this page has not changed after 10 minutes, reload it and try again."].Value, uncertain = true })
        };
    }

    private ObjectResult Refuse(LocalizedString error, int status = 400) => StatusCode(status, new { error = error.Value });

    // For example "tx_failed, op_underfunded". Null or empty when Stellar did not say why.
    internal static string RefusalCodes(SubmitTransactionResponse result)
    {
        var codes = result?.SubmitTransactionResponseExtras?.ExtrasResultCodes;
        return codes is null
            ? null
            : string.Join(", ", new[] { codes.TransactionResultCode }
                .Concat(codes.OperationsResultCodes ?? new())
                .Where(c => !string.IsNullOrEmpty(c)));
    }

    // True when the transaction is a payment for this invoice: one payment or path payment of the invoice
    // asset to the store address, with the invoice memo. The amount is not checked here: BTCPay books a
    // smaller amount as a partial payment, and an exact check could fail after another partial payment.
    internal static bool IsPaymentFor(Transaction transaction, string destination, Asset asset, string memo)
    {
        if (transaction.Operations.Length != 1)
            return false;
        var operation = transaction.Operations[0];
        string to;
        Asset received;
        if (operation is PaymentOperation payment)
        {
            to = payment.Destination.AccountId;
            received = payment.Asset;
        }
        else if (operation is PathPaymentStrictReceiveOperation pathPayment)
        {
            to = pathPayment.Destination.AccountId;
            received = pathPayment.DestAsset;
        }
        else
        {
            return false;
        }
        return to == destination
               && received.CanonicalName() == asset.CanonicalName()
               && transaction.Memo is MemoText text
               && text.MemoTextValue == memo;
    }

    // The visitor's own limit goes first, so calls that it refuses do not count for the whole server.
    private async Task<bool> IsRateLimited() =>
        !await rateLimits.Throttle(RateLimitZone, VisitorKey(HttpContext.Connection.RemoteIpAddress), HttpContext.RequestAborted)
        || !await rateLimits.Throttle(ServerRateLimitZone, "all", HttpContext.RequestAborted);

    // One IPv6 connection has a whole /64 of addresses, so those count as one visitor.
    private static string VisitorKey(IPAddress address)
    {
        if (address is null)
            return "unknown";
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        return address.AddressFamily == AddressFamily.InterNetworkV6
            ? Convert.ToHexString(address.GetAddressBytes(), 0, 8)
            : address.ToString();
    }

    private async Task<(StellarAsset Asset, PaymentPrompt Prompt, string Memo, LocalizedString Error)> GetOpenPrompt(
        string invoiceId, string paymentMethodId)
    {
        var asset = network.Assets.FirstOrDefault(a => a.PaymentMethodId.ToString() == paymentMethodId);
        if (asset is null)
            return (null, null, null, localizer["Unknown Stellar payment method."]);
        var invoice = await invoiceRepository.GetInvoice(invoiceId);
        if (invoice is null || invoice.Status != BTCPayServer.Client.Models.InvoiceStatus.New)
            return (null, null, null, localizer["This invoice is not open for payment."]);
        var prompt = invoice.GetPaymentPrompt(asset.PaymentMethodId);
        var memo = prompt?.Details?.Value<string>("memo");
        if (prompt is null || string.IsNullOrEmpty(prompt.Destination) || string.IsNullOrEmpty(memo))
            return (null, null, null, localizer["This invoice cannot be paid in {0} on Stellar.", asset.Code]);
        return (asset, prompt, memo, null);
    }

    internal static Asset ToSdkAsset(StellarAsset asset) =>
        asset.Issuer.Length == 0
            ? new AssetTypeNative()
            : new AssetTypeCreditAlphaNum4(asset.Code, asset.Issuer);

    private static bool HoldsEnough(AccountResponse account, StellarAsset asset, decimal due) =>
        account.Balances.Any(b => b.AssetCode == asset.Code && b.AssetIssuer == asset.Issuer
                                  && decimal.Parse(b.BalanceString, CultureInfo.InvariantCulture) >= due);

    private static decimal RoundUp(decimal value) => decimal.Ceiling(value * 10_000_000m) / 10_000_000m;

    internal static string Format(decimal value) => value.ToString("0.#######", CultureInfo.InvariantCulture);
}
