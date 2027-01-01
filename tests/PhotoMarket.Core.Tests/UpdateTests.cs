using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Xunit;

namespace PhotoMarket.Core.Tests;

public sealed class UpdaterTests : TempFolderTest
{
    private static readonly Version Current = new(1, 0, 0, 0);

    [Theory]
    [InlineData("v1.0.1", true)]
    [InlineData("v1.10.0", true)]
    [InlineData("v1.0.0", false)]
    [InlineData("v0.9.9", false)]
    public async Task Only_a_newer_version_is_offered(string tag, bool offered)
    {
        var update = await Updater(new FakeGitHub(Zip(), tag)).CheckAsync();

        Assert.Equal(offered, update is not null);
    }

    [Theory]
    [InlineData(403, "{}")]
    [InlineData(404, "{}")]
    [InlineData(500, "{}")]
    [InlineData(200, "<html>")]
    [InlineData(200, """{"tag_name":"v2.0.0","assets":[]}""")]
    [InlineData(200, """{"tag_name":"v2.0.0","assets":[{"name":"PhotoMarket-win-x64.zip","url":"https://example.test/1","size":1,"digest":null}]}""")]
    public async Task Broken_answer_is_reported(int status, string body) =>
        await Assert.ThrowsAsync<ServiceException>(() => Updater(new FakeWeb((status, body))).CheckAsync());

    [Fact]
    public async Task New_version_replaces_the_old_one_and_keeps_other_files()
    {
        WriteDeviceFile("PhotoMarket.exe", "old");
        WriteDeviceFile(@"ru-RU\text.mui", "old");
        WriteDeviceFile("ffmpeg.exe", "mine");
        var updater = Updater(new FakeGitHub(Zip(("PhotoMarket.exe", "new"), ("ru-RU/text.mui", "new"), ("extra/added.dll", "new")), "v1.1.0"));

        // Windows keeps a running program open in exactly the same way.
        using (new FileStream(Path.Combine(Device, "PhotoMarket.exe"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            await updater.InstallAsync((await updater.CheckAsync())!);

        Assert.Equal("new", Read("PhotoMarket.exe"));
        Assert.Equal("new", Read(@"ru-RU\text.mui"));
        Assert.Equal("new", Read(@"extra\added.dll"));
        Assert.Equal("mine", Read("ffmpeg.exe"));
        Assert.True(updater.CleanUp());
        Assert.False(Directory.Exists(Path.Combine(Device, ".update")));
        Assert.False(updater.CleanUp());
    }

    [Fact]
    public async Task Failed_replacement_brings_the_old_version_back()
    {
        WriteDeviceFile("a.dll", "old");
        WriteDeviceFile("PhotoMarket.exe", "old");
        WriteDeviceFile("z.dll", "old");
        var updater = Updater(new FakeGitHub(Zip(("a.dll", "new"), ("PhotoMarket.exe", "new"), ("z.dll", "new")), "v1.1.0"));
        var update = (await updater.CheckAsync())!;

        using (new FileStream(Path.Combine(Device, "z.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
            await Assert.ThrowsAsync<ServiceException>(() => updater.InstallAsync(update));

        Assert.All(["a.dll", "PhotoMarket.exe", "z.dll"], name => Assert.Equal("old", Read(name)));
        Assert.False(updater.CleanUp());
    }

    [Fact]
    public async Task Cleaning_up_at_startup_does_not_break_an_installation()
    {
        WriteDeviceFile("PhotoMarket.exe", "old");
        WriteDeviceFile(@".update\old\left.dll", "left from the previous update");
        var github = new FakeGitHub(Zip(("PhotoMarket.exe", "new")), "v1.1.0");
        var updater = Updater(github);
        github.Downloading = () => updater.CleanUp();

        await updater.InstallAsync((await updater.CheckAsync())!);

        Assert.Equal("new", Read("PhotoMarket.exe"));
    }

    [Fact]
    public async Task Damaged_or_foreign_archive_changes_nothing()
    {
        WriteDeviceFile("PhotoMarket.exe", "old");
        var damaged = new FakeGitHub(Zip(("PhotoMarket.exe", "new")), "v1.1.0", digest: new string('0', 64));
        var foreign = new FakeGitHub(Zip(("other.exe", "new")), "v1.1.0");

        foreach (var github in new[] { damaged, foreign })
        {
            var updater = Updater(github);
            var update = (await updater.CheckAsync())!;
            await Assert.ThrowsAsync<ServiceException>(() => updater.InstallAsync(update));
        }

        Assert.Equal("old", Read("PhotoMarket.exe"));
        Assert.False(File.Exists(Path.Combine(Device, "other.exe")));
    }

    [Fact]
    public async Task File_is_downloaded_when_github_redirects_to_its_storage()
    {
        // A real HttpClient and two addresses: "GitHub" redirects to the "storage".
        using var storage = new HttpListener { Prefixes = { "http://127.0.0.1:48731/" } };
        using var github = new HttpListener { Prefixes = { "http://localhost:48732/" } };
        storage.Start();
        github.Start();
        var zip = Zip(("PhotoMarket.exe", "new"));
        var servers = Task.Run(async () =>
        {
            var first = await github.GetContextAsync();
            first.Response.Redirect("http://127.0.0.1:48731/file");
            first.Response.Close();
            var second = await storage.GetContextAsync();
            second.Response.Close(zip, willBlock: false);
        }, TestContext.Current.CancellationToken);

        await new Updater(Device, Current).InstallAsync(new AppUpdate(
            new Version(1, 1, 0), "", new Uri("http://localhost:48732/asset"), zip.Length, Convert.ToHexStringLower(SHA256.HashData(zip))));
        await servers;

        Assert.Equal("new", Read("PhotoMarket.exe"));
    }

    private Updater Updater(HttpMessageHandler web) => new(Device, Current, web);

    private string Read(string name) => File.ReadAllText(Path.Combine(Device, name));

    private static byte[] Zip(params (string Name, string Content)[] files)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create))
        {
            foreach (var (name, content) in files)
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(content);
            }
        }
        return memory.ToArray();
    }

    private sealed class FakeGitHub(byte[] zip, string tag, string? digest = null) : HttpMessageHandler
    {
        public Action? Downloading { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var isFile = !request.RequestUri!.AbsolutePath.EndsWith("/releases/latest");
            if (isFile)
                Downloading?.Invoke();
            HttpContent content = !isFile
                ? new StringContent(new JsonObject
                {
                    ["tag_name"] = tag,
                    ["body"] = "Что нового",
                    ["assets"] = new JsonArray(new JsonObject
                    {
                        ["name"] = PhotoMarket.Core.Updater.AssetName,
                        ["url"] = "https://api.github.com/repos/alexindacomp/photo-market/releases/assets/1",
                        ["size"] = zip.Length,
                        ["digest"] = "sha256:" + (digest ?? Convert.ToHexStringLower(SHA256.HashData(zip))),
                    }),
                }.ToJsonString())
                : new ByteArrayContent(zip);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }
}

public sealed class AppVersionTests
{
    [Fact]
    public void Version_has_three_parts() => Assert.Matches(@"^\d+\.\d+\.\d+$", AppVersion.Text);
}
