using System.Runtime.CompilerServices;
using Xunit;

// The lines that ask for the HUD addon name the panel's brand.
public class PracticeBrandWiringTests
{
    private static string Code(string file, [CallerFilePath] string testFile = "")
    {
        return File.ReadAllText(Path.Combine(Path.GetDirectoryName(testFile)!, "..", "src", file));
    }

    [Fact]
    public void TheBrandComesFromBrandName()
    {
        Assert.Contains(
            "Brand = BrandUtility.Name(BrandUtility.FromEnvironment());",
            Code("UtilityPracticePlugin.cs")
        );
    }

    [Theory]
    [InlineData("PracticeActions.cs", 2)]
    [InlineData("PracticeEdit.cs", 1)]
    [InlineData("PracticeHud.cs", 1)]
    public void TheHudAddonLinesNameTheBrand(string file, int lines)
    {
        string code = Code(Path.Combine("Hud", file));

        Assert.DoesNotContain("5Stack HUD", code);
        Assert.Equal(lines, code.Split("needs the {Brand} HUD").Length - 1);
    }
}
