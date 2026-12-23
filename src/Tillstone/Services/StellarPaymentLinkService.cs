using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Services.Invoices;
using Dapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using StellarDotnetSdk.Exceptions;
using StellarDotnetSdk.Requests;
using Tillstone.Payments;
using StoreData = BTCPayServer.Data.StoreData;

namespace Tillstone.Services;

// The message is written for the merchant. It never says anything about an invoice of another store.
public class StellarLinkException(LocalizedString message) : Exception(message)
{
    // Set when the payment is already on this invoice, for example after a double click.
    public string AlreadyOnInvoiceId { get; init; }
}

// A payment that reached a store address. Transfers is how many transfers in this asset the operation made to
// the address: only a contract can make more than one.
public record StellarReceivedPayment(StellarAsset Asset, IncomingPayment Payment, bool ThroughContract, int Transfers);

// InvoiceId is the invoice of this store that the memo belongs to, if any.
public record StellarUnlinkedPayment(StellarReceivedPayment Received, LocalizedString Reason, string InvoiceId, bool CanLink);

// Older is where the next page starts, or null. Unreadable has the transaction hashes of records that could not be read.
public record StellarPaymentsPage(List<StellarUnlinkedPayment> Payments, List<string> Unreadable, int Read, DateTimeOffset? Since, long? Older);

// Due is null when the customer chooses the amount.
public record StellarInvoiceToLink(InvoiceEntity Invoice, decimal? Due);

public record StellarLinkProposal(StellarUnlinkedPayment Payment, StellarInvoiceToLink Target);

