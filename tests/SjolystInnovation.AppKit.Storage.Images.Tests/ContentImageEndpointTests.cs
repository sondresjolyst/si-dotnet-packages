using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace SjolystInnovation.AppKit.Storage.Images.Tests;

public class ContentImageEndpointTests
{
    private const string Base = "/api/content-images";

    private static MultipartFormDataContent Form(byte[] file, string name = "photo.png")
    {
        var content = new ByteArrayContent(file);
        // The claimed type is ignored. The type comes from the bytes.
        content.Headers.ContentType = new MediaTypeHeaderValue("image/svg+xml");
        return new MultipartFormDataContent { { content, "file", name } };
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonElement.Parse(await response.Content.ReadAsStringAsync());

    private static async Task<string> UploadAsync(TestApp app, byte[] file, string name = "photo.png")
    {
        var response = await app.SendAsync(HttpMethod.Post, Base, Form(file, name));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await JsonAsync(response)).GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task An_upload_stores_the_file_the_row_the_dimensions_and_the_renditions()
    {
        await using var app = await TestApp.StartAsync();

        var response = await app.SendAsync(HttpMethod.Post, Base, Form(TestImages.Png(1600, 900), "C:\\fakepath\\Bilde ø.png"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await JsonAsync(response);
        var id = body.GetProperty("id").GetString()!;
        Assert.Equal(32, id.Length);
        Assert.Equal($"/content-images/{id}", body.GetProperty("url").GetString());
        var image = await app.WithDbAsync(db => db.Set<ContentImage>().Include(i => i.Variants).SingleAsync());
        Assert.Equal("Bilde ø.png", image.FileName);
        Assert.Equal("image/png", image.ContentType);
        Assert.Equal((1600, 900), (image.Width, image.Height));
        Assert.Equal("u1", image.UploadedByUserId);
        Assert.EndsWith(".png", image.StoredPath, StringComparison.Ordinal);
        Assert.Equal([384, 640, 768, 1024, 1366, 1600], image.Variants.Select(v => v.Width).Order());
        Assert.Equal(7, app.Files().Length);
    }

    [Fact]
    public async Task The_public_base_sets_the_url_in_the_answer()
    {
        await using var app = await TestApp.StartAsync(o => o.PublicBase = "/bilder/");

        var response = await app.SendAsync(HttpMethod.Post, Base, Form(TestImages.Png(10, 10)));

        var body = await JsonAsync(response);
        Assert.Equal($"/bilder/{body.GetProperty("id").GetString()}", body.GetProperty("url").GetString());
    }

    [Theory]
    [InlineData("pdf")]
    [InlineData("empty")]
    [InlineData("svg")]
    [InlineData("avif")]
    [InlineData("undecodable")]
    public async Task A_refused_upload_answers_a_validation_problem_and_stores_nothing(string kind)
    {
        await using var app = await TestApp.StartAsync();
        byte[] file = kind switch
        {
            "pdf" => [.. "%PDF-1.4"u8],
            "empty" => [],
            "avif" => [0, 0, 0, 0x1C, .. "ftypavif"u8, 0, 0, 0, 0, .. "avifmif1miaf"u8, 0, 0, 0, 0],
            "undecodable" => TestImages.BrokenPng(),
            _ => [.. "<svg xmlns=\"http://www.w3.org/2000/svg\"/>"u8],
        };
        var expected = kind switch
        {
            "empty" => "Uploaded file is empty.",
            "undecodable" => "The image could not be read.",
            _ => "Only PNG, JPEG, WebP, or GIF files are accepted.",
        };

        var response = await app.SendAsync(HttpMethod.Post, Base, Form(file));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await JsonAsync(response);
        Assert.Equal(expected, body.GetProperty("title").GetString());
        Assert.Equal(expected, body.GetProperty("errors").GetProperty("file")[0].GetString());
        Assert.Empty(app.Files());
        Assert.Equal(0, await app.WithDbAsync(db => db.Set<ContentImage>().CountAsync()));
    }

    [Fact]
    public async Task An_upload_over_the_limit_is_refused()
    {
        await using var app = await TestApp.StartAsync(storage: new() { ["Storage:MaxImageBytes"] = "1048576" });
        var big = new byte[1024 * 1024 + 1];
        TestImages.Png(1, 1).CopyTo(big, 0);

        var response = await app.SendAsync(HttpMethod.Post, Base, Form(big));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("The file exceeds the 1 MB limit.", (await JsonAsync(response)).GetProperty("title").GetString());
    }

    [Fact]
    public async Task Uploading_and_deleting_require_the_policy()
    {
        await using var app = await TestApp.StartAsync(o => o.Policy = "Owner");
        var id = await app.SeedAsync(TestImages.Png(10, 10), ".png", "image/png");

        Assert.Equal(HttpStatusCode.Unauthorized, (await app.SendAsync(HttpMethod.Post, Base, Form(TestImages.Png(10, 10)), roles: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Post, Base, Form(TestImages.Png(10, 10)), roles: "Admin")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.SendAsync(HttpMethod.Delete, $"{Base}/{id}", roles: null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await app.SendAsync(HttpMethod.Delete, $"{Base}/{id}", roles: "Admin")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.SendAsync(HttpMethod.Post, Base, Form(TestImages.Png(10, 10)), roles: "Owner")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await app.SendAsync(HttpMethod.Delete, $"{Base}/{id}", roles: "Owner")).StatusCode);
    }

    [Fact]
    public async Task A_browser_that_accepts_webp_gets_the_smallest_rendition_at_least_as_wide_as_asked()
    {
        await using var app = await TestApp.StartAsync();
        var id = await UploadAsync(app, TestImages.Png(1600, 900));

        var response = await app.SendAsync(HttpMethod.Get, $"{Base}/{id}?w=700", roles: null, accept: "image/avif,image/webp,image/*");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/webp", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("public, max-age=31536000, immutable", response.Headers.CacheControl!.ToString());
        Assert.Equal("Accept", string.Join(",", response.Headers.Vary));
        Assert.Equal("nosniff", string.Join(",", response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal(768, TestImages.SizeOf(await response.Content.ReadAsByteArrayAsync()).Width);
    }

    [Theory]
    [InlineData("", 1600)]
    [InlineData("?w=5000", 1600)]
    [InlineData("?w=1", 384)]
    [InlineData("?w=640", 640)]
    public async Task The_narrowest_rendition_at_least_w_wide_is_served_or_else_the_widest(string query, int width)
    {
        await using var app = await TestApp.StartAsync();
        var id = await UploadAsync(app, TestImages.Png(1600, 900));

        var response = await app.SendAsync(HttpMethod.Get, $"{Base}/{id}{query}", roles: null, accept: "image/webp");

        Assert.Equal(width, TestImages.SizeOf(await response.Content.ReadAsByteArrayAsync()).Width);
    }

    [Fact]
    public async Task Any_other_browser_gets_the_original()
    {
        await using var app = await TestApp.StartAsync();
        var png = TestImages.Png(300, 200);
        var id = await UploadAsync(app, png);

        var response = await app.SendAsync(HttpMethod.Get, $"{Base}/{id}", roles: null, accept: "image/png,image/*");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/png", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("public, max-age=31536000, immutable", response.Headers.CacheControl!.ToString());
        Assert.Equal("Accept", string.Join(",", response.Headers.Vary));
        Assert.Equal(png, await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task An_unknown_image_or_a_missing_file_answers_not_found()
    {
        await using var app = await TestApp.StartAsync();
        var id = await app.SeedAsync(TestImages.Png(10, 10), ".png", "image/png");
        File.Delete(Path.Combine(app.Root, app.Files()[0]));

        Assert.Equal(HttpStatusCode.NotFound, (await app.SendAsync(HttpMethod.Get, $"{Base}/missing", roles: null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.SendAsync(HttpMethod.Get, $"{Base}/{id}", roles: null)).StatusCode);
    }

    [Fact]
    public async Task An_older_image_gets_its_renditions_on_the_first_webp_request()
    {
        await using var app = await TestApp.StartAsync();
        var id = await app.SeedAsync(TestImages.Jpeg(1000, 500), ".jpg", "image/jpeg");

        var response = await app.SendAsync(HttpMethod.Get, $"{Base}/{id}", roles: null, accept: "image/webp");

        Assert.Equal("image/webp", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("public, max-age=31536000, immutable", response.Headers.CacheControl!.ToString());
        var widths = await app.WithDbAsync(db => db.Set<ContentImageVariant>().Select(v => v.Width).OrderBy(w => w).ToListAsync());
        Assert.Equal([384, 640, 768, 1000], widths);
        Assert.Equal(0, app.Backfill.LockCount);
    }

    [Fact]
    public async Task An_image_that_will_not_decode_serves_the_original_briefly_and_is_not_decoded_again()
    {
        await using var app = await TestApp.StartAsync();
        var broken = TestImages.BrokenPng();
        var id = await app.SeedAsync(broken, ".png", "image/png");

        var first = await app.SendAsync(HttpMethod.Get, $"{Base}/{id}", roles: null, accept: "image/webp");
        var attempts = app.Processor.DecodeAttempts;
        var second = await app.SendAsync(HttpMethod.Get, $"{Base}/{id}", roles: null, accept: "image/webp");

        foreach (var response in new[] { first, second })
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("image/png", response.Content.Headers.ContentType!.MediaType);
            Assert.Equal("public, max-age=3600", response.Headers.CacheControl!.ToString());
            Assert.Equal(broken, await response.Content.ReadAsByteArrayAsync());
        }
        Assert.Equal(1, attempts);
        Assert.Equal(1, app.Processor.DecodeAttempts);
        Assert.True(app.Backfill.HasFailed(id));
        Assert.Equal(0, app.Backfill.LockCount);
    }

    [Fact]
    public async Task Concurrent_requests_backfill_an_image_once()
    {
        await using var app = await TestApp.StartAsync(file: true);
        var id = await app.SeedAsync(TestImages.Png(800, 400), ".png", "image/png");

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => app.SendAsync(HttpMethod.Get, $"{Base}/{id}", roles: null, accept: "image/webp")));

        Assert.All(responses, r => Assert.Equal("image/webp", r.Content.Headers.ContentType!.MediaType));
        Assert.Equal(1, app.Processor.DecodeAttempts);
        Assert.Equal(4, await app.WithDbAsync(db => db.Set<ContentImageVariant>().CountAsync()));
        Assert.Equal(0, app.Backfill.LockCount);
    }

    private static async Task<string> DeleteRenditionAsync(TestApp app, int width)
    {
        var path = await app.WithDbAsync(db => db.Set<ContentImageVariant>().Where(v => v.Width == width).Select(v => v.StoredPath).SingleAsync());
        File.Delete(Path.Combine(app.Root, path));
        return path;
    }

    [Theory]
    [InlineData("", "image/webp")]
    [InlineData(".webp", null)]
    public async Task A_rendition_whose_file_is_gone_is_written_again_and_served(string suffix, string? accept)
    {
        await using var app = await TestApp.StartAsync();
        var id = await UploadAsync(app, TestImages.Png(1600, 900));
        var files = app.Files().Length;
        var kept = await app.WithDbAsync(db => db.Set<ContentImageVariant>().Where(v => v.Width != 768).Select(v => v.StoredPath).ToListAsync());
        var lost = await DeleteRenditionAsync(app, 768);
        var attempts = app.Processor.DecodeAttempts;

        var first = await app.SendAsync(HttpMethod.Get, $"{Base}/{id}{suffix}?w=700", roles: null, accept: accept);
        var second = await app.SendAsync(HttpMethod.Get, $"{Base}/{id}{suffix}?w=700", roles: null, accept: accept);

        foreach (var response in new[] { first, second })
        {
            Assert.Equal("image/webp", response.Content.Headers.ContentType!.MediaType);
            Assert.Equal("public, max-age=31536000, immutable", response.Headers.CacheControl!.ToString());
            Assert.Equal(768, TestImages.SizeOf(await response.Content.ReadAsByteArrayAsync()).Width);
        }
        Assert.Equal(attempts + 1, app.Processor.DecodeAttempts);
        var paths = await app.WithDbAsync(db => db.Set<ContentImageVariant>().Select(v => v.StoredPath).ToListAsync());
        Assert.Equal(6, paths.Count);
        Assert.DoesNotContain(lost, paths);
        Assert.All(kept, p => Assert.Contains(p, paths));
        Assert.All(paths, p => Assert.True(File.Exists(Path.Combine(app.Root, p))));
        Assert.Equal(files, app.Files().Length);
        Assert.Equal(0, app.Backfill.LockCount);
    }

    [Fact]
    public async Task Concurrent_requests_write_a_lost_rendition_once()
    {
        await using var app = await TestApp.StartAsync(file: true);
        var id = await UploadAsync(app, TestImages.Png(1600, 900));
        var files = app.Files().Length;
        await DeleteRenditionAsync(app, 768);
        var attempts = app.Processor.DecodeAttempts;

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => app.SendAsync(HttpMethod.Get, $"{Base}/{id}?w=700", roles: null, accept: "image/webp")));

        foreach (var response in responses)
            Assert.Equal(768, TestImages.SizeOf(await response.Content.ReadAsByteArrayAsync()).Width);
        Assert.Equal(attempts + 1, app.Processor.DecodeAttempts);
        Assert.Equal(files, app.Files().Length);
        Assert.Equal(0, app.Backfill.LockCount);
    }

    [Fact]
    public async Task A_lost_rendition_of_a_width_no_longer_made_is_dropped_and_the_width_now_made_is_written()
    {
        await using var app = await TestApp.StartAsync();
        var id = await UploadAsync(app, TestImages.Png(1600, 900));
        await DeleteRenditionAsync(app, 1366);
        await app.WithDbAsync(db => db.Set<ContentImageVariant>().Where(v => v.Width == 1366).ExecuteUpdateAsync(u => u.SetProperty(v => v.Width, 1300)));
        var files = app.Files().Length;

        var first = await app.SendAsync(HttpMethod.Get, $"{Base}/{id}?w=1300", roles: null, accept: "image/webp");
        var attempts = app.Processor.DecodeAttempts;
        var second = await app.SendAsync(HttpMethod.Get, $"{Base}/{id}?w=1300", roles: null, accept: "image/webp");

        foreach (var response in new[] { first, second })
        {
            Assert.Equal("public, max-age=31536000, immutable", response.Headers.CacheControl!.ToString());
            Assert.Equal(1366, TestImages.SizeOf(await response.Content.ReadAsByteArrayAsync()).Width);
        }
        Assert.Equal(attempts, app.Processor.DecodeAttempts);
        Assert.Equal([384, 640, 768, 1024, 1366, 1600], await app.WithDbAsync(db => db.Set<ContentImageVariant>().Select(v => v.Width).OrderBy(w => w).ToListAsync()));
        // The 1366 file was deleted to start with, and the heal writes it again.
        Assert.Equal(files + 1, app.Files().Length);
    }

    [Fact]
    public async Task While_a_lost_rendition_cannot_be_written_the_next_best_stands_in_briefly()
    {
        await using var app = await TestApp.StartAsync();
        var id = await UploadAsync(app, TestImages.Png(1600, 900));
        await DeleteRenditionAsync(app, 768);
        var original = await app.WithDbAsync(db => db.Set<ContentImage>().Select(i => i.StoredPath).SingleAsync());
        await File.WriteAllBytesAsync(Path.Combine(app.Root, original), TestImages.BrokenPng());

        var first = await app.SendAsync(HttpMethod.Get, $"{Base}/{id}?w=700", roles: null, accept: "image/webp");
        var attempts = app.Processor.DecodeAttempts;
        var second = await app.SendAsync(HttpMethod.Get, $"{Base}/{id}?w=700", roles: null, accept: "image/webp");

        foreach (var response in new[] { first, second })
        {
            Assert.Equal("image/webp", response.Content.Headers.ContentType!.MediaType);
            Assert.Equal("public, max-age=3600", response.Headers.CacheControl!.ToString());
            Assert.Equal(1024, TestImages.SizeOf(await response.Content.ReadAsByteArrayAsync()).Width);
        }
        Assert.Equal(attempts, app.Processor.DecodeAttempts);
        Assert.True(app.Backfill.HasFailed(id));
    }

    [Fact]
    public async Task The_webp_route_serves_a_rendition_without_an_accept_header_and_writes_missing_ones()
    {
        await using var app = await TestApp.StartAsync();
        var id = await app.SeedAsync(TestImages.Jpeg(1000, 500), ".jpg", "image/jpeg", 1000, 500);

        var response = await app.SendAsync(HttpMethod.Get, $"{Base}/{id}.webp", roles: null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/webp", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("public, max-age=31536000, immutable", response.Headers.CacheControl!.ToString());
        Assert.Equal("nosniff", string.Join(",", response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal(1000, TestImages.SizeOf(await response.Content.ReadAsByteArrayAsync()).Width);
        Assert.Equal(4, await app.WithDbAsync(db => db.Set<ContentImageVariant>().CountAsync()));

        // The id route and dimensions still resolve next to the webp route.
        var original = await app.SendAsync(HttpMethod.Get, $"{Base}/{id}", roles: null);
        Assert.Equal("image/jpeg", original.Content.Headers.ContentType!.MediaType);
        var dimensions = await JsonAsync(await app.SendAsync(HttpMethod.Get, $"{Base}/dimensions?ids={id}", roles: null));
        Assert.Equal(1000, dimensions[0].GetProperty("width").GetInt32());
    }

    [Theory]
    [InlineData("", 1600)]
    [InlineData("?w=700", 768)]
    [InlineData("?w=5000", 1600)]
    public async Task The_webp_route_picks_the_rendition_by_width(string query, int width)
    {
        await using var app = await TestApp.StartAsync();
        var id = await UploadAsync(app, TestImages.Png(1600, 900));

        var response = await app.SendAsync(HttpMethod.Get, $"{Base}/{id}.webp{query}", roles: null, accept: "image/png");

        Assert.Equal("image/webp", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal(width, TestImages.SizeOf(await response.Content.ReadAsByteArrayAsync()).Width);
    }

    [Fact]
    public async Task The_webp_route_serves_the_original_briefly_when_there_is_no_rendition()
    {
        await using var app = await TestApp.StartAsync();
        var broken = TestImages.BrokenPng();
        var id = await app.SeedAsync(broken, ".png", "image/png");

        var response = await app.SendAsync(HttpMethod.Get, $"{Base}/{id}.webp", roles: null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/png", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("public, max-age=3600", response.Headers.CacheControl!.ToString());
        Assert.Equal(broken, await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task The_webp_route_answers_not_found_for_an_unknown_image_or_a_missing_file()
    {
        await using var app = await TestApp.StartAsync();
        var id = await app.SeedAsync(TestImages.Png(10, 10), ".png", "image/png");
        File.Delete(Path.Combine(app.Root, app.Files()[0]));

        Assert.Equal(HttpStatusCode.NotFound, (await app.SendAsync(HttpMethod.Get, $"{Base}/missing.webp", roles: null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.SendAsync(HttpMethod.Get, $"{Base}/{id}.webp", roles: null)).StatusCode);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
            await Task.Delay(10, deadline.Token);
    }

    private static Task<List<string>> PathsAsync(TestApp app) =>
        app.WithDbAsync(db => db.Set<ContentImageVariant>().OrderBy(v => v.Width).Select(v => v.StoredPath).ToListAsync());

    private static async Task AssertStandInAsync(HttpResponseMessage response)
    {
        Assert.Equal("image/webp", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("public, max-age=3600", response.Headers.CacheControl!.ToString());
        Assert.Equal(1024, TestImages.SizeOf(await response.Content.ReadAsByteArrayAsync()).Width);
    }

    [Fact]
    public async Task A_rewrite_that_fails_to_write_is_not_tried_again_for_a_while()
    {
        await using var app = await TestApp.StartAsync(flaky: true);
        var id = await UploadAsync(app, TestImages.Png(1600, 900));
        await DeleteRenditionAsync(app, 768);
        var paths = await PathsAsync(app);
        var files = app.Files().Length;
        var attempts = app.Processor.DecodeAttempts;
        app.Flaky.FailWrites = true;

        var first = await app.SendAsync(HttpMethod.Get, $"{Base}/{id}?w=700", roles: null, accept: "image/webp");
        app.Flaky.FailWrites = false;
        var second = await app.SendAsync(HttpMethod.Get, $"{Base}/{id}.webp?w=700", roles: null);

        await AssertStandInAsync(first);
        await AssertStandInAsync(second);
        Assert.Equal(attempts + 1, app.Processor.DecodeAttempts);
        Assert.Equal(paths, await PathsAsync(app));
        Assert.Equal(files, app.Files().Length);
    }

    [Fact]
    public async Task A_failed_rewrite_is_tried_again_once_the_retry_window_has_passed()
    {
        await using var app = await TestApp.StartAsync(flaky: true);
        var id = await UploadAsync(app, TestImages.Png(1600, 900));
        await DeleteRenditionAsync(app, 768);
        var files = app.Files().Length;
        app.Flaky.FailWrites = true;
        await AssertStandInAsync(await app.SendAsync(HttpMethod.Get, $"{Base}/{id}?w=700", roles: null, accept: "image/webp"));
        app.Flaky.FailWrites = false;
        var attempts = app.Processor.DecodeAttempts;

        app.Time.Advance(VariantBackfill.HealRetryAfter - TimeSpan.FromSeconds(1));
        await AssertStandInAsync(await app.SendAsync(HttpMethod.Get, $"{Base}/{id}?w=700", roles: null, accept: "image/webp"));
        Assert.Equal(attempts, app.Processor.DecodeAttempts);

        app.Time.Advance(TimeSpan.FromSeconds(1));
        var healed = await app.SendAsync(HttpMethod.Get, $"{Base}/{id}?w=700", roles: null, accept: "image/webp");

        Assert.Equal("public, max-age=31536000, immutable", healed.Headers.CacheControl!.ToString());
        Assert.Equal(768, TestImages.SizeOf(await healed.Content.ReadAsByteArrayAsync()).Width);
        Assert.Equal(attempts + 1, app.Processor.DecodeAttempts);
        Assert.Equal(files + 1, app.Files().Length);
    }

    [Fact]
    public async Task Requests_that_waited_for_a_failed_rewrite_do_not_try_it_again()
    {
        await using var app = await TestApp.StartAsync(file: true, flaky: true);
        var id = await UploadAsync(app, TestImages.Png(1600, 900));
        await DeleteRenditionAsync(app, 768);
        var attempts = app.Processor.DecodeAttempts;
        app.Flaky.FailWrites = true;
        var hold = app.Flaky.HoldWrites();

        var first = app.SendAsync(HttpMethod.Get, $"{Base}/{id}?w=700", roles: null, accept: "image/webp");
        await app.Flaky.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var waiting = Enumerable.Range(0, 3).Select(_ => app.SendAsync(HttpMethod.Get, $"{Base}/{id}?w=700", roles: null, accept: "image/webp")).ToList();
        await WaitUntilAsync(() => app.Backfill.UsersOf(id) == 4);
        hold.SetResult();

        foreach (var response in await Task.WhenAll(waiting.Prepend(first)))
            await AssertStandInAsync(response);
        Assert.Equal(attempts + 1, app.Processor.DecodeAttempts);
    }

    [Fact]
    public async Task While_a_failed_rewrite_is_remembered_the_stand_in_does_not_wait_for_the_lock()
    {
        await using var app = await TestApp.StartAsync(flaky: true);
        var id = await UploadAsync(app, TestImages.Png(1600, 900));
        await DeleteRenditionAsync(app, 768);
        app.Flaky.FailWrites = true;
        await AssertStandInAsync(await app.SendAsync(HttpMethod.Get, $"{Base}/{id}?w=700", roles: null, accept: "image/webp"));
        // Another request holds the lock.
        using var held = await app.Backfill.LockAsync(id, CancellationToken.None);

        var response = await app.SendAsync(HttpMethod.Get, $"{Base}/{id}?w=700", roles: null, accept: "image/webp").WaitAsync(TimeSpan.FromSeconds(10));

        await AssertStandInAsync(response);
    }

    [Fact(Timeout = 60_000)]
    public async Task A_request_that_goes_away_while_waiting_for_a_decode_leaves_nothing_remembered()
    {
        await using var app = await TestApp.StartAsync();
        var id = await UploadAsync(app, TestImages.Png(1600, 900));
        await DeleteRenditionAsync(app, 768);
        var files = app.Files().Length;
        var attempts = app.Processor.DecodeAttempts;
        // Other images take both decode slots.
        var busy = new[] { await app.Processor.WaitForDecodeSlotAsync(0, CancellationToken.None), await app.Processor.WaitForDecodeSlotAsync(0, CancellationToken.None) };
        using var abort = new CancellationTokenSource();

        var request = app.Client.GetAsync($"{Base}/{id}.webp?w=700", abort.Token);
        await WaitUntilAsync(() => app.Processor.DecodeWaiters == 1);
        await abort.CancelAsync();
        Exception? outcome;
        try
        {
            outcome = await Record.ExceptionAsync(() => request.WaitAsync(TimeSpan.FromSeconds(10)));
            await WaitUntilAsync(() => app.Backfill.UsersOf(id) == 0);
        }
        finally
        {
            foreach (var slot in busy)
                slot.Dispose();
        }

        Assert.IsAssignableFrom<OperationCanceledException>(outcome);
        Assert.False(app.Backfill.HealFailedRecently(id));
        Assert.Equal(attempts, app.Processor.DecodeAttempts);
        Assert.Equal(files, app.Files().Length);
        var response = await app.SendAsync(HttpMethod.Get, $"{Base}/{id}.webp?w=700", roles: null);
        Assert.Equal("public, max-age=31536000, immutable", response.Headers.CacheControl!.ToString());
        Assert.Equal(768, TestImages.SizeOf(await response.Content.ReadAsByteArrayAsync()).Width);
    }

    [Fact(Timeout = 60_000)]
    public async Task A_lost_rendition_wider_than_the_memory_limit_now_allows_is_replaced_by_the_narrower_ones_that_fit()
    {
        // An image stored with a rendition at its full 1170 px, which the memory limit now caps narrower.
        await using var app = await TestApp.StartAsync();
        var id = await app.SeedAsync(TestImages.Png(1170, 7000), ".png", "image/png", 1170, 7000);
        var kept = $"{Guid.NewGuid():N}.webp";
        await File.WriteAllBytesAsync(Path.Combine(app.Root, kept), TestImages.Webp(384, 2297));
        await app.WithDbAsync(async db =>
        {
            db.AddRange(
                new ContentImageVariant { ContentImageId = id, Width = 384, StoredPath = kept, SizeBytes = 1 },
                new ContentImageVariant { ContentImageId = id, Width = 1170, StoredPath = "gone.webp", SizeBytes = 1 });
            return await db.SaveChangesAsync();
        });

        var response = await app.SendAsync(HttpMethod.Get, $"{Base}/{id}.webp?w=1170", roles: null).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal("image/webp", response.Content.Headers.ContentType!.MediaType);
        Assert.False(app.Backfill.HasFailed(id));
        Assert.False(app.Backfill.HealFailedRecently(id));
        var stored = await app.WithDbAsync(db => db.Set<ContentImage>().Where(i => i.Id == id).Select(i => i.StoredPath).SingleAsync());
        var cap = (await app.Processor.PlanAsync(stored, CancellationToken.None)).MaxRenditionWidth;
        Assert.InRange(cap, 769, 1169);
        // The 1170 row goes, and the configured widths below the new widest one come with it.
        var rows = await app.WithDbAsync(db => db.Set<ContentImageVariant>().Where(v => v.ContentImageId == id).OrderBy(v => v.Width).ToListAsync());
        Assert.Equal([384, 640, 768, cap], rows.Select(r => r.Width));
        Assert.All(rows, r => Assert.True(File.Exists(Path.Combine(app.Root, r.StoredPath)), $"The {r.Width} px file is missing."));
    }

    [Fact(Timeout = 60_000)]
    public async Task A_first_request_waits_until_its_decode_fits_in_the_memory_total()
    {
        await using var app = await TestApp.StartAsync();
        var id = await UploadAsync(app, TestImages.Png(1600, 900));
        await DeleteRenditionAsync(app, 768);
        // Another decode holds all of the total but one byte, and a decode slot is still free.
        var held = await app.Processor.WaitForDecodeSlotAsync(new AppKitContentImagesOptions().MaxTotalDecodeBytes - 1, CancellationToken.None);

        var request = app.SendAsync(HttpMethod.Get, $"{Base}/{id}.webp?w=700", roles: null);
        await WaitUntilAsync(() => app.Processor.DecodeWaiters == 1);
        held.Dispose();
        var response = await request.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal("public, max-age=31536000, immutable", response.Headers.CacheControl!.ToString());
        Assert.Equal(768, TestImages.SizeOf(await response.Content.ReadAsByteArrayAsync()).Width);
    }

    [Fact(Timeout = 60_000)]
    public async Task The_write_timeout_starts_once_a_decode_slot_is_held()
    {
        await using var app = await TestApp.StartAsync();
        var id = await UploadAsync(app, TestImages.Png(1600, 900));
        await DeleteRenditionAsync(app, 768);
        var busy = new[] { await app.Processor.WaitForDecodeSlotAsync(0, CancellationToken.None), await app.Processor.WaitForDecodeSlotAsync(0, CancellationToken.None) };

        var request = app.SendAsync(HttpMethod.Get, $"{Base}/{id}.webp?w=700", roles: null);
        await WaitUntilAsync(() => app.Processor.DecodeWaiters == 1);
        // A burst of other decodes keeps the request queued for longer than the timeout.
        app.Time.Advance(app.Backfill.WriteTimeout * 2);
        foreach (var slot in busy)
            slot.Dispose();
        var response = await request;

        Assert.Equal("public, max-age=31536000, immutable", response.Headers.CacheControl!.ToString());
        Assert.Equal(768, TestImages.SizeOf(await response.Content.ReadAsByteArrayAsync()).Width);
        Assert.False(app.Backfill.HealFailedRecently(id));
    }

    [Fact]
    public async Task Deleting_an_image_waits_for_a_write_of_its_renditions()
    {
        await using var app = await TestApp.StartAsync();
        var id = await UploadAsync(app, TestImages.Png(1600, 900));
        Assert.Equal(7, app.Files().Length);
        var held = await app.Backfill.LockAsync(id, CancellationToken.None);

        var delete = app.SendAsync(HttpMethod.Delete, $"{Base}/{id}");
        await WaitUntilAsync(() => app.Backfill.UsersOf(id) == 2);

        Assert.False(delete.IsCompleted);
        Assert.Equal(1, await app.WithDbAsync(db => db.Set<ContentImage>().CountAsync()));
        held.Dispose();
        Assert.Equal(HttpStatusCode.NoContent, (await delete).StatusCode);
        Assert.Equal(0, await app.WithDbAsync(db => db.Set<ContentImageVariant>().CountAsync()));
        Assert.Empty(app.Files());
    }

    [Fact]
    public async Task The_orphan_cleanup_waits_for_a_write_of_the_renditions()
    {
        await using var app = await TestApp.StartAsync();
        var id = await UploadAsync(app, TestImages.Png(1600, 900));
        var held = await app.Backfill.LockAsync(id, CancellationToken.None);

        var cleanup = app.WithServiceAsync((images, _) => images.DeleteOrphansAsync([id]));
        await WaitUntilAsync(() => app.Backfill.UsersOf(id) == 2);

        Assert.False(cleanup.IsCompleted);
        Assert.Equal(1, await app.WithDbAsync(db => db.Set<ContentImage>().CountAsync()));
        held.Dispose();
        Assert.Equal(1, await cleanup);
        Assert.Equal(0, await app.WithDbAsync(db => db.Set<ContentImageVariant>().CountAsync()));
        Assert.Empty(app.Files());
    }

    [Fact]
    public async Task A_rewrite_stops_when_the_app_stops_and_leaves_no_new_files()
    {
        await using var app = await TestApp.StartAsync(flaky: true);
        var id = await UploadAsync(app, TestImages.Png(1600, 900));
        await DeleteRenditionAsync(app, 640);
        await DeleteRenditionAsync(app, 768);
        var paths = await PathsAsync(app);
        var files = app.Files().Length;
        var hold = app.Flaky.HoldWrites();

        var request = app.SendAsync(HttpMethod.Get, $"{Base}/{id}.webp?w=700", roles: null);
        await app.Flaky.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        app.StopApplication();
        hold.SetResult();
        app.Flaky.Hold = null;
        await AssertStandInAsync(await request);

        Assert.Equal(paths, await PathsAsync(app));
        Assert.Equal(files, app.Files().Length);
    }

    [Fact]
    public async Task A_rendition_the_store_refuses_keeps_its_row()
    {
        await using var app = await TestApp.StartAsync(flaky: true);
        var id = await UploadAsync(app, TestImages.Png(1600, 900));
        await DeleteRenditionAsync(app, 768);
        var paths = await PathsAsync(app);
        app.Flaky.Refuse = "768.webp";

        await AssertStandInAsync(await app.SendAsync(HttpMethod.Get, $"{Base}/{id}?w=700", roles: null, accept: "image/webp"));

        Assert.Equal(paths, await PathsAsync(app));
        Assert.True(app.Backfill.HealFailedRecently(id));
    }

    [Fact]
    public async Task A_rewrite_whose_save_fails_leaves_no_new_files_and_the_rows_unchanged()
    {
        await using var app = await TestApp.StartAsync();
        var id = await UploadAsync(app, TestImages.Png(1600, 900));
        await DeleteRenditionAsync(app, 768);
        var paths = await PathsAsync(app);
        var files = app.Files().Length;
        app.Saves.Fail = true;

        await AssertStandInAsync(await app.SendAsync(HttpMethod.Get, $"{Base}/{id}?w=700", roles: null, accept: "image/webp"));

        app.Saves.Fail = false;
        Assert.Equal(paths, await PathsAsync(app));
        Assert.Equal(files, app.Files().Length);
        Assert.True(app.Backfill.HealFailedRecently(id));
    }

    [Fact]
    public async Task A_rewrite_finishes_and_saves_when_the_request_is_aborted()
    {
        await using var app = await TestApp.StartAsync(flaky: true);
        var id = await UploadAsync(app, TestImages.Png(1600, 900));
        var lost = await DeleteRenditionAsync(app, 768);
        var files = app.Files().Length;
        var hold = app.Flaky.HoldWrites();
        using var abort = new CancellationTokenSource();

        var request = app.Client.GetAsync($"{Base}/{id}.webp?w=700", abort.Token);
        await app.Flaky.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await abort.CancelAsync();
        hold.SetResult();
        app.Flaky.Hold = null;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await WaitUntilAsync(() => app.Backfill.UsersOf(id) == 0);
        var attempts = app.Processor.DecodeAttempts;

        var response = await app.SendAsync(HttpMethod.Get, $"{Base}/{id}.webp?w=700", roles: null);

        Assert.Equal("public, max-age=31536000, immutable", response.Headers.CacheControl!.ToString());
        Assert.Equal(768, TestImages.SizeOf(await response.Content.ReadAsByteArrayAsync()).Width);
        Assert.Equal(attempts, app.Processor.DecodeAttempts);
        Assert.DoesNotContain(lost, await PathsAsync(app));
        Assert.Equal(files + 1, app.Files().Length);
    }

    [Fact]
    public async Task Dimensions_answers_the_recorded_dimensions_without_decoding()
    {
        await using var app = await TestApp.StartAsync();
        var a = await app.SeedAsync(TestImages.BrokenPng(), ".png", "image/png", 800, 600);
        var b = await app.SeedAsync(TestImages.BrokenPng(), ".png", "image/png", 400, 300);

        var response = await app.SendAsync(HttpMethod.Get, $"{Base}/dimensions?ids={a},{b},{a}", roles: null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = (await JsonAsync(response)).EnumerateArray().ToList();
        Assert.Equal(2, body.Count);
        Assert.Contains(body, e => e.GetProperty("id").GetString() == a && e.GetProperty("width").GetInt32() == 800 && e.GetProperty("height").GetInt32() == 600);
        Assert.Contains(body, e => e.GetProperty("id").GetString() == b && e.GetProperty("width").GetInt32() == 400);
    }

    [Fact]
    public async Task Dimensions_measures_and_keeps_the_dimensions_of_an_older_image()
    {
        await using var app = await TestApp.StartAsync();
        var id = await app.SeedAsync(TestImages.Jpeg(1024, 768, SkiaSharp.SKEncodedOrigin.RightTop), ".jpg", "image/jpeg");

        var body = await JsonAsync(await app.SendAsync(HttpMethod.Get, $"{Base}/dimensions?ids={id}", roles: null));

        Assert.Equal(768, body[0].GetProperty("width").GetInt32());
        Assert.Equal(1024, body[0].GetProperty("height").GetInt32());
        var image = await app.WithDbAsync(db => db.Set<ContentImage>().SingleAsync());
        Assert.Equal((768, 1024), (image.Width, image.Height));
    }

    [Fact]
    public async Task Dimensions_leaves_out_images_it_cannot_measure_and_unknown_ids()
    {
        await using var app = await TestApp.StartAsync();
        var id = await app.SeedAsync(TestImages.BrokenPng(), ".png", "image/png");

        foreach (var query in new[] { $"?ids={id}", "?ids=nope,alsonope", "?ids=", "" })
        {
            var response = await app.SendAsync(HttpMethod.Get, $"{Base}/dimensions{query}", roles: null);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(0, (await JsonAsync(response)).GetArrayLength());
        }
    }

    [Fact]
    public async Task Dimensions_reads_at_most_100_ids()
    {
        await using var app = await TestApp.StartAsync();
        var last = await app.SeedAsync(TestImages.BrokenPng(), ".png", "image/png", 10, 10);
        var ids = string.Join(',', Enumerable.Range(0, 100).Select(i => $"id{i}").Append(last));

        var body = await JsonAsync(await app.SendAsync(HttpMethod.Get, $"{Base}/dimensions?ids={ids}", roles: null));

        Assert.Equal(0, body.GetArrayLength());
    }

    [Fact]
    public async Task Delete_removes_the_rows_and_every_file()
    {
        await using var app = await TestApp.StartAsync();
        var keep = await UploadAsync(app, TestImages.Png(500, 500));
        var id = await UploadAsync(app, TestImages.Png(800, 400));
        var kept = app.Files().Length;

        var response = await app.SendAsync(HttpMethod.Delete, $"{Base}/{id}");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(1, await app.WithDbAsync(db => db.Set<ContentImage>().CountAsync()));
        Assert.Equal(2, await app.WithDbAsync(db => db.Set<ContentImageVariant>().CountAsync()));
        Assert.Equal(kept - 5, app.Files().Length);
        Assert.Equal(HttpStatusCode.NotFound, (await app.SendAsync(HttpMethod.Delete, $"{Base}/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.SendAsync(HttpMethod.Get, $"{Base}/{keep}", roles: null)).StatusCode);
    }
}
