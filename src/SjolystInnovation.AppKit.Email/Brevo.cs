using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace SjolystInnovation.AppKit.Email;

/// <summary>The Brevo options, bound from the app's configuration section.</summary>
public sealed class BrevoOptions
{
    /// <summary>The API key, sent as the <c>api-key</c> header.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>The From address. It must be a known sender in Brevo.</summary>
    public string SenderEmail { get; set; } = string.Empty;

    /// <summary>The From name.</summary>
    public string SenderName { get; set; } = string.Empty;

    /// <summary>The API root URL. Defaults to Brevo's own, <c>https://api.brevo.com/v3/</c>.</summary>
    public string BaseUrl { get; set; } = "https://api.brevo.com/v3/";

    /// <summary>
    /// A tag for this app's emails. When set, each email is sent with it in <c>tags</c>, and the statistics
    /// count only emails with it. When blank, emails go untagged and the statistics count the whole account.
    /// </summary>
    public string? Tag { get; set; }

    /// <summary>
    /// When true, each email is sent with the <c>X-Sib-Sandbox: drop</c> header, so Brevo accepts it
    /// without delivering it or logging it. Defaults to false. Only this setting turns sandbox mode on, so
    /// sending a message with its own <c>X-Sib-Sandbox</c> header throws <see cref="ArgumentException"/>.
    /// </summary>
    public bool Sandbox { get; set; }
}

/// <summary>Registers the Brevo email services.</summary>
public static class BrevoServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="IEmailSender"/>, <see cref="IEmailStats"/> and <see cref="IEmailLog"/> on Brevo's
    /// API with their own <see cref="HttpClient"/>, and <see cref="BrevoOptions"/> bound from
    /// <paramref name="section"/>. The app fails to start without an API key, a sender address, a sender
    /// name, and an absolute API root.
    /// </summary>
    public static IHttpClientBuilder AddAppKitBrevo(this IServiceCollection services, IConfigurationSection section)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(section);
        var path = section.Path;
        services.AddOptions<BrevoOptions>()
            .Bind(section)
            .Validate(o => !string.IsNullOrWhiteSpace(o.ApiKey), $"{path}:ApiKey is required.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.SenderEmail), $"{path}:SenderEmail is required.")
            .Validate(o => !string.IsNullOrWhiteSpace(o.SenderName), $"{path}:SenderName is required.")
            .Validate(o => Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _), $"{path}:BaseUrl must be an absolute URL.")
            .ValidateOnStart();
        services.TryAddTransient<IEmailSender>(sp => sp.GetRequiredService<BrevoClient>());
        services.TryAddTransient<IEmailStats>(sp => sp.GetRequiredService<BrevoClient>());
        services.TryAddTransient<IEmailLog>(sp => sp.GetRequiredService<BrevoClient>());
        return services.AddHttpClient<BrevoClient>();
    }
}

