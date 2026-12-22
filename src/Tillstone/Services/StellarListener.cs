using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Services.Invoices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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
    HorizonClient horizon,
    StellarDotnetSdk.Server server,
    ILogger<StellarListener> logger) : BackgroundService
{
    private const string StateKey = "Tillstone.StellarListenerState";
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    // Addresses that could not be read on the last poll, so the warning is logged once and not every 5 seconds.
    private readonly HashSet<string> failingAddresses = new();

    // Payments BTCPay did not save on the last poll, so the error is logged once per payment.
    private readonly HashSet<string> failingPayments = new();

    // When each address was last read (a counter, not a time), so the one that waited longest goes first.
    private readonly Dictionary<string, long> lastRead = new();
    private long reads;
    private DateTimeOffset nextResetCheck = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var pause = PollInterval;
            try
            {
                pause = await PollOnce(stoppingToken);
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
                await Task.Delay(pause, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    // Returns how long to wait before the next round.
    internal async Task<TimeSpan> PollOnce(CancellationToken cancellationToken)
    {
        var state = await settingsRepository.GetSettingAsync<StellarListenerState>(StateKey) ?? new StellarListenerState();
        var openAddresses = new HashSet<string>();
        foreach (var asset in network.Assets)
        {
            var pmi = asset.PaymentMethodId;
            var invoices = await invoiceRepository.GetMonitoredInvoices(pmi, cancellationToken);
            foreach (var invoice in invoices)
            {
                var destination = invoice.GetPaymentPrompt(pmi)?.Destination;
                if (!string.IsNullOrEmpty(destination))
                    openAddresses.Add(destination);
            }
        }

        var requests = 0;
        var changed = false;
        if (network == StellarNetwork.Testnet && state.Cursors.Count > 0 && DateTimeOffset.UtcNow >= nextResetCheck)
        {
            requests++;
            changed = await RestartAfterReset(state, cancellationToken);
        }

        // Keep watching every store address seen before, so a payment that arrives after its
        // invoice expired is still recorded (BTCPay then marks the invoice as paid late).
        TimeSpan? limited = null;
        foreach (var address in AddressesToRead(openAddresses, state.Cursors.Keys, lastRead))
        {
            requests++;
            lastRead[address] = ++reads;
            state.Cursors.TryGetValue(address, out var cursor);
            string newCursor;
            try
            {
                // One read per address; each payment is matched to its asset below.
                newCursor = await ProcessAddress(address, cursor, cancellationToken);
            }
            catch (StellarDotnetSdk.Exceptions.TooManyRequestsException e)
            {
                // Horizon is refusing requests from this server, so asking for the next address makes no sense.
                // This address goes first in the next round.
                lastRead[address] = 0;
                limited = PauseWhenLimited(e.RetryAfterDelay);
                logger.LogWarning("Tillstone: Horizon's rate limit is reached, trying again in {Seconds} seconds", (int)limited.Value.TotalSeconds);
                break;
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
        return limited ?? PauseAfter(requests);
    }

    // Stellar testnet is reset now and then and starts again at ledger 1. The saved cursors then point
    // to a ledger that does not exist yet, and Horizon answers those with an empty page instead of an error.
    private async Task<bool> RestartAfterReset(StellarListenerState state, CancellationToken cancellationToken)
    {
        nextResetCheck = DateTimeOffset.UtcNow.AddHours(1);
        long latestLedger;
        try
        {
            latestLedger = (await server.RootAsync()).HistoryLatestLedger;
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            nextResetCheck = DateTimeOffset.UtcNow.AddMinutes(5);
            logger.LogWarning("Tillstone: could not check Stellar testnet for a reset, will try again: {Error}", e.Message);
            return false;
        }

        var outdated = state.Cursors.Where(c => IsFromBeforeReset(c.Value, latestLedger)).Select(c => c.Key).ToList();
        foreach (var address in outdated)
        {
            state.Cursors[address] = "0";
            logger.LogWarning("Tillstone: Stellar testnet was reset, reading payments for {Address} from the start", address);
        }
        return outdated.Count > 0;
    }

    // The first 32 bits of a cursor are the ledger number. The margin of 1000 ledgers (over an hour)
    // allows for Horizon servers that are not equally up to date.
    internal static bool IsFromBeforeReset(string cursor, long latestLedger) =>
        long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && (id >> 32) > latestLedger + 1000;

    // Every address with an open invoice, plus one of the other known addresses per round. Old addresses
    // only matter for late payments, so they take turns. The address that waited longest goes first.
    internal static List<string> AddressesToRead(HashSet<string> open, IEnumerable<string> known, Dictionary<string, long> lastRead)
    {
        long LastRead(string address) => lastRead.GetValueOrDefault(address);
        var addresses = open.ToList();
        addresses.AddRange(known.Where(a => !open.Contains(a)).OrderBy(LastRead).Take(1));
        return addresses.OrderBy(LastRead).ToList();
    }

    // Horizon allows 3600 requests per hour per IP address by default. 1.5 seconds per request keeps the
    // listener at 2400 or less, so the wallet button in the checkout can still reach Horizon.
    internal static TimeSpan PauseAfter(int requests)
    {
        var pause = TimeSpan.FromSeconds(1.5 * requests);
        return pause > PollInterval ? pause : PollInterval;
    }

    internal static TimeSpan PauseWhenLimited(TimeSpan? retryAfter) =>
        TimeSpan.FromSeconds(Math.Clamp((retryAfter ?? TimeSpan.FromMinutes(1)).TotalSeconds, 5, 3600));

    private async Task<string> ProcessAddress(string address, string cursor, CancellationToken cancellationToken)
    {
        // The first time an address is seen this reads its latest payments, so a payment made
        // right after the first invoice is not missed.
        var records = await horizon.GetPayments(address, cursor, cancellationToken);
        var lastCursor = cursor;
        foreach (var record in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var pagingToken = IncomingPayment.ReadPagingToken(record);
            var incoming = ReadPayment(record, pagingToken);
            var asset = incoming is null ? null : network.Assets.FirstOrDefault(a => a.Matches(incoming.AssetType, incoming.AssetCode, incoming.AssetIssuer));
            if (asset != null)
            {
                try
                {
                    await HandlePayment(asset, address, incoming);
                    failingPayments.Remove(incoming.Id);
                }
                catch (Exception e) when (!cancellationToken.IsCancellationRequested)
                {
                    // Stop before this payment, so the next poll starts with it again and no payment is skipped.
                    if (failingPayments.Add(incoming.Id))
                        logger.LogError(e, "Tillstone: could not record the payment in transaction {TransactionHash}, will keep trying", incoming.TransactionHash);
                    return lastCursor;
                }
            }
            lastCursor = pagingToken;
        }

        return lastCursor;
    }

    // Returns null when the record is not a payment. One that cannot be read must not hold up the payments after it.
    private IncomingPayment ReadPayment(JsonElement record, string pagingToken)
    {
        try
        {
            return IncomingPayment.Read(record);
        }
        catch (Exception e)
        {
            logger.LogError("Tillstone: skipped operation {OperationId} in transaction {TransactionHash}, check it by hand: {Error}",
                pagingToken, IncomingPayment.ReadTransactionHash(record), e.Message);
            return null;
        }
    }

    private async Task HandlePayment(StellarAsset asset, string address, IncomingPayment incoming)
    {
        if (incoming.To != address || !incoming.TransactionSuccessful)
            return;

        var (memo, problem) = ReadMemo(incoming.MemoType, incoming.Memo);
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
        var details = new StellarPaymentData
        {
            TransactionHash = incoming.TransactionHash,
            From = incoming.From,
            PaidWith = incoming.PaidWith ?? ""
        };
        var paymentData = new PaymentData
        {
            Id = incoming.Id,
            Status = PaymentStatus.Settled,
            Amount = incoming.Amount,
            Created = incoming.CreatedAt,
            Currency = asset.Code,
            InvoiceDataId = invoice.Id
        }.Set(invoice, handler, details);

        var entity = await paymentService.AddPayment(paymentData, [incoming.TransactionHash]);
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
                invoice.Id, incoming.Amount, asset.Code, incoming.TransactionHash);
        else
            logger.LogInformation("Tillstone: invoice {InvoiceId} received {Amount} {Currency} (customer paid {PaidWith}) in transaction {TransactionHash}",
                invoice.Id, incoming.Amount, asset.Code, incoming.PaidWith, incoming.TransactionHash);
        eventAggregator.Publish(new InvoiceEvent(invoice, InvoiceEvent.ReceivedPayment) { Payment = entity });
    }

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

    private void LogUnmatched(StellarAsset asset, string address, IncomingPayment payment, string reason)
    {
        logger.LogWarning("Tillstone: payment of {Amount} {Currency} to {Address} in transaction {TransactionHash} was not matched to an invoice ({Reason})",
            payment.Amount, asset.Code, address, payment.TransactionHash, reason);
    }
}
