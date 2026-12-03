namespace BorgStudio.Server.Domain.Notifications;

/// <summary>What the server tells users about; each user switches them on and off.</summary>
public enum NotificationEvent
{
    /// <summary>A scheduled backup did not arrive in time, or there was no backup for too long.</summary>
    Overdue,

    /// <summary>An app reported a failed backup.</summary>
    BackupFailed,

    /// <summary>A check, prune or compact the server ran itself failed.</summary>
    MaintenanceFailed,

    /// <summary>A repository nears its quota, or the server's storage runs low.</summary>
    StorageLow,
}

/// <summary>How an SMTP connection is secured.</summary>
public enum SmtpSecurity
{
    /// <summary>TLS on connect for port 465, STARTTLS where the server offers it otherwise.</summary>
    Auto,

    /// <summary>STARTTLS, required.</summary>
    StartTls,

    /// <summary>TLS from the start (usually port 465).</summary>
    SslOnConnect,

    /// <summary>No encryption (only for mail servers in the local network).</summary>
    None,
}

/// <summary>What a webhook sends.</summary>
public enum WebhookFormat
{
    /// <summary>BorgStudio's own JSON (all details), for scripts and home automation.</summary>
    Json,

    /// <summary>ntfy: the URL is the topic, e.g. https://ntfy.sh/my-backups.</summary>
    Ntfy,

    /// <summary>A Discord channel webhook.</summary>
    Discord,

    /// <summary>A Slack incoming webhook.</summary>
    Slack,

    /// <summary>Gotify: the URL ends in /message; the app token goes in the header X-Gotify-Key.</summary>
    Gotify,
}

/// <summary>
/// The mail server the server sends e-mail through; administrators set it up once for everyone.
/// The password is stored encrypted (<see cref="ProtectedPassword"/>).
/// </summary>
public sealed record MailServer(string Host, int Port, SmtpSecurity Security, string? UserName, string? ProtectedPassword, string From)
{
    public const int MaxHostLength = 255;

    public const int MaxAddressLength = 254;

    public const int MaxUserNameLength = 256;
}

/// <summary>
/// A user's webhook. Its URL (often a secret itself, e.g. Discord's) and the header value are stored encrypted.
/// </summary>
public sealed record WebhookTarget(
    Guid Id, string Name, WebhookFormat Format, string ProtectedUrl, string? HeaderName, string? ProtectedHeaderValue, bool Enabled = true)
{
    public const int MaxNameLength = 64;

    public const int MaxUrlLength = 2048;

    public const int MaxHeaderNameLength = 64;

    public const int MaxHeaderValueLength = 1024;

    /// <summary>The header a format usually wants for its token.</summary>
    public static string? SuggestedHeader(WebhookFormat format) => format switch
    {
        WebhookFormat.Gotify => "X-Gotify-Key",
        WebhookFormat.Ntfy or WebhookFormat.Json => "Authorization",
        _ => null,
    };
}

/// <summary>Who a user is, as far as notifications go: where they go, what about and when the summary comes.</summary>
public sealed class NotificationSettings
{
    public const int MaxWebhooks = 10;

    public static readonly TimeOnly DefaultSummaryTime = new(8, 0);

    public static IReadOnlyList<NotificationEvent> AllEvents { get; } = Enum.GetValues<NotificationEvent>();

    private NotificationSettings()
    {
    }

    /// <summary>A user who has not changed anything: e-mail to their own address, about everything.</summary>
    public static NotificationSettings Default(string userId) => new() { UserId = userId };

    public string UserId { get; private set; } = string.Empty;

    /// <summary>Send e-mail (needs a mail server and an address).</summary>
    public bool EmailEnabled { get; set; } = true;

    /// <summary>Where e-mail goes; <c>null</c>: the address of the account.</summary>
    public string? EmailAddress { get; set; }

    public List<WebhookTarget> Webhooks { get; private set; } = [];

    /// <summary>The events the user wants to hear about.</summary>
    public List<NotificationEvent> Events { get; private set; } = [.. AllEvents];

    /// <summary>When the daily summary comes (server time).</summary>
    public TimeOnly SummaryTime { get; set; } = DefaultSummaryTime;

    /// <summary>Administrators: about every repository; off: only their own.</summary>
    public bool AllRepositories { get; set; } = true;

    /// <summary>About the backups of the user's computers in repositories others share with them.</summary>
    public bool SharedRepositories { get; set; }

    /// <summary>The language messages are written in (the one the user last saved in); <c>null</c>: the server's.</summary>
    public string? Language { get; set; }

    public const int MaxLanguageLength = 16;

    /// <summary>The (server) day the last daily summary was due; <c>null</c>: none yet.</summary>
    public DateOnly? LastSummaryOn { get; set; }

    public bool Wants(NotificationEvent notificationEvent) => Events.Contains(notificationEvent);

    public void SetEvents(IEnumerable<NotificationEvent> events) =>
        Events = [.. events.Distinct().Where(AllEvents.Contains).Order()];

    /// <summary>Adds the webhook or replaces the one with its id.</summary>
    public void SetWebhook(WebhookTarget webhook)
    {
        var index = Webhooks.FindIndex(w => w.Id == webhook.Id);
        if (index < 0)
        {
            if (Webhooks.Count >= MaxWebhooks)
            {
                throw new InvalidOperationException($"At most {MaxWebhooks} webhooks.");
            }

            Webhooks = [.. Webhooks, webhook];
            return;
        }

        var list = Webhooks.ToList();
        list[index] = webhook;
        Webhooks = list;
    }

    public bool RemoveWebhook(Guid id)
    {
        var remaining = Webhooks.Where(w => w.Id != id).ToList();
        if (remaining.Count == Webhooks.Count)
        {
            return false;
        }

        Webhooks = remaining;
        return true;
    }
}
