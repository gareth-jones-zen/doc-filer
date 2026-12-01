using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Decks;

namespace DocFiler;

/// <summary>
/// converter = "Pptx" (1.8.0): a PowerPoint deck to markdown, slide by slide, through background-tools-lib's Decks (the
/// deck's Open XML read directly: no pandoc, no Office), with a frontmatter saying what the markdown can't show, and
/// with <c>pictures = true</c> the deck's own pictures in "&lt;name&gt;-assets/" beside it.
///
/// Nothing half-written is ever left where a copy rule would take it: the deck is read and the markdown made in memory,
/// then the pictures go to "&lt;name&gt;-assets.partial/" and the markdown to "&lt;name&gt;.md.partial", the old pictures
/// are replaced, and the markdown is moved into place last. A run that dies part-way leaves the markdown older than the
/// deck, so the next run converts it again (and clears what the last one left).
/// </summary>
internal static class DeckConverter
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    public static bool Convert(string sourceFile, string destinationFile, ConvertRule rule)
    {
        var folder = Path.GetDirectoryName(destinationFile)!;
        var assetsName = Path.GetFileNameWithoutExtension(destinationFile) + "-assets";
        var assets = Path.Combine(folder, assetsName);
        var partialMarkdown = destinationFile + ".partial";
        var partialAssets = assets + ".partial";
        Log.Info($"Converting {sourceFile} -> {destinationFile}");
        try
        {
            Remove(partialMarkdown, partialAssets);
            var deck = Deck.Read(sourceFile, new DeckOptions
            {
                Pictures = rule.Pictures,
                MaxPictureBytes = (long)(rule.MaxPictureMb * 1024 * 1024),
            });
            var text = Markdown(deck, Path.GetFileName(sourceFile), assetsName, rule);

            if (deck.Pictures.Count > 0)
            {
                Directory.CreateDirectory(partialAssets);
                foreach (var picture in deck.Pictures)
                {
                    File.WriteAllBytes(Path.Combine(partialAssets, picture.Name), picture.Data);
                }
            }

            File.WriteAllText(partialMarkdown, text, Utf8);

            // The swap: the old pictures out, the new ones in, then the markdown, whose time says the deck is done.
            if (Directory.Exists(assets))
            {
                Directory.Delete(assets, recursive: true);
            }

            if (deck.Pictures.Count > 0)
            {
                Directory.Move(partialAssets, assets);
            }

            File.Move(partialMarkdown, destinationFile, overwrite: true);
            var pictures = deck.Pictures.Count > 0 ? $", {deck.Pictures.Count} picture(s) in {assetsName}" : "";
            var leftOut = deck.LeftOut.Count > 0 ? $", {deck.LeftOut.Count} left out by max_picture_mb" : "";
            Log.Info($"{deck.Slides.Count} slides{pictures}{leftOut}");
            return true;
        }
        catch (Exception exception)
        {
            // A deck that isn't one (renamed, corrupt, password-protected), one still syncing, or anything else: a
            // failed conversion, retried by the watcher and then reported, never a run stopped.
            var why = exception is DeckException or IOException or UnauthorizedAccessException ? exception.Message : $"{exception.GetType().Name}: {exception.Message}";
            Log.Error($"Couldn't convert {sourceFile}: {why}");
            try
            {
                Remove(partialMarkdown, partialAssets);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                Log.Warn($"Couldn't remove the partial output beside {destinationFile}: {cleanup.Message}");
            }

            return false;
        }
    }

    private static void Remove(string partialMarkdown, string partialAssets)
    {
        if (File.Exists(partialMarkdown))
        {
            File.Delete(partialMarkdown);
        }

        if (Directory.Exists(partialAssets))
        {
            Directory.Delete(partialAssets, recursive: true);
        }
    }

    /// <summary>The frontmatter, the deck's title as a heading, then the slides.</summary>
    internal static string Markdown(Deck deck, string sourceName, string assetsName, ConvertRule rule)
    {
        var drop = rule.Drop.Select(pattern => new Regex(pattern, RegexOptions.None, TimeSpan.FromSeconds(2)))
            .Select(regex => (Func<string, bool>)regex.IsMatch).ToList();
        var title = deck.Slides.FirstOrDefault()?.Title is { Length: > 0 } first && !drop.Any(d => d(first))
            ? first
            : Path.GetFileNameWithoutExtension(sourceName);
        var unshown = deck.SlidesWithUnshownVisuals;

        var b = new StringBuilder();
        b.Append("---\n");
        b.Append("title: ").Append(Quote(title)).Append('\n');
        b.Append("source: ").Append(Quote(sourceName)).Append('\n');
        b.Append("slides: ").Append(deck.Slides.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        b.Append("converted: ").Append(DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('\n');
        b.Append("pictures: [").Append(string.Join(", ", unshown.Select(n => n.ToString(CultureInfo.InvariantCulture)))).Append(']')
            .Append(rule.Pictures
                ? "   # slides with a picture or object this markdown doesn't show: open the deck for them\n"
                : "   # slides with a picture or object: open the deck for them\n");
        if (deck.LeftOut.Count > 0)
        {
            b.Append("pictures_left_out: [")
                .Append(string.Join(", ", deck.LeftOut.Select(p => Quote($"{p.FileName} ({DeckMarkdown.Megabytes(p.Bytes)})"))))
                .Append("]   # over max_picture_mb, largest first\n");
        }

        b.Append("---\n\n");
        b.Append("# ").Append(title).Append("\n\n");
        b.Append(DeckMarkdown.Write(deck, new DeckMarkdownOptions { Drop = drop, PicturesFolder = assetsName, PdfPages = false }));
        return b.ToString();
    }

    /// <summary>A YAML double-quoted string.</summary>
    private static string Quote(string text) =>
        "\"" + string.Concat(text.Select(ch => ch switch { '\\' => "\\\\", '"' => "\\\"", < ' ' => " ", _ => ch.ToString() })) + "\"";
}
