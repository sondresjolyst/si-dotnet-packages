using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using Xunit;

namespace SjolystInnovation.AppKit.Email.Tests;

public sealed class BrevoClientTests : IDisposable
{
    private sealed class FakeBrevo : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Sent { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage>? Respond { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Sent.Add((request, body));
            return Respond?.Invoke(request) ?? Json(HttpStatusCode.Created, """{"messageId":"<id-1@smtp-relay.mailin.fr>"}""");
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private readonly FakeBrevo _brevo = new();
    private readonly FakeLogger<BrevoClient> _logger = new();

    public void Dispose() => _brevo.Dispose();

    private BrevoClient Client(string baseUrl = "https://api.brevo.com/v3/", string? tag = null, bool sandbox = false) =>
        new(new HttpClient(_brevo), Options.Create(new BrevoOptions
        {
            ApiKey = "xkeysib-test",
            SenderEmail = "post@example.invalid",
            SenderName = "Garge",
            BaseUrl = baseUrl,
            Tag = tag,
            Sandbox = sandbox,
        }), _logger);

    private JsonElement SentBody() => JsonElement.Parse(Assert.Single(_brevo.Sent).Body);

    [Fact]
    public async Task Sends_one_email_to_brevo_with_the_key_and_the_sender()
    {
        var result = await Client().SendAsync(new EmailMessage("kari@example.invalid", "Your code", "<p>123456</p>"));

        Assert.Equal(new EmailResult(true, "<id-1@smtp-relay.mailin.fr>"), result);
        var (request, _) = Assert.Single(_brevo.Sent);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.brevo.com/v3/smtp/email", request.RequestUri!.ToString());
        Assert.Equal("xkeysib-test", Assert.Single(request.Headers.GetValues("api-key")));
        Assert.Contains("application/json", request.Headers.Accept.ToString(), StringComparison.Ordinal);
        var body = SentBody();
        Assert.Equal("post@example.invalid", body.GetProperty("sender").GetProperty("email").GetString());
        Assert.Equal("Garge", body.GetProperty("sender").GetProperty("name").GetString());
        Assert.Equal("kari@example.invalid", Assert.Single(body.GetProperty("to").EnumerateArray()).GetProperty("email").GetString());
        Assert.Equal("Your code", body.GetProperty("subject").GetString());
        Assert.Equal("<p>123456</p>", body.GetProperty("htmlContent").GetString());
        Assert.False(body.TryGetProperty("replyTo", out _));
        Assert.False(body.TryGetProperty("attachment", out _));
        Assert.False(body.GetProperty("to")[0].TryGetProperty("name", out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Without_a_tag_or_sandbox_the_body_is_unchanged(string? tag)
    {
        await Client(tag: tag).SendAsync(new EmailMessage("kari@example.invalid", "S", "B"));

        var (request, body) = Assert.Single(_brevo.Sent);
        Assert.Equal(
            """{"sender":{"email":"post@example.invalid","name":"Garge"},"to":[{"email":"kari@example.invalid"}],"subject":"S","htmlContent":"B"}""",
            body);
        Assert.False(request.Headers.Contains("X-Sib-Sandbox"));
    }

    [Fact]
    public async Task Sends_the_tag_in_tags()
    {
        await Client(tag: "garge").SendAsync(new EmailMessage("kari@example.invalid", "S", "B"));

        var body = SentBody();
        Assert.Equal("garge", Assert.Single(body.GetProperty("tags").EnumerateArray()).GetString());
        Assert.False(body.TryGetProperty("headers", out _));
    }

    [Fact]
    public async Task Sandbox_sends_the_drop_header_in_the_body()
    {
        await Client(sandbox: true).SendAsync(new EmailMessage("kari@example.invalid", "S", "B"));

        var (request, body) = Assert.Single(_brevo.Sent);
        Assert.Contains(""","headers":{"X-Sib-Sandbox":"drop"}}""", body, StringComparison.Ordinal);
        Assert.False(SentBody().TryGetProperty("tags", out _));
        Assert.False(request.Headers.Contains("X-Sib-Sandbox"));
    }

    [Fact]
    public async Task Sends_the_message_tags_after_the_app_tag_without_duplicates()
    {
        await Client(tag: "garge").SendAsync(new EmailMessage("kari@example.invalid", "S", "B") { Tags = ["order-7", "garge", "order-7", "Order-7"] });

        Assert.Equal(["garge", "order-7", "Order-7"], SentBody().GetProperty("tags").EnumerateArray().Select(t => t.GetString()));
    }

    [Fact]
    public async Task Sends_the_message_tags_without_an_app_tag()
    {
        await Client().SendAsync(new EmailMessage("kari@example.invalid", "S", "B") { Tags = ["order-7"] });

        Assert.Equal("order-7", Assert.Single(SentBody().GetProperty("tags").EnumerateArray()).GetString());
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task A_blank_tag_throws_and_sends_nothing(string tag)
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Client(tag: "garge").SendAsync(new EmailMessage("kari@example.invalid", "S", "B") { Tags = ["order-7", tag] }));

        Assert.Empty(_brevo.Sent);
    }

    [Fact]
    public async Task Sends_the_message_headers_in_the_body()
    {
        await Client().SendAsync(new EmailMessage("kari@example.invalid", "S", "B")
        {
            Headers = new Dictionary<string, string> { ["idempotencyKey"] = "3f1c9a52-7d4e-4b8a-9c1e-2a6f0d5b8e17" },
        });

        var (request, body) = Assert.Single(_brevo.Sent);
        Assert.Contains(""","headers":{"idempotencyKey":"3f1c9a52-7d4e-4b8a-9c1e-2a6f0d5b8e17"}}""", body, StringComparison.Ordinal);
        Assert.False(request.Headers.Contains("idempotencyKey"));
    }

    [Fact]
    public async Task Sandbox_adds_the_drop_header_to_the_message_headers()
    {
        await Client(sandbox: true).SendAsync(new EmailMessage("kari@example.invalid", "S", "B")
        {
            Headers = new Dictionary<string, string> { ["X-Order-Id"] = "7" },
        });

        var headers = SentBody().GetProperty("headers");
        Assert.Equal(("7", "drop"), (headers.GetProperty("X-Order-Id").GetString(), headers.GetProperty("X-Sib-Sandbox").GetString()));
    }

    [Theory]
    [InlineData("X-Sib-Sandbox", false)]
    [InlineData("x-sib-sandbox", true)]
    [InlineData("X-SIB-SANDBOX ", true)]
    public async Task A_sandbox_header_in_the_message_throws_and_sends_nothing(string name, bool sandbox)
    {
        var message = new EmailMessage("kari@example.invalid", "S", "B") { Headers = new Dictionary<string, string> { [name] = "none" } };

        await Assert.ThrowsAsync<ArgumentException>(() => Client(sandbox: sandbox).SendAsync(message));

        Assert.Empty(_brevo.Sent);
    }

    [Fact]
    public async Task Sends_the_reply_to_address_and_the_attachments()
    {
        await Client().SendAsync(new EmailMessage("kari@example.invalid", "Invoice", "<p>Thanks</p>")
        {
            ReplyTo = "ola@example.invalid",
            Attachments = [new EmailAttachment("invoice-0007.pdf", [1, 2, 3]), new EmailAttachment("terms.txt", Encoding.UTF8.GetBytes("ok"))],
        });

        var body = SentBody();
        Assert.Equal("ola@example.invalid", body.GetProperty("replyTo").GetProperty("email").GetString());
        var files = body.GetProperty("attachment").EnumerateArray().ToList();
        Assert.Equal(2, files.Count);
        Assert.Equal(("invoice-0007.pdf", "AQID"), (files[0].GetProperty("name").GetString(), files[0].GetProperty("content").GetString()));
        Assert.Equal(("terms.txt", "b2s="), (files[1].GetProperty("name").GetString(), files[1].GetProperty("content").GetString()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task A_blank_reply_to_is_left_out(string replyTo)
    {
        await Client().SendAsync(new EmailMessage("kari@example.invalid", "S", "B") { ReplyTo = replyTo });

        Assert.False(SentBody().TryGetProperty("replyTo", out _));
    }

    [Theory]
    [InlineData("http://localhost:5952/v3")]
    [InlineData("http://localhost:5952/v3/")]
    public async Task The_api_root_can_be_changed_with_or_without_a_trailing_slash(string baseUrl)
    {
        await Client(baseUrl).SendAsync(new EmailMessage("kari@example.invalid", "S", "B"));

        Assert.Equal("http://localhost:5952/v3/smtp/email", Assert.Single(_brevo.Sent).Request.RequestUri!.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task An_empty_recipient_throws_and_sends_nothing(string to)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Client().SendAsync(new EmailMessage(to, "S", "B")));

        Assert.Empty(_brevo.Sent);
    }

    [Fact]
    public async Task A_refusal_comes_back_as_a_result_and_is_logged()
    {
        _brevo.Respond = _ => Json(HttpStatusCode.BadRequest, """{"code":"invalid_parameter","message":"email is not valid in to"}""");

        var result = await Client().SendAsync(new EmailMessage("not-an-email", "S", "B"));

        Assert.Equal(new EmailResult(false, Error: "invalid_parameter: email is not valid in to") { Status = 400, Code = "invalid_parameter" }, result);
        var log = Assert.Single(_logger.Collector.GetSnapshot());
        Assert.Equal(LogLevel.Error, log.Level);
        Assert.Contains("status 400", log.Message, StringComparison.Ordinal);
        Assert.Contains("invalid_parameter: email is not valid in to", log.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_refusal_with_only_a_message_gives_the_message()
    {
        _brevo.Respond = _ => Json(HttpStatusCode.Unauthorized, """{"message":"Key not found"}""");

        Assert.Equal("Key not found", (await Client().SendAsync(new EmailMessage("kari@example.invalid", "S", "B"))).Error);
    }

    [Theory]
    [InlineData("<html>Bad gateway</html>")]
    [InlineData("{}")]
    [InlineData("")]
    public async Task A_refusal_without_brevo_error_json_gives_the_status(string body)
    {
        _brevo.Respond = _ => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent(body) };

        var result = await Client().SendAsync(new EmailMessage("kari@example.invalid", "S", "B"));

        Assert.Equal(new EmailResult(false, Error: "HTTP 502") { Status = 502 }, result);
        Assert.Null(result.Code);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, false)]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.TooManyRequests, false)]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.BadGateway, true)]
    [InlineData(HttpStatusCode.GatewayTimeout, true)]
    public async Task Only_a_4xx_refusal_is_sure_the_email_did_not_go_out(HttpStatusCode status, bool mayHaveBeenAccepted)
    {
        _brevo.Respond = _ => Json(status, """{"code":"failure","message":"Failed"}""");

        var result = await Client().SendAsync(new EmailMessage("kari@example.invalid", "S", "B"));

        Assert.Equal(mayHaveBeenAccepted, result.MayHaveBeenAccepted);
    }

    [Theory]
    [InlineData("duplicate_parameter", true)]
    [InlineData("invalid_parameter", false)]
    public async Task A_repeated_idempotency_key_may_have_been_accepted(string code, bool mayHaveBeenAccepted)
    {
        _brevo.Respond = _ => Json(HttpStatusCode.BadRequest, $$"""{"code":"{{code}}","message":"Email for the idempotency key has already been processed"}""");

        var result = await Client().SendAsync(new EmailMessage("kari@example.invalid", "S", "B"));

        Assert.Equal((400, code, mayHaveBeenAccepted), (result.Status, result.Code, result.MayHaveBeenAccepted));
    }

    [Fact]
    public async Task An_accepted_email_is_not_marked_as_maybe_accepted()
    {
        Assert.False((await Client().SendAsync(new EmailMessage("kari@example.invalid", "S", "B"))).MayHaveBeenAccepted);
    }

    [Fact]
    public async Task A_failed_connection_comes_back_as_a_result_and_is_logged()
    {
        _brevo.Respond = _ => throw new HttpRequestException("No such host is known.");

        var result = await Client().SendAsync(new EmailMessage("kari@example.invalid", "S", "B"));

        Assert.Equal(new EmailResult(false, Error: "No such host is known."), result);
        Assert.True(result.MayHaveBeenAccepted);
        Assert.Equal(LogLevel.Error, Assert.Single(_logger.Collector.GetSnapshot()).Level);
    }

    [Fact]
    public async Task A_timeout_comes_back_as_a_result()
    {
        _brevo.Respond = _ => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.");

        var result = await Client().SendAsync(new EmailMessage("kari@example.invalid", "S", "B"));

        Assert.False(result.Sent);
        Assert.Null(result.Status);
        Assert.True(result.MayHaveBeenAccepted);
    }

    [Fact]
    public async Task The_callers_own_cancellation_is_passed_on()
    {
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Client().SendAsync(new EmailMessage("kari@example.invalid", "S", "B"), cancel.Token));
    }

