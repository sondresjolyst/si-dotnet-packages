using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PuppeteerSharp;
using PuppeteerSharp.Media;

namespace SjolystInnovation.AppKit.Pdf;

/// <summary>Renders an HTML document to a PDF.</summary>
public interface IPdfRenderer
{
    /// <summary>
    /// Renders <paramref name="html"/> to the bytes of a PDF. Pass HTML your app built, with every value
    /// from users escaped. Scripts do not run and remote assets do not load unless the options allow them. A render that takes longer than the
    /// configured timeout throws <see cref="TimeoutException"/>. The caller's cancellation throws
    /// <see cref="OperationCanceledException"/>.
    /// </summary>
    Task<byte[]> RenderAsync(string html, CancellationToken cancellationToken = default);
}

/// <summary>
/// Renders through one headless Chromium that the renderer launches on the first call and reuses. Each
/// render gets its own page. A render that fails or times out retires the browser, so the next render
/// launches a fresh one. A retired browser closes once the renders still using it have finished.
/// </summary>
internal sealed partial class ChromiumPdfRenderer : IPdfRenderer, IAsyncDisposable, IDisposable
{
    private readonly PdfRendererOptions _options;
    private readonly ILogger _logger;
    private readonly Func<LaunchOptions, Task<IBrowser>> _launch;
    private readonly SemaphoreSlim _browserLock = new(1, 1);
    private IBrowser? _browser;
    // The renders using each browser, counted under the lock. A browser closes when it is no longer
    // current and its count reaches zero.
    private readonly Dictionary<IBrowser, int> _renders = new(ReferenceEqualityComparer.Instance);
    private bool _disposed;

    public ChromiumPdfRenderer(IOptions<PdfRendererOptions> options, ILogger<ChromiumPdfRenderer> logger)
        : this(options.Value, logger, LaunchChromiumAsync)
    {
    }

    internal ChromiumPdfRenderer(PdfRendererOptions options, ILogger logger, Func<LaunchOptions, Task<IBrowser>> launch)
    {
        _options = options;
        _logger = logger;
        _launch = launch;
    }

