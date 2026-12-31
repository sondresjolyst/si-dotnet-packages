# SjolystInnovation.AppKit.Email

This package sends transactional email through the Brevo API and reads Brevo's delivery statistics.
Use it for the emails your app sends one at a time, such as contact form messages, receipts, and sign-in
codes. A send returns a result instead of throwing, so an email that Brevo refuses never breaks the
request that sends it. A branded layout with the company details is included, and your app writes the
body.

```sh
dotnet add package SjolystInnovation.AppKit.Email
```

The package targets .NET 11 (`net11.0`), so your app must target .NET 11 or later.

## Get started

`AddAppKitBrevo` registers `IEmailSender`, `IEmailStats` and `IEmailLog` with settings from the
configuration section you pass.

```csharp
using System.Net;
using SjolystInnovation.AppKit.Email;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddAppKitBrevo(builder.Configuration.GetSection("BrevoSettings"));

var app = builder.Build();

app.MapPost("/api/contact", async (ContactRequest request, IEmailSender email, CancellationToken cancellationToken) =>
{
    var message = new EmailMessage("post@example.com", "New enquiry", $"<p>{WebUtility.HtmlEncode(request.Message)}</p>")
    {
        ReplyTo = request.Email,
    };
    var result = await email.SendAsync(message, cancellationToken);
    return result.Sent ? Results.NoContent() : Results.Problem("The message could not be sent.");
});

app.Run();

public sealed record ContactRequest(string Email, string Message);
```

```json
"BrevoSettings": {
  "ApiKey": "xkeysib-...",
  "SenderEmail": "post@example.com",
  "SenderName": "Example"
}
```

| Setting | Default | Meaning |
| --- | --- | --- |
| `ApiKey` | None | Sent as the `api-key` header. Required. |
| `SenderEmail` | None | The From address. Brevo must know it as a sender. Required. |
| `SenderName` | None | The From name. Required. |
| `BaseUrl` | `https://api.brevo.com/v3/` | The API root. Point it at a fake Brevo in tests. |
| `Tag` | None | Sent in `tags` on each email, before the message's own tags, and the statistics count only emails with it. Useful when several apps share one Brevo account. |
| `Sandbox` | `false` | When true, each email carries the `X-Sib-Sandbox: drop` header. Brevo accepts it but neither delivers nor logs it, so `IEmailLog` never finds it. |

If the key, the sender address, or the sender name is missing, or the API root is not an absolute
URL, the app fails to start. The error names the setting by its full path, such as
`BrevoSettings:ApiKey is required.`

## Send an email

```csharp
var result = await email.SendAsync(new EmailMessage("kari@example.no", "Your invoice", html)
{
    ReplyTo = "post@example.com",
    Attachments = [new EmailAttachment("invoice-0007.pdf", pdf)],
});
```

`IEmailSender.SendAsync` posts to `smtp/email`. Brevo takes each attachment's type from its file
name. If the recipient is empty, `SendAsync` throws `ArgumentException`. If the reply-to is blank, it
is left out.

| Outcome | Result |
| --- | --- |
| Brevo accepts it | `Sent` is true and `MessageId` is Brevo's ID. `Status` is null. |
| Brevo refuses it with a 4xx status | `Sent` is false, `Status` is the HTTP status, `Code` is Brevo's error code, and `Error` holds Brevo's code and message. `MayHaveBeenAccepted` is false. The client logs it as an error. |
| Brevo refuses a repeated idempotency key | As for a 4xx, with `Status` 400 and `Code` `duplicate_parameter`. `MayHaveBeenAccepted` is true, because Brevo already processed an email with this key. |
| Brevo answers with a 5xx status | As for a 4xx, but `MayHaveBeenAccepted` is true, because the email may still have gone out. |
| The connection fails or times out | `Sent` is false, `Status` and `Code` are null, and `Error` holds the exception message. `MayHaveBeenAccepted` is true, because Brevo may still have accepted the email. The client logs it as an error. |
| The caller cancels | `SendAsync` throws `OperationCanceledException`. |

