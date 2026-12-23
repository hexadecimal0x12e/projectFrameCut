using projectFrameCut.Drawing.Base;
using projectFrameCut.Drawing.Text.FontHelper;
using projectFrameCut.Render.ClipsAndTracks;
using projectFrameCut.Render.ClipsAndTracks.Text;

namespace projectFrameCut.Render.Contracts.Tests;

[TestClass]
[DoNotParallelize]
public sealed class ClipInitializationFailureTests
{
    [TestMethod]
    public void ResolveBestFontsForText_UsesAvailableFontWithGlyphsWithoutHarmonyOsSansSc()
    {
        string? monoPath = FindPackagedFont("SourceCodePro-Regular.ttf");
        string? cjkPath = FindSystemFont("simfang.ttf") ?? FindSystemFont("msyh.ttc") ?? FindPackagedFont("NotoSansJP-Regular.ttf");
        if (monoPath is null || cjkPath is null)
            Assert.Inconclusive("Required test fonts are unavailable.");

        const string sample = "素材读取失败";
        TextClipFontRegistry.Clear();
        try
        {
            TextClipFontRegistry.AddFont(monoPath);
            TextClipFontRegistry.AddFont(cjkPath);

            var (primary, _) = TextClipFontRegistry.ResolveBestFontsForText(sample, "HarmonyOS Sans SC", "Regular");
            Assert.IsNotNull(primary);
            Assert.AreNotEqual("Source Code Pro", primary.FamilyName);
            Assert.IsTrue(sample.Any(primary.CanDisplayTheChar));
        }
        finally
        {
            TextClipFontRegistry.Clear();
        }
    }

    [TestMethod]
    public void ResolveBestFontsForText_PrefersLoadedFontWhenItCoversAllGlyphs()
    {
        string? latinPath = FindPackagedFont("SourceCodePro-Regular.ttf");
        string? pendingPath = FindPackagedFont("NotoSansJP-Regular.ttf");
        if (latinPath is null || pendingPath is null)
            Assert.Inconclusive("Packaged test fonts are unavailable.");

        TextClipFontRegistry.Clear();
        try
        {
            var loadedMono = FontFace.Load(latinPath);
            TextClipFontRegistry.RegisterFontFace(loadedMono);
            TextClipFontRegistry.AddFont(pendingPath);

            var (primary, _) = TextClipFontRegistry.ResolveBestFontsForText("Source reading failed.", "HarmonyOS Sans SC", "Regular");
            Assert.IsNotNull(primary);
            Assert.AreSame(loadedMono, primary);
        }
        finally
        {
            TextClipFontRegistry.Clear();
        }
    }

    [TestMethod]
    public void ResolveBestFontsForText_ReturnsNullWhenNoFontHasDisplayableGlyphs()
    {
        string? monoPath = FindPackagedFont("SourceCodePro-Regular.ttf");
        if (monoPath is null)
            Assert.Inconclusive("Packaged test font is unavailable.");

        TextClipFontRegistry.Clear();
        try
        {
            var loadedMono = FontFace.Load(monoPath);
            TextClipFontRegistry.RegisterFontFace(loadedMono);

            var (primary, fallbacks) = TextClipFontRegistry.ResolveBestFontsForText("素材读取失败", "HarmonyOS Sans SC", "Regular");
            Assert.IsNull(primary);
            Assert.AreEqual(0, fallbacks.Count);
        }
        finally
        {
            TextClipFontRegistry.Clear();
        }
    }

