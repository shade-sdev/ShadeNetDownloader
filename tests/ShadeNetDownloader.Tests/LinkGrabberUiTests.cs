using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using ShadeNet.Core;
using ShadeNet.Core.Archives;
using ShadeNet.Core.Engine;
using ShadeNet.Core.Links;
using ShadeNet.Core.Models;
using ShadeNet.Core.Storage;
using ShadeNetDownloader.Services;
using ShadeNetDownloader.ViewModels;

namespace ShadeNetDownloader.Tests;

/// <summary>The link grabber's list (narrowed, chosen, added) and a finished archive's Extract on its card.</summary>
public class LinkGrabberUiTests
{
    static EngineSettings Settings(string dir) => new()
    {
        DownloadRoot = Path.Combine(dir, "dl"),
        UseCategoryFolders = false,
        TorrentFolder = Path.Combine(dir, "torrents"),
        TorrentListenAddress = System.Net.IPAddress.Loopback,
        TorrentUseDht = false,
        TorrentPortForwarding = false,
        TorrentLocalPeers = false,
    };

    static GrabbedPage Page() => new("https://site.example/holiday", "Holiday photos", new[]
    {
        new GrabbedLink("https://files.example/photos-1.zip", "First part"),
        new GrabbedLink("https://files.example/photos-2.zip", null),
        new GrabbedLink("https://cdn.example/film.mp4", "The film"),
        new GrabbedLink("https://site.example/about", "About us"),
        new GrabbedLink("magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&dn=Debian", "Debian"),
    });

    [Fact]
    public void The_grabber_lists_the_files_narrows_them_and_adds_the_chosen_ones_with_the_sites_sign_in()
    {
        using var dir = new TempDir();
        using var manager = new DownloadManager(Settings(dir.Path));
        var vm = new LinkGrabberViewModel(manager);
        vm.Show(Page(), new Dictionary<string, string> { ["files.example"] = "sid=42" }, "Test-UA");

        Assert.Equal("Holiday photos", vm.PageTitle);
        Assert.Equal(4, vm.Shown.Count);   // files only: the "About us" page is left out
        Assert.Contains(vm.Kinds, k => k.Name == "Compressed" && k.Count == 2);
        Assert.False(vm.CanAdd);

        vm.OnlyFiles = false;
        Assert.Equal(5, vm.Shown.Count);
        vm.OnlyFiles = true;
        vm.Filter = "photos";
        Assert.Equal(new[] { "photos-1.zip", "photos-2.zip" }, vm.Shown.Select(r => r.Name));
        vm.SelectShownCommand.Execute(null);
        Assert.Equal(2, vm.SelectedCount);
        Assert.Equal("Download 2 files", vm.PrimaryText);

        vm.Filter = "";
        vm.Kinds.Single(k => k.Name == "Compressed").IsOn = false;   // the zips hidden: still chosen
        Assert.DoesNotContain(vm.Shown, r => r.Name.EndsWith(".zip"));
        vm.Shown.Single(r => r.Category == "Torrents").IsSelected = true;

        vm.IntoFolder = true;
        var requests = vm.Build(AddMode.Queue);
        Assert.Equal(3, requests.Count);
        var zip = requests.First(r => r.Url.EndsWith("photos-1.zip"));
        Assert.Equal("sid=42", zip.Cookies);
        Assert.Equal("https://site.example/holiday", zip.Referer);
        Assert.Equal("Test-UA", zip.UserAgent);
        Assert.Equal(Path.Combine(manager.Settings.DownloadRoot, "Holiday photos"), zip.SaveDirectory);
        Assert.Equal(AddMode.Queue, zip.Mode);
        var magnet = requests.Single(r => r.Url.StartsWith("magnet:"));
        Assert.NotNull(magnet.Torrent);
        Assert.Null(magnet.Cookies);

        vm.SelectNoneCommand.Execute(null);
        Assert.False(vm.CanAdd);
    }