Only a 4xx status with another code is a sure refusal. `Code` is null when Brevo's answer has no code. The log names the
status and Brevo's reason, never the recipient.

## Tags and headers

```csharp
await email.SendAsync(new EmailMessage("kari@example.no", "Your receipt", html)
{
    Tags = ["order-7"],
    Headers = new Dictionary<string, string> { ["X-Order-Id"] = "7" },
});
```

`Tags` are sent in `tags`, after the `Tag` setting. A tag sent twice is sent once, and tags differ by
case. `Headers` are sent in `headers`, next to `X-Sib-Sandbox: drop` when `Sandbox` is on. Brevo's API
reference says header names must use Title-Case-Format, and headers not in this format "are
automatically converted". It does not support standard email headers. If a tag is blank, or a header
is named `X-Sib-Sandbox` in any case, `SendAsync` throws `ArgumentException`, because only the
`Sandbox` setting turns sandbox mode on.

## Find a sent email

`IEmailLog` reads Brevo's log of sent emails from `smtp/emails`.

| Method | Answer |
| --- | --- |
| `FindAsync(recipient, tag)` | Every email to `recipient` with `tag` among its tags, from the last 30 days. Tags match by exact case. |
| `FindByMessageIdAsync(messageId)` | The email with Brevo's ID, or null. |

Each `SentEmail` has Brevo's `MessageId`, the recipient in `To`, the `Subject`, the `Date`, and the
`Tags`. Brevo stores addresses in lower case and matches them by exact case, so `FindAsync` looks the
recipient up in lower case. Brevo never logs an email sent with `Sandbox` on, so it is never found.

If an argument is blank, the methods throw `ArgumentException`. If Brevo answers with an error, the
connection fails or times out, or the answer is not its log, they throw, and never answer none. If the
log ends before the count Brevo gave, or goes on past 100 pages, `FindAsync` throws
`InvalidOperationException`. A caller that read an error as none could send the email twice.