    [TestMethod]
    public void ResolveBestFontsForText_IncludesComplementaryLoadedFallbackFont()
    {
        string? arabicPath = FindPackagedFont("HarmonyOS_Sans_Naskh_Arabic_Regular.ttf");
        string? cjkPath = FindPackagedFont("HarmonyOS_Sans_SC_Regular.ttf");
        if (arabicPath is null || cjkPath is null)
            Assert.Inconclusive("Packaged test fonts are unavailable.");

        const string mixed = "素材读取失败 مرحبا";
        TextClipFontRegistry.Clear();
        try
        {
            var arabic = FontFace.Load(arabicPath);
            var cjk = FontFace.Load(cjkPath);
            TextClipFontRegistry.RegisterFontFace(arabic);
            TextClipFontRegistry.RegisterFontFace(cjk);
            if (!cjk.CanDisplayTheChar('م') && arabic.CanDisplayTheChar('م'))
            {
                var (primary, fallbacks) = TextClipFontRegistry.ResolveBestFontsForText(mixed, "HarmonyOS Sans SC", "Regular");
                Assert.IsNotNull(primary);
                Assert.AreSame(cjk, primary);
                Assert.IsTrue(fallbacks.Any(f => ReferenceEquals(f, arabic)));
            }
            else
            {
                Assert.Inconclusive("Test fonts overlap on probe character.");
            }
        }
        finally
        {
            TextClipFontRegistry.Clear();
        }
    }

    [TestMethod]
    public void ResolveBestFontsForText_SkipsIconFontWhenTextFontExists()
    {
        string? iconPath = FindPackagedFont("MaterialSymbolsRounded.ttf");
        string? textPath = FindPackagedFont("SourceCodePro-Regular.ttf");
        if (iconPath is null || textPath is null)
            Assert.Inconclusive("Packaged test fonts are unavailable.");

        TextClipFontRegistry.Clear();
        try
        {
            TextClipFontRegistry.AddFont(iconPath);
            TextClipFontRegistry.AddFont(textPath);

            var (primary, _) = TextClipFontRegistry.ResolveBestFontsForText("error", "HarmonyOS Sans SC", "Regular");
            Assert.IsNotNull(primary);
            Assert.IsFalse(primary.FamilyName?.Contains("Material Symbols", StringComparison.OrdinalIgnoreCase) == true);
        }
        finally
        {
            TextClipFontRegistry.Clear();
        }
    }

    [TestMethod]
    public void CreateFallbackFrame_RendersWithNonHarmonyOsFont()
    {
        string? cjkPath = FindSystemFont("simfang.ttf") ?? FindSystemFont("msyh.ttc");
        if (cjkPath is null)
            Assert.Inconclusive("System CJK font is unavailable.");

        TextClipFontRegistry.Clear();
        try
        {
            TextClipFontRegistry.AddFont(cjkPath);
            var withText = ClipInitializationFailure.CreateFallbackFrame(
                640, 360, IPicture.PicturePixelMode.BytePicture, "SourceReading", "素材读取失败");
            var withoutText = ClipInitializationFailure.CreateFallbackFrame(
                640, 360, IPicture.PicturePixelMode.BytePicture, "SourceReading", null);

            Assert.IsNotNull(withText);
            Assert.IsNotNull(withoutText);
            Assert.AreEqual(640, withText.Width);
            Assert.AreEqual(360, withText.Height);
            Assert.IsTrue(HasPixelDifference(withText, withoutText, startY: 200));
        }
        finally
        {
            TextClipFontRegistry.Clear();
        }
    }

    private static bool HasPixelDifference(IPicture a, IPicture b, int startY)
    {
        var pa = (IPicture<byte>)a;
        var pb = (IPicture<byte>)b;
        for (int i = startY * a.Width; i < a.Width * a.Height; i++)
        {
            if (pa.r[i] != pb.r[i] || pa.g[i] != pb.g[i] || pa.b[i] != pb.b[i])
                return true;
        }
        return false;
    }

    private static string? FindPackagedFont(string fileName)
    {
        foreach (string root in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            for (var dir = new DirectoryInfo(root); dir is not null; dir = dir.Parent)
            {
                string path = Path.Combine(dir.FullName, "projectFrameCut", "Resources", "Fonts", fileName);
                if (File.Exists(path)) return path;
            }
        }
        return null;
    }

    private static string? FindSystemFont(string fileName)
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), fileName);
        return File.Exists(path) ? path : null;
    }
}