    [Fact]
    public void A_page_with_no_file_shows_its_links_and_one_with_no_link_says_so()
    {
        using var dir = new TempDir();
        using var manager = new DownloadManager(Settings(dir.Path));
        var vm = new LinkGrabberViewModel(manager);
        vm.Show(new GrabbedPage("https://site.example/", null, new[] { new GrabbedLink("https://site.example/a", "A") }), null, null);
        Assert.False(vm.OnlyFiles);
        Assert.Single(vm.Shown);
        Assert.Equal("site.example", vm.PageTitle);

        vm.Show(new GrabbedPage("https://site.example/", "Empty", Array.Empty<GrabbedLink>()), null, null);
        Assert.Contains("no links", vm.LoadError);
    }

    /// <summary>A finished download of this file, as ShadeNet finds it after a restart.</summary>
    static (DownloadManager Manager, DownloadJob Job) Finished(string dir, string fileName, byte[] bytes)
    {
        var settings = Settings(dir);
        Directory.CreateDirectory(settings.DownloadRoot);
        File.WriteAllBytes(Path.Combine(settings.DownloadRoot, fileName), bytes);
        var db = Path.Combine(dir, "jobs.db");
        using (var store = new JobStore(db))
        {
            store.SaveJob(new DownloadJob
            {
                Url = "https://files.example/" + fileName, FileName = fileName, SaveDirectory = settings.DownloadRoot, Category = "Compressed",
                State = DownloadState.Completed, TotalSize = bytes.Length, CompletedAt = DateTimeOffset.Now,
            });
        }

        var manager = new DownloadManager(settings, new JobStore(db));
        manager.Load();
        return (manager, manager.Jobs.Single());
    }

