using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace SjolystInnovation.AppKit.Storage.Images.Tests;

/// <summary>Runs the tests that measure the process's memory one at a time, so no other test adds to it.</summary>
[CollectionDefinition(nameof(MemoryMeasured), DisableParallelization = true)]
public sealed class MemoryMeasured;

/// <summary>
/// Records the largest working set of the process while it is alive, which counts the native memory a
/// decoder writes, and the managed bytes allocated meanwhile. On Linux the kernel keeps the peak itself,
/// reset at the start, so no sampler adds garbage of its own.
/// </summary>
internal sealed class PeakMemory : IDisposable
{
    private readonly long _baseline;
    private readonly long _allocatedBefore;
    private readonly bool _kernelPeak;
    private long _allocated;
    private readonly Thread? _thread;
    private long _peak;
    private volatile bool _stop;

    public PeakMemory()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        _kernelPeak = OperatingSystem.IsLinux() && ResetKernelPeak();
        using var process = Process.GetCurrentProcess();
        _baseline = _peak = _kernelPeak ? Status("VmRSS:") : process.WorkingSet64;
        _allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        if (_kernelPeak)
            return;
        _thread = new Thread(() =>
        {
            using var sampled = Process.GetCurrentProcess();
            while (!_stop)
            {
                sampled.Refresh();
                _peak = Math.Max(_peak, sampled.WorkingSet64);
                Thread.Sleep(1);
            }
        }) { IsBackground = true };
        _thread.Start();
    }

    // Writing 5 to clear_refs sets the peak resident size back to the current one.
    private static bool ResetKernelPeak()
    {
        try
        {
            File.WriteAllText("/proc/self/clear_refs", "5");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // A size in bytes from /proc/self/status, where the kernel writes it in kB.
    private static long Status(string key)
    {
        var line = File.ReadLines("/proc/self/status").First(l => l.StartsWith(key, StringComparison.Ordinal));
        return long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1], System.Globalization.CultureInfo.InvariantCulture) * 1024;
    }

    /// <summary>How far the working set grew above where it started, in bytes.</summary>
    public long Growth
    {
        get
        {
            Dispose();
            return _peak - _baseline;
        }
    }

    /// <summary>The managed bytes allocated meanwhile.</summary>
    public long Allocated
    {
        get
        {
            Dispose();
            return _allocated;
        }
    }

    public void Dispose()
    {
        if (_stop)
            return;
        _stop = true;
        _allocated = GC.GetTotalAllocatedBytes(precise: true) - _allocatedBefore;
        if (_kernelPeak)
            _peak = Status("VmHWM:");
        // The sampler sleeps a millisecond at a time, so it stops at once.
        else if (!_thread!.Join(TimeSpan.FromSeconds(10)))
            throw new TimeoutException("The memory sampler did not stop.");
    }
}

/// <summary>Photos and crafted files over the decode limits.</summary>
[Collection(nameof(MemoryMeasured))]
public sealed class LargeImageTests
{
    private const string Base = "/api/content-images";
    private const long MB = 1024 * 1024;

    // A 48 megapixel phone photo, 8064 by 6048 as from a 48 MP main camera. Decoded at full size it takes 186 MB.
    private static readonly Lazy<byte[]> PhonePhoto = new(() => TestImages.Jpeg(8064, 6048));

    private static readonly Dictionary<string, string?> LargeUploads = new() { ["Storage:MaxImageBytes"] = "20971520" };

