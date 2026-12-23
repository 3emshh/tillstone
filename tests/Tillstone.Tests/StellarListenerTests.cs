using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using BTCPayServer;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Logging;
using BTCPayServer.Payments;
using BTCPayServer.Rating;
using BTCPayServer.Services;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Tests;
using BTCPayServer.Tests.Logging;
using Dapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using StellarDotnetSdk.Accounts;
using Tillstone.Payments;
using Tillstone.Services;
using StoreData = BTCPayServer.Data.StoreData;

namespace Tillstone.Tests;

// One database for all tests that need one, on the server TESTS_POSTGRES points to.
public sealed class ListenerDatabase : IAsyncLifetime, ILog
{
    internal DatabaseTester Tester { get; private set; } = null!;

    internal static bool IsAvailable => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TESTS_POSTGRES"));

    public async ValueTask InitializeAsync()
    {
        if (!IsAvailable)
            return;
        Tester = new DatabaseTester(this, NullLoggerFactory.Instance);
        await Tester.MigrateAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (!IsAvailable)
            return;
        NpgsqlConnection.ClearAllPools();
        var server = new NpgsqlConnectionStringBuilder(Tester.ConnectionString) { Database = "postgres" };
        await using var connection = new NpgsqlConnection(server.ToString());
        await connection.ExecuteAsync($"DROP DATABASE \"{Tester.dbname}\" WITH (FORCE)");
    }

    internal async Task<StoreData> CreateStore()
    {
        var store = new StoreData { Id = Guid.NewGuid().ToString("N"), StoreName = "Test store" };
        store.SetStoreBlob(new StoreBlob());
        await using var context = Tester.CreateContext();
        context.Stores.Add(store);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        return store;
    }

    // Follows the steps of BTCPay's invoice controller, with fixed rates. The store gets this address for every asset.
    internal async Task<InvoiceEntity> CreateInvoice(InvoiceRepository invoices, PaymentMethodHandlerDictionary handlers,
        string address, DateTimeOffset? invoiceTime = null, StoreData? store = null, decimal price = 10m, string currency = "USD")
    {
        store ??= await CreateStore();
        foreach (var handler in handlers)
            store.SetPaymentMethodConfig(handler, new StellarPaymentMethodConfig { Address = address });

        var invoice = invoices.CreateNewInvoice(store.Id);
        invoice.Currency = currency;
        invoice.Price = price;
        invoice.InvoiceTime = invoiceTime?.TruncateMilliSeconds() ?? invoice.InvoiceTime;
        invoice.ExpirationTime = invoice.InvoiceTime.AddMinutes(15);
        invoice.MonitoringExpiration = invoice.ExpirationTime.AddDays(1);
        invoice.AddRate(new CurrencyPair("XLM", currency), 1m);
        invoice.AddRate(new CurrencyPair("USDC", currency), 1m);
        invoice.AddRate(new CurrencyPair("EURC", currency), 1m);
        var creation = new InvoiceCreationContext(store, store.GetStoreBlob(), invoice, new InvoiceLogs(), handlers, null, invoices);
        await creation.BeforeFetchingRates();
        await creation.CreatePaymentPrompts();
        Assert.All(creation.PaymentMethodContexts.Values, c => Assert.Equal(PaymentMethodContext.ContextStatus.Created, c.Status));
        invoice.SetPaymentPrompts(new PaymentPromptDictionary(creation.PaymentMethodContexts.Values.Select(c => c.Prompt)));
        await invoices.CreateInvoiceAsync(creation);
        return invoice;
    }

    void ILog.LogInformation(string msg)
    {
    }
}

// Runs the listener against BTCPay's own invoice and payment code on a real database. Only Horizon is a fake.
[Collection(nameof(OwnHorizonCollection))]
public sealed class StellarListenerTests(ListenerDatabase database) : IAsyncLifetime
{
    private const string StateKey = "Tillstone.StellarListenerState";
    private const long Ledger = 66_000_000;
    private static readonly StellarAsset Xlm = StellarNetwork.Mainnet.Xlm;
    private static readonly StellarAsset Usdc = StellarNetwork.Mainnet.Usdc;

    private readonly FakeHorizon horizon = new();
    private readonly ListLogger<StellarListener> logger = new();
    private readonly TestClock clock = new();
    private readonly List<string> received = new();
    private readonly PaymentMethodHandlerDictionary handlers = new([new StellarPaymentMethodHandler(Xlm, NullLogger<StellarPaymentMethodHandler>.Instance), new StellarPaymentMethodHandler(Usdc, NullLogger<StellarPaymentMethodHandler>.Instance)]);
    private EventAggregator events = null!;
    private InvoiceRepository invoices = null!;
    private StellarListener listener = null!;

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        Assert.SkipUnless(ListenerDatabase.IsAvailable, "TESTS_POSTGRES is not set. The listener tests need a Postgres server, see Development in README.md.");
        await Execute("""
            ALTER TABLE "Payments" DROP CONSTRAINT IF EXISTS refused;
            DELETE FROM "Invoices";
            DELETE FROM "Stores";
            DELETE FROM "Settings";
            """);
        events = database.Tester.CreateEventAggregator();
        events.Subscribe<InvoiceEvent>((_, e) =>
        {
            if (e.Name == InvoiceEvent.ReceivedPayment)
                received.Add(e.Payment.Id);
        });
        invoices = database.Tester.GetInvoiceRepository(events);
        listener = CreateListener();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task BooksAPayment()
    {
        var address = horizon.CreateAccount();
        var invoice = await CreateInvoice(address);
        horizon.Add(address, HorizonRecords.Payment(Ledger, address, "10.0000000", Memo(invoice)));

        await Poll();

        var payment = Assert.Single(await PaymentsOf(invoice));
        Assert.Equal(HorizonRecords.Id(Ledger), payment.Id);
        Assert.Equal(Xlm.PaymentMethodId, payment.PaymentMethodId);
        Assert.Equal(10m, payment.Value);
        Assert.Equal("XLM", payment.Currency);
        Assert.Equal(PaymentStatus.Settled, payment.Status);
        Assert.Equal(new DateTimeOffset(2026, 12, 22, 15, 1, 0, TimeSpan.Zero), payment.ReceivedTime);
        var details = Details(payment);
        Assert.Equal(HorizonRecords.Hash(Ledger), details.TransactionHash);
        Assert.Equal(HorizonRecords.Customer, details.From);
        Assert.Equal("", details.FromMuxed);
        Assert.Equal("", details.PaidWith);
        Assert.Equal([payment.Id], received);
        Assert.Empty(logger.Of(LogLevel.Error));
    }

