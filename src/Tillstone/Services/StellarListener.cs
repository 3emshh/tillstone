using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Services.Invoices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Tillstone.Payments;

namespace Tillstone.Services;

public class StellarListenerState
{
    public Dictionary<string, string> Cursors { get; set; } = new();

    // Addresses that have no cursor yet, with the time of their oldest open invoice.
    public Dictionary<string, DateTimeOffset> WaitingSince { get; set; } = new();
}

// Polls Horizon for payments to each store address (plain payments and path payments), matches them
// to an invoice through the memo and asset, and records them in BTCPay. The Stellar network follows
// BTCPay's own network, see StellarNetwork.
public class StellarListener(
    ISettingsRepository settingsRepository,
    InvoiceRepository invoiceRepository,
    StellarPaymentRecorder recorder,
    StellarNetwork network,
    HorizonClient horizon,
    StellarDotnetSdk.Server server,
    ILogger<StellarListener> logger) : BackgroundService
{
    private const string StateKey = "Tillstone.StellarListenerState";
    private const int MaxPagesPerRound = 5;
    private const int MaxAddressesPerStore = 3;

    // This many requests fit in the shortest round, see PauseAfter.
    private const int RequestsPerShortRound = 3;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);

    // Addresses that could not be read on the last poll, so the warning is logged once and not every 5 seconds.
    private readonly HashSet<string> failingAddresses = new();

    // Payments BTCPay did not save on the last poll, so the error is logged once per payment.
    private readonly HashSet<string> failingPayments = new();

    // When each address was last read, or first seen (a counter, not a time), so the one that waited longest goes first.
    private readonly Dictionary<string, long> lastRead = new();
    private long reads;
    private DateTimeOffset nextResetCheck = DateTimeOffset.MinValue;

    // Whether Horizon's latest ledger was too old at the last check, see CheckHorizonIsUpToDate.
    private static readonly TimeSpan MaxLedgerAge = TimeSpan.FromMinutes(2);
    private bool horizonIsBehind;
    private DateTimeOffset nextLedgerAgeCheck = DateTimeOffset.MinValue;
    private DateTimeOffset nextLedgerAgeWarning;
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    // What one round of polling keeps track of.
    private sealed class Round(StellarListenerState state)
    {
        public StellarListenerState State { get; } = state;
        public bool Changed { get; set; }
        public int Requests { get; set; }
        public Task<StellarDotnetSdk.Responses.RootResponse> Root { get; set; }
        public DateTimeOffset RootAskedAt { get; set; }
    }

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
        var round = new Round(state);
        var openAddresses = new Dictionary<string, HashSet<string>>(); // by store
        foreach (var asset in network.Assets)
        {
            var pmi = asset.PaymentMethodId;
            var invoices = await invoiceRepository.GetMonitoredInvoices(pmi, cancellationToken);
            foreach (var invoice in invoices)
            {
                var destination = invoice.GetPaymentPrompt(pmi)?.Destination;
                if (string.IsNullOrEmpty(destination))
                    continue;
                if (!openAddresses.TryGetValue(invoice.StoreId, out var ofStore))
                    openAddresses[invoice.StoreId] = ofStore = new HashSet<string>();
                ofStore.Add(destination);
                if (!lastRead.ContainsKey(destination))
                    lastRead[destination] = ++reads;
                if (!state.Cursors.ContainsKey(destination)
                    && (!state.WaitingSince.TryGetValue(destination, out var since) || invoice.InvoiceTime < since))
                {
                    state.WaitingSince[destination] = invoice.InvoiceTime;
                    round.Changed = true;
                }
            }
        }
        // Saved before the first request to Horizon, so a new address is not forgotten when Horizon
        // cannot be reached until after its invoice expired.
        await SaveChanges(round);

        if (network == StellarNetwork.Testnet && state.Cursors.Count > 0 && DateTimeOffset.UtcNow >= nextResetCheck)
            await RestartAfterReset(round, cancellationToken);

        // Keep watching every store address seen before, so a payment that arrives after its
        // invoice expired is still recorded (BTCPay then marks the invoice as paid late).
        TimeSpan? limited = null;
        var known = state.Cursors.Keys.Concat(state.WaitingSince.Keys).ToList();
        var addresses = AddressesToRead(openAddresses.Values, known, lastRead);
        // On a quiet server there is room for more of the addresses without an open invoice, without a longer round.
        var more = known.Except(openAddresses.Values.SelectMany(a => a)).Except(addresses).OrderBy(a => lastRead.GetValueOrDefault(a)).ToList();
        foreach (var address in addresses.Concat(more.TakeWhile(_ => round.Requests < RequestsPerShortRound)))
        {
            lastRead[address] = ++reads;
            try
            {
                await ProcessAddress(round, address, cancellationToken);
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
        }

        // For an address that failed halfway through a page.
        await SaveChanges(round);
        // After the payments, so a Horizon that does not answer this never delays them in this round.
        if (known.Count > 0 && limited is null)
            await CheckHorizonIsUpToDate(round, cancellationToken);
        return limited ?? PauseAfter(round.Requests);
    }

    private async Task SaveChanges(Round round)
    {
        if (!round.Changed)
            return;
        await settingsRepository.UpdateSetting(round.State, StateKey);
        round.Changed = false;
    }

    // Horizon's root page, with the oldest and the latest ledger it has. Asked for at most once per round.
    private Task<StellarDotnetSdk.Responses.RootResponse> GetRoot(Round round)
    {
        if (round.Root is null)
        {
            round.Requests++;
            round.RootAskedAt = Clock.GetUtcNow();
            round.Root = server.RootAsync();
        }
        return round.Root;
    }

    // A Horizon that no longer gets new ledgers still answers, but without the new payments. Without this
    // check that looks like a quiet day. Asked for at most once a minute.
    private async Task CheckHorizonIsUpToDate(Round round, CancellationToken cancellationToken)
    {
        var now = Clock.GetUtcNow();
        if (now < nextLedgerAgeCheck)
            return;
        nextLedgerAgeCheck = now.AddMinutes(1);
        TimeSpan age;
        try
        {
            var root = await GetRoot(round).WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            age = round.RootAskedAt - root.HistoryLatestLedgerClosedAt;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Says nothing about the age. When Horizon is down, reading the payments fails too, and that is logged.
            return;
        }

        if (age <= MaxLedgerAge)
        {
            if (horizonIsBehind)
                logger.LogInformation("Tillstone: Horizon's latest ledger is recent again");
            horizonIsBehind = false;
            return;
        }
        if (horizonIsBehind && now < nextLedgerAgeWarning)
            return;
        horizonIsBehind = true;
        nextLedgerAgeWarning = now.AddMinutes(10);
        logger.LogWarning("Tillstone: Horizon's latest ledger is {Minutes} minutes old, so Horizon is behind or the clock of this server is wrong. New payments can be missing until this is over", (int)age.TotalMinutes);
    }

    // Stellar testnet is reset now and then and starts again at ledger 1. The saved cursors then point
    // to a ledger that does not exist yet, and Horizon answers those with an empty page instead of an error.
    private async Task RestartAfterReset(Round round, CancellationToken cancellationToken)
    {
        nextResetCheck = DateTimeOffset.UtcNow.AddHours(1);
        long latestLedger;
        try
        {
            latestLedger = (await GetRoot(round)).HistoryLatestLedger;
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            nextResetCheck = DateTimeOffset.UtcNow.AddMinutes(5);
            logger.LogWarning("Tillstone: could not check Stellar testnet for a reset, will try again: {Error}", e.Message);
            return;
        }

        var outdated = round.State.Cursors.Where(c => IsFromBeforeReset(c.Value, latestLedger)).Select(c => c.Key).ToList();
        foreach (var address in outdated)
        {
            round.State.Cursors[address] = "0";
            round.Changed = true;
            logger.LogWarning("Tillstone: Stellar testnet was reset, reading payments for {Address} from the start", address);
        }
    }

    // The first 32 bits of a cursor are the ledger number. The margin of 1000 ledgers (over an hour)
    // allows for Horizon servers that are not equally up to date.
    internal static bool IsFromBeforeReset(string cursor, long latestLedger) =>
        long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && (id >> 32) > latestLedger + 1000;

    // At most three addresses with an open invoice for each store, so one store cannot make every other store wait.
    // An address that stores share is read when it is the turn of any of them. One of the other known addresses is
    // always added: they only matter for late payments. The address that waited longest goes first.
    internal static List<string> AddressesToRead(IReadOnlyCollection<HashSet<string>> openPerStore, IEnumerable<string> known, Dictionary<string, long> lastRead)
    {
        long LastRead(string address) => lastRead.GetValueOrDefault(address);
        var open = openPerStore.SelectMany(addresses => addresses).ToHashSet();
        return openPerStore.SelectMany(addresses => addresses.OrderBy(LastRead).Take(MaxAddressesPerStore))
            .Concat(known.Where(a => !open.Contains(a)).OrderBy(LastRead).Take(1))
            .Distinct()
            .OrderBy(LastRead)
            .ToList();
    }

    // Horizon allows 3600 requests per hour per IP address by default. 1.5 seconds per request keeps the
    // listener at 2400 or less, so the wallet button in the checkout can still reach Horizon.
    internal static TimeSpan PauseAfter(int requests)
    {
        var pause = TimeSpan.FromSeconds(1.5 * requests);
        return pause > PollInterval ? pause : PollInterval;
    }

    // Horizon can ask for much longer. One request every two minutes shows whether it answers again.
    internal static TimeSpan PauseWhenLimited(TimeSpan? retryAfter) =>
        TimeSpan.FromSeconds(Math.Clamp((retryAfter ?? TimeSpan.FromMinutes(1)).TotalSeconds, 5, 120));

    private async Task ProcessAddress(Round round, string address, CancellationToken cancellationToken)
    {
        var state = round.State;
        if (!state.Cursors.ContainsKey(address))
        {
            state.Cursors[address] = await FindFirstCursor(round, state.WaitingSince[address], cancellationToken);
            state.WaitingSince.Remove(address);
            round.Changed = true;
            await SaveChanges(round);
        }

        for (var page = 0; page < MaxPagesPerRound; page++)
        {
            round.Requests++;
            var records = await horizon.GetPayments(address, state.Cursors[address], cancellationToken);
            var allSaved = await ProcessRecords(round, address, records, cancellationToken);
            await SaveChanges(round);
            if (!allSaved || records.Count < HorizonClient.PageSize)
                return;
        }
    }

    // A cursor just before the first ledger that can hold a payment for an invoice from this time. The number of
    // ledgers per second is not fixed, so the time of the ledger is checked. The margin of 5 minutes
    // allows for a clock on this server that is not exact.
    private async Task<string> FindFirstCursor(Round round, DateTimeOffset invoiceTime, CancellationToken cancellationToken)
    {
        var root = await GetRoot(round);
        var distance = (long)Math.Ceiling(Math.Max(0, (DateTimeOffset.UtcNow - invoiceTime).TotalSeconds)) + 100;
        while (true)
        {
            var ledger = root.HistoryLatestLedger - distance;
            if (ledger <= 1)
                return "0";
            round.Requests++;
            var closedAt = await horizon.GetLedgerCloseTime(ledger, cancellationToken);
            if (closedAt is null)
                return CursorBefore(root.HistoryElderLedger);
            if (closedAt <= invoiceTime.AddMinutes(-5))
                return CursorBefore(ledger);
            distance *= 2;
        }
    }

    private static string CursorBefore(long ledger) => (ledger << 32).ToString(CultureInfo.InvariantCulture);

    // Moves the cursor past every record that is done. Returns false when BTCPay did not save a payment.
    private async Task<bool> ProcessRecords(Round round, string address, List<JsonElement> records, CancellationToken cancellationToken)
    {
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
                    return false;
                }
            }
            round.State.Cursors[address] = pagingToken;
            round.Changed = true;
        }

        return true;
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
            LogUnmatched(asset, address, incoming, $"memo {Printable(memo)} matches no invoice");
            return;
        }
        var prompt = invoice.GetPaymentPrompt(pmi);
        if (prompt is null || prompt.Destination != address)
        {
            LogUnmatched(asset, address, incoming, $"memo {Printable(memo)} belongs to invoice {invoice.Id}, which expects another address or asset");
            return;
        }

        // A payment the merchant linked to another invoice by hand stays there.
        if (await recorder.Record(asset, invoice, incoming, linkedByUserId: null) == StellarRecordResult.OnAnotherInvoice)
            logger.LogInformation("Tillstone: the payment in transaction {TransactionHash} is already recorded on another invoice than its memo says",
                incoming.TransactionHash);
    }

    internal const string NulInMemo = "memo with a NUL character";

    // The memo to match on, or the reason why this payment cannot be matched to an invoice.
    internal static (string Memo, string Problem) ReadMemo(string memoType, string memoValue)
    {
        if (memoType == "none")
            return (null, "no memo");
        if (memoType != "text" && memoType != "id")
            return (null, $"memo type {memoType}");
        var memo = (memoValue ?? "").Trim();
        // Postgres refuses this character. Looking such a memo up would fail every time and block the payments after it.
        if (memo.Contains('\0'))
            return (null, NulInMemo);
        return memo.Length == 0 ? (null, "no memo") : (memo, null);
    }

    // Anyone can send a memo, so characters that could make it look like another log line, or like other text on a page, are replaced.
    internal static string Printable(string memo) => string.Concat(memo.Select(c =>
        char.GetUnicodeCategory(c) is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ? '?' : c));

    internal static string AssetLabel(string assetType, string assetCode) =>
        assetType == "native" ? "XLM" : assetCode;

    private void LogUnmatched(StellarAsset asset, string address, IncomingPayment payment, string reason)
    {
        logger.LogWarning("Tillstone: payment of {Amount} {Currency} to {Address} in transaction {TransactionHash} was not matched to an invoice ({Reason})",
            payment.Amount, asset.Code, address, payment.TransactionHash, reason);
    }
}
