using System.Net;
using System.Text.RegularExpressions;
using Jint;
using Jint.Native;

namespace Tillstone.Tests;

// Runs the script of the checkout view with a fake wallet and a fake server, and evaluates
// the conditions in its template the way Vue does.
public partial class CheckoutWalletButtonTests
{
    private const string FakePage = """
        var window = {}, VueQrcode = {}, component, requests = [], submitError = null;
        var Vue = { component: (name, options) => component = options };
        window.freighterApi = {
            isConnected: async () => ({ isConnected: true }),
            requestAccess: async () => ({ address: "GCUSTOMER" }),
            getNetworkDetails: async () => ({ network: "TESTNET", networkPassphrase: "test" }),
            signTransaction: async xdr => ({ signedTxXdr: "signed " + xdr })
        };
        var fetch = async (url, options) => {
            const action = url.split("/").pop();
            requests.push(action);
            if (action === "submit" && submitError)
                return { ok: false, status: 400, json: async () => ({ error: submitError }) };
            return { ok: true, status: 200, json: async () => ({ xdr: "xdr", networkPassphrase: "test", paysWith: "1 XLM", hash: "ab" }) };
        };
        async function show(model) {
            const instance = Object.assign(component.data(), component.methods, { model });
            await component.mounted.call(instance);
            return instance;
        }
        function evaluate(instance, expression) {
            return new Function("instance", "with (instance) { return !!(" + expression + "); }")(instance);
        }
        """;

    private readonly Engine page = new();
    private readonly string isShown;
    private readonly string isDisabled;

    public CheckoutWalletButtonTests()
    {
        var view = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "StellarCheckout.cshtml"));
        isShown = WebUtility.HtmlDecode(ShownWhen().Match(view).Groups[1].Value);
        isDisabled = WebUtility.HtmlDecode(DisabledWhen().Match(view).Groups[1].Value);
        page.Execute(FakePage);
        page.Execute(Script().Match(view).Groups[1].Value.Replace("@Url.Content(\"~/tillstone/stellar/i/\")", "/i/"));
    }

    [GeneratedRegex("""<div v-if="([^"]+)"[^>]*>\s*<button [^>]*id="TillstonePayWithWallet" """)]
    private static partial Regex ShownWhen();

    [GeneratedRegex("""id="TillstonePayWithWallet" :disabled="([^"]+)" """)]
    private static partial Regex DisabledWhen();

    [GeneratedRegex("""<p v-if="([^"]+)"[^>]* id="TillstonePayWithXlmHint" v-text="([^"]+)">""")]
    private static partial Regex Hint();

    [GeneratedRegex("""<script>(.+)</script>""", RegexOptions.Singleline)]
    private static partial Regex Script();

    private JsValue Show(bool isUnsetTopUp = false) =>
        page.Evaluate($$"""show({ invoiceId: "1", paymentMethodId: "XLM-STELLAR", isUnsetTopUp: {{(isUnsetTopUp ? "true" : "false")}} })""").UnwrapIfPromise();

    private void Pay(JsValue checkout) => page.Invoke(page.Evaluate("instance => instance.payWithWallet()"), checkout).UnwrapIfPromise();

    private bool Is(string expression, JsValue checkout)
    {
        Assert.NotEmpty(expression);
        return page.Invoke("evaluate", checkout, expression).AsBoolean();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void TheButtonIsOnlyShownForAFixedAmount(bool isUnsetTopUp, bool expected)
    {
        Assert.Equal(expected, Is(isShown, Show(isUnsetTopUp)));
    }

    [Theory]
    [InlineData("XLM", null)]
    [InlineData("USDC", "No USDC? Varial can pay with XLM if Stellar can convert it, and the store still receives exactly 10 USDC.")]
    [InlineData("EURC", "No EURC? Varial can pay with XLM if Stellar can convert it, and the store still receives exactly 10 EURC.")]
    public void TheHintAboutPayingWithXlmNamesTheAssetOfTheInvoice(string code, string? expected)
    {
        var match = Hint().Match(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "StellarCheckout.cshtml")));
        Assert.True(match.Success);
        page.Execute($$"""var model = { paymentMethodId: "{{code}}-STELLAR", paymentMethodCurrency: "{{code}}", due: "10" };""");

        Assert.Equal(expected != null, page.Evaluate(WebUtility.HtmlDecode(match.Groups[1].Value)).AsBoolean());
        if (expected != null)
            Assert.Equal(expected, page.Evaluate(WebUtility.HtmlDecode(match.Groups[2].Value)).AsString());
    }

    [Fact]
    public void TheButtonStaysOffAfterAPaymentUntilThePageIsReloaded()
    {
        var checkout = Show();
        Assert.False(Is(isDisabled, checkout));

        Pay(checkout);

        Assert.Equal("build,submit", page.Evaluate("requests.join()").AsString());
        Assert.True(Is(isDisabled, checkout));
        // Vue makes a new component when the customer picks another payment method and comes back.
        Assert.True(Is(isDisabled, Show()));
    }

    [Fact]
    public void TheButtonWorksAgainAfterARefusedPayment()
    {
        page.Execute("submitError = 'Stellar refused the payment (tx_failed).'");
        var checkout = Show();

        Pay(checkout);

        Assert.Equal("Stellar refused the payment (tx_failed).", checkout.Get("walletMessage").AsString());
        Assert.False(Is(isDisabled, checkout));
    }
}
