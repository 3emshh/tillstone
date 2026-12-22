using BTCPayServer;
using BTCPayServer.Client.Models;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using NicolasDorier.RateLimits;
using StellarDotnetSdk.Accounts;
using StellarDotnetSdk.Transactions;
using Tillstone.Controllers;
using Tillstone.Payments;
using Tillstone.Services;

namespace Tillstone.Tests;

// When the wallet button may pay an invoice, and until when the payment it prepares can be sent.
[Collection(nameof(OwnHorizonCollection))]
public class WalletInvoiceTests(ListenerDatabase database) : IAsyncLifetime
{
    private static readonly StellarNetwork Network = StellarNetwork.Testnet;

    private readonly FakeRefundHorizon horizon = new();
    private readonly KeyPair customer = KeyPair.Random();
    private readonly PaymentMethodHandlerDictionary handlers = new(Network.Assets.Select(a => new StellarPaymentMethodHandler(a, NullLogger<StellarPaymentMethodHandler>.Instance)));
    private InvoiceRepository invoices = null!;
    private InvoiceEntity invoice = null!;
    private UIStellarWalletController controller = null!;

    public async ValueTask InitializeAsync()
    {
        Assert.SkipUnless(ListenerDatabase.IsAvailable, "TESTS_POSTGRES is not set.");
        var store = KeyPair.Random().AccountId;
        horizon.AddAccount(store, "100", null);
        horizon.AddAccount(customer.AccountId, "100", null);
        invoices = database.Tester.GetInvoiceRepository();
        invoice = await database.CreateInvoice(invoices, handlers, store);
        var rateLimits = new ServiceCollection().AddRateLimits().BuildServiceProvider();
        new Plugin().Execute(null!, rateLimits);
        var http = new HttpClient(horizon);
        controller = new UIStellarWalletController(invoices, Network, new StellarDotnetSdk.Server(Network.HorizonUrl, http),
            new HorizonClient(http, Network.HorizonUrl), rateLimits.GetRequiredService<IRateLimitService>(), NullStringLocalizer.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static (int? Status, JObject Answer) Read(IActionResult result)
    {
        var answer = Assert.IsAssignableFrom<ObjectResult>(result);
        return (answer.StatusCode, JObject.FromObject(answer.Value!));
    }

    private async Task<(int? Status, JObject Answer)> Build() => Read(await controller.Build(invoice.Id, new UIStellarWalletController.BuildRequest
    {
        PaymentMethodId = Network.Xlm.PaymentMethodId.ToString(), From = customer.AccountId
    }));

    private async Task<(int? Status, JObject Answer)> Submit(string xdr) => Read(await controller.Submit(invoice.Id, new UIStellarWalletController.SubmitRequest
    {
        PaymentMethodId = Network.Xlm.PaymentMethodId.ToString(), Xdr = xdr
    }));

    [Theory]
    [InlineData(InvoiceStatus.Processing)]
    [InlineData(InvoiceStatus.Settled)]
    [InlineData(InvoiceStatus.Expired)]
    [InlineData(InvoiceStatus.Invalid)]
    public async Task AClosedInvoiceCannotBePaid(InvoiceStatus status)
    {
        var (built, payment) = await Build();
        Assert.Equal(200, built);
        await invoices.UpdateInvoiceStatus(invoice.Id, new InvoiceState(status, InvoiceExceptionStatus.None));

        // The second one was prepared while the invoice was still open.
        foreach (var (code, answer) in new[] { await Build(), await Submit(payment.Value<string>("xdr")!) })
            Assert.Equal((400, "This invoice is not open for payment."), (code, answer.Value<string>("error")));
        Assert.Empty(horizon.Submitted);
    }

    // Paid, but BTCPay has not changed the status of the invoice yet.
    [Fact]
    public async Task NothingIsPreparedWhenNothingIsDue()
    {
        var events = database.Tester.CreateEventAggregator();
        var recorder = new StellarPaymentRecorder(invoices, new PaymentService(events, database.Tester.CreateContextFactory(), handlers, invoices),
            handlers, events, NullLogger<StellarPaymentRecorder>.Instance);
        await recorder.Record(Network.Xlm, invoice, new IncomingPayment(HorizonRecords.Id(66_000_000), "ab", true, DateTimeOffset.UtcNow,
            customer.AccountId, invoice.GetPaymentPrompt(Network.Xlm.PaymentMethodId)!.Destination, "native", null!, null!, 10m, "text", "1", null!, null!), linkedByUserId: null);
        Assert.Equal(InvoiceStatus.New, (await invoices.GetInvoice(invoice.Id)).Status);

        var (status, answer) = await Build();

        Assert.Equal((400, "Nothing is due on this invoice."), (status, answer.Value<string>("error")));
    }

    [Fact]
    public async Task ThePaymentCanBeSentForFiveMinutes()
    {
        var before = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var (_, answer) = await Build();

        var limit = Transaction.FromEnvelopeXdr(answer.Value<string>("xdr")!).TimeBounds;
        Assert.NotNull(limit);
        Assert.InRange(limit.MaxTime, before + 300, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 300);
    }
}
