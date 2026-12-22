using System.Diagnostics;
using System.Net;
using System.Text;
using StellarDotnetSdk.Accounts;
using StellarDotnetSdk.Assets;
using StellarDotnetSdk.Memos;
using StellarDotnetSdk.Operations;
using StellarDotnetSdk.Transactions;

namespace Tillstone.Tests;

// The helper that creates testnet accounts and sends test payments, see tools/Tillstone.TestPayer.
public class TestPayerCommandTests
{
    private const string Address = "GB2PI5GVFAWUYQ3MEWO5N5LVSRBFNN3XLM5QU6AMNJ37T6RW74GBSI2U";

    private static async Task<(int ExitCode, string Output)> Run(params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("dotnet", ["Tillstone.TestPayer.dll", .. arguments])
        {
            WorkingDirectory = AppContext.BaseDirectory, RedirectStandardOutput = true, RedirectStandardError = true
        })!;
        var output = await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        return (process.ExitCode, output.Trim());
    }

    // There is no account with this name, so nothing here can be sent.
    [Theory]
    [InlineData("8,96", "pay", "no such account", Address, "8,96", "123")]
    [InlineData("1,5", "pay-path", "no such account", Address, "1,5", "123", "USDC", "XLM", "5")]
    [InlineData("5,0", "pay-path", "no such account", Address, "1.5", "123", "USDC", "XLM", "5,0")]
    public async Task RefusesAnAmountWithAComma(string amount, params string[] arguments)
    {
        var (exitCode, output) = await Run(arguments);

        Assert.Equal((1, $"Failed: '{amount}' is not an amount. Use a dot for the decimals, at most 7 of them, for example 8.96."), (exitCode, output));
    }
}

[Collection(nameof(OwnHorizonCollection))]
public class TestPayerPaymentTests
{
    private readonly FakeRefundHorizon horizon = new();
    private readonly KeyPair customer = KeyPair.Random();
    private readonly PaymentOperation payment = new(KeyPair.Random(), new AssetTypeNative(), "1");

    [Theory]
    [InlineData("8.96", "8.96")]
    [InlineData("10", "10")]
    [InlineData("1.0000000", "1")]
    [InlineData("0.0000001", "0.0000001")]
    public void ReadsAnAmountWithADot(string text, string expected) => Assert.Equal(expected, TestnetPayments.ReadAmount(text));

    [Theory]
    [InlineData("8,96")]
    [InlineData("1,000.50")]
    [InlineData("1.00000001")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1e3")]
    [InlineData("")]
    public void RefusesAnyOtherAmount(string text) =>
        Assert.StartsWith($"'{text}' is not an amount.", Assert.Throws<InvalidOperationException>(() => TestnetPayments.ReadAmount(text)).Message);

    [Fact]
    public void ATransactionHasEnoughFeeAndATimeLimit()
    {
        var transaction = TestnetPayments.Build(new Account(customer.AccountId, 41L), payment, "123");

        Assert.Equal(200_000u, transaction.Fee);
        Assert.InRange(transaction.TimeBounds!.MaxTime - DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 290, 300);
        Assert.Equal("123", Assert.IsType<MemoText>(transaction.Memo).MemoTextValue);
    }

    private Task<string> Send(HttpMessageHandler handler) =>
        TestnetPayments.Send(new StellarDotnetSdk.Server("https://horizon-testnet.stellar.org", new HttpClient(handler)), customer, payment, "123");

    [Fact]
    public async Task SendsATransactionAndReturnsItsHash()
    {
        horizon.AddAccount(customer.AccountId, "100", null);

        Assert.Equal(await Send(horizon), Assert.Single(horizon.Submitted));
    }

    [Theory]
    [InlineData(FakeRefundHorizon.Answer.ArrivesButTimesOut)]
    [InlineData(FakeRefundHorizon.Answer.GetsLost)]
    public async Task ATransactionWithoutAnAnswerCanStillArrive(FakeRefundHorizon.Answer answer)
    {
        horizon.AddAccount(customer.AccountId, "100", null);
        horizon.OnSubmit = answer;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Send(horizon));

        Assert.Equal("Stellar did not answer in time. The transaction can still arrive in the next 5 minutes, "
            + $"so look at https://stellar.expert/explorer/testnet/tx/{Assert.Single(horizon.Submitted)} before you try again.", error.Message);
    }

    [Theory]
    [InlineData("""{"transaction":"tx_failed","operations":["op_underfunded"]}""", ": the account has too little to send this (tx_failed, op_underfunded)")]
    [InlineData("""{"transaction":"tx_failed","operations":["op_too_few_offers"]}""", ": nobody on the testnet exchange offers this conversion right now (tx_failed, op_too_few_offers)")]
    [InlineData("""{"transaction":"tx_bad_seq"}""", ": see the codes (tx_bad_seq)")]
    [InlineData("{}", " without a reason")]
    public async Task ARefusalNamesTheReason(string codes, string expected)
    {
        horizon.AddAccount(customer.AccountId, "100", null);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Send(new Refuses(horizon, codes)));

        Assert.Equal($"Stellar refused the transaction{expected}.", error.Message);
    }

    [Fact]
    public async Task AnAccountThatDoesNotExistIsNamed() =>
        Assert.StartsWith($"The account {customer.AccountId} does not exist on Stellar testnet.",
            (await Assert.ThrowsAsync<InvalidOperationException>(() => Send(horizon))).Message);

    // Refuses every transaction with these result codes.
    private sealed class Refuses(HttpMessageHandler horizon, string codes) : DelegatingHandler(horizon)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            request.Method == HttpMethod.Post
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent($$"""{"status":400,"title":"Transaction Failed","extras":{"result_codes":{{codes}} } }""", Encoding.UTF8, "application/problem+json")
                })
                : base.SendAsync(request, cancellationToken);
    }
}
