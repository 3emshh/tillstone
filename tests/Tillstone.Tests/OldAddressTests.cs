using System.Globalization;
using BTCPayServer.Services;
using BTCPayServer.Services.Invoices;
using Dapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Tillstone.Payments;
using Tillstone.Services;

namespace Tillstone.Tests;

// How many addresses without an open invoice the listener reads in a round. They only matter for late payments.
[Collection(nameof(OwnHorizonCollection))]
public sealed class OldAddressTests(ListenerDatabase database) : IAsyncLifetime
{
    private const long Ledger = 66_000_000;
    private static readonly StellarNetwork Network = StellarNetwork.Mainnet;

    private readonly FakeHorizon horizon = new();
    private readonly PaymentMethodHandlerDictionary handlers = new(Network.Assets.Select(a => new StellarPaymentMethodHandler(a, NullLogger<StellarPaymentMethodHandler>.Instance)));
    private readonly List<string> old = [];
    private InvoiceRepository invoices = null!;
    private SettingsRepository settings = null!;
    private StellarListener listener = null!;

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        Assert.SkipUnless(ListenerDatabase.IsAvailable, "TESTS_POSTGRES is not set.");
        await using var context = database.Tester.CreateContext();
        await context.Database.GetDbConnection().ExecuteAsync("""DELETE FROM "Invoices"; DELETE FROM "Stores"; DELETE FROM "Settings";""");
        var events = database.Tester.CreateEventAggregator();
        invoices = database.Tester.GetInvoiceRepository(events);
        settings = new SettingsRepository(database.Tester.CreateContextFactory(), events, new MemoryCache(new MemoryCacheOptions()));
        var http = new HttpClient(horizon);
        listener = new StellarListener(settings, invoices,
            new StellarPaymentRecorder(invoices, new PaymentService(events, database.Tester.CreateContextFactory(), handlers, invoices),
                handlers, events, NullLogger<StellarPaymentRecorder>.Instance), Network,
            new HorizonClient(http, Network.HorizonUrl), new StellarDotnetSdk.Server(Network.HorizonUrl, http), NullLogger<StellarListener>.Instance);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    // Old addresses, and addresses with an open invoice of one store each. All of them were read before.
    private async Task<List<string>> AddAddresses(int oldCount, int openCount)
    {
        var open = Enumerable.Range(0, openCount).Select(_ => horizon.CreateAccount()).ToList();
        old.AddRange(Enumerable.Range(0, oldCount).Select(_ => horizon.CreateAccount()));
        await settings.UpdateSetting(new StellarListenerState { Cursors = old.Concat(open).ToDictionary(a => a, _ => Cursor(Ledger)) }, "Tillstone.StellarListenerState");
        foreach (var address in open)
            await database.CreateInvoice(invoices, handlers, address);
        return open;
    }

    private static string Cursor(long ledger) => (ledger << 32).ToString(CultureInfo.InvariantCulture);

    // The addresses that were read, one for each page. Every round has to pause long enough for the requests it made.
    private async Task<List<string>> Poll()
    {
        horizon.Requests.Clear();
        var pause = await listener.PollOnce(Cancellation);
        Assert.True(horizon.Requests.Count <= pause.TotalSeconds * 2400 / 3600, $"{horizon.Requests.Count} requests, then {pause}");
        return horizon.Requests.Where(r => r.Contains("/payments?")).Select(r => r.Split('/')[2]).ToList();
    }

    [Theory]
    [InlineData(0, 3)]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    [InlineData(3, 1)] // always one, so a late payment is seen on a busy server too
    [InlineData(5, 1)]
    public async Task ReadsOldAddressesWhileTheRoundHasFewerThanThreeRequests(int openCount, int oldPerRound)
    {
        var open = await AddAddresses(6, openCount);

        var read = new List<string>();
        for (var round = 0; round < 6 / oldPerRound; round++)
        {
            var addresses = await Poll();
            Assert.Equal(open.Order(), addresses.Intersect(open).Order());
            Assert.Equal(openCount + oldPerRound, addresses.Count);
            read.AddRange(addresses.Except(open));
        }

        Assert.Equal(old.Order(), read.Order()); // each of them once, so in turn
    }

    [Fact]
    public async Task ANewAddressNeedsMoreRequestsAndLeavesRoomForOneOldAddress()
    {
        await AddAddresses(6, 0);
        var added = horizon.CreateAccount();
        await database.CreateInvoice(invoices, handlers, added);

        var addresses = await Poll();

        Assert.Equal(2, addresses.Count);
        Assert.Contains(added, addresses);
    }

    [Fact]
    public async Task ReadsNoMoreOldAddressesAfterOneWithManyPages()
    {
        await AddAddresses(6, 0);
        foreach (var address in old)
            horizon.Add(address, Enumerable.Range(1, 500).Select(i => HorizonRecords.Payment(Ledger, address, "1.0000000", null, transaction: i)).ToArray());

        Assert.Single((await Poll()).Distinct());
    }

    [Fact]
    public async Task FewOldAddressesAreReadOncePerRound()
    {
        await AddAddresses(2, 0);

        Assert.Equal(old.Order(), (await Poll()).Order());
    }

    [Fact]
    public async Task ReadsNoOldAddressesAfterHorizonRefusedARequest()
    {
        await AddAddresses(6, 0);
        horizon.Intercept = _ => FakeHorizon.TooManyRequests(17);

        Assert.Single(await Poll());
    }
}