    // BTCPay switches a payment method off when another invoice tracks the same destination, so invoices
    // that share an address are tracked by their memo.
    [Fact]
    public async Task InvoicesThatShareAnAddressAreToldApartByTheirMemo()
    {
        var address = horizon.CreateAccount();
        var store = await CreateStore();
        var first = await CreateInvoice(address, store: store);
        var second = await CreateInvoice(address, store: store);
        horizon.Add(address, HorizonRecords.Payment(Ledger, address, "10.0000000", Memo(second)));

        await Poll();

        foreach (var invoice in new[] { first, second })
        {
            Assert.Equal(invoice.Id, (await invoices.GetInvoiceFromAddress(Xlm.PaymentMethodId, Memo(invoice)))?.Id);
            Assert.Equal(invoice.Id, (await invoices.GetInvoiceFromAddress(Usdc.PaymentMethodId, Memo(invoice)))?.Id);
        }
        Assert.Null(await invoices.GetInvoiceFromAddress(Xlm.PaymentMethodId, address));
        Assert.Empty(await PaymentIds(first));
        Assert.Equal([HorizonRecords.Id(Ledger)], await PaymentIds(second));
    }

    [Fact]
    public async Task BooksAPaymentWithOnlyLedgerBoundsAsPrecondition()
    {
        var address = horizon.CreateAccount();
        var invoice = await CreateInvoice(address);
        var payment = HorizonRecords.Payment(Ledger, address, "10.0000000", Memo(invoice));
        payment["transaction"]!["preconditions"] = JsonNode.Parse("""{"ledgerbounds": {"min_ledger": 0, "max_ledger": 66132448}}""");
        horizon.Add(address, payment);

        await Poll();

        Assert.Equal([HorizonRecords.Id(Ledger)], await PaymentIds(invoice));
    }

    [Fact]
    public async Task ReadsPastContractCallsThatMintOrBurn()
    {
        var address = horizon.CreateAccount();
        var invoice = await CreateInvoice(address);
        horizon.Add(address,
            HorizonRecords.ContractCall(Ledger, "mint", address),
            HorizonRecords.ContractCall(Ledger + 1, "burn", address),
            HorizonRecords.Payment(Ledger + 2, address, "10.0000000", Memo(invoice)));

        await Poll();

        Assert.Equal([HorizonRecords.Id(Ledger + 2)], await PaymentIds(invoice));
        Assert.Empty(logger.Of(LogLevel.Error));
    }

    [Theory]
    [InlineData("type", null)]
    [InlineData("id", null)]
    [InlineData("from", null)]
    [InlineData("to", null)]
    [InlineData("amount", null)]
    [InlineData("amount", "\"ten\"")]
    [InlineData("asset_type", null)]
    [InlineData("asset_code", null)]
    [InlineData("asset_issuer", null)]
    [InlineData("created_at", null)]
    [InlineData("created_at", "\"yesterday\"")]
    [InlineData("transaction_successful", null)]
    [InlineData("transaction_successful", "\"true\"")]
    [InlineData("transaction_hash", null)]
    [InlineData("transaction", null)]
    [InlineData("transaction", "{}")]
    public async Task SkipsAnUnreadablePaymentAndReportsItOnce(string field, string? value)
    {
        var address = horizon.CreateAccount();
        var invoice = await CreateInvoice(address);
        var broken = HorizonRecords.Payment(Ledger + 1, address, "10.0000000", Memo(invoice), Usdc);
        if (value is null)
            broken.Remove(field);
        else
            broken[field] = JsonNode.Parse(value);
        horizon.Add(address,
            HorizonRecords.Payment(Ledger, address, "1.0000000", Memo(invoice)),
            broken,
            HorizonRecords.Payment(Ledger + 2, address, "2.0000000", Memo(invoice)));

        await Poll();
        await Poll();

        Assert.Equal([HorizonRecords.Id(Ledger), HorizonRecords.Id(Ledger + 2)], await PaymentIds(invoice));
        Assert.Contains(field == "transaction_hash" ? HorizonRecords.Id(Ledger + 1) : HorizonRecords.Hash(Ledger + 1),
            Assert.Single(logger.Of(LogLevel.Error)));
    }

    [Fact]
    public async Task DoesNotBookAFailedTransaction()
    {
        var address = horizon.CreateAccount();
        var invoice = await CreateInvoice(address);
        var failed = HorizonRecords.Payment(Ledger, address, "10.0000000", Memo(invoice));
        failed["transaction_successful"] = false;
        failed["transaction"]!["successful"] = false;
        horizon.Add(address, failed);

        await Poll();

        await AssertReadButNotBooked(address, invoice);
    }