    [Fact]
    public async Task Extract_on_a_finished_zip_unpacks_it_and_the_card_says_where()
    {
        using var dir = new TempDir();
        byte[] zip;
        using (var ms = new MemoryStream())
        {
            using (var z = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            using (var w = new StreamWriter(z.CreateEntry("photo.txt").Open()))
                w.Write("a photo");
            zip = ms.ToArray();
        }

        var (manager, job) = Finished(dir.Path, "Pack.zip", zip);
        using var _ = manager;
        var toasts = new ToastService();
        var downloads = new DownloadsViewModel(manager, toasts, dialogs: new FakeDialogs());
        var item = downloads.Items.Single();
        Assert.True(item.CanExtract);

        await downloads.CheckExtractAsync(item);

        Assert.Equal("a photo", File.ReadAllText(Path.Combine(manager.Settings.DownloadRoot, "Pack", "photo.txt")));
        Assert.Equal("Extracted to Pack", job.Extraction);
        Assert.Equal("Extracted to Pack", manager.Snapshot(job).Note);
        item.Update(manager.Snapshot(job));
        Assert.Contains("Extracted to Pack", item.DetailText);

        // what the user is told (the archive stays where it is: the Recycle Bin is off)
        downloads.OnExtracted(job, ArchiveExtractor.SetOf(job.TargetPath)!, new ExtractResult(ExtractStatus.Extracted, Path.Combine(manager.Settings.DownloadRoot, "Pack"), 1));
        Assert.Equal("Extracted Pack.zip", toasts.Current!.Message);
        Assert.Equal("Open folder", toasts.Current.ActionText);
        Assert.True(File.Exists(job.TargetPath));
    }

    [Fact]
    public async Task Extract_on_an_archive_with_a_password_asks_for_it()
    {
        const string rar = @"C:\Program Files\WinRAR\Rar.exe";
        if (!File.Exists(rar)) return;   // (WinRAR is not on this computer: skipped)
        using var dir = new TempDir();
        var source = Path.Combine(dir.Path, "source");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "secret.txt"), "the secret");
        var archive = Path.Combine(dir.Path, "Locked.rar");
        var info = new ProcessStartInfo(rar) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var a in new[] { "a", "-ep1", "-idq", "-pS3cret", archive, Path.Combine(source, "*") }) info.ArgumentList.Add(a);
        using (var p = Process.Start(info)!)
        {
            p.StandardOutput.ReadToEnd();
            p.WaitForExit(30_000);
        }

        var (manager, job) = Finished(Path.Combine(dir.Path, "app"), "Locked.rar", File.ReadAllBytes(archive));
        using var _ = manager;
        var toasts = new ToastService();
        var dialogs = new FakeDialogs { Password = "S3cret" };
        var downloads = new DownloadsViewModel(manager, toasts, dialogs: dialogs);

        await downloads.CheckExtractAsync(downloads.Items.Single());
        Assert.Equal("the secret", File.ReadAllText(Path.Combine(manager.Settings.DownloadRoot, "Locked", "secret.txt")));

        Assert.Single(dialogs.PasswordAsks);
    }

    /// <summary>A zip locked with a password, made by the repository's 7-Zip.</summary>
    static byte[] LockedZip(string sevenZip, string dir, string password)
    {
        var source = Path.Combine(dir, "locked-source");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "secret.txt"), "the secret");
        var archive = Path.Combine(dir, "made-locked.zip");
        var info = new ProcessStartInfo(sevenZip) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var a in new[] { "a", "-tzip", "-p" + password, "-bso0", "-bsp0", archive, Path.Combine(source, "secret.txt") }) info.ArgumentList.Add(a);
        using (var p = Process.Start(info)!)
        {
            p.StandardOutput.ReadToEnd();
            p.WaitForExit(60_000);
        }

        return File.ReadAllBytes(archive);
    }

    [Fact]
    public async Task An_archive_found_locked_after_it_finished_asks_for_its_password_at_once()
    {
        if (SevenZipExe() is not { } sevenZip) return;   // (tools\get-tools.ps1 -Tool 7zip fetches it)
        using var dir = new TempDir();
        var (manager, job) = Finished(dir.Path, "Locked.zip", LockedZip(sevenZip, dir.Path, "S3cret"));
        using var _ = manager;
        manager.Settings.SevenZipPath = sevenZip;
        var dialogs = new FakeDialogs();
        dialogs.Passwords.Enqueue("nope");   // a wrong one first
        dialogs.Passwords.Enqueue("S3cret");
        var downloads = new DownloadsViewModel(manager, new ToastService(), dialogs: dialogs);

        // what unpacking it by itself found (the manager says so the same way)
        var found = await manager.ExtractAsync(job.Id);
        Assert.Equal(ExtractStatus.NeedsPassword, found.Status);
        downloads.OnExtracted(job, ArchiveExtractor.SetOf(job.TargetPath)!, found);

        var secret = Path.Combine(manager.Settings.DownloadRoot, "Locked", "secret.txt");
        await Wait.Until(() => File.Exists(secret), "the archive to be unpacked with its password");
        Assert.Equal("the secret", File.ReadAllText(secret));
        lock (dialogs.PasswordAsks)
            Assert.Equal(new[] { ("Locked.zip", false), ("Locked.zip", true) }, dialogs.PasswordAsks);   // asked, then told it was wrong
        await Wait.Until(() => job.Extraction == "Extracted to Locked", "the card to say where its files are");
    }

    [Fact]
    public async Task Cancelling_the_password_it_asked_for_leaves_a_way_back_to_it()
    {
        if (SevenZipExe() is not { } sevenZip) return;
        using var dir = new TempDir();
        var (manager, job) = Finished(dir.Path, "Locked.zip", LockedZip(sevenZip, dir.Path, "S3cret"));
        using var _ = manager;
        manager.Settings.SevenZipPath = sevenZip;
        var toasts = new ToastService();
        var dialogs = new FakeDialogs { Password = null };   // the user cancels
        var downloads = new DownloadsViewModel(manager, toasts, dialogs: dialogs);

        downloads.OnExtracted(job, ArchiveExtractor.SetOf(job.TargetPath)!, new ExtractResult(ExtractStatus.NeedsPassword));
        await Wait.Until(() => toasts.Current?.ActionText == "Enter password", "a way back to the password");
        Assert.Single(dialogs.PasswordAsks);
        Assert.False(Directory.Exists(Path.Combine(manager.Settings.DownloadRoot, "Locked")));

        // and from there it is asked for again
        dialogs.Password = "S3cret";
        toasts.Current!.Action!();
        await Wait.Until(() => File.Exists(Path.Combine(manager.Settings.DownloadRoot, "Locked", "secret.txt")), "the archive to be unpacked");

        // asked by hand (Extract) and cancelled: no reminder, the user just said no
        var handToasts = new ToastService();
        var handDialogs = new FakeDialogs { Password = null };
        var (manager2, job2) = Finished(Path.Combine(dir.Path, "two"), "Locked.zip", LockedZip(sevenZip, Path.Combine(dir.Path, "two-src"), "S3cret"));
        using var __ = manager2;
        manager2.Settings.SevenZipPath = sevenZip;
        var byHand = new DownloadsViewModel(manager2, handToasts, dialogs: handDialogs);
        await byHand.CheckExtractAsync(byHand.Items.Single());
        Assert.Single(handDialogs.PasswordAsks);
        Assert.NotEqual("Enter password", handToasts.Current?.ActionText);
    }

    static byte[] OnePhotoZip()
    {
        using var ms = new MemoryStream();
        using (var z = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        using (var w = new StreamWriter(z.CreateEntry("photo.txt").Open()))
            w.Write("a photo");
        return ms.ToArray();
    }

    [Fact]
    public void While_an_archive_is_extracted_its_card_says_so_and_shows_how_far()
    {
        using var dir = new TempDir();
        var (manager, job) = Finished(dir.Path, "Pack.zip", OnePhotoZip());
        using var _ = manager;
        var downloads = new DownloadsViewModel(manager, new ToastService(), dialogs: new FakeDialogs());
        var item = downloads.Items.Single();

        item.Update(manager.Snapshot(job) with { Note = "Extracting…", Extracting = 0.42 });
        Assert.True(item.IsExtracting);
        Assert.Equal("Extracting", item.StatusText);
        Assert.Equal(0.42, item.Fraction);
        Assert.Equal("42%", item.PercentText.Replace(" ", "").Replace(" ", ""));
        Assert.Contains("unpacking", item.DetailText);
        Assert.False(item.CanExtract);   // not twice at once

        // done: a finished download again, saying where its files are
        job.Extraction = "Extracted to Pack";
        item.Update(manager.Snapshot(job));
        Assert.False(item.IsExtracting);
        Assert.Equal("Completed", item.StatusText);
        Assert.Equal(1, item.Fraction);
        Assert.Equal("", item.PercentText);
        Assert.Contains("Extracted to Pack", item.DetailText);
        Assert.True(item.CanExtract);
    }

    [Fact]
    public void The_folder_opens_by_itself_when_extracting_is_done_if_settings_say_so()
    {
        using var dir = new TempDir();
        var (manager, job) = Finished(dir.Path, "Pack.zip", OnePhotoZip());
        using var _ = manager;
        var toasts = new ToastService();
        var downloads = new DownloadsViewModel(manager, toasts, dialogs: new FakeDialogs());
        var opened = new List<string>();
        downloads.OpenFolder = opened.Add;
        var folder = Directory.CreateDirectory(Path.Combine(manager.Settings.DownloadRoot, "Pack")).FullName;
        var set = ArchiveExtractor.SetOf(job.TargetPath)!;

        // off (the default): only offered
        downloads.OnExtracted(job, set, new ExtractResult(ExtractStatus.Extracted, folder, 1));
        Assert.Empty(opened);
        Assert.Equal("Open folder", toasts.Current!.ActionText);

        manager.Settings.OpenFolderAfterExtracting = true;
        downloads.OnExtracted(job, set, new ExtractResult(ExtractStatus.Extracted, folder, 1));
        Assert.Equal(folder, Assert.Single(opened));
        Assert.Equal("Extracted Pack.zip", toasts.Current!.Message);
        Assert.Null(toasts.Current.ActionText);   // (it is open already)

        // nothing opens for an archive that was not unpacked
        downloads.OnExtracted(job, set, new ExtractResult(ExtractStatus.Failed, Message: "damaged"));
        downloads.OnExtracted(job, set, new ExtractResult(ExtractStatus.NeedsPassword));
        Assert.Single(opened);
    }

    /// <summary>The 7-Zip that tools\get-tools.ps1 put in the repository (to make archives for the tests); null when it is not there.</summary>
    static string? SevenZipExe()
    {
        for (var d = AppContext.BaseDirectory; d != null; d = Path.GetDirectoryName(d))
            if (File.Exists(Path.Combine(d, "tools", "7zip", "7z.exe"))) return Path.Combine(d, "tools", "7zip", "7z.exe");
        return null;
    }

    /// <summary>A 7z archive that takes 7-Zip a second or two to unpack (8 MB of text packed with PPMd, which unpacks slowly).</summary>
    static byte[] SlowArchive(string sevenZip, string dir)
    {
        var source = Path.Combine(dir, "slow-source");
        Directory.CreateDirectory(source);
        var random = new Random(7);
        var text = new System.Text.StringBuilder();
        while (text.Length < 8_000_000) text.Append("word").Append(random.Next(1000)).Append(' ').Append(random.Next(100_000)).Append('\n');
        File.WriteAllText(Path.Combine(source, "words.txt"), text.ToString());
        var archive = Path.Combine(dir, "made.7z");
        var info = new ProcessStartInfo(sevenZip) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var a in new[] { "a", "-t7z", "-m0=PPMd", "-mx9", "-bso0", "-bsp0", archive, Path.Combine(source, "words.txt") }) info.ArgumentList.Add(a);
        using (var p = Process.Start(info)!)
        {
            p.StandardOutput.ReadToEnd();
            p.WaitForExit(120_000);
        }

        return File.ReadAllBytes(archive);
    }

    [Fact]
    public async Task Shutting_down_when_downloads_are_done_waits_for_an_archive_being_extracted()
    {
        if (SevenZipExe() is not { } sevenZip) return;   // (tools\get-tools.ps1 -Tool 7zip fetches it)
        using var dir = new TempDir();
        var (manager, job) = Finished(dir.Path, "Slow.7z", SlowArchive(sevenZip, dir.Path));
        using var _ = manager;
        manager.Settings.SevenZipPath = sevenZip;
        using var server = new TinyServer();
        var power = new FakePower();
        var watcher = new FinishWatcher(manager, power, new ToastService(), countdownSeconds: 60, delay: (_, ct) => Task.Delay(Timeout.Infinite, ct));

        // a download finishes after "shut down when done" was chosen: the countdown begins
        watcher.Action = FinishAction.Shutdown;
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.JobCompleted += j => { if (j.FileName == "other.bin") done.TrySetResult(); };
        manager.Add(new AddDownloadRequest { Url = server.Url("other.bin"), FileName = "other.bin", Mode = AddMode.Start });
        await done.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await Wait.Until(() => watcher.IsCountingDown, "the countdown to begin");

        // an archive is being unpacked: the countdown is off until it is out
        var extracting = manager.ExtractAsync(job.Id);
        await Wait.Until(() => job.ExtractProgress != null && !watcher.IsCountingDown, "the countdown to stop while it is extracted");
        Assert.Equal(ExtractStatus.Extracted, (await extracting).Status);
        await Wait.Until(() => watcher.IsCountingDown, "the countdown to begin again once it is out");
        Assert.Empty(power.Performed);
    }
}
