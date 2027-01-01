using System.Diagnostics;
using System.Net;
using Xunit;

namespace PhotoMarket.Core.Tests;

public sealed class FolderImportTests : TempFolderTest
{
    [Fact]
    public async Task Folder_keeps_its_name_and_subfolders()
    {
        WriteDeviceFile(@"Отпуск\a.jpg", "1");
        WriteDeviceFile(@"Отпуск\День 1\b.mp4", "22");
        WriteDeviceFile(@"Отпуск\notes.txt", "333");

        var sources = ImportSource.Expand(Path.Combine(Device, "Отпуск")).ToList();
        var first = await Sandbox.ImportAsync(sources);
        var second = await Sandbox.ImportAsync(sources);

        Assert.Equal([@"Отпуск\a.jpg", @"Отпуск\День 1\b.mp4"], first.Select(r => Path.GetRelativePath(Sandbox.Root, r.Path!)).Order(StringComparer.Ordinal));
        Assert.All(second, r => Assert.Equal(ImportStatus.Duplicate, r.Status));
        Assert.Equal(["Отпуск"], Sandbox.GetFolders());
    }

    [Fact]
    public void Single_files_and_hidden_folders_have_no_folder_of_their_own()
    {
        var file = WriteDeviceFile(@".tmp\a.jpg", "1");

        Assert.Equal(new ImportSource(file), Assert.Single(ImportSource.Expand(file)));
        Assert.Null(Assert.Single(ImportSource.Expand(Path.Combine(Device, ".tmp"))).Folder);
        Assert.Empty(ImportSource.Expand(WriteDeviceFile("a.txt", "1")));
    }

    [Fact]
    public async Task Months_are_not_listed_as_folders()
    {
        await Sandbox.ImportAsync([WriteDeviceFile("a.jpg", "1")]);

        Assert.Empty(Sandbox.GetFolders());
        Assert.True(Sandbox.GetFreeSpace() > 0);
    }
}

public sealed class MessengerTests
{
    private readonly List<ProcessStartInfo> _started = [];
    private int _copied;

    [Theory]
    [InlineData(Messenger.Telegram, "-sendpath")]
    [InlineData(Messenger.Viber, "ShareFiles")]
    public async Task Files_go_straight_to_the_messenger(Messenger messenger, string verb)
    {
        var outcome = await Create(@"C:\App\App.exe").SendAsync(messenger, [@"C:\Мои фото\a b.jpg", @"C:\c.jpg"], Copy);

        Assert.Equal(SendOutcome.Opened, outcome);
        var command = Assert.Single(_started);
        Assert.Equal(@"C:\App\App.exe", command.FileName);
        Assert.Equal([verb, @"C:\Мои фото\a b.jpg", @"C:\c.jpg"], command.ArgumentList);
        Assert.Equal(0, _copied);
    }

    [Fact]
    public async Task WhatsApp_gets_files_through_the_clipboard()
    {
        var outcome = await Create(null).SendAsync(Messenger.WhatsApp, [@"C:\a.jpg"], Copy);

        Assert.Equal((SendOutcome.PasteNeeded, 1), (outcome, _copied));
        Assert.Contains("whatsapp", Assert.Single(_started).FileName);
    }

    [Fact]
    public async Task Too_many_files_go_through_the_clipboard()
    {
        var files = Enumerable.Range(0, 1000).Select(i => $@"C:\Очень длинное имя папки с фотографиями\{i}.jpg").ToList();

        Assert.Equal(SendOutcome.PasteNeeded, await Create(@"C:\App\App.exe").SendAsync(Messenger.Telegram, files, Copy));
        Assert.Equal(1, _copied);
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\T\\Telegram.exe\"  -- \"%1\"", @"C:\Program Files\T\Telegram.exe")]
    [InlineData(@"C:\T\Viber.exe %1", @"C:\T\Viber.exe")]
    [InlineData(null, null)]
    [InlineData("rundll32 something", null)]
    public void Program_is_found_in_its_link_command(string? command, string? program) => Assert.Equal(program, Messengers.ProgramFrom(command));

    private Messengers Create(string? program) => new(m => m == Messenger.WhatsApp ? null : program, _started.Add);

    private Task Copy()
    {
        _copied++;
        return Task.CompletedTask;
    }
}