    private static MultipartFormDataContent Form(byte[] file, string name)
    {
        var content = new ByteArrayContent(file);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return new MultipartFormDataContent { { content, "file", name } };
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonElement.Parse(await response.Content.ReadAsStringAsync());

    [Fact(Timeout = 120_000)]
    public async Task A_48_megapixel_jpeg_gets_renditions_at_a_reduced_decode_and_the_webp_route_serves_webp()
    {
        var photo = PhonePhoto.Value;
        await using var app = await TestApp.StartAsync(storage: LargeUploads);

        HttpResponseMessage upload;
        long growth, allocated;
        using (var memory = new PeakMemory())
        {
            upload = await app.SendAsync(HttpMethod.Post, Base, Form(photo, "IMG_0001.jpg"));
            (growth, allocated) = (memory.Growth, memory.Allocated);
        }

        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        var id = (await JsonAsync(upload)).GetProperty("id").GetString()!;
        // The full-size bitmap alone would be 186 MB.
        Assert.True(growth < 100 * MB, $"The working set grew {growth / MB} MB.");
        Assert.True(allocated < 50 * MB, $"{allocated / MB} MB were allocated.");
        var image = await app.WithDbAsync(db => db.Set<ContentImage>().Include(i => i.Variants).SingleAsync());
        Assert.Equal((8064, 6048), (image.Width, image.Height));
        Assert.Equal([384, 640, 768, 1024, 1366, 1600, 2000], image.Variants.Select(v => v.Width).Order());

        var webp = await app.SendAsync(HttpMethod.Get, $"{Base}/{id}.webp", roles: null);

        Assert.Equal("image/webp", webp.Content.Headers.ContentType!.MediaType);
        Assert.Equal("public, max-age=31536000, immutable", webp.Headers.CacheControl!.ToString());
        Assert.Equal((2000, 1500), TestImages.SizeOf(await webp.Content.ReadAsByteArrayAsync()));
    }

    [Fact(Timeout = 120_000)]
    public async Task A_48_megapixel_jpeg_stored_without_renditions_gets_them_on_the_first_webp_request()
    {
        await using var app = await TestApp.StartAsync(storage: LargeUploads);
        var id = await app.SeedAsync(PhonePhoto.Value, ".jpg", "image/jpeg", 8064, 6048);

        var webp = await app.SendAsync(HttpMethod.Get, $"{Base}/{id}.webp?w=1024", roles: null);

        Assert.Equal(HttpStatusCode.OK, webp.StatusCode);
        Assert.Equal("image/webp", webp.Content.Headers.ContentType!.MediaType);
        Assert.Equal("public, max-age=31536000, immutable", webp.Headers.CacheControl!.ToString());
        Assert.Equal(1024, TestImages.SizeOf(await webp.Content.ReadAsByteArrayAsync()).Width);
        var widths = await app.WithDbAsync(db => db.Set<ContentImageVariant>().Select(v => v.Width).OrderBy(w => w).ToListAsync());
        Assert.Equal([384, 640, 768, 1024, 1366, 1600, 2000], widths);
        Assert.False(app.Backfill.HasFailed(id));
    }

    [Fact(Timeout = 120_000)]
    public async Task A_long_screenshot_jpeg_decodes_at_the_largest_eighth_scale_whose_renditions_fit_the_memory_limit()
    {
        // 48 megapixels, but only 3000 wide, so a decode at MaxWidth would still be over the cap. At half size
        // its widest rendition, 1500 by 8000, would take more than the default 224 MiB to encode.
        var screenshot = TestImages.Jpeg(3000, 16_000);
        await using var app = await TestApp.StartAsync(storage: LargeUploads);

        var image = await app.WithServiceAsync((images, _) => images.CreateAsync(new MemoryStream(screenshot), "scroll.jpg", "u1"));

        Assert.Equal([384, 640, 768, 1024, 1125], image.Variants.Select(v => v.Width).Order());
    }

    [Fact(Timeout = 120_000)]
    public async Task A_100_megapixel_png_is_refused_before_it_is_decoded_and_leaves_nothing()
    {
        // About 100 KB on disk, 400 MB as a bitmap.
        var png = TestImages.GrayPng(10_000, 10_000);
        await using var app = await TestApp.StartAsync();

        HttpResponseMessage response;
        long growth;
        using (var memory = new PeakMemory())
        {
            response = await app.SendAsync(HttpMethod.Post, Base, Form(png, "flat.png"));
            growth = memory.Growth;
        }

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("The image exceeds the 40 megapixel limit for PNG files. Save it as a standard JPEG, or make it smaller, and try again.", (await JsonAsync(response)).GetProperty("errors").GetProperty("file")[0].GetString());
        Assert.True(growth < 100 * MB, $"The working set grew {growth / MB} MB.");
        Assert.Empty(app.Files());
        Assert.Equal(0, await app.WithDbAsync(db => db.Set<ContentImage>().CountAsync()));
    }

    [Theory(Timeout = 120_000)]
    [InlineData("progressive", "The image exceeds the 40 megapixel limit for progressive JPEG files. Save it as a standard JPEG, or make it smaller, and try again.")]
    [InlineData("lossless", "The image exceeds the 40 megapixel limit for lossless WebP files. Save it as a standard JPEG, or make it smaller, and try again.")]
    public async Task An_image_whose_decoder_holds_it_whole_is_refused_over_the_pixel_cap_before_it_is_decoded(string kind, string expected)
    {
        // The progressive JPEG is 230 KB on disk and takes 240 MB of coefficients to decode.
        var file = kind == "progressive" ? TestImages.ProgressiveJpeg(12_000, 10_000) : TestImages.Webp(8000, 6000, lossless: true);
        await using var app = await TestApp.StartAsync(storage: LargeUploads);

        HttpResponseMessage response;
        long growth, allocated;
        using (var memory = new PeakMemory())
        {
            response = await app.SendAsync(HttpMethod.Post, Base, Form(file, "big.img"));
            (growth, allocated) = (memory.Growth, memory.Allocated);
        }

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(expected, (await JsonAsync(response)).GetProperty("title").GetString());
        Assert.True(growth < 100 * MB, $"The working set grew {growth / MB} MB.");
        Assert.True(allocated < 50 * MB, $"{allocated / MB} MB were allocated.");
        Assert.Empty(app.Files());
        Assert.Equal(0, await app.WithDbAsync(db => db.Set<ContentImage>().CountAsync()));
    }

    // Crafted files of a few hundred KB whose decoders keep far more than their bitmaps: a four-component
    // progressive JPEG keeps 8 bytes a pixel of coefficients, a 16-bit RGBA interlaced PNG 8 bytes a pixel of
    // rows, and a GIF decode 4 bytes a pixel of its screen.
    private static byte[] Crafted(string kind, int width, int height) => kind switch
    {
        "jpeg" => TestImages.ProgressiveJpeg(width, height, components: 4),
        "png" => TestImages.InterlacedPng16(width, height),
        _ => TestImages.FlatGif(width, height),
    };

    [Theory(Timeout = 120_000)]
    [InlineData("jpeg", 4700, 4700)]
    [InlineData("png", 4000, 4000)]
    [InlineData("gif", 6300, 6300)]
    public async Task A_crafted_image_just_under_the_memory_limit_converts_within_its_estimate(string kind, int width, int height)
    {
        var file = Crafted(kind, width, height);
        await using var app = await TestApp.StartAsync();

        HttpResponseMessage upload;
        long growth;
        using (var memory = new PeakMemory())
        {
            upload = await app.SendAsync(HttpMethod.Post, Base, Form(file, $"crafted.{kind}"));
            growth = memory.Growth;
        }

        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        var stored = await app.WithDbAsync(db => db.Set<ContentImage>().Select(i => i.StoredPath).SingleAsync());
        var plan = await app.Processor.PlanAsync(stored, CancellationToken.None);
        Assert.True(plan.Cost <= new AppKitContentImagesOptions().MaxDecodeBytes, $"The estimate is {plan.Cost / MB} MB.");
        // The estimate is the most the decode takes. The margin is for the request and the test host.
        Assert.True(growth < plan.Cost + 16 * MB, $"The working set grew {growth / MB} MB against an estimate of {plan.Cost / MB} MB.");
    }

    [Theory(Timeout = 120_000)]
    [InlineData("jpeg", 6300, 6300, "progressive JPEG")]
    [InlineData("jpeg", 3999, 8000, "progressive JPEG")]
    [InlineData("jpeg", 5200, 5200, "progressive JPEG")]
    [InlineData("png", 6300, 6300, "PNG")]
    [InlineData("png", 4100, 4100, "PNG")]
    public async Task A_crafted_image_over_the_memory_limit_is_refused_before_it_is_decoded(string kind, int width, int height, string encoding)
    {
        var file = Crafted(kind, width, height);
        await using var app = await TestApp.StartAsync();

        HttpResponseMessage response;
        long growth;
        using (var memory = new PeakMemory())
        {
            response = await app.SendAsync(HttpMethod.Post, Base, Form(file, $"crafted.{kind}"));
            growth = memory.Growth;
        }

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal($"The image is too large to convert as a {encoding} file. Save it as a standard JPEG, or make it smaller, and try again.",
            (await JsonAsync(response)).GetProperty("title").GetString());
        Assert.True(growth < 50 * MB, $"The working set grew {growth / MB} MB.");
        Assert.Empty(app.Files());
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1024, true)]
    [InlineData(512, false)]
    public async Task A_lossless_webp_with_a_prefix_code_group_for_each_tile_is_estimated_from_its_tables(int side, bool refused)
    {
        // 65536 groups at 1024 by 1024 take about 350 MiB of tables from a file of under 300 KB. 16384 at 512 take about 90 MiB.
        var file = TestImages.ManyGroupsWebp(side, side);
        await using var app = await TestApp.StartAsync();

        HttpResponseMessage response;
        long growth;
        using (var memory = new PeakMemory())
        {
            response = await app.SendAsync(HttpMethod.Post, Base, Form(file, "groups.webp"));
            growth = memory.Growth;
        }

        if (refused)
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("The image is too large to convert as a lossless WebP file. Save it as a standard JPEG, or make it smaller, and try again.",
                (await JsonAsync(response)).GetProperty("title").GetString());
            Assert.True(growth < 50 * MB, $"The working set grew {growth / MB} MB.");
            return;
        }
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var stored = await app.WithDbAsync(db => db.Set<ContentImage>().Select(i => i.StoredPath).SingleAsync());
        var plan = await app.Processor.PlanAsync(stored, CancellationToken.None);
        Assert.True(plan.Cost > 80 * MB, $"The estimate is {plan.Cost / MB} MB.");
        Assert.True(growth < plan.Cost + 16 * MB, $"The working set grew {growth / MB} MB against an estimate of {plan.Cost / MB} MB.");
    }

    [Fact(Timeout = 120_000)]
    public async Task A_png_of_noisy_colors_and_alpha_converts_within_its_estimate()
    {
        // The WebP encoder takes about 34 bytes a pixel for noise with varying alpha.
        var png = TestImages.NoisyAlphaPng(1500, 1500);
        await using var app = await TestApp.StartAsync(storage: LargeUploads);

        HttpResponseMessage upload;
        long growth;
        using (var memory = new PeakMemory())
        {
            upload = await app.SendAsync(HttpMethod.Post, Base, Form(png, "noise.png"));
            growth = memory.Growth;
        }

        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        var stored = await app.WithDbAsync(db => db.Set<ContentImage>().Select(i => i.StoredPath).SingleAsync());
        var plan = await app.Processor.PlanAsync(stored, CancellationToken.None);
        Assert.True(growth < plan.Cost + 16 * MB, $"The working set grew {growth / MB} MB against an estimate of {plan.Cost / MB} MB.");
    }

    [Fact(Timeout = 120_000)]
    public async Task A_lossless_webp_never_counts_as_opaque_so_noisy_alpha_converts_within_its_estimate()
    {
        // Its alpha_is_used bit is cleared over pixels with alpha. A lossless WebP never takes the opaque
        // encoder figures, whatever the bit says.
        var webp = TestImages.NoisyAlphaWebpClaimingOpaque(1500, 1500);
        await using var app = await TestApp.StartAsync(storage: LargeUploads);

        HttpResponseMessage upload;
        long growth;
        using (var memory = new PeakMemory())
        {
            upload = await app.SendAsync(HttpMethod.Post, Base, Form(webp, "claims-opaque.webp"));
            growth = memory.Growth;
        }

        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        var stored = await app.WithDbAsync(db => db.Set<ContentImage>().Select(i => i.StoredPath).SingleAsync());
        var plan = await app.Processor.PlanAsync(stored, CancellationToken.None);
        Assert.False(plan.Opaque);
        Assert.True(growth < plan.Cost + 16 * MB, $"The working set grew {growth / MB} MB against an estimate of {plan.Cost / MB} MB.");
    }

    [Theory(Timeout = 120_000)]
    [InlineData(1024, true)]
    [InlineData(256, false)]
    public async Task An_animated_frame_with_lossless_alpha_on_a_larger_canvas_is_estimated_at_the_frame_size(int side, bool refused)
    {
        // The frame's alpha stream has a predictor image and a prefix code group for each 4 by 4 tile of the
        // frame, on a canvas twice as wide. 65536 groups at 1024 take about 350 MiB.
        var animated = TestImages.AnimatedAlphaFrame(side, side, 2 * side, 2 * side);
        await using var app = await TestApp.StartAsync();

        HttpResponseMessage response;
        long growth;
        using (var memory = new PeakMemory())
        {
            response = await app.SendAsync(HttpMethod.Post, Base, Form(animated, "animated.webp"));
            growth = memory.Growth;
        }

        if (refused)
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("The image is too large to convert as an animated WebP file. Save it as a standard JPEG, or make it smaller, and try again.",
                (await JsonAsync(response)).GetProperty("title").GetString());
            Assert.True(growth < 50 * MB, $"The working set grew {growth / MB} MB.");
            return;
        }
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var stored = await app.WithDbAsync(db => db.Set<ContentImage>().Select(i => i.StoredPath).SingleAsync());
        var plan = await app.Processor.PlanAsync(stored, CancellationToken.None);
        Assert.True(growth < plan.Cost + 16 * MB, $"The working set grew {growth / MB} MB against an estimate of {plan.Cost / MB} MB.");
    }

    [Fact(Timeout = 180_000)]
    public async Task Two_crafted_images_uploaded_at_once_convert_one_after_the_other_within_the_total()
    {
        var jpeg = Crafted("jpeg", 4700, 4700);
        var png = Crafted("png", 4000, 4000);
        await using var app = await TestApp.StartAsync();

        HttpResponseMessage[] uploads;
        long growth;
        using (var memory = new PeakMemory())
        {
            uploads = await Task.WhenAll(
                app.SendAsync(HttpMethod.Post, Base, Form(jpeg, "a.jpg")),
                app.SendAsync(HttpMethod.Post, Base, Form(png, "b.png")));
            growth = memory.Growth;
        }

        Assert.All(uploads, u => Assert.Equal(HttpStatusCode.OK, u.StatusCode));
        // Each would take most of the 224 MiB, so the second waits for the first.
        Assert.True(growth < new AppKitContentImagesOptions().MaxTotalDecodeBytes + 16 * MB, $"The working set grew {growth / MB} MB.");
    }

    [Theory(Timeout = 120_000)]
    [InlineData("png", "The image exceeds the 32768 pixel limit per side. Make it smaller and try again.")]
    [InlineData("jpeg", "The image exceeds the 250 megapixel limit. Make it smaller and try again.")]
    public async Task A_crafted_header_over_the_image_limits_is_refused_before_it_is_decoded(string kind, string expected)
    {
        var file = kind == "png" ? TestImages.GrayPng(100_000, 100_000, rows: 10) : TestImages.JpegClaiming(20_000, 20_000);
        await using var app = await TestApp.StartAsync();

        var response = await app.SendAsync(HttpMethod.Post, Base, Form(file, $"bomb.{kind}"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(expected, (await JsonAsync(response)).GetProperty("title").GetString());
        Assert.Empty(app.Files());
        Assert.Equal(0, await app.WithDbAsync(db => db.Set<ContentImage>().CountAsync()));
    }
}
