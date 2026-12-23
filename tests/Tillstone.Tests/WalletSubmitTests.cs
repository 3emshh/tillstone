using System.Text.Json;
using BTCPayServer.Services.Invoices;
using BTCPayServer;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NicolasDorier.RateLimits;
using StellarDotnetSdk.Accounts;
using StellarDotnetSdk.Assets;
using StellarDotnetSdk.Memos;
using StellarDotnetSdk.Operations;
using StellarDotnetSdk.Transactions;
using Tillstone.Controllers;
using Tillstone.Payments;
using Tillstone.Services;

namespace Tillstone.Tests;

// The public endpoint that sends the customer's signed payment to Stellar.
[Collection(nameof(OwnHorizonCollection))]
public class WalletSubmitTests(ListenerDatabase database)
{
    private static readonly StellarNetwork Network = StellarNetwork.Testnet;

    private readonly FakeRefundHorizon horizon = new();
    private readonly KeyPair customer = KeyPair.Random();
    private readonly string store = KeyPair.Random().AccountId;

    private string Sign(string destination, string memo)
    {
        var transaction = new TransactionBuilder(new Account(customer.AccountId, 1L))
            .AddOperation(new PaymentOperation(KeyPair.FromAccountId(destination), new AssetTypeNative(), "10"))
            .AddMemo(Memo.Text(memo))
            .AddTimeBounds(new TimeBounds(0, DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 300))
            .Build();
        transaction.Sign(customer, new StellarDotnetSdk.Network(Network.Passphrase));
        return transaction.ToEnvelopeXdrBase64();
    }

    private static string Json(ObjectResult result) => JsonSerializer.Serialize(result.Value, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    // Signs a payment for a new invoice and sends it as often as asked. Returns the last answer.
    private async Task<ObjectResult> Submit(bool toTheStore = true, bool withItsMemo = true, int times = 1)
    {
        horizon.AddAccount(store, "100", null);
        horizon.AddAccount(customer.AccountId, "100", null);
        var invoices = database.Tester.GetInvoiceRepository();
        var handlers = new PaymentMethodHandlerDictionary(Network.Assets.Select(a => new StellarPaymentMethodHandler(a, NullLogger<StellarPaymentMethodHandler>.Instance)));
        var invoice = await database.CreateInvoice(invoices, handlers, store);
        var rateLimits = new ServiceCollection().AddRateLimits().BuildServiceProvider();
        new Plugin().Execute(null!, rateLimits);
        var controller = new UIStellarWalletController(invoices, Network, new StellarDotnetSdk.Server(Network.HorizonUrl, new HttpClient(horizon)),
            new HorizonClient(new HttpClient(horizon), Network.HorizonUrl), rateLimits.GetRequiredService<IRateLimitService>(), NullStringLocalizer.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var request = new UIStellarWalletController.SubmitRequest
        {
            PaymentMethodId = Network.Xlm.PaymentMethodId.ToString(),
            Xdr = Sign(toTheStore ? store : customer.AccountId, withItsMemo ? StellarPaymentMethodHandler.MemoForInvoice(invoice.Id) : "123")
        };
        for (var i = 1; i < times; i++)
            await controller.Submit(invoice.Id, request);
        return Assert.IsAssignableFrom<ObjectResult>(await controller.Submit(invoice.Id, request));
    }

    [Theory]
    [InlineData(true, true, 200)]
    [InlineData(false, true, 400)]
    [InlineData(true, false, 400)]
    public async Task OnlySendsThePaymentForThisInvoice(bool toTheStore, bool withItsMemo, int expectedStatus)
    {
        Assert.SkipUnless(ListenerDatabase.IsAvailable, "TESTS_POSTGRES is not set.");
        var result = await Submit(toTheStore, withItsMemo);

        Assert.Equal(expectedStatus, result.StatusCode);
        Assert.Equal(expectedStatus == 200 ? 1 : 0, horizon.Submitted.Count);
        if (expectedStatus == 400)
            Assert.Contains("This transaction is not the payment for this invoice.", result.Value!.ToString());
    }

    // The payment may have arrived, so the checkout must not offer to pay again.
    [Theory]
    [InlineData(FakeRefundHorizon.Answer.GetsLost, "")]
    [InlineData(FakeRefundHorizon.Answer.ArrivesButTimesOut, "")]
    [InlineData(FakeRefundHorizon.Answer.Refuses, "")] // without a result code
    [InlineData(FakeRefundHorizon.Answer.Refuses, "tx_bad_seq")]
    public async Task SaysSoWhenTheOutcomeIsUncertain(FakeRefundHorizon.Answer answer, string code)
    {
        Assert.SkipUnless(ListenerDatabase.IsAvailable, "TESTS_POSTGRES is not set.");
        (horizon.OnSubmit, horizon.RefusalCode) = (answer, code);

        var result = await Submit();

        Assert.Single(horizon.Submitted);
        Assert.Equal(400, result.StatusCode);
        Assert.Equal("{\"error\":\"Stellar did not confirm the payment in time. It may still arrive, so do not pay again yet. If this page has not changed after 10 minutes, reload it and try again.\",\"uncertain\":true}", Json(result));
    }

    [Fact]
    public async Task ARefusalByStellarIsCertain()
    {
        Assert.SkipUnless(ListenerDatabase.IsAvailable, "TESTS_POSTGRES is not set.");
        (horizon.OnSubmit, horizon.RefusalCode) = (FakeRefundHorizon.Answer.Refuses, "tx_failed");

        var result = await Submit();

        Assert.Single(horizon.Submitted);
        Assert.Equal((400, "{\"error\":\"Stellar refused the payment (tx_failed).\"}"), (result.StatusCode, Json(result)));
    }

    [Fact]
    public async Task NothingWasSentAfterTooManyAttempts()
    {
        Assert.SkipUnless(ListenerDatabase.IsAvailable, "TESTS_POSTGRES is not set.");

        var result = await Submit(times: 11);

        Assert.Equal(10, horizon.Submitted.Count);
        Assert.Equal((429, "{\"error\":\"Too many attempts, so nothing was sent. Wait a minute and try again.\"}"), (result.StatusCode, Json(result)));
    }
}
