using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using FiveStack.Utilities;
using Xunit;

// The in-game texts name the panel's brand, and stay 5Stack on a panel without one.
public class BrandUtilityTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\n\"; ")]
    public void WithoutABrandTheTextsStay5Stack(string? brandName)
    {
        Assert.Equal("5Stack", BrandUtility.Name(brandName));
        Assert.Equal("5Stack.gg", BrandUtility.Hostname(brandName));
        Assert.Equal("5stack.gg", BrandUtility.LoginHost(brandName, "https://api.cs.adria.gg"));
    }

    [Fact]
    public void ABrandNamesTheServer()
    {
        Assert.Equal("Esport Adria", BrandUtility.Name(" Esport Adria "));
        Assert.Equal("Esport Adria", BrandUtility.Hostname(" Esport Adria "));
    }

    [Theory]
    [InlineData("https://api.cs.adria.gg", "cs.adria.gg")]
    [InlineData("https://api.cs.adria.gg/", "cs.adria.gg")]
    [InlineData("https://api.panel.example:8443", "panel.example:8443")]
    [InlineData("https://localhost:5585", "5stack.gg")]
    [InlineData("", "5stack.gg")]
    public void ABrandedPanelSendsPlayersToItsOwnWebsite(string apiDomain, string host)
    {
        Assert.Equal(host, BrandUtility.LoginHost("Adria", apiDomain));
    }

    [Theory]
    [InlineData("Adria\"; quit; \"", "Adria quit")]
    [InlineData("Adria\r\nrcon_password x", "Adria rcon_password x")]
    [InlineData("Ad\u0001ria\tGG", "Ad ria GG")]
    [InlineData("  Esport   Adria  ", "Esport Adria")]
    public void AHostileBrandIsMadeSafe(string brandName, string safe)
    {
        Assert.Equal(safe, BrandUtility.Hostname(brandName));
        Assert.Equal(safe, BrandUtility.Name(brandName));
    }

    [Fact]
    public void ALongBrandIsCutWithoutSplittingACharacter()
    {
        Assert.Equal(new string('a', 64), BrandUtility.Hostname(new string('a', 100)));
        Assert.Equal(new string('a', 63), BrandUtility.Hostname(new string('a', 63) + "\U0001F600"));
    }

    [Fact]
    public void TheBrandComesFromTheBrandNameVariable()
    {
        string? before = Environment.GetEnvironmentVariable("BRAND_NAME");

        try
        {
            Environment.SetEnvironmentVariable("BRAND_NAME", "Adria");
            Assert.Equal("Adria", BrandUtility.FromEnvironment());
        }
        finally
        {
            Environment.SetEnvironmentVariable("BRAND_NAME", before);
        }
    }

    [Fact]
    public void TheMatchServerIsNamedAfterTheBrand()
    {
        Assert.Contains(
            "ConVar.Find(\"hostname\")?.SetValue(BrandUtility.Hostname(BrandUtility.FromEnvironment()));",
            Regex.Replace(File.ReadAllText(MatchManager()), @"\s+", "")
        );
    }

    private static string MatchManager([CallerFilePath] string testFile = "")
    {
        return Path.Combine(
            Path.GetDirectoryName(testFile)!,
            "..",
            "src",
            "FiveStack.Services",
            "MatchManager.cs"
        );
    }
}