    [Fact]
    public async Task Reads_the_counts_for_the_last_days()
    {
        _brevo.Respond = _ => Json(HttpStatusCode.OK, """
            {"range":"2026-10-07|2026-10-13","requests":120,"delivered":115,"hardBounces":2,"softBounces":1,
             "clicks":9,"opens":40,"spamReports":1,"blocked":3,"invalid":4,"unsubscribed":0}
            """);

        var stats = await Client().GetAsync(7);

        Assert.Equal(new EmailStats(7, 120, 115, 2, 1, 1, 3, 4), stats);
        var (request, _) = Assert.Single(_brevo.Sent);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://api.brevo.com/v3/smtp/statistics/aggregatedReport?days=7", request.RequestUri!.ToString());
        Assert.Equal("xkeysib-test", Assert.Single(request.Headers.GetValues("api-key")));
    }

    [Fact]
    public async Task Counts_default_to_the_last_30_days()
    {
        _brevo.Respond = _ => Json(HttpStatusCode.OK, "{}");

        var stats = await Client().GetAsync();

        Assert.Equal(new EmailStats(30, 0, 0, 0, 0, 0, 0, 0), stats);
        Assert.EndsWith("days=30", _brevo.Sent[0].Request.RequestUri!.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("garge", "days=7&tag=garge")]
    [InlineData("nord & sør/2", "days=7&tag=nord%20%26%20s%C3%B8r%2F2")]
    public async Task Counts_only_the_tag_when_set(string tag, string query)
    {
        _brevo.Respond = _ => Json(HttpStatusCode.OK, "{}");

        await Client(tag: tag).GetAsync(7);

        Assert.Equal($"https://api.brevo.com/v3/smtp/statistics/aggregatedReport?{query}", Assert.Single(_brevo.Sent).Request.RequestUri!.AbsoluteUri);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    public async Task Counts_the_whole_account_without_a_tag(string? tag)
    {
        _brevo.Respond = _ => Json(HttpStatusCode.OK, "{}");

        await Client(tag: tag, sandbox: true).GetAsync(7);

        Assert.Equal("https://api.brevo.com/v3/smtp/statistics/aggregatedReport?days=7", Assert.Single(_brevo.Sent).Request.RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task Counts_that_cannot_be_read_throw()
    {
        _brevo.Respond = _ => Json(HttpStatusCode.Unauthorized, """{"message":"Key not found"}""");

        await Assert.ThrowsAsync<HttpRequestException>(() => Client().GetAsync());
    }

    [Fact]
    public void Brevo_reports_on_at_most_90_days()
    {
        Assert.Equal(90, ((IEmailStats)Client()).MaxDays);
    }

    [Fact]
    public async Task Counts_for_90_days_are_read()
    {
        _brevo.Respond = _ => Json(HttpStatusCode.OK, "{}");

        Assert.Equal(90, (await Client().GetAsync(90)).Days);
        Assert.EndsWith("days=90", _brevo.Sent[0].Request.RequestUri!.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(91)]
    public async Task Counts_outside_1_to_90_days_throw_and_ask_nothing(int days)
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Client().GetAsync(days));
        Assert.Empty(_brevo.Sent);
    }

    private static string LogPage(int? count, params string[] emails) =>
        $$"""{{{(count is null ? "" : $"\"count\":{count},")}}"transactionalEmails":[{{string.Join(',', emails)}}]}""";

    private static string Logged(string messageId, params string[] tags) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["email"] = "kari@example.invalid",
            ["subject"] = "Your receipt",
            ["templateId"] = null,
            ["messageId"] = messageId,
            ["uuid"] = "5c1b2e7a-0d3f-4c55-9f61-8a2b7c9e4d10",
            ["date"] = "2026-12-30T14:05:09.000+01:00",
            ["from"] = "post@example.invalid",
            ["tags"] = tags.Length == 0 ? null : tags,
        });

    [Fact]
    public async Task Finds_the_emails_to_an_address_with_a_tag()
    {
        _brevo.Respond = _ => Json(HttpStatusCode.OK, LogPage(1, Logged("<id-1@smtp-relay.mailin.fr>", "garge", "order-7")));

        var found = await Client().FindAsync("kari+shop@example.invalid", "order-7");

        var email = Assert.Single(found);
        Assert.Equal("<id-1@smtp-relay.mailin.fr>", email.MessageId);
        Assert.Equal(("kari@example.invalid", "Your receipt"), (email.To, email.Subject));
        Assert.Equal(new DateTimeOffset(2026, 12, 30, 14, 5, 9, TimeSpan.FromHours(1)), email.Date);
        Assert.Equal(["garge", "order-7"], email.Tags);
        var (request, _) = Assert.Single(_brevo.Sent);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://api.brevo.com/v3/smtp/emails?email=kari%2Bshop%40example.invalid&limit=500&offset=0", request.RequestUri!.AbsoluteUri);
        Assert.Equal("xkeysib-test", Assert.Single(request.Headers.GetValues("api-key")));
    }

    [Fact]
    public async Task Looks_the_recipient_up_in_lower_case()
    {
        _brevo.Respond = _ => Json(HttpStatusCode.OK, "{}");

        await Client().FindAsync("Kari.Nordmann@Example.Invalid", "order-7");

        Assert.Equal("?email=kari.nordmann%40example.invalid&limit=500&offset=0", Assert.Single(_brevo.Sent).Request.RequestUri!.Query);
    }

    [Fact]
    public async Task Finds_only_the_emails_with_the_exact_tag()
    {
        _brevo.Respond = _ => Json(HttpStatusCode.OK, LogPage(4,
            Logged("<a@x>", "order-7"), Logged("<b@x>", "Order-7", "order-70"), Logged("<c@x>"), Logged("<d@x>", "garge", "order-7")));

        var found = await Client().FindAsync("kari@example.invalid", "order-7");

        Assert.Equal(["<a@x>", "<d@x>"], found.Select(e => e.MessageId));
    }

    [Fact]
    public async Task Reads_every_page_of_the_log()
    {
        _brevo.Respond = request => request.RequestUri!.Query.EndsWith("offset=0", StringComparison.Ordinal)
            ? Json(HttpStatusCode.OK, LogPage(3, Logged("<a@x>", "order-7"), Logged("<b@x>", "order-8")))
            : Json(HttpStatusCode.OK, LogPage(3, Logged("<c@x>", "order-7")));

        var found = await Client().FindAsync("kari@example.invalid", "order-7");

        Assert.Equal(["<a@x>", "<c@x>"], found.Select(e => e.MessageId));
        Assert.Equal(["?email=kari%40example.invalid&limit=500&offset=0", "?email=kari%40example.invalid&limit=500&offset=2"],
            _brevo.Sent.Select(s => s.Request.RequestUri!.Query));
    }

    [Fact(Timeout = 30_000)]
    public async Task A_full_page_without_a_count_reads_the_next_page()
    {
        var full = Enumerable.Range(0, BrevoClient.LogPageSize).Select(i => Logged($"<{i}@x>", i == 0 ? "order-7" : "order-8")).ToArray();
        _brevo.Respond = request => request.RequestUri!.Query.EndsWith("offset=0", StringComparison.Ordinal)
            ? Json(HttpStatusCode.OK, LogPage(null, full))
            : Json(HttpStatusCode.OK, LogPage(null, Logged("<last@x>", "order-7")));

        var found = await Client().FindAsync("kari@example.invalid", "order-7", TestContext.Current.CancellationToken);

        Assert.Equal(["<0@x>", "<last@x>"], found.Select(e => e.MessageId));
        Assert.EndsWith("offset=500", _brevo.Sent[1].Request.RequestUri!.Query, StringComparison.Ordinal);
        Assert.Equal(2, _brevo.Sent.Count);
    }

    [Fact(Timeout = 30_000)]
    public async Task An_empty_page_before_the_count_throws()
    {
        _brevo.Respond = request => request.RequestUri!.Query.EndsWith("offset=0", StringComparison.Ordinal)
            ? Json(HttpStatusCode.OK, LogPage(5, Logged("<a@x>", "order-7")))
            : Json(HttpStatusCode.OK, LogPage(5));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Client().FindAsync("kari@example.invalid", "order-7", TestContext.Current.CancellationToken));
        Assert.Equal(2, _brevo.Sent.Count);
    }

