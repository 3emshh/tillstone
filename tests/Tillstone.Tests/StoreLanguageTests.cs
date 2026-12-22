using System.Net.Http.Json;
using System.Reflection;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Data;
using BTCPayServer.Logging;
using BTCPayServer.Plugins;
using BTCPayServer.Plugins.Translations;
using BTCPayServer.Security;
using BTCPayServer.Services;
using BTCPayServer.Services.Stores;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NBitcoin;
using NBXplorer;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Tillstone.Controllers;

namespace Tillstone.Tests;

// The plugin's texts through BTCPay's own translation code, with the languages in a real database.
[Collection(nameof(OwnHorizonCollection))]
public sealed class StoreLanguageTests(ListenerDatabase database) : IAsyncLifetime
{
    private static readonly string[] Languages = ["nl-NL", "fr-FR"];

    // Null when there is no database, and then every test is skipped.
    private WebApplication? app;
    private readonly HttpClient http = new();

    public async ValueTask InitializeAsync()
    {
        if (!ListenerDatabase.IsAvailable)
            return;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var services = builder.Services;
        var bootstrap = new ServiceCollection().AddSingleton(new NBXplorerNetworkProvider(ChainName.Regtest)).BuildServiceProvider();
        var plugin = new ServiceCollection();
        new Plugin().Execute(new PluginServiceCollection(plugin, bootstrap));
        foreach (var translations in plugin.Where(s => s.ServiceType == typeof(IDefaultTranslationProvider) || s.ServiceType == typeof(IPluginTranslationProvider)))
            services.Add(translations);

        var contexts = database.Tester.CreateContextFactory();
        var logs = new Logs();
        logs.Configure(NullLoggerFactory.Instance);
        services.AddRateLimits();
        services.AddMemoryCache();
        services.AddSingleton(logs);
        services.AddSingleton(contexts);
        services.AddSingleton<ISettingsAccessor<PoliciesSettings>>(new EnglishServer());
        services.AddSingleton<LocalizerService>();
        services.AddSingleton<TranslationsAccessor>();
        services.AddSingleton<IStringLocalizerFactory, LocalizerFactory>();
        services.AddSingleton(provider => provider.GetRequiredService<IStringLocalizerFactory>().Create("", ""));
        services.AddSingleton(new StoreRepository(contexts, new JsonSerializerSettings(), database.Tester.CreateEventAggregator(), null!));
        services.AddSingleton(database.Tester.GetInvoiceRepository());
        services.AddSingleton<RouteStoreResolver>();
        // As in BTCPayServerServices.
        services.AddSingleton(new BuiltInPermissionScopeProvider.RouteValueToStoreIdQuery("invoiceId", "SELECT \"StoreDataId\" FROM \"Invoices\" WHERE \"Id\" = @id"));
        services.AddSingleton(Payments.StellarNetwork.Testnet);
        services.AddSingleton(new StellarDotnetSdk.Server("http://127.0.0.1:1", new HttpClient())); // never asked
        services.AddSingleton(new Services.HorizonClient(new HttpClient(), "http://127.0.0.1:1")); // never asked
        services.AddControllersWithViews().AddNewtonsoftJson().ConfigureApplicationPartManager(parts =>
        {
            parts.ApplicationParts.Clear();
            parts.FeatureProviders.Clear();
            parts.ApplicationParts.Add(new AssemblyPart(typeof(Plugin).Assembly));
            parts.FeatureProviders.Add(new OnlyTheWalletController());
        });
        app = builder.Build();
        new Plugin().Execute(null!, app.Services);
        var accessor = app.Services.GetRequiredService<TranslationsAccessor>();
        app.Use(async (_, next) =>
        {
            // As in BTCPay's UserLanguageMiddleware for a visitor without a login.
            using (accessor.BeginRequest())
                await next();
        });
        app.MapControllers();
        await app.StartAsync(TestContext.Current.CancellationToken);
        http.BaseAddress = new Uri(app.Urls.Single());

        var localizer = app.Services.GetRequiredService<LocalizerService>();
        var installed = (await localizer.GetTranslations()).Select(t => t.TranslationName).ToList();
        foreach (var code in Languages.Where(l => !installed.Contains(l)))
            await localizer.CreateTranslation(code, "Custom", new LanguageMetadata(code));
    }

    public async ValueTask DisposeAsync()
    {
        http.Dispose();
        if (app != null)
            await app.DisposeAsync();
    }

    private sealed class EnglishServer : ISettingsAccessor<PoliciesSettings>
    {
        public PoliciesSettings Settings { get; } = new();
    }

    private sealed class OnlyTheWalletController : ControllerFeatureProvider
    {
        protected override bool IsController(TypeInfo type) => type == typeof(UIStellarWalletController);
    }

    private async Task<string> CreateInvoice(string? language)
    {
        var store = await database.CreateStore();
        var invoices = database.Tester.GetInvoiceRepository();
        var invoice = await database.CreateInvoice(invoices, new([]), "", store: store);
        await using var context = database.Tester.CreateContext();
        var saved = (await context.Stores.FindAsync([store.Id], TestContext.Current.CancellationToken))!;
        var blob = saved.GetStoreBlob();
        blob.StorefrontLanguage = language;
        saved.SetStoreBlob(blob);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        return invoice.Id;
    }

    // Nothing in the request says which store or language it is, only the invoice id.
    [Theory]
    [InlineData("build")]
    [InlineData("submit")]
    public async Task TheWalletEndpointsAnswerInTheLanguageOfTheStore(string action)
    {
        Assert.SkipUnless(ListenerDatabase.IsAvailable, "TESTS_POSTGRES is not set.");
        foreach (var (language, expected) in new[]
                 {
                     ("nl-NL", "Deze factuur kan niet in XLM op Stellar worden betaald."),
                     ("fr-FR", "Cette facture ne peut pas être payée en XLM sur Stellar."),
                     (null, "This invoice cannot be paid in XLM on Stellar.")
                 })
        {
            var answer = await http.PostAsync($"tillstone/stellar/i/{await CreateInvoice(language)}/{action}", JsonContent.Create(new { paymentMethodId = "XLM-STELLAR" }), TestContext.Current.CancellationToken);

            Assert.Equal(400, (int)answer.StatusCode);
            Assert.Equal(expected, JObject.Parse(await answer.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)).Value<string>("error"));
        }
    }

    [Fact]
    public async Task ATextWithoutATranslationIsShownInEnglish()
    {
        Assert.SkipUnless(ListenerDatabase.IsAvailable, "TESTS_POSTGRES is not set.");
        const string missing = "Payment sent";
        var services = app!.Services;
        var localizer = new LocalizerService(NullLogger<LocalizerService>.Instance, services.GetRequiredService<ApplicationDbContextFactory>(), new EnglishServer(),
            services.GetServices<IDefaultTranslationProvider>(), services.GetServices<IPluginTranslationProvider>().Select(p => new Without(p, missing)), new MemoryCache(new MemoryCacheOptions()));

        var dutch = (await localizer.GetTranslations("nl-NL")).Translations;

        Assert.Equal((missing, "Betalen met Varial"), (dutch[missing], dutch["Pay with Varial"]));
    }

    private sealed class Without(IPluginTranslationProvider translations, string text) : IPluginTranslationProvider
    {
        public async Task<IReadOnlyDictionary<string, string>?> GetTranslations(string languageCode) =>
            (await translations.GetTranslations(languageCode))?.Where(t => t.Key != text).ToDictionary();
    }
}
