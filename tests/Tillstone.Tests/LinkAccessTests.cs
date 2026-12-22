using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using BTCPayServer;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Client;
using BTCPayServer.Data;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Tillstone.Controllers;
using Tillstone.Payments;
using Tillstone.Services;
using StoreData = BTCPayServer.Data.StoreData;

namespace Tillstone.Tests;

// Who gets to the pages with payments, over HTTP with ASP.NET's own login and antiforgery checks. BTCPay's rules for who
// has which permission in a store are not part of this: the request says which permissions the user has.
public class LinkAccessTests : IAsyncLifetime
{
    private const string List = "/stores/store/tillstone/stellar/payments";
    private const string Payment = List + "/XLM-STELLAR/283467841536004097";
    private const string View = Policies.CanViewInvoices;
    private const string Modify = Policies.CanViewInvoices + "," + Policies.CanModifyInvoices;

    private WebApplication app = null!;
    private HttpClient http = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddRateLimits();
        builder.Services.AddSingleton<IStringLocalizer>(NullStringLocalizer.Instance);
        // No payment method has an address and no id is a real one, so nothing here needs a database or Horizon.
        builder.Services.AddSingleton(new StellarPaymentLinkService(null!, new([]), null!, StellarNetwork.Testnet, null!, NullStringLocalizer.Instance, NullLogger<StellarPaymentLinkService>.Instance));
        builder.Services.AddControllersWithViews().ConfigureApplicationPartManager(parts =>
        {
            parts.ApplicationParts.Clear();
            parts.FeatureProviders.Clear();
            parts.ApplicationParts.Add(new AssemblyPart(typeof(Plugin).Assembly));
            parts.FeatureProviders.Add(new OnlyThisController());
        });
        builder.Services.AddSingleton<IActionResultExecutor<ViewResult>, ShowsTheNameOfTheView>();
        builder.Services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, PermissionsFromTheRequest>(AuthenticationSchemes.Cookie, null);
        builder.Services.AddAuthorization(options =>
        {
            foreach (var policy in new[] { Policies.CanViewInvoices, Policies.CanModifyInvoices })
                options.AddPolicy(policy, p => p.RequireClaim("permission", policy));
        });
        app = builder.Build();
        new Plugin().Execute(null!, app.Services);
        app.Use((context, next) =>
        {
            context.SetStoreData(new StoreData { Id = "store" });
            return next(context);
        });
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        app.MapGet("/token", (HttpContext context, IAntiforgery antiforgery) => antiforgery.GetAndStoreTokens(context).RequestToken);
        await app.StartAsync(TestContext.Current.CancellationToken);
        http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(app.Urls.Single()) };
    }

    public async ValueTask DisposeAsync()
    {
        http.Dispose();
        await app.DisposeAsync();
    }

    private sealed class OnlyThisController : ControllerFeatureProvider
    {
        protected override bool IsController(TypeInfo type) => type == typeof(UIStellarPaymentsController);
    }

    private sealed class ShowsTheNameOfTheView : IActionResultExecutor<ViewResult>
    {
        public Task ExecuteAsync(ActionContext context, ViewResult result) => context.HttpContext.Response.WriteAsync(result.ViewName!);
    }

    private sealed class PermissionsFromTheRequest(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("X-Permissions", out var permissions))
                return Task.FromResult(AuthenticateResult.NoResult());
            var claims = permissions.ToString().Split(',').Select(p => new Claim("permission", p)).Append(new Claim(ClaimTypes.NameIdentifier, "user"));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name)), Scheme.Name)));
        }
    }

    private async Task<(int Status, string Body)> Send(HttpMethod method, string path, string? permissions, string? token = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (permissions != null)
            request.Headers.Add("X-Permissions", permissions);
        if (token != null)
            request.Headers.Add("RequestVerificationToken", token);
        if (method == HttpMethod.Post)
            request.Content = new FormUrlEncodedContent([KeyValuePair.Create("invoiceId", "")]);
        using var response = await http.SendAsync(request, TestContext.Current.CancellationToken);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(List, null, 401, "")]
    [InlineData(List, "btcpay.store.canviewstoresettings", 403, "")]
    [InlineData(List, View, 200, "StellarUnlinkedPayments")]
    [InlineData(List, Modify, 200, "StellarUnlinkedPayments")]
    [InlineData(Payment, null, 401, "")]
    [InlineData(Payment, View, 403, "")]
    [InlineData(Payment, Modify, 404, "")] // this store has no address, so there is no payment to show
    [InlineData(Payment + "/link", null, 401, "")]
    [InlineData(Payment + "/link", View, 403, "")]
    [InlineData(Payment + "/link", Modify, 400, "StellarLinkPayment")] // no invoice id
    public async Task ViewingAndLinkingNeedTheirOwnPermission(string path, string? permissions, int status, string view)
    {
        var (actual, body) = await Send(HttpMethod.Get, path, permissions);

        Assert.Equal(status, actual);
        if (status != 404)
            Assert.Equal(view, body);
    }

    [Fact]
    public async Task LinkingNeedsThePermissionAndAnAntiforgeryToken()
    {
        var (_, token) = await Send(HttpMethod.Get, "/token", Modify);

        Assert.Equal((401, ""), await Send(HttpMethod.Post, Payment + "/link", null, token));
        Assert.Equal((403, ""), await Send(HttpMethod.Post, Payment + "/link", View, token));
        var (status, body) = await Send(HttpMethod.Post, Payment + "/link", Modify);
        Assert.Equal(400, status);
        Assert.DoesNotContain("StellarLinkPayment", body);
        Assert.Equal((400, "StellarLinkPayment"), await Send(HttpMethod.Post, Payment + "/link", Modify, token));
    }

    // An API key must not work here, and nothing may be open to everyone.
    [Fact]
    public void OnlyTheCookieLoginCounts()
    {
        var controller = typeof(UIStellarPaymentsController);
        var actions = controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        Assert.Equal(["ChooseInvoice", "ConfirmLink", "Link", "Payments"], actions.Select(a => a.Name).Order());
        Assert.All(actions.Append<MemberInfo>(controller).SelectMany(m => m.GetCustomAttributes<AuthorizeAttribute>()),
            a => Assert.Equal(AuthenticationSchemes.Cookie, a.AuthenticationSchemes));
        Assert.All(actions.Append<MemberInfo>(controller), m =>
        {
            Assert.Empty(m.GetCustomAttributes<AllowAnonymousAttribute>());
            Assert.Empty(m.GetCustomAttributes<IgnoreAntiforgeryTokenAttribute>());
        });
    }
}
