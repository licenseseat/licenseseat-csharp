using System.Reflection;
using System.Text.RegularExpressions;

namespace LicenseSeat.Tests;

public class PackageReadmeTests
{
    private static readonly string Readme = File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "PackageReadme.md"));

    [Fact]
    public void Install_UsesAssemblyVersionAndSeparatePublishedUnityTag()
    {
        var version = typeof(LicenseSeatClient).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        Assert.Equal(LicenseSeatClient.SdkVersion, version);
        Assert.Contains("dotnet add package LicenseSeat --version " + version, Readme, StringComparison.Ordinal);

        // Update this pin only after a separately qualified Unity release.
        const string unityUrl = "https://github.com/licenseseat/licenseseat-csharp.git?path=src/LicenseSeat.Unity";
        var urls = Regex.Matches(Readme, Regex.Escape(unityUrl) + @"[^\s""\x60]*").Cast<Match>().ToArray();
        Assert.NotEmpty(urls);
        Assert.All(urls, url => Assert.Equal(unityUrl + "#v0.6.0", url.Value));
    }

    [Fact]
    public void Setup_ListsPermissionsForTheOperationsItDemonstrates()
    {
        foreach (var scope in new[] { "activate", "validate", "deactivate", "heartbeat", "offline_token" })
        {
            Assert.Contains("licenses:" + scope, Readme, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Examples_UsePublicEventConstantsAndExceptionProperties()
    {
        var events = Regex.Matches(Readme, @"LicenseSeatEvents\.(\w+)").Cast<Match>().ToArray();
        Assert.NotEmpty(events);
        Assert.All(events, match =>
        {
            var name = match.Groups[1].Value;
            var field = typeof(LicenseSeatEvents).GetField(name, BindingFlags.Public | BindingFlags.Static);
            Assert.True(field?.IsLiteral == true && field.FieldType == typeof(string), name);
        });

        var properties = Regex.Matches(Readme, @"\bex\.(\w+)").Cast<Match>().ToArray();
        Assert.NotEmpty(properties);
        Assert.All(properties, match =>
        {
            var name = match.Groups[1].Value;
            Assert.NotNull(typeof(ApiException).GetProperty(name, BindingFlags.Public | BindingFlags.Instance));
        });
    }
}
