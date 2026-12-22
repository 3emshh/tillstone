using System.Net;
using System.Text.RegularExpressions;
using BTCPayServer.Models.InvoicingModels;
using Jint;
using Jint.Native;

namespace Tillstone.Tests;

// Runs the script of the checkout view with a fake wallet and a fake server, and evaluates
// the conditions in its template the way Vue does.
public partial class CheckoutWalletButtonTests : IAsyncLifetime
{
    private const string FakePage = """
        var window = {}, VueQrcode = {}, component, requests = [], submitAnswer = null, offline = null;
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
            if (action === offline)
                throw new TypeError("Failed to fetch");
            if (action === "submit" && submitAnswer)
                return { ok: false, status: 400, json: async () => JSON.parse(submitAnswer) };
            return { ok: true, status: 200, json: async () => ({ xdr: "xdr", networkPassphrase: "test", approve: "Approve 1 XLM.", hash: "ab" }) };
        };
        async function show(model) {
            const instance = Object.assign(component.data(), component.methods, { model });
            await component.mounted.call(instance);
            return instance;
        }
        function evaluate(instance, expression) {
            return new Function("instance", "with (instance) { return " + expression + "; }")(instance);
        }
        """;

    private Engine page = new();
    private string view = "";
    private string isShown = "";
    private string isDisabled = "";
    private string buttonText = "";
    private (string IsShown, string Text) message;

    public ValueTask InitializeAsync() => Load("en");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async ValueTask Load(string language)
    {
        page = new Engine();
        view = await ViewRenderer.Render("StellarCheckout", new CheckoutModel(), language == "en" ? BTCPayServer.NullStringLocalizer.Instance : TestLocalizer.For(language));
        isShown = WebUtility.HtmlDecode(ShownWhen().Match(view).Groups[1].Value);
        isDisabled = WebUtility.HtmlDecode(DisabledWhen().Match(view).Groups[1].Value);
        buttonText = WebUtility.HtmlDecode(ButtonText().Match(view).Groups[1].Value);
        var match = Message().Match(view);
        message = (WebUtility.HtmlDecode(match.Groups[1].Value), WebUtility.HtmlDecode(match.Groups[2].Value));
        page.Execute(FakePage);
        page.Execute(Script().Match(view).Groups[1].Value);
    }

    [GeneratedRegex("""<div v-if="([^"]+)"[^>]*>\s*<button [^>]*id="TillstonePayWithWallet" """)]
    private static partial Regex ShownWhen();

    [GeneratedRegex("""id="TillstonePayWithWallet" :disabled="([^"]+)" """)]
    private static partial Regex DisabledWhen();

    [GeneratedRegex("""id="TillstonePayWithWallet" [^>]*v-text="([^"]+)">""")]
    private static partial Regex ButtonText();

    [GeneratedRegex("""<p v-if="([^"]+)"[^>]* v-text="([^"]+)" id="TillstoneWalletMessage">""")]
    private static partial Regex Message();

    [GeneratedRegex("""<p v-if="([^"]+)"[^>]* id="TillstonePayWithXlmHint" v-text="([^"]+)">""")]
    private static partial Regex Hint();

    [GeneratedRegex("""<script nonce="[^"]+">(.+)</script>""", RegexOptions.Singleline)]
    private static partial Regex Script();

    private JsValue Show(bool isUnsetTopUp = false, string code = "XLM") =>
        page.Evaluate($$"""show({ invoiceId: "1", paymentMethodId: "{{code}}-STELLAR", paymentMethodCurrency: "{{code}}", due: "10.5", isUnsetTopUp: {{(isUnsetTopUp ? "true" : "false")}} })""").UnwrapIfPromise();

    private void Pay(JsValue checkout) => page.Invoke(page.Evaluate("instance => instance.payWithWallet()"), checkout).UnwrapIfPromise();

    private bool Is(string expression, JsValue checkout) => Evaluate("!!(" + expression + ")", checkout).AsBoolean();

    // What the customer reads: the text on the button, and the message under it if there is one.
    private (string Button, string? Message) Read(JsValue checkout) =>
        (Evaluate(buttonText, checkout).AsString(), Is(message.IsShown, checkout) ? Evaluate(message.Text, checkout).AsString() : null);

    // Vue leaves the attribute out for false, null and undefined only. An empty text also switches the button off.
    private bool IsOff(JsValue checkout) => Evaluate(isDisabled, checkout) is var value && !(value.IsNull() || value.IsUndefined() || value.IsBoolean() && !value.AsBoolean());