    [Fact]
    public async Task DoesNotBookAnOutgoingPayment()
    {
        var address = horizon.CreateAccount();
        var invoice = await CreateInvoice(address);
        var outgoing = HorizonRecords.Payment(Ledger, HorizonRecords.Customer, "10.0000000", Memo(invoice));
        outgoing["from"] = address;
        horizon.Add(address, outgoing);

        await Poll();

        await AssertReadButNotBooked(address, invoice);
    }

    [Fact]
    public async Task DoesNotBookUsdcFromAnotherIssuer()
    {
        var address = horizon.CreateAccount();
        var invoice = await CreateInvoice(address);
        horizon.Add(address, HorizonRecords.Payment(Ledger, address, "10.0000000", Memo(invoice), Usdc with { Issuer = HorizonRecords.Customer }));

        await Poll();

        await AssertReadButNotBooked(address, invoice);
    }

    [Fact]
    public async Task DoesNotBookAPaymentToAnotherAddressThanTheInvoiceExpects()
    {
        var address = horizon.CreateAccount();
        var otherAddress = horizon.CreateAccount();
        var invoice = await CreateInvoice(address);
        await CreateInvoice(otherAddress);
        horizon.Add(otherAddress, HorizonRecords.Payment(Ledger, otherAddress, "10.0000000", Memo(invoice)));

        await Poll();

        await AssertReadButNotBooked(otherAddress, invoice);
        Assert.Contains($"belongs to invoice {invoice.Id}", Assert.Single(logger.Of(LogLevel.Warning)));
    }

    // Anyone can send a memo with a line break and text that looks like another log line.
    // Horizon removes this character from a memo, but Tillstone does not count on it.
    [Fact]
    public async Task AMemoWithANulCharacterDoesNotBlockTheNextPayment()
    {
        var address = horizon.CreateAccount();
        var invoice = await CreateInvoice(address);
        horizon.Add(address,
            HorizonRecords.Payment(Ledger, address, "1.0000000", Memo(invoice) + "\0"),
            HorizonRecords.Payment(Ledger + 1, address, "10.0000000", Memo(invoice)));

        await Poll();

        Assert.Equal([HorizonRecords.Id(Ledger + 1)], await PaymentIds(invoice));
        Assert.EndsWith("was not matched to an invoice (memo with a NUL character)", Assert.Single(logger.Of(LogLevel.Warning)));
        Assert.Empty(logger.Of(LogLevel.Error));
    }

    [Fact]
    public async Task LogsAMemoWithoutControlCharacters()
    {
        var address = horizon.CreateAccount();
        await CreateInvoice(address);
        horizon.Add(address, HorizonRecords.Payment(Ledger, address, "10.0000000", "12\r\n34\u001b[31m\u2028\u202e5é"));

        await Poll();

        Assert.Contains("(memo 12??34?[31m??5é matches no invoice)", Assert.Single(logger.Of(LogLevel.Warning)));
    }

    [Theory]
    [InlineData("path_payment_strict_send")]
    [InlineData("path_payment_strict_receive")]
    public async Task BooksWhatThePathPaymentDelivered(string type)
    {
        var address = horizon.CreateAccount();
        var invoice = await CreateInvoice(address);
        horizon.Add(address, HorizonRecords.PathPayment(type, Ledger, address, "9.5000000", Usdc, "21.2500000", Xlm, Memo(invoice)));

        await Poll();

        var payment = Assert.Single(await PaymentsOf(invoice));
        Assert.Equal(Usdc.PaymentMethodId, payment.PaymentMethodId);
        Assert.Equal(9.5m, payment.Value);
        Assert.Equal("21.2500000 XLM", Details(payment).PaidWith);
    }

    [Theory]
    [InlineData("payment")]
    [InlineData("path_payment_strict_send")]
    [InlineData("path_payment_strict_receive")]
    public async Task KeepsTheMuxedAddressOfTheCustomer(string type)
    {
        var address = horizon.CreateAccount();
        var invoice = await CreateInvoice(address);
        var muxed = new MuxedAccountMed25519(KeyPair.FromAccountId(HorizonRecords.Customer), 7).Address;
        var record = type == "payment"
            ? HorizonRecords.Payment(Ledger, address, "10.0000000", Memo(invoice))
            : HorizonRecords.PathPayment(type, Ledger, address, "10.0000000", Xlm, "21.2500000", Usdc, Memo(invoice));
        record["from_muxed"] = muxed;
        record["from_muxed_id"] = "7";
        horizon.Add(address, record);

        await Poll();

        var details = Details(Assert.Single(await PaymentsOf(invoice)));
        Assert.StartsWith("M", details.FromMuxed);
        Assert.Equal((HorizonRecords.Customer, muxed), (details.From, details.FromMuxed));
    }

