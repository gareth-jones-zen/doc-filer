using WinBackground;

namespace DocFiler.Tests;

/// <summary>The pdf command's work folder (1.9.2): each run works in a folder of its own under doc-filer's state
/// folder, gives Edge its profile there and pandoc and Edge its temp folder, and deletes it afterwards, so nothing is
/// left in %TEMP%. Serial: it points this process's TMP and TEMP into the work folder while it runs.</summary>
[Collection("Serial")]
public sealed class PdfWorkFolderTests : IDisposable
{
    private readonly string previousRoot = Pdf.WorkRoot;
    private readonly string root = TestTemp.NewFolder("pdf");

    public PdfWorkFolderTests() => Pdf.WorkRoot = root;

    public void Dispose()
    {
        Pdf.WorkRoot = previousRoot;
        TestTemp.Delete(root);
    }

    [Fact]
    public void Edge_gets_a_profile_of_its_own_inside_the_work_folder()
    {
        var work = Path.Combine(root, "0123456789ab");
        var args = Pdf.BrowserArguments(work, @"C:\out\notes.pdf", Path.Combine(work, "document.html"));
        Assert.Contains("--headless", args);
        Assert.Contains($"--user-data-dir={Path.Combine(work, "edge")}", args);
        Assert.Contains(@"--print-to-pdf=C:\out\notes.pdf", args);
    }

    [Fact]
    public void A_run_works_under_the_state_folder_with_its_children_given_its_temp_and_leaves_nothing()
    {
        var before = (Environment.GetEnvironmentVariable("TMP"), Environment.GetEnvironmentVariable("TEMP"));
        string? seen = null, childTemp = null;
        var code = Pdf.InWorkFolder(work =>
        {
            seen = work;
            Assert.Equal(root, Path.GetDirectoryName(work));
            Assert.Matches("^[0-9a-f]{12}$", Path.GetFileName(work));
            Assert.Equal(Path.Combine(work, "temp"), Environment.GetEnvironmentVariable("TMP"));
            Assert.Equal(Path.Combine(work, "temp"), Environment.GetEnvironmentVariable("TEMP"));
            File.WriteAllText(Path.Combine(work, "document.html"), "<p>hello</p>");
            Directory.CreateDirectory(Path.Combine(work, "edge", "Default"));
            // A child process (as pandoc and Edge are) asks the system for its temp folder and gets the run's.
            childTemp = Shell.Run("cmd.exe", ["/c", "echo %TEMP%"], TimeSpan.FromSeconds(30)).StandardOutput.Trim();
            return 7;
        });
        Assert.Equal(7, code);
        Assert.Equal(Path.Combine(seen!, "temp"), childTemp);
        Assert.False(Directory.Exists(seen));
        Assert.Equal(before, (Environment.GetEnvironmentVariable("TMP"), Environment.GetEnvironmentVariable("TEMP")));
    }

    [Fact]
    public void The_work_folder_goes_even_when_the_work_throws()
    {
        string? seen = null;
        Assert.Throws<InvalidOperationException>(() => Pdf.InWorkFolder(work =>
        {
            seen = work;
            throw new InvalidOperationException("pandoc fell over");
        }));
        Assert.False(Directory.Exists(seen));
    }

    [Fact]
    public async Task A_file_held_for_a_moment_after_Edge_exits_doesnt_stop_the_delete()
    {
        var work = Path.Combine(root, "abcdef012345");
        Directory.CreateDirectory(Path.Combine(work, "edge"));
        var held = new FileStream(Path.Combine(work, "edge", "Local State"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        var release = Task.Run(async () =>
        {
            await Task.Delay(1000, TestContext.Current.CancellationToken);
            await held.DisposeAsync();
        }, TestContext.Current.CancellationToken);
        Assert.True(Pdf.DeleteWorkFolder(work));
        Assert.False(Directory.Exists(work));
        await release;
    }

    [Fact]
    public void The_sweep_takes_only_work_folders_over_a_day_old()
    {
        var now = DateTime.UtcNow;
        string Make(string name, TimeSpan age)
        {
            var path = Path.Combine(root, name);
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, "body.md"), "# left");
            Directory.SetCreationTimeUtc(path, now - age);
            return path;
        }

        var old = Make("aaaaaaaaaaaa", TimeSpan.FromDays(2));
        var recent = Make("bbbbbbbbbbbb", TimeSpan.FromHours(23));
        var stranger = Make("not-a-run-folder", TimeSpan.FromDays(5));
        var upper = Make("CCCCCCCCCCCC", TimeSpan.FromDays(5));

        Assert.Equal(1, Pdf.Sweep(root, now));
        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(recent));
        Assert.True(Directory.Exists(stranger));
        Assert.True(Directory.Exists(upper));
    }

    [Fact]
    public void No_work_root_yet_is_nothing_to_sweep() =>
        Assert.Equal(0, Pdf.Sweep(Path.Combine(root, "not-made-yet"), DateTime.UtcNow));
}
