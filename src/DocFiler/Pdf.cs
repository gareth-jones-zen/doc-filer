using WinBackground;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;

namespace DocFiler;

/// <summary>
/// Renders a markdown file to a styled PDF beside it: pandoc makes self-contained HTML, then
/// headless Edge (or Chrome) prints it. No LaTeX needed.
///
///   doc-filer pdf notes.md [--css my.css] [--image-width 1200] [--output other.pdf]
///
/// It came from the EA repo's make-summary-pdf.sh (Aug to Nov 2026), and keeps the fixes for
/// the traps that script hit, every one of which failed silently:
///   * YAML frontmatter is stripped first. Left in, pandoc reads it as metadata and prints the
///     title twice.
///   * Relative image links resolve against the source file's folder (--resource-path), not
///     the work folder the stripped body is written to. Without that, every image was dropped
///     and the PDF still "passed": 89KB against 832KB with its thirteen screenshots.
///     pandoc's "Could not fetch resource" warning is now an error, so that can't recur.
///   * The PDF path is absolute, because Edge resolves --print-to-pdf against its own working
///     directory and otherwise writes nowhere useful.
///   * The old PDF is deleted before printing. A PDF open in a viewer can't be overwritten, and
///     last run's file then passed every check (24 Sep 2026); now a lock fails the run.
///   * Edge's exit code is ignored (it is non-zero on corporate-policy noise); the file is
///     checked instead: it must exist, start "%PDF-" and be over 10KB.
///
/// Each run works in a folder of its own under doc-filer's state folder, never %TEMP%:
/// %LOCALAPPDATA%\doc-filer\pdf-work\&lt;12 hex&gt;\ holds pandoc's input and HTML, the shrunk
/// images, Edge's profile (--user-data-dir; without one, headless Edge makes a HeadlessEdg*
/// profile in %TEMP% and leaves it) and the temp folder pandoc and Edge are given (TMP and TEMP,
/// so Edge's scoped_dir* folders land there too). It's deleted when the run ends, tried for
/// five seconds because Edge holds files for a moment after it exits; one that still can't go
/// is deleted by a run more than a day later.
/// </summary>
[SupportedOSPlatform("windows")]
public static partial class Pdf
{
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromMinutes(5);

    /// <summary>How long a work folder that couldn't be deleted is left before a later run deletes it.</summary>
    internal static readonly TimeSpan SweepAge = TimeSpan.FromDays(1);

    /// <summary>The tries at deleting a run's work folder after Edge exits, and the wait between them.</summary>
    private const int DeleteTries = 20;
    private static readonly TimeSpan DeleteWait = TimeSpan.FromMilliseconds(250);

    /// <summary>Where each run's work folder goes: %LOCALAPPDATA%\doc-filer\pdf-work (doc-filer's state folder, as
    /// the watcher's). Tests point it elsewhere.</summary>
    internal static string WorkRoot { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "doc-filer", "pdf-work");

