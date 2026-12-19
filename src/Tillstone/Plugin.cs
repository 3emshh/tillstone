using BTCPayServer;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Tillstone;

public class Plugin : BaseBTCPayServerPlugin
{
    public const string Area = "Tillstone";
    public const string ViewsDirectory = "/Plugins/" + Area + "/Views";

    public override IBTCPayServerPlugin.PluginDependency[] Dependencies { get; } =
    {
        new IBTCPayServerPlugin.PluginDependency { Identifier = nameof(BTCPayServer), Condition = ">=2.5.1" }
    };

    public override void Execute(IServiceCollection services)
    {
        try
        {
            using var keyPair = StellarDotnetSdk.Accounts.KeyPair.Random();
            var data = System.Text.Encoding.UTF8.GetBytes("tillstone-proof3");
            var signature = keyPair.Sign(data);
            using var publicOnly = StellarDotnetSdk.Accounts.KeyPair.FromAccountId(keyPair.AccountId);
            var verified = publicOnly.Verify(data, signature);
            var tamperedRejected = !publicOnly.Verify(System.Text.Encoding.UTF8.GetBytes("tillstone-proof4"), signature);
            System.Console.WriteLine($"TILLSTONE-PROOF3 result={(verified && tamperedRejected ? "OK" : "FAIL")} verified={verified} tamperedRejected={tamperedRejected} rid={System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier}");
        }
        catch (System.Exception e)
        {
            System.Console.WriteLine("TILLSTONE-PROOF3 result=ERROR " + e);
        }
        services.AddUIExtension("user-nav", $"{ViewsDirectory}/NavExtension.cshtml");
    }
}
