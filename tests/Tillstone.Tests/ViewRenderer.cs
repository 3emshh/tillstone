using System.Security.Claims;
using System.Text.Encodings.Web;
using BTCPayServer.Abstractions.Services;
using BTCPayServer.Security;
using BTCPayServer.Services;
using Ganss.Xss;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Localization;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewEngines;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging;
using Tillstone.Payments;

namespace Tillstone.Tests;

// Renders the plugin's own compiled views, without BTCPay's layout and view components.
internal static class ViewRenderer
{
    public static async Task<string> Render(string view, object model, IStringLocalizer localizer)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        var services = builder.Services;
        services.AddControllersWithViews().AddNewtonsoftJson().ConfigureApplicationPartManager(parts =>
        {
            parts.ApplicationParts.Clear();
            parts.ApplicationParts.Add(new AssemblyPart(typeof(Plugin).Assembly));
            parts.ApplicationParts.Add(new CompiledRazorAssemblyPart(typeof(Plugin).Assembly));
        });
        services.Configure<MvcViewOptions>(options => options.ViewEngines.Add(new EmptyPartials()));
        services.AddSingleton(localizer);
        services.AddSingleton<IHtmlLocalizerFactory>(new HtmlLocalizerFactory(new OneLocalizer(localizer)));
        services.AddSingleton<ViewLocalizer>();
        // The serializer that BTCPay uses for text in a script.
        services.Replace(ServiceDescriptor.Singleton(typeof(IJsonHelper), typeof(BTCPayServer.Extensions).Assembly.GetType("BTCPayServer.Services.StrictJsonHelper", true)!));
        services.AddTransient<Safe>();
        services.AddSingleton<HtmlSanitizer>();
        services.AddSingleton<RichTextHtmlSanitizer>();
        services.AddScoped<ContentSecurityPolicies>();
        services.AddHttpContextAccessor();
        services.AddSingleton<IAuthorizationService, AllowsEverything>();
        services.AddSingleton(StellarNetwork.Testnet);
        services.AddSingleton(new TransactionLinkProviders([], null!));
        services.AddSingleton(new DisplayFormatter(null!));
        services.Replace(ServiceDescriptor.Transient<IViewComponentHelper, NoViewComponents>());
        await using var app = builder.Build();
        app.MapControllers();

        await using var scope = app.Services.CreateAsyncScope();
        var http = new DefaultHttpContext { RequestServices = scope.ServiceProvider, User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "merchant")], "test")) };
        scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>().HttpContext = http;
        var routes = new RouteData { Values = { ["area"] = Plugin.Area, ["storeId"] = "store" } };
        routes.Routers.Add(new RouteCollection());
        var action = new ActionContext(http, routes, new ActionDescriptor());
        var found = scope.ServiceProvider.GetRequiredService<IRazorViewEngine>().GetView(null, $"{Plugin.ViewsDirectory}/{view}.cshtml", isMainPage: false);
        Assert.True(found.Success, view);
        await using var html = new StringWriter();
        var context = new ViewContext(action, found.View,
            new ViewDataDictionary(new EmptyModelMetadataProvider(), new ModelStateDictionary()) { Model = model },
            scope.ServiceProvider.GetRequiredService<ITempDataDictionaryFactory>().GetTempData(http), html, new HtmlHelperOptions());
        await found.View.RenderAsync(context);
        // The layout would show these, for example the script of the refund page.
        foreach (var section in ((RazorView)found.View).RazorPage.SectionWriters.Values)
            await section();
        return html.ToString();
    }

    private sealed class OneLocalizer(IStringLocalizer localizer) : IStringLocalizerFactory
    {
        public IStringLocalizer Create(Type resourceSource) => localizer;
        public IStringLocalizer Create(string baseName, string location) => localizer;
    }

    private sealed class AllowsEverything : IAuthorizationService
    {
        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, IEnumerable<IAuthorizationRequirement> requirements) => Task.FromResult(AuthorizationResult.Success());
        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, string policyName) => Task.FromResult(AuthorizationResult.Success());
    }

    // For BTCPay's own partials, such as _StatusMessage.
    private sealed class EmptyPartials : IViewEngine, IView
    {
        public string Path => "";
        public Task RenderAsync(ViewContext context) => Task.CompletedTask;
        public ViewEngineResult FindView(ActionContext context, string viewName, bool isMainPage) => ViewEngineResult.Found(viewName, this);
        public ViewEngineResult GetView(string? executingFilePath, string viewPath, bool isMainPage) => ViewEngineResult.NotFound(viewPath, []);
    }

    private sealed class NoViewComponents : IViewComponentHelper
    {
        public Task<IHtmlContent> InvokeAsync(string name, object? arguments) => Task.FromResult<IHtmlContent>(HtmlString.Empty);
        public Task<IHtmlContent> InvokeAsync(Type componentType, object? arguments) => Task.FromResult<IHtmlContent>(HtmlString.Empty);
    }
}