// Finds the payments to a store that are on no invoice, and links one to an invoice when the merchant asks for it.
// Nothing about them is stored: every page comes straight from Horizon.
// MayModifyInvoices tells whether the user may modify the invoices of the store with this id.
public class StellarPaymentLinkService(
    InvoiceRepository invoiceRepository,
    PaymentMethodHandlerDictionary handlers,
    StellarPaymentRecorder recorder,
    StellarNetwork network,
    HorizonClient horizon,
    IStringLocalizer localizer,
    ILogger<StellarPaymentLinkService> logger)
{
    internal const int MaxInvoicesToCompare = 500;

    internal TimeSpan HorizonTimeout { get; init; } = TimeSpan.FromSeconds(15);
    internal TimeSpan StatusTimeout { get; init; } = TimeSpan.FromSeconds(3);

    // Held while a payment is recorded, so an invoice never gets two payments from one operation. Not held while waiting for Stellar.
    private readonly SemaphoreSlim changes = new(1, 1);

    // The addresses of this store with the assets each one is for. An asset that is switched off counts too,
    // because an invoice from before that can still be paid in it.
    public List<(string Address, List<StellarAsset> Assets)> GetAddresses(StoreData store) => network.Assets
        .Select(asset => (Asset: asset, store.GetPaymentMethodConfig<StellarPaymentMethodConfig>(asset.PaymentMethodId, handlers)?.Address))
        .Where(a => !string.IsNullOrEmpty(a.Address))
        .GroupBy(a => a.Address, a => a.Asset)
        .Select(g => (g.Key, g.ToList()))
        .ToList();

    public StellarAsset FindAsset(string paymentMethodId) =>
        network.Assets.FirstOrDefault(a => a.PaymentMethodId.ToString() == paymentMethodId);

    // One page of Horizon's payments to this address, without the ones that are on an invoice.
    public async Task<StellarPaymentsPage> GetPayments(string storeId, string address, List<StellarAsset> assets, long? before,
        Func<string, Task<bool>> mayModifyInvoices, CancellationToken cancellationToken)
    {
        List<JsonElement> records;
        try
        {
            records = await AskHorizon(ct => horizon.GetLatestPayments(address, before, ct), cancellationToken);
        }
        catch (HttpResponseException e) when (e.StatusCode == 404)
        {
            throw new StellarLinkException(localizer["This account does not exist on Stellar {0} yet.", network.Name]);
        }

        var received = new List<StellarReceivedPayment>();
        var unreadable = new List<string>();
        foreach (var record in records)
        {
            try
            {
                received.AddRange(ReadReceived(record, address).Where(r => assets.Contains(r.Asset)));
            }
            catch (System.FormatException)
            {
                unreadable.Add(IncomingPayment.ReadTransactionHash(record));
            }
        }

        var ids = received.Select(r => r.Payment.Id).Distinct().ToArray();
        await using var context = invoiceRepository.DbContextFactory.CreateContext();
        var recorded = (await context.Payments
                .Where(p => ids.Contains(p.Id))
                .Select(p => new { p.Id, p.PaymentMethodId })
                .ToListAsync(cancellationToken))
            .Select(p => (p.Id, p.PaymentMethodId))
            .ToHashSet();
        received.RemoveAll(r => recorded.Contains((r.Payment.Id, r.Asset.PaymentMethodId.ToString())));

        var last = records.LastOrDefault();
        return new StellarPaymentsPage(
            await Explain(storeId, address, received, mayModifyInvoices, cancellationToken),
            unreadable,
            records.Count,
            records.Count > 0 && last.TryGetProperty("created_at", out var createdAt) && createdAt.TryGetDateTimeOffset(out var since) ? since : null,
            records.Count == HorizonClient.PageSize ? long.Parse(IncomingPayment.ReadPagingToken(last), CultureInfo.InvariantCulture) : null);
    }

    // The payment, with the invoices of this store it could be for. Address is the store's own address for this asset.
    public async Task<(StellarUnlinkedPayment Payment, List<StellarInvoiceToLink> Suggestions)> GetSuggestions(
        string storeId, string address, StellarAsset asset, string operationId, Func<string, Task<bool>> mayModifyInvoices, CancellationToken cancellationToken)
    {
        await ThrowIfRecorded(storeId, asset, operationId, toThisStore: false);
        var payment = await GetPayment(storeId, address, asset, operationId, mayModifyInvoices, cancellationToken) ??
            throw new StellarLinkException(localizer["This operation is not a successful {0} payment to your address.", asset.Code]);
        var invoices = await invoiceRepository.GetInvoices(new InvoiceQuery
        {
            StoreId = [storeId],
            Status = [nameof(InvoiceStatus.New), nameof(InvoiceStatus.Expired)],
            EndDate = payment.Received.Payment.CreatedAt,
            Take = MaxInvoicesToCompare
        }, cancellationToken);
        return (payment, invoices
            .Where(i => i.GetPaymentPrompt(asset.PaymentMethodId)?.Destination == address)
            .Select(i => new StellarInvoiceToLink(i, GetDue(i, asset)))
            .Where(i => i.Due == payment.Received.Payment.Amount)
            .ToList());
    }

    // Checks everything again with Horizon and the database. Throws when this payment cannot be linked to this invoice.
    public async Task<StellarLinkProposal> Check(string storeId, StellarAsset asset, string operationId, string invoiceId,
        Func<string, Task<bool>> mayModifyInvoices, CancellationToken cancellationToken)
    {
        invoiceId = (invoiceId ?? "").Trim();
        var invoice = invoiceId.Length == 0 ? null : await invoiceRepository.GetInvoice(invoiceId);
        if (invoice is null || invoice.StoreId != storeId)
            throw NoInvoice();
        await ThrowIfRecorded(storeId, asset, operationId, toThisStore: false);
        ThrowIfNotOpen(invoice, operationId);
        var address = invoice.GetPaymentPrompt(asset.PaymentMethodId)?.Destination;
        if (string.IsNullOrEmpty(address))
            throw new StellarLinkException(localizer["This invoice cannot be paid in {0} on Stellar.", asset.Code]);

        var payment = await GetPayment(storeId, address, asset, operationId, mayModifyInvoices, cancellationToken) ??
            throw new StellarLinkException(localizer["This operation is not a successful {0} payment to the address of this invoice, {1}.", asset.Code, address]);
        if (!payment.CanLink)
            throw new StellarLinkException(payment.Reason);
        return new StellarLinkProposal(payment, new StellarInvoiceToLink(invoice, GetDue(invoice, asset)));
    }

    // Records the payment on the invoice, with everything as Horizon reports it now. Returns the status BTCPay gives
    // the invoice, and whether that is a new status.
    public async Task<(StellarLinkProposal Linked, InvoiceState State, bool Changed)> Link(
        string storeId, StellarAsset asset, string operationId, string invoiceId, string userId, Func<string, Task<bool>> mayModifyInvoices, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(userId);
        var proposal = await Check(storeId, asset, operationId, invoiceId, mayModifyInvoices, cancellationToken);
        var id = proposal.Target.Invoice.Id;
        InvoiceEntity invoice;
        // From here on the merchant closing the page must not stop it halfway, so without the cancellation token.
        await changes.WaitAsync(CancellationToken.None);
        try
        {
            invoice = await invoiceRepository.GetInvoice(id) ?? throw NoInvoice();
            await ThrowIfRecorded(storeId, asset, operationId, toThisStore: true);
            ThrowIfNotOpen(invoice, operationId);
            StellarRecordResult result;
            try
            {
                result = await recorder.Record(asset, invoice, proposal.Payment.Received.Payment, userId);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Tillstone: could not link the payment in transaction {TransactionHash} to invoice {InvoiceId}",
                    proposal.Payment.Received.Payment.TransactionHash, id);
                throw new StellarLinkException(localizer["BTCPay Server did not confirm that it saved the payment. Look at the invoice before you try again."]);
            }
            // The listener or another BTCPay process can still have been first.
            if (result != StellarRecordResult.Recorded)
                await ThrowIfRecorded(storeId, asset, operationId, toThisStore: true);
            if (result == StellarRecordResult.InvoiceIsGone)
                throw NoInvoice();
        }
        finally
        {
            changes.Release();
        }
        var before = invoice.GetInvoiceState();
        var state = await WaitForNewState(id, before);
        return (proposal, state, state != before);
    }

    private StellarLinkException NoInvoice() => new(localizer["This store has no invoice with this id."]);

    private static decimal? GetDue(InvoiceEntity invoice, StellarAsset asset) =>
        invoice.IsUnsetTopUp() ? null : invoice.GetPaymentPrompt(asset.PaymentMethodId).Calculate().Due;

    // BTCPay updates the invoice in the background, normally well within a second.
    private async Task<InvoiceState> WaitForNewState(string invoiceId, InvoiceState before)
    {
        var until = DateTimeOffset.UtcNow + StatusTimeout;
        while (true)
        {
            var state = (await invoiceRepository.GetInvoice(invoiceId))?.GetInvoiceState() ?? before;
            if (state != before || DateTimeOffset.UtcNow >= until)
                return state;
            await Task.Delay(100);
        }
    }

    private void ThrowIfNotOpen(InvoiceEntity invoice, string operationId)
    {
        if (invoice.Status is not (InvoiceStatus.New or InvoiceStatus.Expired))
            throw new StellarLinkException(localizer["The status of this invoice is {0}. Only a new or an expired invoice can get a payment.", invoice.GetInvoiceState()]);
        // BTCPay finds the payments of an invoice by their id, so it cannot have two with the same one.
        if (invoice.GetPayments(false).Any(p => p.Id == operationId))
            throw new StellarLinkException(localizer["This invoice already has a payment in another asset from the same operation. BTCPay Server cannot keep both on one invoice."]);
    }

    // Another store's invoice only counts for a payment to the address of this store (toThisStore), so a merchant
    // learns nothing about other payments on this server.
    private async Task ThrowIfRecorded(string storeId, StellarAsset asset, string operationId, bool toThisStore)
    {
        var recordedOn = await recorder.FindInvoiceId(asset, operationId);
        if (recordedOn is null)
            return;
        if ((await invoiceRepository.GetInvoice(recordedOn))?.StoreId == storeId)
            throw new StellarLinkException(localizer["This payment is already recorded on invoice {0}.", recordedOn]) { AlreadyOnInvoiceId = recordedOn };
        if (toThisStore)
            throw new StellarLinkException(localizer["This payment is already recorded on this server."]);
    }

    // Null when Horizon does not have it, or when it is not a successful payment in this asset to this address.
    private async Task<StellarUnlinkedPayment> GetPayment(string storeId, string address, StellarAsset asset, string operationId,
        Func<string, Task<bool>> mayModifyInvoices, CancellationToken cancellationToken)
    {
        if (!long.TryParse(operationId, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            return null;
        var record = await AskHorizon(ct => horizon.GetOperation(id, ct), cancellationToken);
        if (record is null)
            return null;
        StellarReceivedPayment received;
        try
        {
            // Horizon also accepts an id with zeros in front. That would be a second id for the same payment.
            received = ReadReceived(record.Value, address).FirstOrDefault(r => r.Asset == asset && r.Payment.Id == operationId);
        }
        catch (System.FormatException e)
        {
            logger.LogWarning("Tillstone: could not read operation {OperationId}: {Error}", operationId, e.Message);
            throw new StellarLinkException(localizer["Tillstone cannot read this payment. Check it by hand."]);
        }
        if (received is null)
            return null;
        await ThrowIfRecorded(storeId, asset, operationId, toThisStore: true);
        return (await Explain(storeId, address, [received], mayModifyInvoices, cancellationToken)).Single();
    }

    // The successful payments in this operation from someone else to this address, in the assets of this network.
    private List<StellarReceivedPayment> ReadReceived(JsonElement record, string address)
    {
        var plain = IncomingPayment.Read(record);
        var all = plain is null ? IncomingPayment.ReadContractTransfers(record, address) : [plain];
        return all
            .Where(p => p.TransactionSuccessful && p.To == address)
            .Select(p => (Asset: network.Assets.FirstOrDefault(a => a.Matches(p.AssetType, p.AssetCode, p.AssetIssuer)), Payment: p))
            .Where(p => p.Asset != null)
            .GroupBy(p => p.Asset)
            .SelectMany(g => g.Select(p => new StellarReceivedPayment(p.Asset, p.Payment, plain is null, g.Count())))
            .Where(r => r.Payment.From != address && r.Payment.Amount > 0)
            .ToList();
    }

    // Why each payment is on no invoice, and whether this user may link it.
    private async Task<List<StellarUnlinkedPayment>> Explain(string storeId, string address, List<StellarReceivedPayment> payments,
        Func<string, Task<bool>> mayModifyInvoices, CancellationToken cancellationToken)
    {
        var memos = payments.Select(p => StellarListener.ReadMemo(p.Payment.MemoType, p.Payment.Memo).Memo).Where(m => m != null).Distinct().ToArray();
        var paymentMethodIds = network.Assets.Select(a => a.PaymentMethodId.ToString()).ToArray();
        await using var context = invoiceRepository.DbContextFactory.CreateContext();
        var byMemo = (await context.AddressInvoices
                .Include(a => a.InvoiceData)
                .Where(a => memos.Contains(a.Address) && paymentMethodIds.Contains(a.PaymentMethodId))
                .AsNoTracking()
                .ToListAsync(cancellationToken))
            .ToDictionary(a => (a.Address, a.PaymentMethodId), a => invoiceRepository.ToEntity(a.InvoiceData));
        var otherStores = await FindOtherStores(context, storeId, address, paymentMethodIds, cancellationToken);
        var mayModifyAll = true;
        foreach (var otherStore in otherStores)
            mayModifyAll = mayModifyAll && await mayModifyInvoices(otherStore);
        return payments.Select(p => Explain(storeId, address, p, byMemo, otherStores, mayModifyAll)).ToList();
    }

    // The other stores that have this address in their settings now, for any asset. An asset that is switched off counts too.
    private static async Task<HashSet<string>> FindOtherStores(ApplicationDbContext context, string storeId, string address, string[] paymentMethodIds, CancellationToken cancellationToken) =>
        (await context.Database.GetDbConnection().QueryAsync<string>(new CommandDefinition(
            """
            SELECT "Id" FROM "Stores"
            WHERE "Id" <> @storeId AND EXISTS (
                SELECT 1 FROM unnest(@paymentMethodIds) AS pmi
                WHERE jsonb_extract_path_text("DerivationStrategies", pmi, 'address') = @address);
            """,
            new { storeId, address, paymentMethodIds }, cancellationToken: cancellationToken)))
        .ToHashSet();

    private StellarUnlinkedPayment Explain(string storeId, string address, StellarReceivedPayment received,
        Dictionary<(string Memo, string PaymentMethodId), InvoiceEntity> byMemo, HashSet<string> otherStores, bool mayModifyAll)
    {
        var code = received.Asset.Code;
        var pmi = received.Asset.PaymentMethodId;
        var (memo, problem) = StellarListener.ReadMemo(received.Payment.MemoType, received.Payment.Memo);
        var match = memo is null ? null : byMemo.GetValueOrDefault((memo, pmi.ToString()));
        var isExpected = match?.GetPaymentPrompt(pmi)?.Destination == address;
        var ofMemo = byMemo.Where(m => m.Key.Memo == memo).Select(m => m.Value).ToList();
        var own = ofMemo.FirstOrDefault(i => i.StoreId == storeId);

        // Anyone can fill in any address in their own store, also the address of another store. Without this
        // check they could take a payment there before the listener records it on the right invoice.
        if (ofMemo.Any(i => i.StoreId != storeId && (otherStores.Contains(i.StoreId) || network.Assets.Any(a => i.GetPaymentPrompt(a.PaymentMethodId)?.Destination == address))))
            return new StellarUnlinkedPayment(received, localizer["The memo matches no invoice of this store. It can belong to another store with the same address, so this payment cannot be linked here."], null, false);
        if (received.Transfers > 1)
            return new StellarUnlinkedPayment(received, localizer["Paid by a contract that made {0} {1} transfers to you in one operation. BTCPay Server keeps one payment per operation, so this one cannot be linked.", received.Transfers, code], own?.Id, false);
        // Without a memo of this store nothing shows which of the stores the customer paid.
        if (own is null && !mayModifyAll)
            return new StellarUnlinkedPayment(received, localizer["Another store on this server uses the same address, so Tillstone cannot tell which store this payment is for. Someone who can change the invoices of both stores can link it, or a server admin who can change the invoices of this store."], null, false);

        var reason = own is null
            ? problem switch
            {
                null or StellarListener.NulInMemo => localizer["The memo matches no invoice of this store."],
                "no memo" => localizer["No memo."],
                _ => localizer["The memo has a type that Tillstone does not use ({0}).", received.Payment.MemoType]
            }
            : match?.StoreId != storeId ? localizer["The memo is from invoice {0}, but that invoice cannot be paid in {1}.", own.Id, code]
            : !isExpected ? localizer["The memo is from invoice {0}, but that invoice expects the payment on another address.", own.Id]
            : received.ThroughContract ? localizer["The memo is from invoice {0}.", own.Id]
            : localizer["The memo is from invoice {0}. Tillstone normally records this payment by itself, so wait a few minutes first.", own.Id];
        if (received.ThroughContract)
            reason = localizer["Paid by a contract, and Tillstone does not record those by itself. {0}", reason];
        return new StellarUnlinkedPayment(received, reason, own?.Id, true);
    }

    private async Task<T> AskHorizon<T>(Func<CancellationToken, Task<T>> request, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(HorizonTimeout);
        try
        {
            return await request(timeout.Token);
        }
        catch (HttpResponseException e) when (e.StatusCode == 404)
        {
            throw;
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Tillstone: could not read payments from Stellar for a merchant: {Error}", e.Message);
            throw new StellarLinkException(e is TooManyRequestsException
                ? localizer["Stellar gets too many requests from this server. Wait a few minutes and try again."]
                : localizer["Could not reach Stellar. Try again in a minute."]);
        }
    }
}