public sealed class GoogleFilesTests : TempFolderTest
{
    private static readonly GoogleClient Client = new("client", "secret");
    private readonly FakeSecrets _secrets = new();

    [Fact]
    public async Task Picked_drive_files_land_in_the_sandbox()
    {
        var web = new RoutedWeb(request => request.Uri switch
        {
            var u when u.Contains("oauth2.googleapis.com/token") => Json("""{"access_token":"at","scope":"https://www.googleapis.com/auth/drive.file"}"""),
            var u when u.Contains("files/one") && u.Contains("alt=media") => Data("image data", "image/jpeg"),
            var u when u.Contains("files/one") => Json("""{"name":"../Кот.jpg","mimeType":"image/jpeg","modifiedTime":"2024-05-06T12:00:00.000Z"}"""),
            var u when u.Contains("files/two") && u.Contains("alt=media") => Data("text", "text/plain"),
            _ => Json("""{"name":"notes.txt","mimeType":"text/plain"}"""),
        });
        using var google = new GoogleFiles(_secrets, Sandbox, web);
        Dictionary<string, string> asked = [];

        var results = await google.AddFromDriveAsync(Client, url => asked = Answer(url, "code=1&picked_file_ids=one%2Ctwo"));

        Assert.Equal([ImportStatus.Imported, ImportStatus.Failed], results.Select(r => r.Status));
        Assert.Equal(@"2024-05\Кот.jpg", Path.GetRelativePath(Sandbox.Root, results[0].Path!));
        Assert.Equal("image data", File.ReadAllText(results[0].Path!));
        Assert.Equal(("true", "consent", "https://www.googleapis.com/auth/drive.file"), (asked["trigger_onepick"], asked["prompt"], asked["scope"]));
        Assert.All(Enum.GetValues<Secret>(), s => Assert.Null(_secrets[s]));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(Sandbox.Root, ".tmp")));
    }

    [Fact]
    public async Task Picked_photos_are_downloaded_when_the_user_is_done()
    {
        var polls = 0;
        var web = new RoutedWeb(request => request switch
        {
            { Uri: var u } when u.Contains("oauth2") => Json("""{"access_token":"at","refresh_token":"rt","scope":"https://www.googleapis.com/auth/photospicker.mediaitems.readonly"}"""),
            { Method: "POST" } => Json("""{"id":"s1","pickerUri":"https://photos.google.com/picker/s1","pollingConfig":{"pollInterval":"0.05s"}}"""),
            { Method: "DELETE" } => Json("{}"),
            { Uri: var u } when u.EndsWith("/sessions/s1") => Json(++polls < 2 ? """{"id":"s1","pollingConfig":{"pollInterval":"0.05s"}}""" : """{"id":"s1","mediaItemsSet":true}"""),
            { Uri: var u } when u.Contains("pageToken=next") => Json("""{"mediaItems":[{"type":"VIDEO","createTime":"2024-05-06T12:00:00Z","mediaFile":{"baseUrl":"https://lh3.googleusercontent.com/v","mimeType":"video/quicktime","filename":"clip.MOV"}}]}"""),
            { Uri: var u } when u.Contains("/mediaItems") => Json("""{"nextPageToken":"next","mediaItems":[{"type":"PHOTO","createTime":"2024-05-06T12:00:00Z","mediaFile":{"baseUrl":"https://lh3.googleusercontent.com/p","mimeType":"image/heic","filename":"IMG.HEIC"}}]}"""),
            { Uri: "https://lh3.googleusercontent.com/p=d" } => Data("photo", "image/jpeg"),
            { Uri: "https://lh3.googleusercontent.com/v=dv" } => Data("video", "video/mp4"),
            _ => Data("?", "text/plain", 404),
        });
        using var google = new GoogleFiles(_secrets, Sandbox, web);
        var opened = new List<Uri>();

        var results = await google.AddFromPhotosAsync(Client, url =>
        {
            opened.Add(url);
            if (url.Host == "accounts.google.com")
                Answer(url, "code=1");
        });

        Assert.Equal(["IMG.jpg", "clip.mp4"], results.Select(r => Path.GetFileName(r.Path)));
        Assert.Equal("https://photos.google.com/picker/s1/autoclose", opened[1].AbsoluteUri);
        Assert.Equal("rt", _secrets[Secret.GooglePhotosToken]);
        Assert.Contains(web.Requests, r => r is { Method: "DELETE" } && r.Uri.EndsWith("/sessions/s1"));
    }

    [Fact]
    public async Task Token_is_not_sent_to_other_sites()
    {
        var web = new RoutedWeb(request => request switch
        {
            { Uri: var u } when u.Contains("oauth2") => Json("""{"access_token":"at","scope":"https://www.googleapis.com/auth/photospicker.mediaitems.readonly"}"""),
            { Method: "POST" } => Json("""{"id":"s1","pickerUri":"https://photos.google.com/picker/s1","mediaItemsSet":true}"""),
            { Uri: var u } when u.Contains("/mediaItems") => Json("""{"mediaItems":[{"type":"PHOTO","mediaFile":{"baseUrl":"https://googleusercontent.com.evil.example/p","filename":"a.jpg"}}]}"""),
            _ => Json("{}"),
        });
        using var google = new GoogleFiles(_secrets, Sandbox, web);

        var results = await google.AddFromPhotosAsync(Client, url => { if (url.Host == "accounts.google.com") Answer(url, "code=1"); });

        Assert.Equal(ImportStatus.Failed, Assert.Single(results).Status);
        Assert.DoesNotContain(web.Requests, r => r.Uri.Contains("evil"));
    }

    [Fact]
    public async Task Expired_photos_sign_in_opens_the_browser_again()
    {
        _secrets[Secret.GooglePhotosToken] = "old";
        var tokens = 0;
        var web = new RoutedWeb(request => request switch
        {
            { Uri: var u } when u.Contains("oauth2") => ++tokens == 1 ? Json("""{"error":"invalid_grant"}""", 400)
                : Json("""{"access_token":"at","refresh_token":"new","scope":"https://www.googleapis.com/auth/photospicker.mediaitems.readonly"}"""),
            _ => Json("""{"error":{"message":"API disabled"}}""", 403),
        });
        using var google = new GoogleFiles(_secrets, Sandbox, web);

        var error = await Assert.ThrowsAsync<ServiceException>(() => google.AddFromPhotosAsync(Client, url => Answer(url, "code=1")));

        Assert.Contains("API disabled", error.Message);
        Assert.Equal("new", _secrets[Secret.GooglePhotosToken]);
    }

    [Fact]
    public async Task Disconnecting_photos_revokes_the_saved_sign_in()
    {
        _secrets[Secret.GooglePhotosToken] = "old";
        var web = new RoutedWeb(_ => Json("{}"));
        using var google = new GoogleFiles(_secrets, Sandbox, web);

        Assert.True(google.IsPhotosConnected);
        Assert.True(await google.DisconnectPhotosAsync());

        Assert.False(google.IsPhotosConnected);
        Assert.Equal([("POST", "https://oauth2.googleapis.com/revoke")], web.Requests);
    }

    private static Dictionary<string, string> Answer(Uri url, string answer)
    {
        var asked = url.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => WebUtility.UrlDecode(p[1]));
        _ = Task.Run(async () =>
        {
            using var browser = new HttpClient();
            await browser.GetStringAsync($"{asked["redirect_uri"]}/?state={asked["state"]}&{answer}");
        });
        return asked;
    }

    private static HttpResponseMessage Json(string text, int status = 200) => Data(text, "application/json", status);

    private static HttpResponseMessage Data(string text, string type, int status = 200) =>
        new((HttpStatusCode)status) { Content = new StringContent(text, System.Text.Encoding.UTF8, type) };

    private sealed class RoutedWeb(Func<(string Method, string Uri), HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<(string Method, string Uri)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Method.Method, request.RequestUri!.AbsoluteUri));
            return Task.FromResult(answer(Requests[^1]));
        }
    }
}