    private JsValue Evaluate(string expression, JsValue checkout)
    {
        Assert.NotEmpty(expression);
        return page.Invoke("evaluate", checkout, expression);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void TheButtonIsOnlyShownForAFixedAmount(bool isUnsetTopUp, bool expected)
    {
        Assert.Equal(expected, Is(isShown, Show(isUnsetTopUp)));
    }

    [Theory]
    [InlineData("en", "XLM", null)]
    [InlineData("en", "USDC", "No USDC? Varial can pay with XLM if Stellar can convert it, and the store still receives exactly 10.5 USDC.")]
    [InlineData("en", "EURC", "No EURC? Varial can pay with XLM if Stellar can convert it, and the store still receives exactly 10.5 EURC.")]
    [InlineData("nl", "EURC", "Geen EURC? Met Varial kun je ook in XLM betalen, als Stellar dat kan omwisselen. De winkel ontvangt dan nog steeds precies 10.5 EURC.")]
    public async Task TheHintAboutPayingWithXlmNamesTheAssetOfTheInvoice(string language, string code, string? expected)
    {
        await Load(language);
        var match = Hint().Match(view);
        Assert.True(match.Success);
        var checkout = Show(code: code);

        Assert.Equal(expected != null, Is(WebUtility.HtmlDecode(match.Groups[1].Value), checkout));
        if (expected != null)
            Assert.Equal(expected, Evaluate(WebUtility.HtmlDecode(match.Groups[2].Value), checkout).AsString());
    }

    [Theory]
    [InlineData("build", "De winkel was niet bereikbaar om de betaling klaar te zetten. Er is niets verstuurd. Probeer het opnieuw.")]
    [InlineData("submit", "Stellar heeft de betaling niet op tijd bevestigd. De betaling kan nog aankomen, dus betaal nu niet opnieuw. Is deze pagina na 10 minuten niet veranderd, laad hem dan opnieuw en probeer het nog een keer.")]
    public async Task WithoutAnAnswerFromTheStoreTheCustomerReadsWhetherThePaymentWasSent(string action, string expected)
    {
        await Load("nl");
        page.Execute($"offline = '{action}'");
        var checkout = Show();

        Pay(checkout);

        Assert.Equal(("Betalen met Varial", expected), Read(checkout));
        Assert.Equal(action == "submit", IsOff(checkout));
    }

    [Fact]
    public void TheButtonStaysOffAfterAPaymentUntilThePageIsReloaded()
    {
        var checkout = Show();
        Assert.False(IsOff(checkout));

        Pay(checkout);

        Assert.Equal("build,submit", page.Evaluate("requests.join()").AsString());
        Assert.True(IsOff(checkout));
        // Vue makes a new component when the customer picks another payment method and comes back.
        Assert.True(IsOff(Show()));
        Assert.Equal("Payment sent", Read(Show()).Button);
    }

    [Theory]
    [InlineData("offline = 'submit'")]
    [InlineData("submitAnswer = '<html>'")]
    [InlineData("submitAnswer = 'null'")]
    [InlineData("submitAnswer = '{}'")]
    [InlineData("submitAnswer = JSON.stringify({ error: 'The store does not know.', uncertain: true })", "The store does not know.")]
    public void TheButtonStaysOffAfterAnUncertainOutcomeUntilThePageIsReloaded(string answer,
        string expected = "Stellar did not confirm the payment in time. It may still arrive, so do not pay again yet. If this page has not changed after 10 minutes, reload it and try again.")
    {
        page.Execute(answer);
        var checkout = Show();
        var openedMeanwhile = Show(code: "USDC");

        Pay(checkout);

        Assert.Equal("build,submit", page.Evaluate("requests.join()").AsString());
        // Also in a component that Vue made before the answer came, and in the ones it makes after it.
        Assert.All([checkout, openedMeanwhile, Show(code: "USDC"), Show()], c =>
        {
            Assert.True(IsOff(c));
            Assert.Equal(("Pay with Varial", expected), Read(c));
        });
    }

    [Theory]
    [InlineData("Stellar refused the payment (tx_failed).")]
    [InlineData("Too many attempts, so nothing was sent. Wait a minute and try again.")]
    public void TheButtonWorksAgainAfterARefusedPayment(string error)
    {
        page.Execute($"submitAnswer = JSON.stringify({{ error: '{error}' }})");
        var checkout = Show();

        Pay(checkout);

        Assert.Equal(("Pay with Varial", error), Read(checkout));
        Assert.False(IsOff(checkout));
        Assert.False(IsOff(Show()));
    }

    [Fact]
    public void TheButtonWorksAgainWhenTheCustomerRefusesInTheWallet()
    {
        page.Execute("window.freighterApi.signTransaction = async () => ({ signedTxXdr: '' })");
        var checkout = Show();

        Pay(checkout);

        Assert.Equal("build", page.Evaluate("requests.join()").AsString());
        Assert.Equal(("Pay with Varial", "The payment was not approved in the wallet."), Read(checkout));
        Assert.False(IsOff(checkout));
    }
}
