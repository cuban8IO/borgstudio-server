using BorgStudio.Server.Application.Abstractions.Notifications;
using BorgStudio.Server.Domain.Notifications;

namespace BorgStudio.Server.Tests.Web;

/// <summary>Collects what the server sends instead of mailing and posting it.</summary>
public sealed class FakeNotificationSender : INotificationSender
{
    public sealed record Mail(MailServer Server, string? Password, IReadOnlyList<string> Recipients, NotificationMessage Message);

    public sealed record Post(WebhookFormat Format, string Url, string? HeaderName, string? HeaderValue, NotificationMessage Message);

    private readonly object gate = new();

    public List<Mail> Mails { get; } = [];

    public List<Post> Posts { get; } = [];

    /// <summary>When set, every delivery fails with this message.</summary>
    public string? Failure { get; set; }

    public Task SendMailAsync(MailServer server, string? password, IReadOnlyList<string> recipients, NotificationMessage message,
        CancellationToken cancellationToken)
    {
        Fail();
        lock (gate)
        {
            Mails.Add(new Mail(server, password, recipients, message));
        }

        return Task.CompletedTask;
    }

    public Task SendWebhookAsync(WebhookFormat format, string url, string? headerName, string? headerValue, NotificationMessage message,
        CancellationToken cancellationToken)
    {
        Fail();
        lock (gate)
        {
            Posts.Add(new Post(format, url, headerName, headerValue, message));
        }

        return Task.CompletedTask;
    }

    private void Fail()
    {
        if (Failure is { } failure)
        {
            throw new NotificationException(failure);
        }
    }
}