public sealed class EditToolsTests : TempFolderTest
{
    [Fact]
    public void Sliders_change_their_own_part_of_the_photo()
    {
        Assert.True(Gray(60, new PhotoEdit { Shadows = 60 }) > 80);
        Assert.InRange(Gray(230, new PhotoEdit { Shadows = 60 }), 230, 233);
        Assert.True(Gray(200, new PhotoEdit { Highlights = -60 }) < 185);
        Assert.InRange(Gray(25, new PhotoEdit { Highlights = -60 }), 23, 25);
        Assert.True(Gray(100, new PhotoEdit { Exposure = 50 }) > 150);
        var magenta = Adjust(Solid(120, 120, 120), new PhotoEdit { Tint = 80 }).Pixels;
        Assert.True(magenta[1] < 120 && magenta[0] > 120 && magenta[2] > 120);
    }

    [Fact]
    public void Tone_curves_never_reverse_brightness()
    {
        foreach (var value in new[] { -100.0, 100 })
        {
            foreach (var edit in new[] { new PhotoEdit { Shadows = value }, new PhotoEdit { Highlights = value }, new PhotoEdit { Shadows = value, Highlights = -value } })
            {
                var levels = Enumerable.Range(0, 256).Select(i => Gray((byte)i, edit)).ToList();
                Assert.Equal(levels.Order(), levels);
            }
        }
    }