An empty answer right after a lost answer to a send does not prove the email was not sent. Brevo does
not document how soon an accepted email shows up in its log. Brevo can refuse a lookup with 429 Too
Many Requests under its [rate limits](https://developers.brevo.com/docs/api-limits), and the lookup
then throws `HttpRequestException`. Do not poll the log in a tight loop.

## Send an email exactly once

Brevo's idempotency guide describes an `idempotencyKey` header, sent in `headers` to `smtp/email`. It
says "The `idempotencyKey` must be a UUID" and "The TTL for `idempotencyKey` is 30 minutes". A request
with a key used in the last 30 minutes gets a `duplicate_parameter` error, and Brevo does not process
it. Its message reads "Email for the idempotency key has already been processed". So `Code` set to
`duplicate_parameter` means Brevo processed a request with that key earlier, and
`MayHaveBeenAccepted` is true.

Give each email a UUID that your app stores with it before the first attempt, and send that key on
the first attempt and on every retry:

```csharp
var message = new EmailMessage(order.Email, "Your receipt", html)
{
    Tags = [$"receipt-{order.Id}"],
    Headers = new Dictionary<string, string> { ["idempotencyKey"] = order.ReceiptKey.ToString() },
};
var result = await email.SendAsync(message, cancellationToken);
var sent = result.Sent || result.Code == "duplicate_parameter";
```

If `sent` is false and `MayHaveBeenAccepted` is true, send the same message again within 30 minutes of
the first attempt. After 30 minutes the key no longer guards the email. Before a retry then, call
`FindAsync` with the recipient and the tag as a fallback. An email it finds went out. An empty answer
does not prove that it did not.

## Branded layout

`EmailLayout.Render` wraps your email in a branded layout: a colored header with the brand name, the
company details and a badge, then a heading, your body, an optional button, optional HTML after the
button, and an optional footer line. It uses tables and inline styles, so common email clients show it
the same way. On screens narrower than 480 pixels the badge moves under the company details, in
clients that read the style in the head. The AppKit.Auth emails use the same layout.

```csharp
var company = new EmailCompany("Example")
{
    LegalName = "Example AS",
    OrgNumber = "923202374",
    VatRegistered = true,
    RegisterName = "Foretaksregisteret",
    Address = "Torget 2, 5014 Bergen",
    Email = "post@example.com",
};

var html = EmailLayout.Render(new EmailLayoutRequest(company, EmailLayoutLanguage.Norwegian, "Betalingslenke", "Ny betalingslenke",
    $"<p style=\"margin:0 0 10px;{EmailLayout.TextStyle}\">Ordrenummer: <strong>{WebUtility.HtmlEncode(reference)}</strong></p>")
{
    HeaderColor = "#0f3d3a",
    AccentColor = "#00887a",
    Button = new EmailButton("Betal med Vipps", paymentUrl),
});
await email.SendAsync(new EmailMessage(buyer, "Ny betalingslenke", html), cancellationToken);
```

| Request | Default | Meaning |
| --- | --- | --- |
| `Company` | None | The company details for the header. Blank details are left out. |
| `Language` | None | `EmailLayoutLanguage.English` or `Norwegian`, for the organization number label. |
| `Badge`, `Heading` | None | Plain text. The layout encodes it. |
| `BodyHtml` | None | Your HTML, with every value already encoded. `EmailLayout.TextStyle` gives paragraphs the layout's text style. |
| `HeaderColor` | `#182232` | The header band, as `#rrggbb`. |
| `AccentColor` | `#0284c7` | The button, as `#rrggbb`. |
| `Button` | None | The button text and an absolute http or https address. |
| `AfterButtonHtml` | None | Your HTML after the button, already encoded. |
| `Footer` | None | A plain text line at the bottom. The layout encodes it. |

Text on the header and the button is white. If a color is too light for white text, with a WCAG
contrast below 3 to 1, that text turns near black. `EmailLayout.ReadsOnWhite` makes the same check
for your own colored text. A color that is not `#rrggbb`, or a button address that is not an absolute
http or https address, throws `ArgumentException`.

The header lists the legal name, the organization number line, the address and the email. Pass the
organization number as stored. `EmailLayout.OrgNumberLine` writes the line in the email's language:

| `OrgNumber` | `VatRegistered` | `RegisterName` | Norwegian | English |
| --- | --- | --- | --- | --- |
| `923202374` | `false` | None | `Org.nr. 923 202 374` | `Org. no. 923 202 374` |
| `923202374` | `true` | None | `Org.nr. 923 202 374 MVA` | `Org. no. 923 202 374 MVA` |
| `923202374` | `true` | `Foretaksregisteret` | `Org.nr. 923 202 374 MVA Foretaksregisteret` | `Org. no. 923 202 374 MVA Foretaksregisteret` |
| Blank | Either | Either | No line | No line |

Nine digits, with or without spaces, are grouped in threes. Anything else is shown trimmed as given.
Both languages write `MVA`, because Norwegian bookkeeping rules (bokføringsforskriften § 5-1-2) put
those letters after the organization number of a business in the VAT register, also in English.
`EmailLayout.CompanyLines` gives the same company lines as plain text, for a plain text email or a
footer of your own.

## Check an address a user typed

`EmailAddress.IsSingle` tells whether a typed address is one plain address and nothing else. Use it
before the address becomes a recipient or a `ReplyTo`, so a user cannot add recipients or a display
name to your email.

```csharp
var address = request.Email?.Trim();
if (!EmailAddress.IsSingle(address))
    return Results.ValidationProblem(new Dictionary<string, string[]> { ["email"] = ["Enter one email address."] });
// Use address, not request.Email, as the recipient or the ReplyTo.
```

It returns false for a blank value, a list separator (comma or semicolon), a display name, angle
brackets, quotes, a backslash, a domain literal in square brackets, a line break, a NUL character, and a trailing dot.
Surrounding spaces are allowed, and plus addressing such as `kari+shop@example.no` is accepted.

## Limit receipts

`EmailReceiptGate` decides whether your app may send a receipt to a typed address. A mailbox gets one
receipt per window, and all mailboxes together get a capped number per hour. Spellings of one mailbox
count as one: the case, a `+tag`, and for Gmail the dots in the name and `googlemail.com`.

```csharp
builder.Services.AddAppKitEmailReceiptGate(o => o.GlobalLimit = 20);

app.MapPost("/api/contact", async (ContactRequest request, EmailReceiptGate gate, IEmailSender email) =>
{
    var address = request.Email?.Trim();
    if (!EmailAddress.IsSingle(address))
        return Results.ValidationProblem(new Dictionary<string, string[]> { ["email"] = ["Enter one email address."] });

    // Send your own copy first. The gate only guards the receipt.
    if (gate.TryAcquire(address!))
        await email.SendAsync(new EmailMessage(address!, "We got your message", "<p>Thank you.</p>"));
    return Results.NoContent();
});
```

`AddAppKitEmailReceiptGate` also takes a configuration section. The gate is a singleton that keeps its
counts in memory, so each app instance counts for itself. It uses the registered `TimeProvider`, or the
system clock if there is none.

| Setting | Default | Meaning |
| --- | --- | --- |
| `AddressWindow` | 10 minutes | How long a mailbox waits between receipts. |
| `GlobalWindow` | 1 hour | The period that `GlobalLimit` counts over. |
| `GlobalLimit` | 30 | The most receipts across all mailboxes in `GlobalWindow`. |

A window or limit that is not above zero stops the app at startup. `TryAcquire` returns false for an address longer than 254 characters, `EmailReceiptGate.MaxAddressLength`. `TryAcquire` counts a send as soon as it returns true. A refused receipt is not counted.
`EmailReceiptGate.Mailbox` gives the folded mailbox name if you need it for logging or storage.

## Read statistics

```csharp
var stats = await emailStats.GetAsync(days: 30);
```

`IEmailStats.GetAsync` reads Brevo's aggregated report for the last `days` days, today included. The
`EmailStats` it returns counts requests, delivered, hard and soft bounces, spam reports, blocked, and
invalid. If `Tag` is set, it counts only emails with that tag. Brevo reports on at most 90 days, which
`IEmailStats.MaxDays` gives. If `days` is below 1 or above `MaxDays`, or Brevo cannot be read,
`GetAsync` throws. Another provider can implement `IEmailStats` and set `MaxDays` to its own limit. It
defaults to no limit.

`MapAppKitEmailStats` maps the stats for an admin page, behind the `Admin` policy by default:

```csharp
app.MapAppKitEmailStats();                                          // GET /api/admin/email-stats
app.MapAppKitEmailStats("/admin/mail", o => o.Policy = "Support");  // another route and policy
```

| Request | Answer |
| --- | --- |
| `GET` or `GET ?days=7` | `200 { days, requests, delivered, hardBounces, softBounces, spamReports, blocked, invalid }`. `days` defaults to 30. |
| `days` below 1 | `400`, a validation problem on `days`: `Must be at least 1.` |
| `days` above `MaxDays`, 90 for Brevo | `400`, a validation problem on `days`: `Must be at most 90.` Brevo is not asked. |
| Brevo cannot be read | `502`, a problem with the `detail` `Failed to fetch email stats from Brevo.` The endpoint logs the error. |

The endpoint needs ASP.NET Core, so the package references the `Microsoft.AspNetCore.App` framework.

## Links

- [Source code](https://github.com/sondresjolyst/si-dotnet-packages/tree/main/src/SjolystInnovation.AppKit.Email)
- [Changelog](https://github.com/sondresjolyst/si-dotnet-packages/blob/main/src/SjolystInnovation.AppKit.Email/CHANGELOG.md)
- [All AppKit packages](https://github.com/sondresjolyst/si-dotnet-packages/blob/main/README.md)