    [Fact]
    public async Task KeepsTryingAPaymentThatIsNotSaved()
    {
        var address = horizon.CreateAccount();
        var invoice = await CreateInvoice(address);
        horizon.Add(address,
            HorizonRecords.Payment(Ledger, address, "1.0000000", Memo(invoice)),
            HorizonRecords.Payment(Ledger + 1, address, "2.0000000", Memo(invoice)),
            HorizonRecords.Payment(Ledger + 2, address, "3.0000000", Memo(invoice)));
        await Execute($"""ALTER TABLE "Payments" ADD CONSTRAINT refused CHECK ("Id" <> '{HorizonRecords.Id(Ledger + 1)}')""");

        await Poll();
        await Poll();

        Assert.Equal([HorizonRecords.Id(Ledger)], await PaymentIds(invoice));
        Assert.Equal(HorizonRecords.Id(Ledger), (await SavedState()).Cursors[address]);
        Assert.Contains(HorizonRecords.Hash(Ledger + 1), Assert.Single(logger.Of(LogLevel.Error)));

        await Execute("""ALTER TABLE "Payments" DROP CONSTRAINT refused""");
        await Poll();

        Assert.Equal([HorizonRecords.Id(Ledger), HorizonRecords.Id(Ledger + 1), HorizonRecords.Id(Ledger + 2)], await PaymentIds(invoice));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task AnAddressThatCannotBeReadDoesNotStopTheOthers(HttpStatusCode status)
    {
        var unreadable = horizon.CreateAccount();
        await CreateInvoice(unreadable);
        horizon.Intercept = uri => uri.AbsolutePath.Contains(unreadable) ? FakeHorizon.Status(status) : null;
        await Poll();
        var first = horizon.CreateAccount();
        var second = horizon.CreateAccount();
        var firstInvoice = await CreateInvoice(first);
        var secondInvoice = await CreateInvoice(second);
        horizon.Add(first, HorizonRecords.Payment(Ledger, first, "10.0000000", Memo(firstInvoice)));
        horizon.Add(second, HorizonRecords.Payment(Ledger, second, "10.0000000", Memo(secondInvoice), transaction: 2));

        // The unreadable address has waited longest, so this round starts with it.
        Assert.Equal(unreadable, (await PollAndGetAddresses())[0]);

        Assert.Equal([HorizonRecords.Id(Ledger)], await PaymentIds(firstInvoice));
        Assert.Equal([HorizonRecords.Id(Ledger, 2)], await PaymentIds(secondInvoice));
        Assert.Contains(unreadable, Assert.Single(logger.Of(LogLevel.Warning)));
    }

    [Fact]
    public async Task AnUnreadablePagingTokenFailsTheAddressAndKeepsWhatWasReadBeforeIt()
    {
        var address = horizon.CreateAccount();
        var invoice = await CreateInvoice(address);
        var broken = HorizonRecords.Payment(Ledger + 1, address, "2.0000000", Memo(invoice));
        broken["paging_token"] = "now";
        horizon.Add(address, HorizonRecords.Payment(Ledger, address, "1.0000000", Memo(invoice)), broken);

        await Poll();

        Assert.Equal([HorizonRecords.Id(Ledger)], await PaymentIds(invoice));
        Assert.Equal(HorizonRecords.Id(Ledger), (await SavedState()).Cursors[address]);
        Assert.Contains(address, Assert.Single(logger.Of(LogLevel.Warning)));
    }

    [Fact]
    public async Task ContinuesFromTheSavedCursorAfterARestart()
    {
        var address = horizon.CreateAccount();
        var invoice = await CreateInvoice(address);
        horizon.Add(address, HorizonRecords.Payment(Ledger, address, "1.0000000", Memo(invoice)));
        await Poll();
        Assert.Equal(HorizonRecords.Id(Ledger), (await SavedState()).Cursors[address]);

        horizon.Add(address, HorizonRecords.Payment(Ledger + 1, address, "2.0000000", Memo(invoice)));
        horizon.Requests.Clear();
        listener = CreateListener();
        await Poll();

        Assert.Contains($"cursor={HorizonRecords.Id(Ledger)}", Assert.Single(PaymentRequests(address)));
        Assert.Equal([HorizonRecords.Id(Ledger), HorizonRecords.Id(Ledger + 1)], await PaymentIds(invoice));
    }

    [Fact]
    public async Task WaitsAsLongAsHorizonAsksAndThenStartsWithTheRefusedAddress()
    {
        await CreateInvoice(horizon.CreateAccount());
        await CreateInvoice(horizon.CreateAccount());
        await Poll();
        horizon.Requests.Clear();
        horizon.Intercept = _ => FakeHorizon.TooManyRequests(17);

        Assert.Equal(TimeSpan.FromSeconds(17), await Poll());

        var refused = Assert.Single(horizon.Requests);
        horizon.Intercept = _ => null;
        await Poll();
        Assert.Equal(refused, horizon.Requests[1]);
        Assert.Empty(logger.Of(LogLevel.Error));
    }

    [Fact]
    public async Task AFailedRoundDoesNotStopTheService()
    {
        var address = horizon.CreateAccount();
        var invoice = await CreateInvoice(address);
        horizon.Add(address, HorizonRecords.Payment(Ledger, address, "10.0000000", Memo(invoice)));
        listener = CreateListener(new FailsOnce(CreateSettings()));
        var booked = events.WaitNext<InvoiceEvent>(e => e.Name == InvoiceEvent.ReceivedPayment, Cancellation);

        await listener.StartAsync(Cancellation);
        // The second round starts 5 seconds after the first.
        await booked.WaitAsync(TimeSpan.FromSeconds(30), Cancellation);
        await listener.StopAsync(Cancellation);

        Assert.Equal([HorizonRecords.Id(Ledger)], await PaymentIds(invoice));
        Assert.Equal("Tillstone: error while polling Stellar", Assert.Single(logger.Of(LogLevel.Error)));
    }

    [Theory]
    [InlineData(101, 1)]
    [InlineData(1500, 5)]
    public async Task FindsAPaymentWithManyNewerOperationsBehindIt(int newerOperations, int pagesInTheFirstRound)
    {
        var address = horizon.CreateAccount();
        var invoice = await CreateInvoice(address, DateTimeOffset.UtcNow.AddHours(-1));
        var ledger = horizon.LedgerAt(invoice.InvoiceTime.AddMinutes(1));
        horizon.Add(address, HorizonRecords.Payment(ledger, address, "10.0000000", Memo(invoice)));
        AddOtherPayments(address, ledger, newerOperations);

        var pause = await Poll();

        Assert.Equal([HorizonRecords.Id(ledger)], await PaymentIds(invoice));
        Assert.Equal(pagesInTheFirstRound, PaymentRequests(address).Count());
        // The first round also asks for the root page and one ledger.
        Assert.Equal(pagesInTheFirstRound + 2, horizon.Requests.Count);
        Assert.Equal(StellarListener.PauseAfter(horizon.Requests.Count), pause);

        await Poll();

        Assert.Equal(HorizonRecords.Id(ledger, newerOperations + 1), (await SavedState()).Cursors[address]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FindsAPaymentAfterHorizonWasAwayUntilTheInvoiceExpired(bool restart)
    {
        var address = horizon.CreateAccount();
        var invoice = await CreateInvoice(address, DateTimeOffset.UtcNow.AddHours(-1));
        var ledger = horizon.LedgerAt(invoice.InvoiceTime.AddMinutes(1));
        horizon.Add(address, HorizonRecords.Payment(ledger, address, "10.0000000", Memo(invoice)));
        horizon.Intercept = _ => throw new HttpRequestException("Connection refused");
        await Poll();
        await invoices.UpdateInvoiceStatus(invoice.Id, new InvoiceState(InvoiceStatus.Expired, InvoiceExceptionStatus.None));
        await Poll();
        Assert.Empty(await PaymentIds(invoice));

        horizon.Intercept = _ => null;
        if (restart)
            listener = CreateListener();
        await Poll();

        Assert.Equal([HorizonRecords.Id(ledger)], await PaymentIds(invoice));
        var state = await SavedState();
        Assert.Equal(HorizonRecords.Id(ledger), state.Cursors[address]);
        Assert.Empty(state.WaitingSince);
    }

    [Fact]
    public async Task SavesANewAddressBeforeTheFirstRequestToHorizon()
    {
        var address = horizon.CreateAccount();
        var invoice = await CreateInvoice(address);
        var older = await CreateInvoice(address, invoice.InvoiceTime.AddMinutes(-10));
        await CreateInvoice(address, invoice.InvoiceTime.AddMinutes(-5));
        Dictionary<string, DateTimeOffset>? waiting = null;
        horizon.Intercept = _ =>
        {
            waiting ??= SavedState().GetAwaiter().GetResult().WaitingSince;
            return null;
        };

        await Poll();

        Assert.Equal(new Dictionary<string, DateTimeOffset> { [address] = older.InvoiceTime }, waiting);
    }

    [Fact]
    public async Task KeepsTheFirstPageWhenTheSecondIsRefused()
    {
        var address = horizon.CreateAccount();
        var invoice = await CreateInvoice(address);
        horizon.Add(address, HorizonRecords.Payment(Ledger, address, "1.0000000", Memo(invoice)));
        AddOtherPayments(address, Ledger, HorizonClient.PageSize - 1);
        horizon.Add(address, HorizonRecords.Payment(Ledger + 1, address, "2.0000000", Memo(invoice)));
        horizon.Intercept = _ => PaymentRequests(address).Count() == 2 ? FakeHorizon.TooManyRequests(17) : null;

        Assert.Equal(TimeSpan.FromSeconds(17), await Poll());

        var endOfFirstPage = HorizonRecords.Id(Ledger, HorizonClient.PageSize);
        Assert.Equal(endOfFirstPage, (await SavedState()).Cursors[address]);
        Assert.Equal([HorizonRecords.Id(Ledger)], await PaymentIds(invoice));

        await Poll();

        Assert.EndsWith($"cursor={endOfFirstPage}", PaymentRequests(address).Last());
        Assert.Equal([HorizonRecords.Id(Ledger), HorizonRecords.Id(Ledger + 1)], await PaymentIds(invoice));
    }

    [Fact]
    public async Task KeepsTheFirstPageWhenBTCPayStopsDuringTheSecond()
    {
        var address = horizon.CreateAccount();
        await CreateInvoice(address);
        AddOtherPayments(address, Ledger, HorizonClient.PageSize + 1);
        using var stop = new CancellationTokenSource();
        horizon.Intercept = _ =>
        {
            if (PaymentRequests(address).Count() == 2)
                stop.Cancel();
            stop.Token.ThrowIfCancellationRequested();
            return null;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => listener.PollOnce(stop.Token));

        Assert.Equal(HorizonRecords.Id(Ledger, HorizonClient.PageSize + 1), (await SavedState()).Cursors[address]);
    }

    [Fact]
    public async Task ReadsNoFurtherPageWhenAPaymentIsNotSaved()
    {
        var address = horizon.CreateAccount();
        var invoice = await CreateInvoice(address);
        horizon.Add(address, HorizonRecords.Payment(Ledger, address, "1.0000000", Memo(invoice)));
        AddOtherPayments(address, Ledger, HorizonClient.PageSize);
        await Execute($"""ALTER TABLE "Payments" ADD CONSTRAINT refused CHECK ("Id" <> '{HorizonRecords.Id(Ledger)}')""");

        await Poll();

        Assert.Single(PaymentRequests(address));
        Assert.Single(logger.Of(LogLevel.Error));
    }

    [Fact]
    public async Task ContinuesFromCursorsSavedByAnOlderVersion()
    {
        var address = horizon.CreateAccount();
        var invoice = await CreateInvoice(address);
        var newAddress = horizon.CreateAccount();
        var newInvoice = await CreateInvoice(newAddress);
        horizon.Add(address, HorizonRecords.Payment(Ledger, address, "10.0000000", Memo(invoice)));
        horizon.Add(newAddress, HorizonRecords.Payment(Ledger, newAddress, "10.0000000", Memo(newInvoice), transaction: 2));
        var cursor = HorizonRecords.Id(Ledger - 1_000_000);
        await Execute($$"""INSERT INTO "Settings" ("Id", "Value") VALUES ('{{StateKey}}', '{"Cursors": {"{{address}}": "{{cursor}}"} }')""");

        await Poll();

        Assert.EndsWith($"cursor={cursor}", Assert.Single(PaymentRequests(address)));
        Assert.Equal([HorizonRecords.Id(Ledger)], await PaymentIds(invoice));
        Assert.Equal([HorizonRecords.Id(Ledger, 2)], await PaymentIds(newInvoice));
        Assert.Equal([address, newAddress], (await SavedState()).Cursors.Keys.OrderBy(a => a != address));
    }

    [Fact]
    public async Task FindsAPaymentWhenLedgersCloseFasterThanOnePerSecond()
    {
        horizon.SecondsPerLedger = 0.5;
        var address = horizon.CreateAccount();
        var invoice = await CreateInvoice(address, DateTimeOffset.UtcNow.AddHours(-1));
        var ledger = horizon.LedgerAt(invoice.InvoiceTime.AddMinutes(1));
        horizon.Add(address, HorizonRecords.Payment(ledger, address, "10.0000000", Memo(invoice)));

        await Poll();

        Assert.Equal([HorizonRecords.Id(ledger)], await PaymentIds(invoice));
    }

    [Fact]
    public async Task StartsAtTheOldestLedgerHorizonStillHas()
    {
        horizon.ElderLedger = horizon.LatestLedger - 700;
        var address = horizon.CreateAccount();
        var invoice = await CreateInvoice(address, DateTimeOffset.UtcNow.AddHours(-1));
        horizon.Add(address, HorizonRecords.Payment(horizon.ElderLedger, address, "10.0000000", Memo(invoice)));

        await Poll();

        Assert.Equal([HorizonRecords.Id(horizon.ElderLedger)], await PaymentIds(invoice));
    }

    [Theory]
    [InlineData("404")]
    [InlineData("429")]
    [InlineData("500")]
    [InlineData("timeout")]
    public async Task TriesAgainWhenTheFirstLedgerCannotBeChecked(string answer)
    {
        var address = horizon.CreateAccount();
        var invoice = await CreateInvoice(address);
        horizon.Add(address, HorizonRecords.Payment(Ledger, address, "10.0000000", Memo(invoice)));
        horizon.Intercept = uri => !uri.AbsolutePath.StartsWith("/ledgers/") ? null
            : answer == "timeout" ? throw new TaskCanceledException("The request timed out")
            : FakeHorizon.Status((HttpStatusCode)int.Parse(answer));

        await Poll();

        Assert.Empty(PaymentRequests(address));
        var state = await SavedState();
        Assert.Empty(state.Cursors);
        Assert.Equal([address], state.WaitingSince.Keys);

        horizon.Intercept = _ => null;
        await Poll();

        Assert.Equal([HorizonRecords.Id(Ledger)], await PaymentIds(invoice));
        Assert.Empty((await SavedState()).WaitingSince);
    }

    [Theory]
    [InlineData(60)] // the calculation ends below 0
    [InlineData(101)] // and here on ledger 1 or just below
    public async Task ReadsAYoungChainFromTheStart(long latestLedger)
    {
        horizon.LatestLedger = latestLedger;
        horizon.ElderLedger = 1;
        var address = horizon.CreateAccount();
        var invoice = await CreateInvoice(address);
        horizon.Add(address, HorizonRecords.Payment(1, address, "10.0000000", Memo(invoice)));

        await Poll();

        Assert.DoesNotContain(horizon.Requests, r => r.StartsWith("/ledgers/"));
        Assert.EndsWith("cursor=0", Assert.Single(PaymentRequests(address)));
        Assert.Equal([HorizonRecords.Id(1)], await PaymentIds(invoice));
    }

    [Fact]
    public async Task AsksForTheLatestLedgerOncePerRound()
    {
        listener = CreateListener(network: StellarNetwork.Testnet);
        var known = horizon.CreateAccount();
        var invoice = await CreateInvoice(known);
        horizon.Add(known, HorizonRecords.Payment(Ledger, known, "10.0000000", Memo(invoice)));
        await CreateInvoice(horizon.CreateAccount());
        await CreateInvoice(horizon.CreateAccount());
        // A cursor from before a testnet reset, so this round also needs the latest ledger for the reset check.
        await CreateSettings().UpdateSetting(new StellarListenerState { Cursors = { [known] = HorizonRecords.Id(horizon.LatestLedger + 2000) } }, StateKey);

        var pause = await Poll();

        Assert.Single(horizon.Requests, r => r == "/");
        Assert.Equal(StellarListener.PauseAfter(horizon.Requests.Count), pause);
        Assert.Equal([HorizonRecords.Id(Ledger)], await PaymentIds(invoice));
        Assert.Equal(3, (await SavedState()).Cursors.Count);
    }

    private const string RecentAgain = "Tillstone: Horizon's latest ledger is recent again";

    private static string Behind(int minutes) =>
        $"Tillstone: Horizon's latest ledger is {minutes} minutes old, so Horizon is behind or the clock of this server is wrong. New payments can be missing until this is over";

    // An address that was read before, so only the check on the latest ledger asks for the root page.
    private async Task<string> AddKnownAddress()
    {
        var address = horizon.CreateAccount();
        var state = await SavedState();
        state.Cursors[address] = HorizonRecords.Id(Ledger - 1);
        await CreateSettings().UpdateSetting(state, StateKey);
        listener = CreateListener();
        return address;
    }

    [Fact]
    public async Task WarnsEveryTenMinutesWhileHorizonIsBehind()
    {
        await AddKnownAddress();
        var latestLedger = clock.Now;
        horizon.LatestLedgerClosedAt = () => latestLedger;

        async Task<string[]> LinesAfter(TimeSpan time)
        {
            clock.Now += time;
            var (warnings, others) = (logger.Of(LogLevel.Warning).Count(), logger.Of(LogLevel.Information).Count());
            await Poll();
            return [.. logger.Of(LogLevel.Warning).Skip(warnings), .. logger.Of(LogLevel.Information).Skip(others)];
        }

        Assert.Empty(await LinesAfter(TimeSpan.FromMinutes(2)));
        Assert.Equal([Behind(3)], await LinesAfter(TimeSpan.FromMinutes(1)));
        for (var minute = 4; minute < 13; minute++)
            Assert.Empty(await LinesAfter(TimeSpan.FromMinutes(1)));
        Assert.Equal([Behind(13)], await LinesAfter(TimeSpan.FromMinutes(1)));
        Assert.Empty(await LinesAfter(TimeSpan.FromMinutes(1)));

        horizon.LatestLedgerClosedAt = () => clock.Now.AddSeconds(-5);
        Assert.Equal([RecentAgain], await LinesAfter(TimeSpan.FromMinutes(1)));
        Assert.Empty(await LinesAfter(TimeSpan.FromMinutes(1)));

        // Behind again within 10 minutes of the last warning.
        latestLedger = clock.Now;
        horizon.LatestLedgerClosedAt = () => latestLedger;
        Assert.Equal([Behind(3)], await LinesAfter(TimeSpan.FromMinutes(3)));
    }

    [Fact]
    public async Task ChecksTheLatestLedgerAtMostOnceAMinuteAndCountsTheRequest()
    {
        for (var i = 0; i < 3; i++)
            await AddKnownAddress();

        Assert.Equal(TimeSpan.FromSeconds(6), await Poll());
        Assert.Equal(4, horizon.Requests.Count);
        clock.Now += TimeSpan.FromSeconds(59);
        Assert.Equal(TimeSpan.FromSeconds(5), await Poll());
        Assert.Single(horizon.Requests, r => r == "/");
        clock.Now += TimeSpan.FromSeconds(1);
        await Poll();
        Assert.Equal(2, horizon.Requests.Count(r => r == "/"));
    }

    [Fact]
    public async Task DoesNotCheckTheLatestLedgerWithoutAnAddressToRead()
    {
        await Poll();

        Assert.Empty(horizon.Requests);
    }

    [Theory]
    [InlineData("404")]
    [InlineData("429")]
    [InlineData("500")]
    [InlineData("timeout")]
    [InlineData("no JSON")]
    public async Task ReadsPaymentsWhenTheLatestLedgerCannotBeChecked(string answer)
    {
        var address = await AddKnownAddress();
        var invoice = await CreateInvoice(address);
        horizon.Intercept = uri => uri.AbsolutePath != "/" ? null : answer switch
        {
            "timeout" => throw new TaskCanceledException("The request timed out"),
            "no JSON" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>") },
            _ => FakeHorizon.Status((HttpStatusCode)int.Parse(answer))
        };

        for (var round = 0; round < 2; round++)
        {
            horizon.Add(address, HorizonRecords.Payment(Ledger + round, address, "5.0000000", Memo(invoice)));
            Assert.Equal(TimeSpan.FromSeconds(5), await Poll());
            Assert.Equal(round + 1, (await PaymentIds(invoice)).Count());
            clock.Now += TimeSpan.FromMinutes(1);
        }

        Assert.Equal(2, horizon.Requests.Count(r => r == "/"));
        Assert.Empty(logger.Of(LogLevel.Warning));
        Assert.Empty(logger.Of(LogLevel.Error));
    }

    // BTCPay can stop after a payment is saved and before the invoice is updated. The invoice is then
    // only updated when something asks for it.
    [Theory]
    [InlineData(InvoiceStatus.New, 1)]
    [InlineData(InvoiceStatus.Expired, 1)]
    [InlineData(InvoiceStatus.Settled, 0)]
    public async Task AsksToUpdateAnInvoiceThatDoesNotCountItsPaymentYet(InvoiceStatus status, int expectedEvents)
    {
        var address = horizon.CreateAccount();
        var invoice = await CreateInvoice(address);
        horizon.Add(address, HorizonRecords.Payment(Ledger, address, "10.0000000", Memo(invoice)));
        await Poll();
        Assert.Equal([HorizonRecords.Id(Ledger)], await PaymentIds(invoice));
        await invoices.UpdateInvoiceStatus(invoice.Id, new InvoiceState(status, InvoiceExceptionStatus.None));
        // The payment is saved, the cursor is not.
        await CreateSettings().UpdateSetting(new StellarListenerState { Cursors = { [address] = HorizonRecords.Id(Ledger - 1) } }, StateKey);
        horizon.Requests.Clear();
        received.Clear();
        var updates = new List<string>();
        events.Subscribe<InvoiceNeedUpdateEvent>((_, e) => updates.Add(e.InvoiceId));
        listener = CreateListener();

        await Poll();
        await Poll();

        Assert.EndsWith($"cursor={HorizonRecords.Id(Ledger - 1)}", PaymentRequests(address).First());
        Assert.Equal(Enumerable.Repeat(invoice.Id, expectedEvents), updates);
        Assert.Empty(received);
        Assert.Single(await PaymentIds(invoice));
        Assert.Empty(logger.Of(LogLevel.Error));
    }

    [Fact]
    public async Task ReadsAtMostThreeAddressesOfOneStorePerRoundInTurn()
    {
        var busyStore = await CreateStore();
        var busy = new List<string>();
        for (var i = 0; i < 7; i++)
        {
            busy.Add(horizon.CreateAccount());
            await CreateInvoice(busy[i], store: busyStore);
        }
        var other = horizon.CreateAccount();
        await CreateInvoice(other);
        var added = horizon.CreateAccount();

        var read = new List<string>();
        for (var round = 0; round < 4; round++)
        {
            var addresses = await PollAndGetAddresses();
            Assert.Equal(1, addresses.Count(a => a == other));
            Assert.Equal(3, addresses.Count(a => a != other));
            read.AddRange(addresses.Where(a => a != other));
            if (round == 0)
                await CreateInvoice(added, store: busyStore);
        }

        Assert.Equal(busy.Order(), read.Take(7).Order());
        // The ones that were read first are next, and only then the address that came after them.
        Assert.Equal([read[0], read[1], read[2], added], read.Skip(7).Take(4));
    }

    [Fact]
    public async Task AnAddressThatStoresShareIsReadForEachStoreThatWaitsForIt()
    {
        var shared = horizon.CreateAccount();
        var busyStore = await CreateStore();
        for (var i = 0; i < 6; i++)
            await CreateInvoice(horizon.CreateAccount(), store: busyStore);
        await CreateInvoice(shared, store: busyStore);
        await CreateInvoice(shared);

        for (var round = 0; round < 4; round++)
            Assert.Contains(shared, await PollAndGetAddresses());
    }

    private async Task<List<string>> PollAndGetAddresses()
    {
        horizon.Requests.Clear();
        await Poll();
        return horizon.Requests.Where(r => r.Contains("/payments?")).Select(r => r.Split('/')[2]).ToList();
    }

    // Payments to the same address that belong to no invoice, in the ledger given, after transaction 1.
    private void AddOtherPayments(string address, long ledger, int count) =>
        horizon.Add(address, Enumerable.Range(2, count).Select(i => HorizonRecords.Payment(ledger, address, "1.0000000", null, transaction: i)).ToArray());

    private IEnumerable<string> PaymentRequests(string address) => horizon.Requests.Where(r => r.StartsWith($"/accounts/{address}/payments?"));

    private Task<TimeSpan> Poll() => listener.PollOnce(Cancellation);

    // A new listener has nothing in memory, like after a restart of BTCPay Server.
    private StellarListener CreateListener(ISettingsRepository? settings = null, StellarNetwork? network = null)
    {
        network ??= StellarNetwork.Mainnet;
        var http = new HttpClient(horizon);
        return new StellarListener(settings ?? CreateSettings(), invoices,
            new StellarPaymentRecorder(invoices, new PaymentService(events, database.Tester.CreateContextFactory(), handlers, invoices),
                handlers, events, NullLogger<StellarPaymentRecorder>.Instance), network,
            new HorizonClient(http, network.HorizonUrl), new StellarDotnetSdk.Server(network.HorizonUrl, http), logger) { Clock = clock };
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow.TruncateMilliSeconds();

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private SettingsRepository CreateSettings() =>
        new(database.Tester.CreateContextFactory(), events, new MemoryCache(new MemoryCacheOptions()));

    private async Task<StellarListenerState> SavedState() =>
        await CreateSettings().GetSettingAsync<StellarListenerState>(StateKey) ?? new StellarListenerState();

    private Task<StoreData> CreateStore() => database.CreateStore();

    private Task<InvoiceEntity> CreateInvoice(string address, DateTimeOffset? invoiceTime = null, StoreData? store = null) =>
        database.CreateInvoice(invoices, handlers, address, invoiceTime, store);

    private static string Memo(InvoiceEntity invoice) => StellarPaymentMethodHandler.MemoForInvoice(invoice.Id);

    private async Task<List<PaymentEntity>> PaymentsOf(InvoiceEntity invoice) =>
        (await invoices.GetInvoice(invoice.Id)).GetPayments(false).OrderBy(p => long.Parse(p.Id, CultureInfo.InvariantCulture)).ToList();

    private async Task<IEnumerable<string>> PaymentIds(InvoiceEntity invoice) => (await PaymentsOf(invoice)).Select(p => p.Id);

    private StellarPaymentData Details(PaymentEntity payment) =>
        (StellarPaymentData)handlers[payment.PaymentMethodId].ParsePaymentDetails(payment.Details);

    private async Task AssertReadButNotBooked(string address, InvoiceEntity invoice)
    {
        Assert.Equal(HorizonRecords.Id(Ledger), (await SavedState()).Cursors[address]);
        Assert.Empty(await PaymentIds(invoice));
        Assert.Empty(received);
        Assert.Empty(logger.Of(LogLevel.Error));
    }

    private async Task Execute(string sql)
    {
        await using var context = database.Tester.CreateContext();
        await context.Database.GetDbConnection().ExecuteAsync(sql);
    }

    private sealed class FailsOnce(ISettingsRepository settings) : ISettingsRepository
    {
        private bool failed;

        public Task<T?> GetSettingAsync<T>(string? name = null) where T : class
        {
            if (failed)
                return settings.GetSettingAsync<T>(name);
            failed = true;
            throw new InvalidOperationException("The database is not reachable");
        }

        public Task UpdateSetting<T>(T obj, string? name = null) where T : class => settings.UpdateSetting(obj, name);

        public Task<T> WaitSettingsChanged<T>(CancellationToken cancellationToken = default) where T : class =>
            settings.WaitSettingsChanged<T>(cancellationToken);
    }
}