    [Fact(Timeout = 30_000)]
    public async Task A_log_that_never_ends_throws()
    {
        _brevo.Respond = _ => Json(HttpStatusCode.OK, LogPage(1_000_000, Logged("<a@x>", "order-7")));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Client().FindAsync("kari@example.invalid", "order-7", TestContext.Current.CancellationToken));
        Assert.Equal(BrevoClient.MaxLogPages, _brevo.Sent.Count);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"count":0,"transactionalEmails":[]}""")]
    public async Task An_empty_log_finds_nothing(string json)
    {
        _brevo.Respond = _ => Json(HttpStatusCode.OK, json);

        Assert.Empty(await Client().FindAsync("kari@example.invalid", "order-7"));
        Assert.Null(await Client().FindByMessageIdAsync("<id-1@smtp-relay.mailin.fr>"));
    }

    [Fact]
    public async Task Finds_an_email_by_its_message_id()
    {
        _brevo.Respond = _ => Json(HttpStatusCode.OK, LogPage(1, Logged("<id-1@smtp-relay.mailin.fr>", "order-7")));

        var email = await Client().FindByMessageIdAsync("<id-1@smtp-relay.mailin.fr>");

        Assert.Equal(("<id-1@smtp-relay.mailin.fr>", "kari@example.invalid"), (email?.MessageId, email?.To));
        Assert.Equal("https://api.brevo.com/v3/smtp/emails?messageId=%3Cid-1%40smtp-relay.mailin.fr%3E",
            Assert.Single(_brevo.Sent).Request.RequestUri!.AbsoluteUri);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task A_log_that_cannot_be_read_throws(HttpStatusCode status)
    {
        _brevo.Respond = _ => Json(status, """{"code":"not_found","message":"No email found"}""");

        await Assert.ThrowsAsync<HttpRequestException>(() => Client().FindAsync("kari@example.invalid", "order-7"));
        await Assert.ThrowsAsync<HttpRequestException>(() => Client().FindByMessageIdAsync("<id-1@smtp-relay.mailin.fr>"));
    }

    [Fact]
    public async Task A_failed_connection_to_the_log_throws()
    {
        _brevo.Respond = _ => throw new HttpRequestException("No such host is known.");

        await Assert.ThrowsAsync<HttpRequestException>(() => Client().FindAsync("kari@example.invalid", "order-7"));
        await Assert.ThrowsAsync<HttpRequestException>(() => Client().FindByMessageIdAsync("<id-1@smtp-relay.mailin.fr>"));
    }

    [Fact]
    public async Task A_timeout_on_the_log_throws()
    {
        _brevo.Respond = _ => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.");

        await Assert.ThrowsAsync<TaskCanceledException>(() => Client().FindAsync("kari@example.invalid", "order-7"));
        await Assert.ThrowsAsync<TaskCanceledException>(() => Client().FindByMessageIdAsync("<id-1@smtp-relay.mailin.fr>"));
    }

    [Theory]
    [InlineData("<html>Bad gateway</html>")]
    [InlineData("null")]
    [InlineData("")]
    public async Task A_log_answer_that_is_not_json_throws(string body)
    {
        _brevo.Respond = _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        await Assert.ThrowsAsync<JsonException>(() => Client().FindAsync("kari@example.invalid", "order-7"));
        await Assert.ThrowsAsync<JsonException>(() => Client().FindByMessageIdAsync("<id-1@smtp-relay.mailin.fr>"));
    }

    [Theory]
    [InlineData("", "order-7")]
    [InlineData("kari@example.invalid", " ")]
    public async Task A_blank_address_or_tag_throws_and_asks_nothing(string to, string tag)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Client().FindAsync(to, tag));
        await Assert.ThrowsAsync<ArgumentException>(() => Client().FindByMessageIdAsync(" "));
        Assert.Empty(_brevo.Sent);
    }

    private static Dictionary<string, string?> Settings(string? apiKey = "k", string? email = "post@example.invalid", string? name = "Garge", string? baseUrl = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["BrevoSettings:ApiKey"] = apiKey,
            ["BrevoSettings:SenderEmail"] = email,
            ["BrevoSettings:SenderName"] = name,
        };
        if (baseUrl is not null)
            settings["BrevoSettings:BaseUrl"] = baseUrl;
        return settings;
    }

    [Fact]
    public void Registration_binds_the_section_and_resolves_the_services()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(Settings(baseUrl: "http://localhost:5952/v3")).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddAppKitBrevo(config.GetSection("BrevoSettings"));
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<BrevoOptions>>().Value;
        Assert.Equal(("k", "post@example.invalid", "Garge", "http://localhost:5952/v3"), (options.ApiKey, options.SenderEmail, options.SenderName, options.BaseUrl));
        Assert.IsType<BrevoClient>(provider.GetRequiredService<IEmailSender>());
        Assert.IsType<BrevoClient>(provider.GetRequiredService<IEmailStats>());
        Assert.IsType<BrevoClient>(provider.GetRequiredService<IEmailLog>());
    }

    [Fact]
    public void The_api_root_defaults_to_brevo()
    {
        Assert.Equal("https://api.brevo.com/v3/", new BrevoOptions().BaseUrl);
    }

    [Fact]
    public void Tag_and_sandbox_are_off_by_default_and_bind_from_the_section()
    {
        Assert.Equal((null, false), (new BrevoOptions().Tag, new BrevoOptions().Sandbox));

        var settings = Settings();
        settings["BrevoSettings:Tag"] = "garge";
        settings["BrevoSettings:Sandbox"] = "true";
        var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddAppKitBrevo(config.GetSection("BrevoSettings"));
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<BrevoOptions>>().Value;
        Assert.Equal(("garge", true), (options.Tag, options.Sandbox));
    }

    [Theory]
    [InlineData(null, "post@example.invalid", "Garge", null)]
    [InlineData("k", " ", "Garge", null)]
    [InlineData("k", "post@example.invalid", "", null)]
    [InlineData("k", "post@example.invalid", "Garge", "api.brevo.com/v3")]
    public async Task Missing_settings_stop_the_app(string? apiKey, string? email, string? name, string? baseUrl)
    {
        using var host = new HostBuilder()
            .ConfigureAppConfiguration(c => c.AddInMemoryCollection(Settings(apiKey, email, name, baseUrl)))
            .ConfigureServices((context, s) => s.AddAppKitBrevo(context.Configuration.GetSection("BrevoSettings")))
            .Build();

        await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
    }

    [Fact]
    public async Task A_missing_setting_names_the_section_it_was_read_from()
    {
        using var host = new HostBuilder()
            .ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Email:Brevo:SenderEmail"] = "post@example.invalid",
                ["Email:Brevo:SenderName"] = "Garge",
            }))
            .ConfigureServices((context, s) => s.AddAppKitBrevo(context.Configuration.GetSection("Email:Brevo")))
            .Build();

        var ex = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
        Assert.Equal(["Email:Brevo:ApiKey is required."], ex.Failures);
    }
}