    public static int Run(string[] args)
    {
        string? source = null, css = null, output = null, keepHtml = null;
        int? imageWidth = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--css" when i + 1 < args.Length:
                    css = args[++i];
                    break;
                case "--keep-html" when i + 1 < args.Length:
                    // Hidden: also save pandoc's intermediate HTML here, for comparing two builds.
                    keepHtml = args[++i];
                    break;
                case "--output" when i + 1 < args.Length:
                    output = args[++i];
                    break;
                case "--image-width" when i + 1 < args.Length && int.TryParse(args[i + 1], out var width) && width > 0:
                    imageWidth = width;
                    i++;
                    break;
                case "--help" or "-h":
                    PrintUsage();
                    return 0;
                default:
                    if (source is null && !args[i].StartsWith('-'))
                    {
                        source = args[i];
                        break;
                    }
                    Console.Error.WriteLine($"Unknown argument: {args[i]}");
                    PrintUsage();
                    return 2;
            }
        }

        if (source is null || !File.Exists(source))
        {
            Console.Error.WriteLine(source is null ? "Name the markdown file to render." : $"Not found: {source}");
            PrintUsage();
            return 2;
        }

        source = Path.GetFullPath(source);
        output = Path.GetFullPath(output ?? Path.ChangeExtension(source, ".pdf"));
        css = Path.GetFullPath(css ?? Path.Combine(AppContext.BaseDirectory, "styles", "document.css"));
        if (!File.Exists(css))
        {
            Console.Error.WriteLine($"Stylesheet not found: {css}");
            return 2;
        }

        var browser = FindBrowser();
        if (browser is null)
        {
            Console.Error.WriteLine("No Edge or Chrome found to print the PDF.");
            return 2;
        }

        return InWorkFolder(work => Render(source, output, css, imageWidth, browser, work, keepHtml));
    }

    /// <summary>Runs the work in a new folder of its own under <see cref="WorkRoot"/>, with this process's TMP and
    /// TEMP (which pandoc and Edge inherit) pointed at its temp\ subfolder, then puts them back and deletes the
    /// folder. Work folders an earlier run couldn't delete are swept first.</summary>
    internal static int InWorkFolder(Func<string, int> work)
    {
        Sweep(WorkRoot, DateTime.UtcNow);
        var folder = Path.Combine(WorkRoot, Guid.NewGuid().ToString("N")[..12]);
        var temp = Path.Combine(folder, "temp");
        Directory.CreateDirectory(temp);
        var (tmp, tempVariable) = (Environment.GetEnvironmentVariable("TMP"), Environment.GetEnvironmentVariable("TEMP"));
        Environment.SetEnvironmentVariable("TMP", temp);
        Environment.SetEnvironmentVariable("TEMP", temp);
        try
        {
            return work(folder);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TMP", tmp);
            Environment.SetEnvironmentVariable("TEMP", tempVariable);
            if (!DeleteWorkFolder(folder))
                Console.Error.WriteLine($"Couldn't remove the work folder {folder} yet (something still has a file open); a pdf run more than a day from now deletes it.");
        }
    }

    /// <summary>Deletes a run's work folder, trying for about five seconds: Edge (and its crash handler) hold files
    /// in the profile for a moment after the browser exits. True when it's gone.</summary>
    internal static bool DeleteWorkFolder(string folder)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt >= DeleteTries)
                    return !Directory.Exists(folder);
                Thread.Sleep(DeleteWait);
            }
        }
    }

    /// <summary>Deletes work folders earlier runs left (named as a run's: 12 hex digits) created more than
    /// <see cref="SweepAge"/> before now; a held one is left for the next run. Nothing else in the root is touched.
    /// The number deleted.</summary>
    internal static int Sweep(string root, DateTime nowUtc)
    {
        var gone = 0;
        try
        {
            foreach (var dir in new DirectoryInfo(root).EnumerateDirectories())
            {
                if (!IsWorkName(dir.Name) || dir.Attributes.HasFlag(FileAttributes.ReparsePoint) || nowUtc - dir.CreationTimeUtc <= SweepAge)
                    continue;
                try
                {
                    dir.Delete(recursive: true);
                    gone++;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // no root yet, or it can't be read: nothing to sweep
        }
        return gone;
    }

    private static bool IsWorkName(string name) => name.Length == 12 && name.All(char.IsAsciiHexDigitLower);

    /// <summary>What headless Edge is started with: a profile of its own inside the run's work folder.</summary>
    internal static string[] BrowserArguments(string work, string output, string html) =>
    [
        "--headless", "--disable-gpu", "--no-pdf-header-footer", "--no-first-run", "--no-default-browser-check",
        $"--user-data-dir={Path.Combine(work, "edge")}", $"--print-to-pdf={output}", new Uri(html).AbsoluteUri,
    ];

    private static int Render(string source, string output, string css, int? imageWidth, string browser, string work, string? keepHtml)
    {
        var body = StripFrontmatter(File.ReadAllText(source));
        if (string.IsNullOrWhiteSpace(body))
        {
            Console.Error.WriteLine("Nothing left to render after the frontmatter.");
            return 1;
        }
        var bodyPath = Path.Combine(work, "body.md");
        File.WriteAllText(bodyPath, body);

        var title = TitleLine().Match(body) is { Success: true } match ? match.Groups[1].Value.Trim() : Path.GetFileNameWithoutExtension(source);
        var sourceFolder = Path.GetDirectoryName(source)!;
        var resourcePath = sourceFolder;
        if (imageWidth is int width)
        {
            var reduced = Path.Combine(work, "img");
            var count = ShrinkImages(body, sourceFolder, reduced, width);
            Console.WriteLine($"{count} images reduced to at most {width}px wide for the PDF");
            resourcePath = $"{reduced};{sourceFolder}";
        }

        var html = Path.Combine(work, "document.html");
        var (code, errors) = RunProcess(Pandoc(), [
            bodyPath, "-f", "gfm", "-t", "html5", "--standalone", "--embed-resources",
            "--resource-path", resourcePath, "--css", css, "--metadata", $"pagetitle={title}", "-o", html,
        ]);
        if (code != 0)
        {
            Console.Error.WriteLine($"pandoc failed: {errors.Trim()}");
            return 1;
        }
        var missing = errors.Split('\n').Where(line => line.Contains("Could not fetch resource")).Select(line => line.Trim()).ToList();
        if (missing.Count > 0)
        {
            Console.Error.WriteLine("Images or other resources couldn't be found, so the PDF would be missing them:");
            missing.ForEach(line => Console.Error.WriteLine($"  {line}"));
            return 1;
        }

        if (keepHtml is not null)
        {
            File.Copy(html, Path.GetFullPath(keepHtml), overwrite: true);
        }

        try
        {
            File.Delete(output);
        }
        catch (IOException)
        {
            Console.Error.WriteLine($"Can't replace {output}: it's open somewhere (a PDF viewer, or OneDrive). Close it and run again.");
            return 1;
        }

        var (_, browserLog) = RunProcess(browser, BrowserArguments(work, output, html));

        // Edge's exit code is unreliable, so check what it made.
        var file = new FileInfo(output);
        if (!file.Exists)
        {
            Console.Error.WriteLine("The browser didn't produce a PDF. Its output:");
            Console.Error.WriteLine(string.Join(Environment.NewLine, browserLog.Trim().Split('\n').TakeLast(20)));
            return 1;
        }
        var header = new byte[5];
        using (var stream = file.OpenRead())
        {
            stream.ReadExactly(header);
        }
        if (file.Length < 10_000 || System.Text.Encoding.ASCII.GetString(header) != "%PDF-")
        {
            Console.Error.WriteLine($"The PDF looks wrong: {file.Length} bytes.");
            return 1;
        }

        Console.WriteLine($"{output}  ({file.Length:N0} bytes)");
        return 0;
    }

    /// <summary>Drops a leading YAML block (--- ... ---). A file without one is left as it is.</summary>
    public static string StripFrontmatter(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        if (lines.Length == 0 || lines[0].TrimEnd() != "---")
        {
            return text;
        }
        var end = Array.FindIndex(lines, 1, line => line.TrimEnd() is "---" or "...");
        return end < 0 ? text : string.Join("\n", lines.Skip(end + 1));
    }

    private static int ShrinkImages(string body, string sourceFolder, string target, int width)
    {
        var paths = ImageLink().Matches(body).Select(m => m.Groups["angled"].Success ? m.Groups["angled"].Value : m.Groups["plain"].Value)
            .Where(path => !path.Contains("://"))
            .Distinct();
        var count = 0;
        foreach (var path in paths)
        {
            var extension = Path.GetExtension(path).ToLowerInvariant();
            var from = Path.Combine(sourceFolder, Uri.UnescapeDataString(path));
            if (extension is not (".jpg" or ".jpeg" or ".png") || !File.Exists(from))
            {
                continue;
            }
            var to = Path.Combine(target, Uri.UnescapeDataString(path));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            using var image = Image.FromFile(from);
            var newWidth = Math.Min(width, image.Width);
            var newHeight = (int)Math.Round(image.Height * (double)newWidth / image.Width);
            using var resized = new Bitmap(newWidth, newHeight);
            using (var graphics = Graphics.FromImage(resized))
            {
                graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                graphics.DrawImage(image, 0, 0, newWidth, newHeight);
            }
            if (extension == ".png")
            {
                resized.Save(to, ImageFormat.Png);
            }
            else
            {
                var jpeg = ImageCodecInfo.GetImageEncoders().First(codec => codec.FormatID == ImageFormat.Jpeg.Guid);
                using var parameters = new EncoderParameters(1);
                parameters.Param[0] = new EncoderParameter(Encoder.Quality, 72L);
                resized.Save(to, jpeg, parameters);
            }
            count++;
        }
        return count;
    }

    private static string Pandoc()
    {
        var named = Environment.GetEnvironmentVariable("DOC_FILER_PANDOC");
        return !string.IsNullOrWhiteSpace(named) && File.Exists(named) ? named : Bundled.Pandoc() ?? "pandoc";
    }

    private static string? FindBrowser()
    {
        string[] candidates =
        [
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
            @"C:\Program Files\Google\Chrome\Application\chrome.exe",
            @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    private static (int Code, string Errors) RunProcess(string file, string[] arguments)
    {
        // WinBackground's Shell.Run: no window, stdin closed, both streams read as they come (so neither fills its
        // pipe and blocks the process), and the program killed with everything it started if it runs too long.
        try
        {
            var done = Shell.Run(file, arguments, ProcessTimeout);
            return (done.ExitCode, done.StandardError + done.StandardOutput);
        }
        catch (ShellTimeoutException)
        {
            throw new TimeoutException($"{Path.GetFileName(file)} didn't finish within {ProcessTimeout.TotalMinutes} minutes");
        }
    }

    private static void PrintUsage()
    {
        Console.WriteLine("""
            doc-filer pdf: render a markdown file to a styled PDF beside it.

              doc-filer pdf <file.md> [options]

            Options:
                  --css <p>          Stylesheet (default: styles/document.css, shipped with the tool).
                  --image-width <n>  Shrink images wider than n pixels, in the PDF only. Worth it on
                                     image-heavy documents; the originals aren't touched.
                  --output <p>       Where to write the PDF (default: beside the source, as .pdf).

            Fails, rather than writing an incomplete PDF, if an image can't be found.
            """);
    }

    [GeneratedRegex(@"^# (.+)$", RegexOptions.Multiline)]
    private static partial Regex TitleLine();

    [GeneratedRegex(@"!\[[^\]]*\]\((?:<(?<angled>[^>]+)>|(?<plain>[^)<>\s]+))")]
    private static partial Regex ImageLink();
}
