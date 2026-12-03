using BorgStudio.Server.Domain.Notifications;

namespace BorgStudio.Server.Application.Abstractions.Notifications;

/// <summary>Delivers messages by e-mail and to webhooks.</summary>
public interface INotificationSender
{
    /// <exception cref="NotificationException">The message could not be delivered; the message says why.</exception>
    Task SendMailAsync(MailServer server, string? password, IReadOnlyList<string> recipients, NotificationMessage message,
        CancellationToken cancellationToken);

    /// <exception cref="NotificationException">The message could not be delivered; the message says why.</exception>
    Task SendWebhookAsync(WebhookFormat format, string url, string? headerName, string? headerValue, NotificationMessage message,
        CancellationToken cancellationToken);
}

/// <summary>Encrypts what notifications need to keep secret: the mail password, webhook URLs and tokens.</summary>
public interface INotificationSecrets
{
    string Protect(string secret);

    /// <summary>The secret again; <c>null</c> if it cannot be decrypted any more (e.g. the server's key ring was lost).</summary>
    string? Unprotect(string protectedSecret);
}

public interface INotificationStore
{
    Task<NotificationSettings?> GetAsync(string userId, CancellationToken cancellationToken);

    void Add(NotificationSettings settings);

    Task SaveChangesAsync(CancellationToken cancellationToken);
}

/// <summary>What kind of message it is.</summary>
public enum NotificationKind
{
    /// <summary>Something went wrong.</summary>
    Problem,

    /// <summary>Something that went wrong works again.</summary>
    Recovered,

    /// <summary>The daily summary.</summary>
    Summary,

    /// <summary>Sent with a "Send test" button.</summary>
    Test,
}

/// <summary>One message, worded for people (<see cref="Title"/>, <see cref="Body"/>) and with the details for machines.</summary>
public sealed record NotificationMessage(NotificationKind Kind, string Title, string Body, DateTimeOffset Time)
{
    /// <summary>What it is about; <c>null</c> for summaries and tests.</summary>
    public NotificationEvent? Event { get; init; }

    /// <summary>The server's name, e.g. "Backups at home".</summary>
    public string Server { get; init; } = string.Empty;

    public Guid? RepositoryId { get; init; }

    public string? Repository { get; init; }

    /// <summary>The computer it is about.</summary>
    public string? Device { get; init; }

    /// <summary>The backup job it is about.</summary>
    public string? Job { get; init; }

    /// <summary>Where to look in the web interface.</summary>
    public string? Link { get; init; }

    /// <summary>Problems stand out (red), recoveries and tests do not.</summary>
    public bool IsProblem => Kind == NotificationKind.Problem;
}

/// <summary>A message could not be delivered; the message says why (shown to the user).</summary>
public sealed class NotificationException(string message, Exception? inner = null) : Exception(message, inner);
