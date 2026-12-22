using System.Net;
using BTCPayServer;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Tillstone.Controllers;
using Tillstone.Payments;

namespace Tillstone.Tests;

// The limits on the public wallet endpoints, with BTCPay's own rate limiter and the zones the plugin sets.
public class WalletRateLimitTests
{
    private readonly NicolasDorier.RateLimits.IRateLimitService rateLimits = CreateRateLimits();

    internal static NicolasDorier.RateLimits.IRateLimitService CreateRateLimits()
    {
        var services = new ServiceCollection().AddRateLimits().BuildServiceProvider();
        new Plugin().Execute(null!, services);
        return services.GetRequiredService<NicolasDorier.RateLimits.IRateLimitService>();
    }

    // Without a payment method the endpoint answers 400 before it needs the database or Horizon.
    private async Task<bool> IsAllowed(string? address, bool submit = false)
    {
        var controller = new UIStellarWalletController(null!, StellarNetwork.Testnet, null!, null!, rateLimits, NullStringLocalizer.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        controller.HttpContext.Connection.RemoteIpAddress = address is null ? null : IPAddress.Parse(address);
        var result = Assert.IsAssignableFrom<ObjectResult>(submit
            ? await controller.Submit("invoice", new UIStellarWalletController.SubmitRequest())
            : await controller.Build("invoice", new UIStellarWalletController.BuildRequest()));
        Assert.Contains(result.StatusCode, new int?[] { 400, 429 });
        return result.StatusCode == 400;
    }

    private async Task<int> CountAllowed(IEnumerable<string?> addresses)
    {
        var allowed = 0;
        var submit = false;
        foreach (var address in addresses)
        {
            allowed += await IsAllowed(address, submit) ? 1 : 0;
            submit = !submit;
        }
        return allowed;
    }

    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7")]
    [InlineData("203.0.113.7", "::ffff:203.0.113.7")] // the same IPv4 address, written as IPv6
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2:ffff:ffff:ffff:ffff")] // the same /64
    public async Task OneVisitorGetsTenCallsAtOnce(string first, string second)
    {
        Assert.Equal(10, await CountAllowed(Enumerable.Range(0, 20).Select(i => i % 2 == 0 ? first : second)));
    }

    [Theory]
    [InlineData("203.0.113.7", "203.0.113.8")]
    [InlineData("::ffff:203.0.113.7", "::ffff:203.0.113.8")]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:3::1")]
    public async Task AnotherVisitorHasTheirOwnLimit(string first, string second)
    {
        Assert.Equal(10, await CountAllowed(Enumerable.Repeat(first, 15)));
        Assert.Equal(10, await CountAllowed(Enumerable.Repeat(second, 15)));
    }

    [Fact]
    public async Task AllVisitorsTogetherGetThirtyCallsAtOnce()
    {
        Assert.Equal(30, await CountAllowed(Enumerable.Range(1, 60).Select(i => $"203.0.113.{i}")));
    }

    [Fact]
    public async Task RefusedCallsOfOneVisitorDoNotUseUpTheLimitOfTheServer()
    {
        Assert.Equal(10, await CountAllowed(Enumerable.Repeat("203.0.113.7", 60)));
        Assert.Equal(20, await CountAllowed(Enumerable.Range(8, 40).Select(i => $"203.0.113.{i}")));
    }

    [Fact]
    public async Task VisitorsWithoutAnAddressShareOneLimit()
    {
        Assert.Equal(10, await CountAllowed(Enumerable.Repeat((string?)null, 20)));
    }
}
