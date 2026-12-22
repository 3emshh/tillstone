using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Data;
using BTCPayServer.Services.Invoices;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using StellarDotnetSdk.Accounts;
using StellarDotnetSdk.Assets;
using StellarDotnetSdk.Memos;
using StellarDotnetSdk.Operations;
using StellarDotnetSdk.Requests;
using StellarDotnetSdk.Responses;
using StellarDotnetSdk.Transactions;
using Tillstone.Controllers;
using Tillstone.Payments;
using TimeBounds = StellarDotnetSdk.Transactions.TimeBounds;

namespace Tillstone.Services;

// Where refunds are read from and saved. The tests replace it, so they need no database.
public interface IStellarRefundStore
{
    Task<InvoiceEntity> GetInvoice(string invoiceId);
    Task SavePayment(PaymentEntity payment);
}

public class StellarRefundStore(InvoiceRepository invoiceRepository) : IStellarRefundStore
{
    public Task<InvoiceEntity> GetInvoice(string invoiceId) => invoiceRepository.GetInvoice(invoiceId);

    // Not with BTCPay's PaymentService.UpdatePayments: that finds a payment by its id only, and fails when a contract
    // paid in two assets in one operation. Those two payments have the same id and another payment method.
    public async Task SavePayment(PaymentEntity payment)
    {
        await using var context = invoiceRepository.DbContextFactory.CreateContext();
        var saved = await context.Payments.FindAsync(payment.Id, payment.PaymentMethodId.ToString());
        saved.SetBlob(payment);
        await context.SaveChangesAsync();
    }
}

// The message is written for the merchant.
public class StellarRefundException(LocalizedString message) : Exception(message);

public record StellarRefundTarget(string StoreId, string InvoiceId, string PaymentId);

public record StellarRefundablePayment(PaymentEntity Payment, StellarAsset Asset, StellarPaymentData Details)
{
    public decimal Refundable => StellarRefundRules.Refundable(Payment.Value, Details.Refunds);
}

public class StellarRefundRequest
{
    public string From { get; set; }
    public string Address { get; set; }
    public string Amount { get; set; }
    public string MemoType { get; set; }
    public string Memo { get; set; }
}

// What the merchant sees before signing. Notice is set when the customer gets another asset than the store sends.
public record StellarRefundProposal(string Xdr, string NetworkPassphrase, string From, string Address, string Memo,
    string Sends, string Receives, string Fee, string Notice);