    [Fact]
    public void Vignette_follows_the_crop()
    {
        var crop = new CropRect(0.5, 0, 0.5, 1);
        var image = Solid(200, 200, 200, 200, 100);
        var target = new byte[image.Pixels.Length];

        PhotoEditor.Adjust(image, target, new PhotoEdit { Vignette = 100 }, crop);

        int At(int x, int y) => target[(y * 200 + x) * 4];
        Assert.Equal(200, At(150, 50));
        Assert.True(At(199, 0) < 80 && At(101, 99) < 80);
    }

    [Fact]
    public void Sharpness_acts_on_edges_only()
    {
        var image = Solid(100, 100, 100, 40, 10);
        for (var i = 0; i < 400; i++)
            if (i % 40 >= 20)
                image.Pixels[i * 4] = image.Pixels[i * 4 + 1] = image.Pixels[i * 4 + 2] = 160;

        var sharp = Adjust(image, new PhotoEdit { Sharpness = 100 }).Pixels;
        var soft = Adjust(image, new PhotoEdit { Sharpness = -100 }).Pixels;

        Assert.Equal((100, 160), (sharp[5 * 4], sharp[35 * 4]));
        Assert.True(sharp[19 * 4] < 95 && sharp[20 * 4] > 165);
        Assert.True(soft[19 * 4] > 105 && soft[20 * 4] < 155);
    }

    [Fact]
    public void Auto_tone_stretches_a_dull_photo_and_spares_a_good_one()
    {
        var dull = new PixelImage(141, 1, [.. Enumerable.Range(60, 141).SelectMany(i => new[] { (byte)i, (byte)i, (byte)i, (byte)255 })]);
        var good = new PixelImage(256, 1, [.. Enumerable.Range(0, 256).SelectMany(i => new[] { (byte)i, (byte)i, (byte)i, (byte)255 })]);

        var bright = Adjust(dull, new PhotoEdit { Auto = AutoTone.Find(dull) }).Pixels;
        var same = Adjust(good, new PhotoEdit { Auto = AutoTone.Find(good) }).Pixels;

        Assert.True(bright[0] < dull.Pixels[0] - 15 && bright[^2] > dull.Pixels[^2] + 20);
        Assert.InRange(same[128 * 4], 118, 145);
        Assert.Equal(dull.Pixels, Adjust(dull, new PhotoEdit { Auto = AutoTone.Find(dull), AutoIntensity = 0 }).Pixels);
    }