    public async Task<byte[]> RenderAsync(string html, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(html);
        ObjectDisposedException.ThrowIf(_disposed, this);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.Timeout);
        IBrowser? browser = null;
        var retire = false;
        try
        {
            browser = await GetBrowserAsync(timeout.Token);
            return await RenderPageAsync(browser, html, _options).WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            Log.TimedOut(_logger, _options.Timeout);
            retire = true;
            throw new TimeoutException($"Rendering the PDF took longer than {_options.Timeout}.");
        }
        // An ObjectDisposedException comes from a render that ran into Dispose, which is not a browser fault.
        catch (Exception ex) when (ex is not (OperationCanceledException or ObjectDisposedException))
        {
            Log.Failed(_logger, ex);
            retire = true;
            throw;
        }
        finally
        {
            if (browser != null) await ReleaseAsync(browser, retire);
        }
    }

    internal static LaunchOptions BuildLaunchOptions(PdfRendererOptions options)
    {
        var args = new List<string> { "--disable-dev-shm-usage" };
        if (options.NoSandbox)
        {
            args.Add("--no-sandbox");
            args.Add("--disable-setuid-sandbox");
        }

        return new LaunchOptions
        {
            Headless = true,
            ExecutablePath = string.IsNullOrWhiteSpace(options.ExecutablePath) ? null : options.ExecutablePath,
            Args = [.. args],
            // Starting Chromium may take as long as the whole render. Zero would turn the limit off, and a
            // launch that hangs would then never end.
            Timeout = Milliseconds(options.Timeout),
            // Every render opens its own page, so the launch does not wait for the first tab.
            WaitForInitialPage = false,
            // One CDP command, such as printing a long document, may take as long as the whole render.
            ProtocolTimeout = Math.Max(DefaultProtocolTimeout, Milliseconds(options.Timeout)),
        };
    }

    private static readonly int DefaultProtocolTimeout = new LaunchOptions().ProtocolTimeout;

    private static int Milliseconds(TimeSpan timeout) => (int)Math.Min(Math.Ceiling(timeout.TotalMilliseconds), int.MaxValue);

    internal static PdfOptions BuildPdfOptions() => new()
    {
        Format = PaperFormat.A4,
        PrintBackground = true,
        // The page's own @page rule may set the size and the margins.
        PreferCSSPageSize = true,
    };

    private static async Task<IBrowser> LaunchChromiumAsync(LaunchOptions options)
    {
        if (options.ExecutablePath == null)
            await new BrowserFetcher().DownloadAsync();
        return await Puppeteer.LaunchAsync(options);
    }

    /// <summary>
    /// True for the URLs a page may load: <c>data:</c> URLs, <c>about:blank</c>, and URLs on an allowed
    /// origin, matched on scheme, host and port.
    /// </summary>
    internal static bool IsAllowed(string url, IEnumerable<string> allowedOrigins)
    {
        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(url, "about:blank", StringComparison.OrdinalIgnoreCase)) return true;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var target)) return false;
        return allowedOrigins.Any(origin =>
            Uri.TryCreate(origin, UriKind.Absolute, out var allowed)
            && string.Equals(allowed.Scheme, target.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(allowed.IdnHost, target.IdnHost, StringComparison.OrdinalIgnoreCase)
            && allowed.Port == target.Port);
    }

    private static async Task<byte[]> RenderPageAsync(IBrowser browser, string html, PdfRendererOptions options)
    {
        // PuppeteerSharp gives opening, loading and printing a page 30 seconds by default. The render's own
        // timeout is the limit, and it started first, so it ends the render before these do.
        browser.DefaultWaitForTimeout = Milliseconds(options.Timeout);
        await using var page = await browser.NewPageAsync();
        page.DefaultTimeout = Milliseconds(options.Timeout);
        await page.SetJavaScriptEnabledAsync(options.AllowJavaScript);
        // Every request the page makes, each redirect included, passes here, so the HTML cannot make the
        // server fetch an internal URL.
        var allowed = options.AllowedOrigins.ToArray();
        await page.SetRequestInterceptionAsync(true);
        page.Request += async (_, e) =>
        {
            try
            {
                if (IsAllowed(e.Request.Url, allowed)) await e.Request.ContinueAsync();
                else await e.Request.AbortAsync();
            }
            // The page may be closing. An unhandled exception in this event would end the process.
            catch (Exception ex) when (ex is PuppeteerException or ObjectDisposedException or InvalidOperationException)
            {
            }
        };
        await page.SetContentAsync(html, new SetContentOptions { WaitUntil = [WaitUntilNavigation.Load] });
        return await page.PdfDataAsync(BuildPdfOptions());
    }

    private async Task<IBrowser> GetBrowserAsync(CancellationToken cancellationToken)
    {
        IBrowser? stale = null;
        try
        {
            await _browserLock.WaitAsync(cancellationToken);
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_browser is not { IsConnected: true, IsClosed: false })
                {
                    // A crashed browser closes at once, after the lock is released. The renders still on
                    // it fail anyway, and without a count they do not close it again.
                    stale = _browser;
                    _browser = null;
                    if (stale != null) _renders.Remove(stale);

                    var launching = _launch(BuildLaunchOptions(_options));
                    try
                    {
                        _browser = await launching.WaitAsync(cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        // The launch goes on in the background. Close the browser it brings, if any.
                        _ = launching.ContinueWith(t => CloseQuietlyAsync(t.Result), CancellationToken.None,
                            TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default).Unwrap();
                        throw;
                    }
                }

                _renders[_browser] = _renders.GetValueOrDefault(_browser) + 1;
                return _browser;
            }
            finally
            {
                _browserLock.Release();
            }
        }
        finally
        {
            if (stale != null) await CloseQuietlyAsync(stale);
        }
    }

    // Ends one render's use of its browser. A browser that is no longer current closes when its last
    // render ends.
    private async Task ReleaseAsync(IBrowser browser, bool retire)
    {
        var close = false;
        await _browserLock.WaitAsync(CancellationToken.None);
        try
        {
            if (retire && ReferenceEquals(_browser, browser)) _browser = null;
            // A browser with no count was closed already, because it crashed or the renderer was disposed.
            if (_renders.TryGetValue(browser, out var count))
            {
                if (count > 1)
                {
                    _renders[browser] = count - 1;
                }
                else
                {
                    _renders.Remove(browser);
                    close = !ReferenceEquals(_browser, browser);
                }
            }
        }
        finally
        {
            _browserLock.Release();
        }
        if (close) await CloseQuietlyAsync(browser);
    }

    private async Task CloseQuietlyAsync(IBrowser browser)
    {
        try
        {
            await browser.DisposeAsync();
        }
        // A browser that is already gone cannot be closed again. That is not the caller's problem.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.CloseFailed(_logger, ex);
        }
    }

    // The lock stays undisposed, so a render that ends after this can still release its browser.
    public async ValueTask DisposeAsync()
    {
        List<IBrowser> open;
        await _browserLock.WaitAsync(CancellationToken.None);
        try
        {
            if (_disposed) return;
            _disposed = true;
            open = [.. _renders.Keys];
            if (_browser != null && !_renders.ContainsKey(_browser)) open.Add(_browser);
            _browser = null;
            _renders.Clear();
        }
        finally
        {
            _browserLock.Release();
        }
        foreach (var browser in open) await CloseQuietlyAsync(browser);
    }

    // A container that is disposed synchronously still closes the browser.
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Error, Message = "Rendering a PDF took longer than {Timeout}. The next render launches a fresh browser.")]
        public static partial void TimedOut(ILogger logger, TimeSpan timeout);

        [LoggerMessage(Level = LogLevel.Error, Message = "Rendering a PDF failed. The next render launches a fresh browser.")]
        public static partial void Failed(ILogger logger, Exception exception);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Closing the PDF browser failed.")]
        public static partial void CloseFailed(ILogger logger, Exception exception);
    }
}