// Refunds a Stellar payment from the merchant's own wallet. Build makes the unsigned transaction and Submit
// sends it once the wallet has signed it. Tillstone never sees a secret key.
public class StellarRefundService(
    IStellarRefundStore store,
    PaymentMethodHandlerDictionary handlers,
    StellarNetwork network,
    StellarDotnetSdk.Server server,
    IMemoryCache cache,
    IStringLocalizer localizer,
    ILogger<StellarRefundService> logger)
{
    private static readonly TimeSpan TimeToSign = TimeSpan.FromMinutes(5);

    private sealed record CacheKey(string TransactionHash);
    private sealed record BuiltRefund(StellarRefundTarget Target, StellarRefund Refund);

    // Held while refunds are read, checked and saved, so two requests can never both use the same amount.
    // Never held while waiting for Stellar.
    private readonly SemaphoreSlim changes = new(1, 1);

    // The payment, or null when it is not a settled Stellar payment on an invoice of this store.
    public async Task<StellarRefundablePayment> Find(StellarRefundTarget target)
    {
        var invoice = await store.GetInvoice(target.InvoiceId);
        if (invoice is null || invoice.StoreId != target.StoreId)
            return null;
        var payment = invoice.GetPayments(false).FirstOrDefault(p => p.Id == target.PaymentId);
        var asset = network.Assets.FirstOrDefault(a => a.PaymentMethodId == payment?.PaymentMethodId);
        if (asset is null || payment.Status != PaymentStatus.Settled)
            return null;
        return new StellarRefundablePayment(payment, asset, payment.GetDetails<StellarPaymentData>(handlers[asset.PaymentMethodId]));
    }

    // Asks Stellar what became of the pending refunds of this payment.
    public async Task<StellarRefundablePayment> CheckPending(StellarRefundTarget target)
    {
        var payment = await Find(target);
        if (payment is null)
            return null;
        foreach (var refund in payment.Details.Refunds.Where(r => r.Status == StellarRefundStatus.Pending).ToList())
        {
            var status = await LookUp(refund);
            if (status != StellarRefundStatus.Pending)
                payment = await SaveStatus(target, refund.TransactionHash, status);
        }
        return payment;
    }

    public async Task<StellarRefundProposal> Build(StellarRefundTarget target, StellarRefundRequest request)
    {
        var payment = await CheckPending(target) ?? throw NotFound();
        var asset = payment.Asset;
        var address = (request.Address ?? "").Trim();
        var error = StellarAddress.Validate(address, localizer);
        if (error != null)
            throw new StellarRefundException(error);
        if (!StellarDotnetSdk.StrKey.IsValidEd25519PublicKey(request.From))
            throw new StellarRefundException(localizer["The wallet did not give a valid Stellar address."]);
        if (address == request.From || address == payment.Payment.Destination)
            throw new StellarRefundException(localizer["This is your own address. Enter the address of the customer."]);
        error = StellarRefundRules.ReadAmount(request.Amount, payment.Refundable, asset.Code, localizer, out var amount);
        if (error != null)
            throw new StellarRefundException(error);
        var memo = ReadMemo(request.MemoType, request.Memo);

        var wallet = await GetAccount(request.From) ??
            throw new StellarRefundException(localizer["Your wallet account does not exist on Stellar {0}.", network.Name]);
        var customer = await GetAccount(address) ??
            throw new StellarRefundException(localizer["The address {0} does not exist on Stellar {1}, so it cannot receive a refund. Ask the customer for another address.", address, network.Name]);
        if (memo is null && StellarRefundRules.RequiresMemo(customer))
            throw new StellarRefundException(localizer["This address only accepts payments with a memo. It probably belongs to an exchange. Ask the customer which memo to use."]);
        CheckBalance(wallet, asset, amount);

        var amountText = UIStellarWalletController.Format(amount);
        var sends = $"{amountText} {asset.Code}";
        var destination = KeyPair.FromAccountId(address);
        var sdkAsset = UIStellarWalletController.ToSdkAsset(asset);
        Operation operation;
        string receives;
        string converted = "";
        string notice = null;
        if (StellarRefundRules.CanReceive(customer, asset, amount))
        {
            operation = new PaymentOperation(destination, sdkAsset, amountText);
            receives = sends;
        }
        else
        {
            var quote = await GetXlmQuote(sdkAsset, amountText, asset.Code);
            var best = StellarRefundRules.Parse(quote.DestinationAmount);
            var minimum = StellarRefundRules.MinimumReceived(best);
            if (minimum <= 0)
                throw new StellarRefundException(localizer["{0} is too little to convert to XLM. Ask the customer for an address that accepts {1}.", sends, asset.Code]);
            var minimumText = UIStellarWalletController.Format(minimum);
            operation = new PathPaymentStrictSendOperation(sdkAsset, amountText, destination, new AssetTypeNative(), minimumText, quote.Path.ToArray());
            converted = $"{StellarRefund.AtLeast}{minimumText} XLM";
            receives = localizer["at least {0} (about {1} at the current rate)", $"{minimumText} XLM", $"{UIStellarWalletController.Format(best)} XLM"];
            notice = localizer["This address cannot receive {0}: it has no {1} trustline, or not enough room on it. If you continue, {0} leaves your wallet and Stellar converts it, so the customer gets XLM.", sends, asset.Code];
        }

        var createdAt = DateTimeOffset.UtcNow;
        var validUntil = DateTimeOffset.FromUnixTimeSeconds((createdAt + TimeToSign).ToUnixTimeSeconds());
        var builder = new TransactionBuilder(wallet)
            .SetFee(UIStellarWalletController.MaxFee)
            .AddOperation(operation)
            .AddTimeBounds(new TimeBounds(0, validUntil.ToUnixTimeSeconds()));
        if (memo != null)
            builder.AddMemo(memo);
        var transaction = builder.Build();

        var refund = new StellarRefund
        {
            TransactionHash = HashOf(transaction),
            Amount = amount,
            Currency = asset.Code,
            Address = address,
            Receives = converted,
            CreatedAt = createdAt,
            ValidUntil = validUntil
        };
        cache.Set(new CacheKey(refund.TransactionHash), new BuiltRefund(target, refund), validUntil);
        return new StellarRefundProposal(transaction.ToUnsignedEnvelopeXdrBase64(), network.Passphrase, request.From, address,
            memo switch { null => "", MemoId id => $"{id.IdValue} (ID)", _ => request.Memo.Trim() }, sends, receives, localizer["at most {0}", $"{UIStellarWalletController.Format(MaxFeeInXlm)} XLM"], notice);
    }

    // Sends a transaction that Build made for this payment and that the merchant's wallet signed.
    public async Task<(StellarRefundStatus Status, string Message)> Submit(StellarRefundTarget target, string xdr)
    {
        if (await Find(target) is null)
            throw NotFound();
        string envelope, hash;
        try
        {
            var transaction = Transaction.FromEnvelopeXdr(xdr ?? "");
            hash = HashOf(transaction);
            envelope = transaction.ToEnvelopeXdrBase64();
        }
        catch (Exception)
        {
            throw new StellarRefundException(localizer["The signed transaction could not be read. Nothing was sent."]);
        }
        if (!cache.TryGetValue(new CacheKey(hash), out BuiltRefund built) || built.Target != target)
            throw new StellarRefundException(localizer["This is not the refund that was prepared for this payment, or it took longer than 5 minutes to sign. Nothing was sent. Prepare the refund again."]);

        await SavePending(target, built.Refund);

        SubmitTransactionResponse response = null;
        try
        {
            // Build already checked whether the address requires a memo.
            response = await server.SubmitTransaction(envelope, new SubmitTransactionOptions { SkipMemoRequiredCheck = true });
        }
        catch (Exception e)
        {
            logger.LogWarning("Tillstone: no answer from Stellar for refund {TransactionHash}, it stays pending: {Error}", hash, e.Message);
        }
        var status = StellarRefundRules.StatusAfterSubmit(response);
        if (status != StellarRefundStatus.Pending)
            await SaveStatus(target, hash, status);
        var refunded = $"{UIStellarWalletController.Format(built.Refund.Amount)} {built.Refund.Currency}";
        return (status, status switch
        {
            StellarRefundStatus.Completed => localizer["Refund of {0} sent.", refunded],
            StellarRefundStatus.Failed => localizer["Stellar refused the refund ({0}). The customer did not receive anything.", UIStellarWalletController.RefusalCodes(response)],
            _ => localizer["Stellar did not confirm the refund of {0} yet. It may still arrive, so do not send it again from your wallet. Open this page again in a few minutes to see the result.", refunded]
        });
    }

    private static decimal MaxFeeInXlm => UIStellarWalletController.MaxFee / 10_000_000m;

    private StellarRefundException NotFound() => new(localizer["This payment cannot be refunded here."]);

    // The network comes from StellarNetwork: the SDK's Network.Current is a static that Tillstone never sets.
    private string HashOf(Transaction transaction) =>
        Convert.ToHexStringLower(transaction.Hash(new StellarDotnetSdk.Network(network.Passphrase)));

    private async Task SavePending(StellarRefundTarget target, StellarRefund refund)
    {
        await changes.WaitAsync();
        try
        {
            var payment = await Find(target) ?? throw NotFound();
            if (payment.Details.Refunds.Any(r => r.TransactionHash == refund.TransactionHash))
                throw new StellarRefundException(localizer["This refund was already sent. Reload the page to see its status."]);
            if (refund.Amount > payment.Refundable)
                throw new StellarRefundException(localizer["At most {0} of this payment can still be refunded. Nothing was sent.", $"{UIStellarWalletController.Format(payment.Refundable)} {refund.Currency}"]);
            payment.Details.Refunds.Add(refund);
            await Save(payment);
        }
        finally
        {
            changes.Release();
        }
    }

    private async Task<StellarRefundablePayment> SaveStatus(StellarRefundTarget target, string hash, StellarRefundStatus status)
    {
        await changes.WaitAsync();
        try
        {
            var payment = await Find(target) ?? throw NotFound();
            var refund = payment.Details.Refunds.Single(r => r.TransactionHash == hash);
            if (refund.Status == StellarRefundStatus.Pending)
            {
                refund.Status = status;
                await Save(payment);
                logger.LogInformation("Tillstone: refund of {Amount} {Currency} for invoice {InvoiceId} in transaction {TransactionHash}: {Status}",
                    refund.Amount, refund.Currency, target.InvoiceId, hash, status);
            }
            return payment;
        }
        finally
        {
            changes.Release();
        }
    }

    private Task Save(StellarRefundablePayment payment)
    {
        payment.Payment.SetDetails(handlers[payment.Asset.PaymentMethodId], payment.Details);
        return store.SavePayment(payment.Payment);
    }

    private async Task<StellarRefundStatus> LookUp(StellarRefund refund)
    {
        try
        {
            // Read before the transaction, so "not found" covers at least every ledger up to this one.
            var history = await server.RootAsync();
            try
            {
                var transaction = await server.Transactions.Transaction(refund.TransactionHash);
                return transaction.Successful ? StellarRefundStatus.Completed : StellarRefundStatus.Failed;
            }
            catch (HttpResponseException e) when (e.StatusCode == 404)
            {
                var firstLedger = await server.Ledgers.Ledger(history.HistoryElderLedger);
                return StellarRefundRules.NeverArrived(refund, firstLedger.ClosedAt, history.HistoryLatestLedgerClosedAt)
                    ? StellarRefundStatus.Failed
                    : StellarRefundStatus.Pending;
            }
        }
        catch (Exception e)
        {
            logger.LogWarning("Tillstone: could not check refund {TransactionHash}, it stays pending: {Error}", refund.TransactionHash, e.Message);
            return StellarRefundStatus.Pending;
        }
    }

    // Null when the account does not exist.
    private async Task<AccountResponse> GetAccount(string address)
    {
        try
        {
            return await server.Accounts.Account(address);
        }
        catch (HttpResponseException e) when (e.StatusCode == 404)
        {
            return null;
        }
        catch (Exception)
        {
            throw new StellarRefundException(localizer["Could not reach Stellar to prepare the refund. Try again."]);
        }
    }

    private async Task<PathResponse> GetXlmQuote(Asset asset, string amount, string code)
    {
        Page<PathResponse> paths;
        try
        {
            paths = await server.PathStrictSend
                .SourceAsset(asset)
                .SourceAmount(amount)
                .DestinationAssets(new Asset[] { new AssetTypeNative() })
                .Execute();
        }
        catch (Exception)
        {
            throw new StellarRefundException(localizer["Could not reach Stellar to find an XLM price. Try again."]);
        }
        return paths.Records.MaxBy(p => StellarRefundRules.Parse(p.DestinationAmount)) ??
            throw new StellarRefundException(localizer["This address cannot receive {0}, and {0} cannot be converted to XLM on Stellar right now. Ask the customer for an address that accepts {0}.", code]);
    }

    private void CheckBalance(AccountResponse wallet, StellarAsset asset, decimal amount)
    {
        var xlm = StellarRefundRules.Spendable(wallet, network.Xlm);
        if (asset == network.Xlm)
        {
            if (xlm < amount + MaxFeeInXlm)
                throw new StellarRefundException(localizer["Your wallet can spend {0}. This refund needs {1} plus at most {2} for the network fee.",
                    $"{UIStellarWalletController.Format(xlm)} XLM", $"{UIStellarWalletController.Format(amount)} XLM", $"{UIStellarWalletController.Format(MaxFeeInXlm)} XLM"]);
            return;
        }
        var spendable = StellarRefundRules.Spendable(wallet, asset);
        if (spendable < amount)
            throw new StellarRefundException(localizer["Your wallet can spend {0}. This refund needs {1}.",
                $"{UIStellarWalletController.Format(spendable)} {asset.Code}", $"{UIStellarWalletController.Format(amount)} {asset.Code}"]);
        if (xlm < MaxFeeInXlm)
            throw new StellarRefundException(localizer["Your wallet needs at least {0} to spend for the network fee.", $"{UIStellarWalletController.Format(MaxFeeInXlm)} XLM"]);
    }

    private Memo ReadMemo(string type, string value)
    {
        value = (value ?? "").Trim();
        if (value.Length == 0)
            return null;
        if (type == "id")
            return ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                ? Memo.Id(id)
                : throw new StellarRefundException(localizer["A memo of the type ID is a whole number."]);
        if (Encoding.UTF8.GetByteCount(value) > 28)
            throw new StellarRefundException(localizer["A text memo has at most 28 characters."]);
        return Memo.Text(value);
    }
}