    [Fact]
    public void Filters_obey_their_intensity()
    {
        var image = Solid(40, 120, 200);
        foreach (var filter in PhotoFilter.All)
        {
            Assert.Equal(image.Pixels, Adjust(image, new PhotoEdit { Filter = filter, FilterIntensity = 0 }).Pixels);
            Assert.NotEqual(image.Pixels, Adjust(image, new PhotoEdit { Filter = filter }).Pixels);
        }
        var mono = Adjust(image, new PhotoEdit { Filter = PhotoFilter.All.Single(f => f.Name == "Ч/б") }).Pixels;
        Assert.True(mono[0] == mono[1] && mono[1] == mono[2]);
    }

    [Theory]
    [InlineData(300, 200, 10)]
    [InlineData(200, 300, -45)]
    [InlineData(300, 200, 45)]
    public void Straightening_leaves_no_empty_corners(int width, int height, double angle)
    {
        var tilted = PhotoEditor.Transform(Solid(10, 20, 30, width, height), new PhotoEdit { Straighten = angle }, CropRect.Full);

        Assert.Equal((width, height), (tilted.Width, tilted.Height));
        Assert.All(Enumerable.Range(0, width * height), i => Assert.Equal(30, tilted.Pixels[i * 4 + 2]));
        // At this angle the corner of the frame touches the edge of the photo, and not further.
        var corners = new[] { new PhotoPoint(0, 0), new(1, 0), new(0, 1), new(1, 1) }
            .Select(p => PhotoEditor.ToSource(new PhotoEdit { Straighten = angle }, p, width, height)).SelectMany(p => new[] { p.X, 1 - p.X, p.Y, 1 - p.Y }).ToList();
        Assert.Equal(0, corners.Min(), 6);
    }

    [Theory]
    [InlineData("")]
    [InlineData("R")]
    [InlineData("LM")]
    [InlineData("MRR")]
    [InlineData("SRM")]
    [InlineData("MSL")]
    public void A_point_is_traced_back_to_the_source(string steps)
    {
        var image = Solid(0, 0, 0, 120, 80);
        for (var y = 20; y < 30; y++)
            for (var x = 70; x < 80; x++)
                image.Pixels[(y * 120 + x) * 4] = 255;
        var edit = steps.Aggregate(new PhotoEdit(), (e, s) => s switch
        {
            'R' => e.RotateRight(), 'L' => e.RotateLeft(), 'M' => e.Mirror(), _ => e with { Straighten = 12 },
        });

        var turned = PhotoEditor.Transform(image, edit, CropRect.Full);

        var lit = Enumerable.Range(0, turned.Width * turned.Height).Where(i => turned.Pixels[i * 4] > 128).ToList();
        var center = new PhotoPoint(lit.Average(i => i % turned.Width + 0.5) / turned.Width, lit.Average(i => i / turned.Width + 0.5) / turned.Height);
        var source = PhotoEditor.ToSource(edit, center, 120, 80);
        Assert.Equal(75 / 120.0, source.X, 2);
        Assert.Equal(25 / 80.0, source.Y, 2);
    }

    [Fact]
    public void Translucent_line_is_even_where_it_crosses_itself()
    {
        var image = Solid(0, 0, 0, 100, 100);
        var stroke = new PhotoStroke([new(0.1, 0.5), new(0.9, 0.5), new(0.5, 0.5), new(0.5, 0.1)], 0.1, 0x80FFFFFF);

        PhotoDrawing.Draw(image, [stroke], 100, 100, 0, 0);

        int At(int x, int y) => image.Pixels[(y * 100 + x) * 4];
        Assert.Equal(At(20, 50), At(50, 50));
        Assert.InRange(At(50, 50), 126, 130);
        Assert.Equal(0, At(20, 60));
    }

    [Fact]
    public void Eraser_finds_the_topmost_line()
    {
        PhotoStroke Line(double y) => new([new(0.1, y), new(0.9, y)], 0.02, 0xFF000000);

        Assert.Equal(1, PhotoDrawing.FindStroke([Line(0.5), Line(0.51)], new(0.5, 0.505), 1.5, 0.01));
        Assert.Equal(-1, PhotoDrawing.FindStroke([Line(0.5)], new(0.5, 0.6), 1.5, 0.01));
        foreach (var shape in Enum.GetValues<PhotoShape>())
            Assert.Contains(PhotoDrawing.Outline(shape, new(0.2, 0.3), new(0.8, 0.7), 1.5), p => Math.Abs(p.X - 0.8) < 0.01);
    }

