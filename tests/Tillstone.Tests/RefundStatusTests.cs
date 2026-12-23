using System.Security.Claims;
using System.Text.Json.Nodes;
using BTCPayServer;
using BTCPayServer.Services;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using NicolasDorier.RateLimits;
using StellarDotnetSdk.Accounts;
using StellarDotnetSdk.Transactions;
using Tillstone.Controllers;
using Tillstone.Payments;
using Tillstone.Services;

namespace Tillstone.Tests;

// What Tillstone makes of a refund whose result it has to look up, and how often one user can ask for it.
public class RefundStatusTests
{
    private readonly StellarNetwork network = StellarNetwork.Testnet;
    private readonly KeyPair merchant = KeyPair.Random();
    private readonly KeyPair customer = KeyPair.Random();
    private readonly FakeRefundHorizon horizon = new();
    private readonly FakeStore store = new();
    private readonly StellarRefundTarget payment = new("store", "invoice", "1");
    private readonly ListLogger<StellarRefundService> log = new();
    private readonly StellarRefundService service;

    // Runs for every transaction that is looked up, and can change it.
    private Action<JsonObject> onLookUp = _ => { };

    public RefundStatusTests()
    {
        horizon.AddAccount(merchant.AccountId, "100", null);
        horizon.AddAccount(customer.AccountId, "100", null);
        store.Add("1", network.Xlm, 10m, $$"""{"transactionHash":"ab","from":"{{customer.AccountId}}"}""");
        var http = new HttpClient(new ChangedAnswers(horizon, (path, answer) =>
        {
            if (path.StartsWith("/transactions/"))
                onLookUp(answer);
        }));
        service = new StellarRefundService(store, new PaymentMethodHandlerDictionary(network.Assets.Select(a => new StellarPaymentMethodHandler(a, NullLogger<StellarPaymentMethodHandler>.Instance))),
            network, new StellarDotnetSdk.Server(network.HorizonUrl, http), new HorizonClient(http, network.HorizonUrl),
            new MemoryCache(new MemoryCacheOptions()), NullStringLocalizer.Instance, log);
    }

    private async Task<string> BuildAndSign()
    {
        var proposal = await service.Build(payment, new StellarRefundRequest
        {
            From = merchant.AccountId, Address = customer.AccountId, Amount = "10", MemoType = "text", Memo = ""
        });
        var transaction = Transaction.FromEnvelopeXdr(proposal.Xdr);
        transaction.Sign(merchant, StellarDotnetSdk.Network.Test());
        return transaction.ToEnvelopeXdrBase64();
    }

    // The refund reached Stellar, but the answer to the submit was lost.
    private async Task SendWithoutAnswer()
    {
        horizon.OnSubmit = FakeRefundHorizon.Answer.ArrivesButTimesOut;
        Assert.Equal(StellarRefundStatus.Pending, (await service.Submit(payment, await BuildAndSign(), "user")).Status);
    }

    [Fact]
    public async Task KeepsWhoSentTheRefundAndFromWhichWallet()
    {
        var controller = CreateController();
        controller.TempData = new TempDataDictionary(controller.HttpContext, new NoTempData());

        Assert.IsType<OkObjectResult>(await controller.Submit("store", "invoice", "1", new UIStellarRefundController.SubmitRequest { Xdr = await BuildAndSign() }));

        var stored = Assert.Single(store.Details("1")["refunds"]!);
        Assert.Equal(("merchant", merchant.AccountId), ((string?)stored["userId"], (string?)stored["from"]));
        Assert.Equal($"Tillstone: refund of 10 XLM for invoice invoice in transaction {Assert.Single(horizon.Submitted)}: Completed, sent by user merchant",
            Assert.Single(log.Of(LogLevel.Information)));
    }

    // The refund was sent before Tillstone kept the user.
    [Fact]
    public async Task AnOldRefundWithoutAUserIsStillLookedUp()
    {
        await SendWithoutAnswer();
        var details = (JObject)store.Details("1");
        var refund = (JObject)details["refunds"]![0]!;
        Assert.True(refund.Remove("userId") && refund.Remove("from"));
        store.Add("1", network.Xlm, 10m, details.ToString());

        await service.CheckPending(payment);

        Assert.Equal((StellarRefundStatus.Completed, 0m), await Stored());
        Assert.EndsWith(": Completed, sent by user unknown", Assert.Single(log.Of(LogLevel.Information)));
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private async Task<(StellarRefundStatus Status, decimal Refundable)> Stored()
    {
        var found = await service.Find(payment);
        return (Assert.Single(found.Details.Refunds).Status, found.Refundable);
    }

    // Stellar also keeps transactions that failed. Those moved no money.
    [Fact]
    public async Task ARefundThatFailedOnStellarCanBeMadeAgain()
    {
        await SendWithoutAnswer();
        onLookUp = transaction => transaction["successful"] = false;

        await service.CheckPending(payment);

        Assert.Equal((StellarRefundStatus.Failed, 10m), await Stored());
    }

    [Fact]
    public async Task OpeningTheRefundPageLooksUpAPendingRefund()
    {
        await SendWithoutAnswer();
        Assert.Equal((StellarRefundStatus.Pending, 0m), await Stored());

        var page = Assert.IsType<StellarRefundViewModel>(Assert.IsType<ViewResult>(await CreateController().Refund("store", "invoice", "1")).Model);

        Assert.Equal(StellarRefundStatus.Completed, Assert.Single(page.Refunds).Refund.Status);
        Assert.Equal((StellarRefundStatus.Completed, 0m), await Stored());
    }

    private UIStellarRefundController CreateController()
    {
        var services = new ServiceCollection().AddRateLimits().BuildServiceProvider();
        new Plugin().Execute(null!, services);
        return new UIStellarRefundController(service, new TransactionLinkProviders([], null!), services.GetRequiredService<IRateLimitService>(), NullStringLocalizer.Instance)
        {
            ControllerContext = CreateContext("merchant")
        };
    }

    private static ControllerContext CreateContext(string user) => new()
    {
        HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user)], "test")) }
    };

    // Two open pages look up the same refund. The first to finish sets the final status.
    [Fact]
    public async Task AFinalStatusIsNotOverwritten()
    {
        await SendWithoutAnswer();
        onLookUp = transaction =>
        {
            onLookUp = _ => { };
            Task.Run(() => service.CheckPending(payment)).GetAwaiter().GetResult();
            transaction["successful"] = false;
        };

        await service.CheckPending(payment);

        Assert.Equal((StellarRefundStatus.Completed, 0m), await Stored());
    }

    // Without an address or a transaction the endpoints answer 400 before they need Horizon.
    [Fact]
    public async Task OneUserGetsTenRefundRequestsAtOnce()
    {
        var controller = CreateController();

        async Task<int> CountAllowed(string user)
        {
            controller.ControllerContext = CreateContext(user);
            var allowed = 0;
            for (var i = 0; i < 20; i++)
            {
                var result = Assert.IsAssignableFrom<ObjectResult>(i % 2 == 0
                    ? await controller.Build("store", "invoice", "1", new StellarRefundRequest())
                    : await controller.Submit("store", "invoice", "1", new UIStellarRefundController.SubmitRequest()));
                Assert.Contains(result.StatusCode, new int?[] { 400, 429 });
                allowed += result.StatusCode == 400 ? 1 : 0;
            }
            return allowed;
        }

        Assert.Equal(10, await CountAllowed("first"));
        Assert.Equal(10, await CountAllowed("second"));
    }
}
