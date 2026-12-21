using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Services.Invoices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StellarDotnetSdk.Requests;
using StellarDotnetSdk.Responses.Operations;
using Tillstone.Payments;

namespace Tillstone.Services;

public class StellarListenerState
{
    public Dictionary<string, string> Cursors { get; set; } = new();
}

// Polls Horizon for payments to each store address (plain payments and path payments), matches them
// to an invoice through the memo and asset, and records them in BTCPay. The Stellar network follows
// BTCPay's own network, see StellarNetwork.
public class StellarListener(
    ISettingsRepository settingsRepository,
    InvoiceRepository invoiceRepository,
    PaymentService paymentService,
    PaymentMethodHandlerDictionary handlers,
    EventAggregator eventAggregator,
    StellarNetwork network,
    ILogger<StellarListener> logger) : BackgroundService
{
    private const string StateKey = "Tillstone.StellarListenerState";
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    // Addresses that could not be read on the last poll, so the warning is logged once and not every 5 seconds.
    private readonly HashSet<string> failingAddresses = new();

    // Payments BTCPay did not save on the last poll, so the error is logged once per payment.
    private readonly HashSet<long> failingPayments = new();

    // A payment to the store as the listener sees it, whatever the Stellar operation type.
    // PaidWith is set only for path payments.
    private sealed record IncomingPayment(OperationResponse Operation, string From, string To,
        string AssetType, string AssetCode, string AssetIssuer, string Amount, string PaidWith);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var server = new StellarDotnetSdk.Server(network.HorizonUrl);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PollOnce(server, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                logger.LogError(e, "Tillstone: error while polling Stellar");
            }

            try
            {
                await Task.Delay(PollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task PollOnce(StellarDotnetSdk.Server server, CancellationToken cancellationToken)
    {
        var state = await settingsRepository.GetSettingAsync<StellarListenerState>(StateKey) ?? new StellarListenerState();
        // Keep watching every store address seen before, so a payment that arrives after its
        // invoice expired is still recorded (BTCPay then marks the invoice as paid late).
        var addresses = new HashSet<string>(state.Cursors.Keys);
        foreach (var asset in network.Assets)
        {
            var pmi = asset.PaymentMethodId;
            var invoices = await invoiceRepository.GetMonitoredInvoices(pmi, cancellationToken);
            foreach (var invoice in invoices)
            {
                var destination = invoice.GetPaymentPrompt(pmi)?.Destination;
                if (!string.IsNullOrEmpty(destination))
                    addresses.Add(destination);
            }
        }
        if (addresses.Count == 0)
            return;

        var changed = false;
        foreach (var address in addresses)
        {
            state.Cursors.TryGetValue(address, out var cursor);
            string newCursor;
            try
            {
                // One read per address; each payment is matched to its asset below.
                newCursor = await ProcessAddress(server, address, cursor, cancellationToken);
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                // One address that cannot be read, for example a store address that is not funded yet
                // (Horizon answers 404), must not stop the payments of every other address.
                // A Horizon timeout also lands here (.NET reports it as TaskCanceledException); only a real shutdown stops the loop.
                if (failingAddresses.Add(address))
                    logger.LogWarning("Tillstone: could not read payments for {Address}, will keep trying: {Error}", address, e.Message);
                continue;
            }
            if (failingAddresses.Remove(address))
                logger.LogInformation("Tillstone: payments for {Address} can be read again", address);
            if (newCursor != null && newCursor != cursor)
            {
                state.Cursors[address] = newCursor;
                changed = true;
            }
        }

        if (changed)
            await settingsRepository.UpdateSetting(state, StateKey);
    }

    private async Task<string> ProcessAddress(StellarDotnetSdk.Server server, string address,
        string cursor, CancellationToken cancellationToken)
    {
        List<OperationResponse> records;
        if (cursor is null)
        {
            // First time we see this address: read its latest payments, so a payment made
            // right after the first invoice is not missed.
            var page = await server.Payments.ForAccount(address).IncludeTransaction()
                .Order(OrderDirection.DESC).Limit(100).Execute();
            records = page.Records.AsEnumerable().Reverse().ToList();
        }
        else
        {
            var page = await server.Payments.ForAccount(address).IncludeTransaction()
                .Cursor(cursor).Order(OrderDirection.ASC).Limit(200).Execute();
            records = page.Records;
        }

        var lastCursor = cursor;
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var incoming = ToIncoming(record);
            if (incoming != null)
            {
                var asset = network.Assets.FirstOrDefault(a => Matches(a, incoming));
                if (asset != null)
                {
                    try
                    {
                        await HandlePayment(asset, address, incoming);
                        failingPayments.Remove(record.Id);
                    }
                    catch (Exception e) when (!cancellationToken.IsCancellationRequested)
                    {
                        // Stop before this payment, so the next poll starts with it again and no payment is skipped.
                        if (failingPayments.Add(record.Id))
                            logger.LogError(e, "Tillstone: could not record the payment in transaction {TransactionHash}, will keep trying", record.TransactionHash);
                        return lastCursor;
                    }
                }
            }
            lastCursor = record.PagingToken;
        }

        return lastCursor;
    }

    private async Task HandlePayment(StellarAsset asset, string address, IncomingPayment incoming)
    {
        var operation = incoming.Operation;
        if (incoming.To != address || !operation.TransactionSuccessful)
            return;
        if (!Matches(asset, incoming))
            return;

        var transaction = operation.Transaction;
        if (transaction is null)
            return;
        var (memo, problem) = ReadMemo(transaction.MemoType, transaction.MemoValue);
        if (problem != null)
        {
            LogUnmatched(asset, address, incoming, problem);
            return;
        }

        var pmi = asset.PaymentMethodId;
        var invoice = await invoiceRepository.GetInvoiceFromAddress(pmi, memo);
        if (invoice is null)
        {
            LogUnmatched(asset, address, incoming, $"memo {memo} matches no invoice");
            return;
        }
        var prompt = invoice.GetPaymentPrompt(pmi);
        if (prompt is null || prompt.Destination != address)
        {
            LogUnmatched(asset, address, incoming, $"memo {memo} belongs to invoice {invoice.Id}, which expects another address or asset");
            return;
        }

        var handler = handlers[pmi];
        var amount = decimal.Parse(incoming.Amount, NumberStyles.Number, CultureInfo.InvariantCulture);
        var details = new StellarPaymentData
        {
            TransactionHash = operation.TransactionHash,
            From = incoming.From,
            PaidWith = incoming.PaidWith ?? ""
        };
        var paymentData = new PaymentData
        {
            Id = operation.Id.ToString(CultureInfo.InvariantCulture),
            Status = PaymentStatus.Settled,
            Amount = amount,
            Created = operation.CreatedAt,
            Currency = asset.Code,
            InvoiceDataId = invoice.Id
        }.Set(invoice, handler, details);

        var entity = await paymentService.AddPayment(paymentData, [operation.TransactionHash]);
        if (entity is null)
        {
            // BTCPay answers null for a duplicate, but also when the database refused the write for
            // another reason. Only a payment that is really on the invoice may be skipped.
            var current = await invoiceRepository.GetInvoice(invoice.Id);
            if (current != null && !IsRecorded(current, pmi, paymentData.Id))
                throw new InvalidOperationException($"BTCPay did not save payment {paymentData.Id} for invoice {invoice.Id}");
            return;
        }

        if (incoming.PaidWith is null)
            logger.LogInformation("Tillstone: invoice {InvoiceId} received {Amount} {Currency} in transaction {TransactionHash}",
                invoice.Id, amount, asset.Code, operation.TransactionHash);
        else
            logger.LogInformation("Tillstone: invoice {InvoiceId} received {Amount} {Currency} (customer paid {PaidWith}) in transaction {TransactionHash}",
                invoice.Id, amount, asset.Code, incoming.PaidWith, operation.TransactionHash);
        eventAggregator.Publish(new InvoiceEvent(invoice, InvoiceEvent.ReceivedPayment) { Payment = entity });
    }

    private static IncomingPayment ToIncoming(OperationResponse record) => record switch
    {
        PaymentOperationResponse p => new IncomingPayment(p, p.From, p.To,
            p.AssetType, p.AssetCode, p.AssetIssuer, p.Amount, null),
        PathPaymentStrictReceiveOperationResponse r => new IncomingPayment(r, r.From, r.To,
            r.AssetType, r.AssetCode, r.AssetIssuer, r.Amount,
            $"{r.SourceAmount} {AssetLabel(r.SourceAssetType, r.SourceAssetCode)}"),
        PathPaymentStrictSendOperationResponse s => new IncomingPayment(s, s.From, s.To,
            s.AssetType, s.AssetCode, s.AssetIssuer, s.Amount,
            $"{s.SourceAmount} {AssetLabel(s.SourceAssetType, s.SourceAssetCode)}"),
        _ => null
    };

    // The memo to match on, or the reason why this payment cannot be matched to an invoice.
    internal static (string Memo, string Problem) ReadMemo(string memoType, string memoValue)
    {
        if (memoType == "none")
            return (null, "no memo");
        if (memoType != "text" && memoType != "id")
            return (null, $"memo type {memoType}");
        var memo = (memoValue ?? "").Trim();
        return memo.Length == 0 ? (null, "no memo") : (memo, null);
    }

    internal static bool IsRecorded(InvoiceEntity invoice, BTCPayServer.Payments.PaymentMethodId paymentMethodId, string paymentId) =>
        invoice.GetPayments(false).Any(p => p.Id == paymentId && p.PaymentMethodId == paymentMethodId);

    internal static string AssetLabel(string assetType, string assetCode) =>
        assetType == "native" ? "XLM" : assetCode;

    private static bool Matches(StellarAsset asset, IncomingPayment payment) =>
        asset.Matches(payment.AssetType, payment.AssetCode, payment.AssetIssuer);

    private void LogUnmatched(StellarAsset asset, string address, IncomingPayment payment, string reason)
    {
        logger.LogWarning("Tillstone: payment of {Amount} {Currency} to {Address} in transaction {TransactionHash} was not matched to an invoice ({Reason})",
            payment.Amount, asset.Code, address, payment.Operation.TransactionHash, reason);
    }
}