    [Fact]
    public void Background_changes_and_the_subject_stays()
    {
        var image = Noise(200, 100);
        var mask = new SubjectMask(4, [.. Enumerable.Range(0, 16).Select(i => (byte)(i % 4 < 2 ? 255 : 0))]);

        var blurred = PhotoBackground.Apply(image, mask, new BackgroundEdit(BackgroundMode.Blur, 50)).Pixels;
        var removed = PhotoBackground.Apply(image, mask, new BackgroundEdit(BackgroundMode.Remove)).Pixels;
        var replaced = PhotoBackground.Apply(image, mask, new BackgroundEdit(BackgroundMode.Replace, Color: 0xFF112233)).Pixels;

        int subject = (50 * 200 + 20) * 4, background = (50 * 200 + 180) * 4;
        foreach (var result in new[] { blurred, removed, replaced })
            Assert.Equal(image.Pixels[subject..(subject + 4)], result[subject..(subject + 4)]);
        Assert.InRange(blurred[background], 100, 155); // Noise averages out to gray.
        Assert.Equal(0, removed[background + 3]);
        Assert.Equal([0x33, 0x22, 0x11, 255], replaced[background..(background + 4)]);
    }

    [Fact]
    public async Task Saved_copy_matches_the_preview()
    {
        var item = await PhotoAsync(900, 600);
        await using var session = await EditSession.OpenAsync(Sandbox, item, 1600);
        session.SetSubject(new SubjectMask(2, [255, 0, 255, 0]));
        session.Commit(new PhotoEdit
        {
            Straighten = 7, Exposure = 15, Shadows = 30, Highlights = -20, Vignette = 50, Sharpness = 30, Tint = 10,
            Filter = PhotoFilter.All[4], Auto = AutoTone.Find(session.Original),
            Background = new BackgroundEdit(BackgroundMode.Blur, 40), Crop = new CropRect(0.2, 0.1, 0.6, 0.7),
        }.RotateRight().Mirror());

        var preview = new PreviewRenderer().Render(session.Current);
        var saved = await PhotoCodec.DecodeAsync(await session.SaveAsync((_, _) => throw new InvalidOperationException()), null);

        Assert.Equal(session.ResultSize, (saved.Width, saved.Height));
        var expected = PhotoEditor.Transform(preview, new PhotoEdit(), session.Edit.Crop);
        var difference = Enumerable.Range(0, expected.Pixels.Length).Average(i => Math.Abs(expected.Pixels[i] - saved.Pixels[i]));
        Assert.True(difference < 3, $"Средняя разница {difference:0.0}");
    }

