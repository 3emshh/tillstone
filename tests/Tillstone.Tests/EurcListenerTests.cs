using BTCPayServer.Data;
using BTCPayServer.Services;
using BTCPayServer.Services.Invoices;
using Dapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Tillstone.Payments;
using Tillstone.Services;

namespace Tillstone.Tests;

// The listener with EURC payments, against BTCPay's own invoice and payment code on a real database.
[Collection(nameof(OwnHorizonCollection))]
public class EurcListenerTests(ListenerDatabase database)
{
    private const long Ledger = 66_000_000;

    private readonly FakeHorizon horizon = new();

    // Sends one payment of 10 to the store and returns what BTCPay has on the invoice after the listener read it.
    private async Task<(PaymentEntity? Payment, InvoiceEntity Invoice)> Receive(StellarNetwork network, StellarAsset sent)
    {
        Assert.SkipUnless(ListenerDatabase.IsAvailable, "TESTS_POSTGRES is not set.");
        await using (var context = database.Tester.CreateContext())
            await context.Database.GetDbConnection().ExecuteAsync("""DELETE FROM "Invoices"; DELETE FROM "Stores"; DELETE FROM "Settings";""");
        var events = database.Tester.CreateEventAggregator();
        var invoices = database.Tester.GetInvoiceRepository(events);
        var handlers = new PaymentMethodHandlerDictionary(network.Assets.Select(a => new StellarPaymentMethodHandler(a, NullLogger<StellarPaymentMethodHandler>.Instance)));
        var address = horizon.CreateAccount();
        var invoice = await database.CreateInvoice(invoices, handlers, address);
        horizon.Add(address, HorizonRecords.Payment(Ledger, address, "10.0000000", StellarPaymentMethodHandler.MemoForInvoice(invoice.Id), sent));
        var settings = new SettingsRepository(database.Tester.CreateContextFactory(), events, new MemoryCache(new MemoryCacheOptions()));
        var http = new HttpClient(horizon);
        var listener = new StellarListener(settings, invoices,
            new StellarPaymentRecorder(invoices, new PaymentService(events, database.Tester.CreateContextFactory(), handlers, invoices),
                handlers, events, NullLogger<StellarPaymentRecorder>.Instance), network,
            new HorizonClient(http, network.HorizonUrl), new StellarDotnetSdk.Server(network.HorizonUrl, http), NullLogger<StellarListener>.Instance);

        await listener.PollOnce(TestContext.Current.CancellationToken);

        var state = await settings.GetSettingAsync<StellarListenerState>("Tillstone.StellarListenerState");
        Assert.Equal(HorizonRecords.Id(Ledger), state!.Cursors[address]); // the payment was read
        var saved = await invoices.GetInvoice(invoice.Id);
        return (saved.GetPayments(false).SingleOrDefault(), saved);
    }

    public static TheoryData<string> Networks => ["mainnet", "testnet"];

    private static StellarNetwork Network(string name) => name == "mainnet" ? StellarNetwork.Mainnet : StellarNetwork.Testnet;

    [Theory]
    [MemberData(nameof(Networks))]
    public async Task BooksCirclesEurc(string name)
    {
        var network = Network(name);

        var (payment, invoice) = await Receive(network, network.Eurc);

        Assert.NotNull(payment);
        Assert.Equal(("EURC-STELLAR", "EURC", 10m, PaymentStatus.Settled),
            (payment.PaymentMethodId.ToString(), payment.Currency, payment.Value, payment.Status));
        Assert.Equal(0m, invoice.NetDue);
    }

    [Theory]
    [MemberData(nameof(Networks))]
    public async Task DoesNotBookEurcFromAnotherIssuer(string name)
    {
        var network = Network(name);

        Assert.Null((await Receive(network, network.Eurc with { Issuer = HorizonRecords.Customer })).Payment);
    }

    [Theory]
    [MemberData(nameof(Networks))]
    public async Task DoesNotBookEurcOfTheOtherNetwork(string name)
    {
        var other = name == "mainnet" ? StellarNetwork.Testnet : StellarNetwork.Mainnet;

        Assert.Null((await Receive(Network(name), other.Eurc)).Payment);
    }
}
