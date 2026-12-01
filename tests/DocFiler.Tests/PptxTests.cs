using System.IO.Compression;
using System.Net;
using System.Text;

namespace DocFiler.Tests;

/// <summary>1.8.0: converter = "Pptx" (background-tools-lib's Decks), its frontmatter, drop, pictures and
/// max_picture_mb, convert rules' recurse, and the self-test for a file in a subfolder. Made-up decks only.</summary>
[Collection("Serial")]
public sealed class PptxTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("doc-filer-pptx-").FullName;
    private readonly string staging;
    private readonly string repo;
    private readonly LogCapture log;

    public PptxTests()
    {
        staging = Path.Combine(root, "staging");
        repo = Path.Combine(root, "repo");
        Directory.CreateDirectory(Path.Combine(staging, "Briefings", "Ad-hoc"));
        Directory.CreateDirectory(Path.Combine(staging, "Conferences", "2026-03 Expo"));
        Directory.CreateDirectory(repo);
        log = new LogCapture(root);
    }

    public void Dispose()
    {
        log.Dispose();
        try
        {
            Directory.Delete(root, true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>GJ-shaped rules in TOML: ad-hoc decks with pictures, conference decks recursively.</summary>
    private FilerConfig Config(string adHocExtra = "pictures = true", string extra = "")
    {
        var path = Path.Combine(root, "doc-filer.toml");
        File.WriteAllText(path, $$"""
            source_root = '{{staging}}'
            repo_root = 'repo'
            {{extra}}

            [[convert]]
            from = 'Briefings/Ad-hoc'
            match = '^(?<label>.*?) ?(?<date>\d{4}-\d{2})$'
            extensions = ['.pptx']
            to = '../markdown/ad-hoc'
            name = '{date}-{label-slug}-deck'
            converter = 'Pptx'
            drop = ['(?i)^classified as confidential$']
            {{adHocExtra}}

            [[convert]]
            from = 'Conferences'
            match = '^(?<label>.+)$'
            extensions = ['.pptx']
            to = '../markdown/conferences'
            name = '{label-slug}-deck'
            converter = 'Pptx'
            recurse = true

            [[copy]]
            from = 'Briefings/Ad-hoc'
            extensions = ['.pdf', '.pptx']
            to = 'reports/ad-hoc'

            [[copy]]
            from = 'Briefings/markdown/ad-hoc'
            extensions = ['.md', '.png', '.jpg', '.gif']
            to = 'reports/ad-hoc'
            recurse = true

            [[copy]]
            from = 'Conferences'
            extensions = ['.pdf', '.pptx', '.md']
            to = 'events/conferences'
            recurse = true

            [[copy]]
            from = 'markdown/conferences'
            extensions = ['.md', '.png', '.jpg', '.gif']
            to = 'events/conferences'
            recurse = true

            [[self_test]]
            from = 'Briefings/Ad-hoc'
            file = 'Openreach CP AI session 2026-11.pptx'
            folder = '../markdown/ad-hoc'
            name = '2026-11-openreach-cp-ai-session-deck.md'

            [[self_test]]
            from = 'Conferences'
            file = '2026-03 Expo/Keynote day one.pptx'
            folder = '../markdown/conferences/2026-03 Expo'
            name = 'keynote-day-one-deck.md'
            why = 'A recursive rule keeps the event folder'
            """);
        return FilerConfig.Load(path);
    }

    private static int Run(FilerConfig config) => Filer.Run(config, dryRun: false, hook: false, [], TimeSpan.FromMinutes(1));

    private string Staged(string folder, string name, byte[] bytes)
    {
        var path = Path.GetFullPath(Path.Combine(staging, folder, name));
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private string Read(string relative) => File.ReadAllText(Path.Combine(repo, relative));

    [Fact]
    public void A_deck_is_filed_as_markdown_with_its_frontmatter_pictures_and_the_original()
    {
        var config = Config();
        Staged("Briefings/Ad-hoc", "Openreach CP AI session 2026-11.pptx", new MiniDeck()
            .Media("shot.png", MiniDeck.Png(1200, 800)).Media("chart.emf", MiniDeck.Emf()).Media("tick.png", MiniDeck.Png(24, 24, seed: 3))
            .Slide("AI collaboration", "Classified as Confidential", "Shared roadmap")
            .Slide("Architecture", pictures: [("shot.png", "Target architecture")])
            .Slide("Numbers", pictures: [("chart.emf", "")])
            .Slide("Next steps", ["Pilot in Q1"], [("tick.png", "Tick")])
            .Build());

        Assert.Equal(0, Run(config));

        var md = Read("reports/ad-hoc/2026-11-openreach-cp-ai-session-deck.md");
        Assert.StartsWith(
            "---\ntitle: \"AI collaboration\"\nsource: \"Openreach CP AI session 2026-11.pptx\"\nslides: 4\nconverted: "
            + DateTime.Today.ToString("yyyy-MM-dd") + "\npictures: [3]   # slides with a picture or object this markdown doesn't show: open the deck for them\n---\n\n# AI collaboration\n\n## Slide 1: AI collaboration\n\nShared roadmap\n",
            md);
        Assert.DoesNotContain("Classified", md);
        Assert.DoesNotContain("pictures_left_out", md);
        Assert.Contains("## Slide 2: Architecture\n\n![Slide 2, picture 1: Target architecture](2026-11-openreach-cp-ai-session-deck-assets/slide-02-1.png)\n", md);
        Assert.Contains("[picture (EMF, not extracted)]\n\n*No readable text on this slide (a picture or embedded object, or empty): see the original deck.*", md);
        Assert.Contains("Pilot in Q1\n\n[image: Tick]\n", md);   // an icon is skipped, not flagged

        // The picture came through with its markdown, and the deck beside it; nothing partial anywhere.
        Assert.Equal(MiniDeck.Png(1200, 800), File.ReadAllBytes(Path.Combine(repo, "reports/ad-hoc/2026-11-openreach-cp-ai-session-deck-assets/slide-02-1.png")));
        Assert.Single(Directory.GetFiles(Path.Combine(repo, "reports/ad-hoc/2026-11-openreach-cp-ai-session-deck-assets")));
        Assert.True(File.Exists(Path.Combine(repo, "reports/ad-hoc/Openreach CP AI session 2026-11.pptx")));
        Assert.Empty(Directory.GetFileSystemEntries(staging, "*.partial", SearchOption.AllDirectories));
        Assert.Empty(DirectoryProcessor.FindUnmatched(config));

        // Unchanged: nothing converted again.
        var result = new DirectoryProcessor(config, dryRun: false).Run();
        Assert.Equal(0, result.Converted);
    }

    [Fact]
    public void Pictures_off_by_default_and_every_picture_slide_is_listed()
    {
        var config = Config(adHocExtra: "");
        Staged("Briefings/Ad-hoc", "Vendor pitch 2026-12.pptx", new MiniDeck()
            .Media("shot.png", MiniDeck.Png(1200, 800))
            .Slide("Pitch", "Words")
            .Slide("Screens", pictures: [("shot.png", "Screen")])
            .Build());
        Assert.Equal(0, Run(config));
        var md = Read("reports/ad-hoc/2026-12-vendor-pitch-deck.md");
        Assert.Contains("\npictures: [2]   # slides with a picture or object: open the deck for them\n", md);
        Assert.Contains("[image: Screen]\n\n*No readable text on this slide (a picture or embedded object, or empty): see the original deck.*", md);
        Assert.False(Directory.Exists(Path.Combine(staging, "Briefings/markdown/ad-hoc/2026-12-vendor-pitch-deck-assets")));
    }

    [Fact]
    public void Past_max_picture_mb_the_largest_are_left_out_and_listed()
    {
        var config = Config(adHocExtra: "pictures = true\nmax_picture_mb = 0.5");
        Staged("Briefings/Ad-hoc", "Photos 2026-10.pptx", new MiniDeck()
            .Media("big.png", MiniDeck.Png(3000, 2000, padding: 400_000, seed: 1)).Media("small.png", MiniDeck.Png(800, 600, padding: 200_000, seed: 2))
            .Slide("Stand", pictures: [("big.png", "Stand"), ("small.png", "Crowd")])
            .Build());
        Assert.Equal(0, Run(config));
        var md = Read("reports/ad-hoc/2026-10-photos-deck.md");
        Assert.Contains("\npictures: [1]   #", md);
        Assert.Contains("\npictures_left_out: [\"slide-01-1.png (391 KB)\"]   # over max_picture_mb, largest first\n", md);
        Assert.Contains("![Slide 1, picture 2: Crowd](2026-10-photos-deck-assets/slide-01-2.png)", md);
        Assert.False(File.Exists(Path.Combine(repo, "reports/ad-hoc/2026-10-photos-deck-assets/slide-01-1.png")));
    }

    [Fact]
    public void A_file_that_isnt_a_deck_fails_and_leaves_nothing_half_written()
    {
        var config = Config();
        Staged("Briefings/Ad-hoc", "Renamed spreadsheet 2026-11.pptx", "PK not really a zip"u8.ToArray());
        Assert.Equal(1, Run(config));
        Assert.False(Directory.Exists(Path.Combine(staging, "Briefings", "markdown", "ad-hoc"))
                     && Directory.EnumerateFileSystemEntries(Path.Combine(staging, "Briefings", "markdown", "ad-hoc")).Any());
        Assert.False(File.Exists(Path.Combine(repo, "reports/ad-hoc/2026-11-renamed-spreadsheet-deck.md")));
        Assert.Contains(log.Lines, line => line.Contains("Couldn't convert") && line.Contains("Not a PowerPoint deck"));
    }

    [Fact]
    public void A_deck_converted_again_replaces_its_pictures()
    {
        var config = Config();
        var deck = Staged("Briefings/Ad-hoc", "Roadmap 2026-09.pptx", new MiniDeck()
            .Media("a.png", MiniDeck.Png(800, 600, seed: 1)).Media("b.png", MiniDeck.Png(800, 600, seed: 2))
            .Slide("Roadmap", pictures: [("a.png", ""), ("b.png", "")]).Build());
        Assert.Equal(0, Run(config));
        var assets = Path.Combine(staging, "Briefings/markdown/ad-hoc/2026-09-roadmap-deck-assets");
        Assert.Equal(2, Directory.GetFiles(assets).Length);

        File.WriteAllBytes(deck, new MiniDeck().Media("a.png", MiniDeck.Png(800, 600, seed: 1)).Slide("Roadmap", pictures: [("a.png", "")]).Build());
        File.SetLastWriteTimeUtc(deck, DateTime.UtcNow.AddMinutes(5));
        Assert.Equal(0, Run(config));
        Assert.Single(Directory.GetFiles(assets));
    }

    [Fact]
    public void A_recursive_convert_rule_keeps_the_subfolder_and_checks_it_for_unmatched_files()
    {
        var config = Config();
        Staged("Conferences/2026-03 Expo", "Keynote day one.pptx", new MiniDeck().Slide("Keynote", "Welcome").Build());
        Staged("Conferences/2026-03 Expo", "Field report.pdf", "%PDF-1.7"u8.ToArray());
        var stray = Staged("Conferences/2026-03 Expo", "Expenses.xlsx", [1, 2, 3]);

        Assert.Equal([stray], DirectoryProcessor.FindUnmatched(config));
        Assert.Equal(0, Run(config));
        Assert.Contains("## Slide 1: Keynote\n\nWelcome\n", Read("events/conferences/2026-03 Expo/keynote-day-one-deck.md"));
        Assert.True(File.Exists(Path.Combine(repo, "events/conferences/2026-03 Expo/Field report.pdf")));
    }

    [Fact]
    public void A_convert_rule_without_recurse_leaves_subfolders_alone()
    {
        var config = Config();
        Directory.CreateDirectory(Path.Combine(staging, "Briefings", "Ad-hoc", "old"));
        Staged("Briefings/Ad-hoc/old", "Archive deck 2025-01.pptx", new MiniDeck().Slide("Old", "Text").Build());
        Assert.Equal(0, Run(config));
        Assert.False(Directory.Exists(Path.Combine(repo, "reports")));
        Assert.Empty(DirectoryProcessor.FindUnmatched(config));
    }

    [Fact]
    public void The_self_test_routes_a_deck_and_one_in_a_recursive_rules_subfolder()
    {
        var config = Config();
        var output = new StringWriter();
        var before = Console.Out;
        Console.SetOut(output);
        try
        {
            Assert.Equal(0, SelfTest.Run(config));
        }
        finally
        {
            Console.SetOut(before);
        }

        Assert.Contains("ok    Conferences/2026-03 Expo/Keynote day one.pptx -> ../markdown/conferences/2026-03 Expo/keynote-day-one-deck.md", output.ToString());
    }

    [Theory]
    [InlineData("converter = 'Pandoc'\ndrop = ['x']", "drop and pictures are for converter = \"Pptx\" only")]
    [InlineData("converter = 'Pandoc'\npictures = true", "drop and pictures are for converter = \"Pptx\" only")]
    [InlineData("converter = 'Pptx'\ndrop = ['(unclosed']", "drop pattern '(unclosed' isn't a valid regex")]
    [InlineData("converter = 'Pptx'\nmax_picture_mb = 0", "max_picture_mb should be more than 0")]
    public void Pptx_settings_are_checked(string settings, string problem)
    {
        var path = Path.Combine(root, "bad.toml");
        File.WriteAllText(path, $$"""
            source_root = '{{staging}}'
            repo_root = 'repo'

            [[convert]]
            from = 'Briefings/Ad-hoc'
            match = '^(?<date>\d{4}-\d{2})$'
            extensions = ['.pptx']
            {{settings}}
            """);
        var error = Assert.Throws<InvalidDataException>(() => FilerConfig.Load(path));
        Assert.Contains(problem, error.Message);
    }
}

/// <summary>Small made-up decks: slides with a title, text paragraphs and pictures, and the media they embed.</summary>
internal sealed class MiniDeck
{
    private const string Ns = "xmlns:p=\"http://schemas.openxmlformats.org/presentationml/2006/main\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"";
    private const string Rels = "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">";
    private const string Type = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/";

    private readonly List<(string Title, string[] Text, (string Media, string Alt)[] Pictures)> slides = [];
    private readonly Dictionary<string, byte[]> media = [];

    public MiniDeck Media(string name, byte[] data)
    {
        media[name] = data;
        return this;
    }

    public MiniDeck Slide(string title, params string[] text) => Slide(title, text, []);

    public MiniDeck Slide(string title, string[]? text = null, (string Media, string Alt)[]? pictures = null)
    {
        slides.Add((title, text ?? [], pictures ?? []));
        return this;
    }

    public byte[] Build()
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string path, byte[] bytes)
            {
                using var s = zip.CreateEntry(path).Open();
                s.Write(bytes);
            }

            void Text(string path, string text) => Add(path, Encoding.UTF8.GetBytes(text));

            Text("ppt/presentation.xml", $"<p:presentation {Ns}><p:sldIdLst>"
                + string.Concat(slides.Select((_, i) => $"<p:sldId id=\"{256 + i}\" r:id=\"rId{i + 1}\"/>")) + "</p:sldIdLst></p:presentation>");
            Text("ppt/_rels/presentation.xml.rels", Rels
                + string.Concat(slides.Select((_, i) => $"<Relationship Id=\"rId{i + 1}\" Type=\"{Type}slide\" Target=\"slides/slide{i + 1}.xml\"/>")) + "</Relationships>");
            foreach (var (name, data) in media)
                Add("ppt/media/" + name, data);
            for (var i = 0; i < slides.Count; i++)
            {
                var (title, text, pictures) = slides[i];
                var y = 1000;
                var shapes = new StringBuilder(Shape("title", 100, title));
                foreach (var paragraph in text)
                    shapes.Append(Shape(null, y += 500, paragraph));
                var rels = new StringBuilder(Rels);
                for (var p = 0; p < pictures.Length; p++)
                {
                    var alt = pictures[p].Alt.Length > 0 ? $" descr=\"{WebUtility.HtmlEncode(pictures[p].Alt)}\"" : "";
                    shapes.Append($"<p:pic><p:nvPicPr><p:cNvPr id=\"{10 + p}\" name=\"P\"{alt}/><p:cNvPicPr/><p:nvPr/></p:nvPicPr><p:blipFill><a:blip r:embed=\"img{p}\"/></p:blipFill>"
                        + $"<p:spPr><a:xfrm><a:off x=\"0\" y=\"{y += 500}\"/></a:xfrm></p:spPr></p:pic>");
                    rels.Append($"<Relationship Id=\"img{p}\" Type=\"{Type}image\" Target=\"../media/{pictures[p].Media}\"/>");
                }
                Text($"ppt/slides/slide{i + 1}.xml", $"<p:sld {Ns}><p:cSld><p:spTree>{shapes}</p:spTree></p:cSld></p:sld>");
                Text($"ppt/slides/_rels/slide{i + 1}.xml.rels", rels + "</Relationships>");
            }
        }

        return memory.ToArray();
    }

    private static string Shape(string? placeholder, int y, string text) =>
        $"<p:sp><p:nvSpPr><p:cNvPr id=\"2\" name=\"S\"/><p:cNvSpPr/><p:nvPr>{(placeholder is null ? "" : $"<p:ph type=\"{placeholder}\"/>")}</p:nvPr></p:nvSpPr>"
        + $"<p:spPr><a:xfrm><a:off x=\"0\" y=\"{y}\"/></a:xfrm></p:spPr><p:txBody><a:p><a:r><a:t>{WebUtility.HtmlEncode(text)}</a:t></a:r></a:p></p:txBody></p:sp>";

    /// <summary>A PNG signature and IHDR at the given size, then padding (only the header is read).</summary>
    public static byte[] Png(int width, int height, int padding = 64, byte seed = 1) =>
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, 0x49, 0x48, 0x44, 0x52,
        (byte)(width >> 24), (byte)(width >> 16), (byte)(width >> 8), (byte)width,
        (byte)(height >> 24), (byte)(height >> 16), (byte)(height >> 8), (byte)height, 8, 2, 0, 0, 0,
        .. Enumerable.Repeat(seed, padding),
    ];

    /// <summary>An EMF header: record type 1, and " EMF" at byte 40.</summary>
    public static byte[] Emf()
    {
        var b = new byte[88];
        b[0] = 1;
        " EMF"u8.CopyTo(b.AsSpan(40));
        return b;
    }
}
