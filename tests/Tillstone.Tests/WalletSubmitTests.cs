using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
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

    [Theory]
    [InlineData(true, true, 200)]
    [InlineData(false, true, 400)]
    [InlineData(true, false, 400)]
    public async Task OnlySendsThePaymentForThisInvoice(bool toTheStore, bool withItsMemo, int expectedStatus)
    {
        Assert.SkipUnless(ListenerDatabase.IsAvailable, "TESTS_POSTGRES is not set.");
        horizon.AddAccount(store, "100", null);
        horizon.AddAccount(customer.AccountId, "100", null);
        var invoices = database.Tester.GetInvoiceRepository();
        var handlers = new PaymentMethodHandlerDictionary(Network.Assets.Select(a => new StellarPaymentMethodHandler(a)));
        var invoice = await database.CreateInvoice(invoices, handlers, store);
        var rateLimits = new ServiceCollection().AddRateLimits().BuildServiceProvider();
        new Plugin().Execute(null!, rateLimits);
        var controller = new UIStellarWalletController(invoices, Network, new StellarDotnetSdk.Server(Network.HorizonUrl, new HttpClient(horizon)),
            new HorizonClient(new HttpClient(horizon), Network.HorizonUrl), rateLimits.GetRequiredService<IRateLimitService>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var result = Assert.IsAssignableFrom<ObjectResult>(await controller.Submit(invoice.Id, new UIStellarWalletController.SubmitRequest
        {
            PaymentMethodId = Network.Xlm.PaymentMethodId.ToString(),
            Xdr = Sign(toTheStore ? store : customer.AccountId, withItsMemo ? StellarPaymentMethodHandler.MemoForInvoice(invoice.Id) : "123")
        }));

        Assert.Equal(expectedStatus, result.StatusCode);
        Assert.Equal(expectedStatus == 200 ? 1 : 0, horizon.Submitted.Count);
        if (expectedStatus == 400)
            Assert.Contains("This transaction is not the payment for this invoice.", result.Value!.ToString());
    }
}