internal sealed partial class BrevoClient(HttpClient http, IOptions<BrevoOptions> options, ILogger<BrevoClient> logger) : IEmailSender, IEmailStats, IEmailLog
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // Brevo reads the sandbox switch from the email headers in the body, not from the HTTP request.
    private const string SandboxHeader = "X-Sib-Sandbox";

    // Brevo documents 500 as the default page size of its email log.
    internal const int LogPageSize = 500;

    // 100 pages hold 50 000 emails to one recipient, far more than a real 30 day log, so a log that goes on is a fault.
    internal const int MaxLogPages = 100;

    private readonly BrevoOptions _options = options.Value;

    public async Task<EmailResult> SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (string.IsNullOrWhiteSpace(message.To))
            throw new ArgumentException("The recipient address is empty.", nameof(message));
        if (message.Tags.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("A tag is empty.", nameof(message));
        if (message.Headers.Keys.Any(name => string.Equals(name.Trim(), SandboxHeader, StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException($"The {SandboxHeader} header is set by the Sandbox option only.", nameof(message));

        var tags = (string.IsNullOrWhiteSpace(_options.Tag) ? message.Tags : message.Tags.Prepend(_options.Tag))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var headers = new Dictionary<string, string>(message.Headers);
        if (_options.Sandbox)
            headers[SandboxHeader] = "drop";

        var body = new SendRequest(
            new Address(_options.SenderEmail, _options.SenderName),
            [new Address(message.To, null)],
            message.Subject,
            message.HtmlBody,
            string.IsNullOrWhiteSpace(message.ReplyTo) ? null : new Address(message.ReplyTo, null),
            message.Attachments.Count == 0 ? null : message.Attachments.Select(a => new Attachment(a.Name, Convert.ToBase64String(a.Content))).ToList(),
            tags.Count == 0 ? null : tags,
            headers.Count == 0 ? null : headers);

        try
        {
            using var request = Request(HttpMethod.Post, "smtp/email");
            request.Content = JsonContent.Create(body, options: Json);
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var sent = await response.Content.ReadFromJsonAsync<SendResponse>(Json, cancellationToken);
                return new EmailResult(true, sent?.MessageId);
            }

            var (error, code) = await ReadErrorAsync(response, cancellationToken);
            Log.Refused(logger, (int)response.StatusCode, error);
            return new EmailResult(false, Error: error) { Status = (int)response.StatusCode, Code = code };
        }
        // Report a connection that fails or times out like a refusal, so an email never breaks the
        // request that sends it. Only the caller's own cancellation passes through.
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            Log.Failed(logger, ex);
            return new EmailResult(false, Error: ex.Message);
        }
    }

    /// <summary>Brevo's aggregated report covers at most 90 days.</summary>
    public int MaxDays => 90;

    public async Task<EmailStats> GetAsync(int days = 30, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(days, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(days, MaxDays);
        var query = string.IsNullOrWhiteSpace(_options.Tag) ? $"days={days}" : $"days={days}&tag={Uri.EscapeDataString(_options.Tag)}";
        using var request = Request(HttpMethod.Get, $"smtp/statistics/aggregatedReport?{query}");
        using var response = await http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var report = await response.Content.ReadFromJsonAsync<AggregatedReport>(Json, cancellationToken) ?? new AggregatedReport();
        return new EmailStats(days, report.Requests, report.Delivered, report.HardBounces, report.SoftBounces,
            report.SpamReports, report.Blocked, report.Invalid);
    }

    public async Task<IReadOnlyList<SentEmail>> FindAsync(string recipient, string tag, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recipient);
        ArgumentException.ThrowIfNullOrWhiteSpace(tag);
        var found = new List<SentEmail>();
        var offset = 0;
        for (var pages = 0; pages < MaxLogPages; pages++)
        {
            var page = await ReadLogAsync($"email={Uri.EscapeDataString(recipient.ToLowerInvariant())}&limit={LogPageSize}&offset={offset}", cancellationToken);
            var emails = page.TransactionalEmails ?? [];
            if (emails.Count == 0)
            {
                if (offset < page.Count)
                    throw new InvalidOperationException($"Brevo's email log ended at {offset} of {page.Count} emails.");
                return found;
            }
            found.AddRange(emails.Where(e => e.Tags?.Contains(tag, StringComparer.Ordinal) == true).Select(ToSentEmail));
            offset += emails.Count;
            if (page.Count is { } count ? offset >= count : emails.Count < LogPageSize)
                return found;
        }
        throw new InvalidOperationException($"Brevo's email log did not end within {MaxLogPages} pages.");
    }

    public async Task<SentEmail?> FindByMessageIdAsync(string messageId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(messageId);
        var page = await ReadLogAsync($"messageId={Uri.EscapeDataString(messageId)}", cancellationToken);
        return page.TransactionalEmails is [var email, ..] ? ToSentEmail(email) : null;
    }

    private async Task<EmailLogPage> ReadLogAsync(string query, CancellationToken cancellationToken)
    {
        using var request = Request(HttpMethod.Get, $"smtp/emails?{query}");
        using var response = await http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<EmailLogPage>(Json, cancellationToken)
            ?? throw new JsonException("Brevo answered the email log with an empty body.");
    }

    private static SentEmail ToSentEmail(LoggedEmail email) =>
        new(email.MessageId ?? string.Empty, email.Email ?? string.Empty, email.Subject ?? string.Empty, email.Date, email.Tags ?? []);

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var root = _options.BaseUrl.EndsWith('/') ? _options.BaseUrl : _options.BaseUrl + "/";
        var request = new HttpRequestMessage(method, new Uri(new Uri(root), path));
        request.Headers.Add("api-key", _options.ApiKey);
        request.Headers.Accept.ParseAdd("application/json");
        return request;
    }

    private static async Task<(string Error, string? Code)> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        string? code = null;
        try
        {
            var error = await response.Content.ReadFromJsonAsync<ErrorResponse>(Json, cancellationToken);
            code = string.IsNullOrEmpty(error?.Code) ? null : error.Code;
            if (!string.IsNullOrEmpty(error?.Message))
                return (code is null ? error.Message : $"{code}: {error.Message}", code);
        }
        // If the body is not Brevo's error JSON, the status code is the reason.
        catch (JsonException)
        {
        }
        return ($"HTTP {(int)response.StatusCode}", code);
    }

    private sealed record Address(string Email, string? Name);
    private sealed record Attachment(string Name, string Content);
    private sealed record SendRequest(Address Sender, IReadOnlyList<Address> To, string Subject, string HtmlContent, Address? ReplyTo,
        [property: JsonPropertyName("attachment")] IReadOnlyList<Attachment>? Attachments, IReadOnlyList<string>? Tags,
        IReadOnlyDictionary<string, string>? Headers);
    private sealed record SendResponse(string? MessageId);
    private sealed record ErrorResponse(string? Code, string? Message);
    private sealed record EmailLogPage(int? Count, IReadOnlyList<LoggedEmail>? TransactionalEmails);
    private sealed record LoggedEmail(string? MessageId, string? Email, string? Subject, DateTimeOffset Date, IReadOnlyList<string>? Tags);

    private sealed class AggregatedReport
    {
        public int Requests { get; set; }
        public int Delivered { get; set; }
        public int HardBounces { get; set; }
        public int SoftBounces { get; set; }
        public int SpamReports { get; set; }
        public int Blocked { get; set; }
        public int Invalid { get; set; }
    }

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Error, Message = "Brevo refused an email with status {Status}: {Error}")]
        public static partial void Refused(ILogger logger, int status, string error);

        [LoggerMessage(Level = LogLevel.Error, Message = "Sending an email through Brevo failed.")]
        public static partial void Failed(ILogger logger, Exception exception);
    }
}
