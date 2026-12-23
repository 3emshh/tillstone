using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace Tillstone.Tests;

public class VarialSdkTests
{
    // The checkout and the refund page run this file. Git leaves its line endings alone (.gitattributes), so the bytes
    // are the same on every system.
    [Fact]
    public void TheScriptInThePluginIsTheOneInTheNotices()
    {
        var notices = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "THIRD_PARTY_NOTICES.md"));
        var notice = Assert.Single(Regex.Matches(notices, @"`src/Tillstone/Resources/tillstone/(varial-sdk-[^`]+\.js)`.*\(SHA-256 `([0-9a-f]{64})`\)"));
        var plugin = typeof(Plugin).Assembly;
        var script = Assert.Single(plugin.GetManifestResourceNames(), n => n.Contains("varial", StringComparison.OrdinalIgnoreCase));
        Assert.EndsWith($".{notice.Groups[1].Value}", script);

        using var stream = plugin.GetManifestResourceStream(script)!;
        Assert.Equal(notice.Groups[2].Value, Convert.ToHexStringLower(SHA256.HashData(stream)));
    }
}