    [Fact]
    public async Task Every_step_can_be_undone_including_ai()
    {
        var item = await PhotoAsync(300, 200);
        var before = File.ReadAllBytes(item.Path);
        var session = await EditSession.OpenAsync(Sandbox, item, 100);
        session.Commit(session.Edit with { Brightness = 10 }, "Brightness");
        session.Commit(session.Edit with { Brightness = 30 }, "Brightness");
        session.Commit(session.Edit with { Contrast = 5 }, "Contrast");

        await session.ApplyAsync((image, _) => Task.FromResult(new PixelImage(600, 400, [.. Enumerable.Repeat((byte)255, 600 * 400 * 4)])));

        Assert.Equal((600, 400), session.ResultSize);
        Assert.Equal(30, session.Edit.Brightness);
        Assert.Equal(100, session.Current.Base.Preview.Width);
        var saved = await PhotoCodec.DecodeAsync(await session.SaveAsync((_, _) => throw new InvalidOperationException()), null);
        Assert.Equal((600, 400), (saved.Width, saved.Height));
        session.Undo();
        Assert.Equal((300, 200), session.ResultSize);
        session.Undo();
        Assert.Equal((30, 0), (session.Edit.Brightness, session.Edit.Contrast));
        session.Undo();
        Assert.False(session.CanUndo || session.IsChanged);
        session.Redo();
        session.Reset();
        Assert.False(session.CanRedo || session.IsChanged);
        session.Undo();
        Assert.Equal(30, session.Edit.Brightness);
        await session.DisposeAsync();
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(Sandbox.Root, ".tmp")));
        Assert.Equal(before, File.ReadAllBytes(item.Path));
    }

    [Fact]
    public async Task Found_subject_is_not_an_edit_and_survives_undo()
    {
        await using var session = await EditSession.OpenAsync(Sandbox, await PhotoAsync(300, 200), 100);
        session.Commit(session.Edit with { Brightness = 10 });

        session.SetSubject(new SubjectMask(1, [255]));
        session.Commit(session.Edit with { Background = new BackgroundEdit(BackgroundMode.Blur) });
        session.Undo();
        session.Undo();

        Assert.False(session.IsChanged);
        Assert.NotNull(session.Current.Base.Subject);
    }

    [Fact]
    public async Task Redrawn_photo_forgets_the_old_subject()
    {
        await using var session = await EditSession.OpenAsync(Sandbox, await PhotoAsync(300, 200), 100);
        session.SetSubject(new SubjectMask(1, [255]));
        session.Commit(session.Edit with { Brightness = 10, Background = new BackgroundEdit(BackgroundMode.Remove) });

        await session.ApplyAsync((image, _) => Task.FromResult(image));
        Assert.NotNull(session.Current.Base.Subject);
        await session.ApplyAsync((image, _) => Task.FromResult(image), redrawn: true);

        Assert.Null(session.Current.Base.Subject);
        Assert.Equal((10, null), (session.Edit.Brightness, session.Edit.Background));
        session.Undo();
        Assert.NotNull(session.Edit.Background);
    }

    [Fact]
    public void Preview_keeps_up_with_a_slider()
    {
        // A shared build server is slower than any computer the limit is meant for, and its speed changes from run to run.
        Assert.SkipWhen(Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true", "Скорость проверяется только на своём компьютере");

        var state = new EditState(new EditBase(Noise(1600, 1200), 1600, 1200), new PhotoEdit { Straighten = 5, Filter = PhotoFilter.All[0], Vignette = 30, Sharpness = 30 });
        var renderer = new PreviewRenderer();
        var buffer = renderer.Render(state).Pixels;

        var clock = Stopwatch.StartNew();
        for (var i = 1; i <= 5; i++)
            renderer.Render(state with { Edit = state.Edit with { Brightness = i } }, buffer);

        Assert.True(clock.ElapsedMilliseconds / 5 < 250, $"{clock.ElapsedMilliseconds / 5} мс на кадр");
    }

    private async Task<MediaItem> PhotoAsync(int width, int height)
    {
        Directory.CreateDirectory(Device);
        var (path, blank) = (Path.Combine(Device, "photo.jpg"), Path.Combine(Device, "blank.png"));
        await File.WriteAllBytesAsync(blank, Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg=="));
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < width * height; i++)
            (pixels[i * 4], pixels[i * 4 + 1], pixels[i * 4 + 2], pixels[i * 4 + 3]) =
                ((byte)(i % width * 255 / width), (byte)(i / width * 255 / height), (byte)(128 + 90 * Math.Sin(i % width / 25.0)), 255);
        await PhotoCodec.EncodeAsync(new PixelImage(width, height, pixels), blank, path, 95);
        return MediaItem.FromPath(path)!;
    }

    private static int Gray(byte value, PhotoEdit edit) => Adjust(Solid(value, value, value), edit).Pixels[1];

    private static PixelImage Adjust(PixelImage image, PhotoEdit edit)
    {
        var result = new byte[image.Pixels.Length];
        PhotoEditor.Adjust(image, result, edit);
        return image with { Pixels = result };
    }

    private static PixelImage Solid(byte blue, byte green, byte red, int width = 1, int height = 1) =>
        new(width, height, [.. Enumerable.Repeat(new[] { blue, green, red, (byte)255 }, width * height).SelectMany(p => p)]);

    private static PixelImage Noise(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        new Random(1).NextBytes(pixels);
        for (var i = 3; i < pixels.Length; i += 4)
            pixels[i] = 255;
        return new PixelImage(width, height, pixels);
    }
}
