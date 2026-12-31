namespace SjolystInnovation.AppKit.Email;

/// <summary>One transactional email to one recipient.</summary>
/// <param name="To">The recipient's address.</param>
/// <param name="Subject">The subject line.</param>
/// <param name="HtmlBody">The whole HTML body.</param>
public sealed record EmailMessage(string To, string Subject, string HtmlBody)
{
    /// <summary>The address replies go to instead of the sender, for example the person who filled in a contact form.</summary>
    public string? ReplyTo { get; init; }

    /// <summary>The files sent with the email. Defaults to none.</summary>
    public IReadOnlyList<EmailAttachment> Attachments { get; init; } = [];

    /// <summary>
    /// The tags sent with the email, next to the app's own tag. A tag can be the app's own id for the email,
    /// so <see cref="IEmailLog.FindAsync"/> can find it later. Defaults to none.
    /// </summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>
    /// The custom headers sent with the email, by name. The provider decides which headers it takes.
    /// Defaults to none.
    /// </summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();
}

/// <summary>A file sent with an email. The provider takes its type from the file name's extension.</summary>
/// <param name="Name">The file name, such as <c>invoice-0007.pdf</c>. Its extension sets the type.</param>
/// <param name="Content">The file's bytes.</param>
public sealed record EmailAttachment(string Name, byte[] Content);

/// <summary>The result of sending an email, including whether the provider accepted it for delivery.</summary>
/// <param name="Sent">Whether the provider accepted the email.</param>
/// <param name="MessageId">The provider's id for an accepted email.</param>
/// <param name="Error">The reason the email was not accepted, as the provider or the connection reported it.</param>
public sealed record EmailResult(bool Sent, string? MessageId = null, string? Error = null)
{
    /// <summary>
    /// The HTTP status of a refusal. Null when the email was accepted, or when the connection failed or timed
    /// out, so the provider may have accepted the email without the answer arriving.
    /// </summary>
    public int? Status { get; init; }

    /// <summary>The provider's error code for a refusal, such as <c>duplicate_parameter</c>. Null when the provider gave none.</summary>
    public string? Code { get; init; }

    /// <summary>
    /// Whether an email that was not accepted may still have gone out. A failed connection, a timeout, or a
    /// 5xx status leaves it open. So does Brevo's <c>duplicate_parameter</c> code, because Brevo already
    /// processed an email with the same idempotency key. Any other refusal with a 4xx status is sure.
    /// </summary>
    public bool MayHaveBeenAccepted => !Sent && (Status is null || Status >= 500 || Code == "duplicate_parameter");
}

/// <summary>The delivery counts over the last days, including today.</summary>
/// <param name="Days">The number of days the counts cover.</param>
/// <param name="Requests">The emails sent to the provider.</param>
/// <param name="Delivered">The emails delivered.</param>
/// <param name="HardBounces">The emails refused for good, such as to an address that does not exist.</param>
/// <param name="SoftBounces">The emails refused for now, such as to a full mailbox.</param>
/// <param name="SpamReports">The emails that recipients marked as spam.</param>
/// <param name="Blocked">The emails the provider did not send, such as to an address that bounced before.</param>
/// <param name="Invalid">The emails to an address that is not valid.</param>
public sealed record EmailStats(int Days, int Requests, int Delivered, int HardBounces, int SoftBounces, int SpamReports, int Blocked, int Invalid);

/// <summary>Sends transactional email.</summary>
public interface IEmailSender
{
    /// <summary>
    /// Sends <paramref name="message"/>. A refusal or a failed connection does not throw. The sender logs
    /// it and returns a result with <see cref="EmailResult.Sent"/> set to false. Only cancellation and a
    /// message without a recipient or with a blank tag throw.
    /// </summary>
    Task<EmailResult> SendAsync(EmailMessage message, CancellationToken cancellationToken = default);
}

/// <summary>Reads delivery statistics.</summary>
public interface IEmailStats
{
    /// <summary>The most days the provider reports on. Defaults to <see cref="int.MaxValue"/>, no limit.</summary>
    int MaxDays => int.MaxValue;

    /// <summary>
    /// Gets the counts for the last <paramref name="days"/> days. Throws when <paramref name="days"/> is below 1
    /// or above <see cref="MaxDays"/>, or the provider cannot be read.
    /// </summary>
    Task<EmailStats> GetAsync(int days = 30, CancellationToken cancellationToken = default);
}

/// <summary>An email the provider logged as sent.</summary>
/// <param name="MessageId">The provider's id for the email.</param>
/// <param name="To">The recipient's address.</param>
/// <param name="Subject">The subject line.</param>
/// <param name="Date">When the provider took the email.</param>
/// <param name="Tags">The tags the email was sent with.</param>
public sealed record SentEmail(string MessageId, string To, string Subject, DateTimeOffset Date, IReadOnlyList<string> Tags);

/// <summary>Finds emails in the provider's log of sent emails.</summary>
public interface IEmailLog
{
    /// <summary>
    /// Finds the emails to <paramref name="recipient"/> that were sent with <paramref name="tag"/>. Brevo stores
    /// addresses in lower case and matches them by exact case, so the recipient is looked up in lower case.
    /// Throws when <paramref name="recipient"/> or
    /// <paramref name="tag"/> is blank, or the log cannot be read in full, and never answers none on an
    /// error. The Brevo log looks only at the last 30 days and leaves out every email sent in sandbox mode,
    /// so such emails are never found. An empty answer right after a lost answer to a send does not prove the
    /// email was not sent, because Brevo does not document how soon an accepted email shows up in its log.
    /// </summary>
    Task<IReadOnlyList<SentEmail>> FindAsync(string recipient, string tag, CancellationToken cancellationToken = default);

    /// <summary>
    /// Finds the email with the provider's id <paramref name="messageId"/>, or null when there is none.
    /// Throws when <paramref name="messageId"/> is blank or the log cannot be read.
    /// </summary>
    Task<SentEmail?> FindByMessageIdAsync(string messageId, CancellationToken cancellationToken = default);
}
