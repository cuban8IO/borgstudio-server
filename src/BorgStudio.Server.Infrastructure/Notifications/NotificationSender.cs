using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

using BorgStudio.Server.Application.Abstractions.Notifications;
using BorgStudio.Server.Domain.Notifications;

using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;

using MimeKit;

namespace BorgStudio.Server.Infrastructure.Notifications;

/// <summary>Sends messages as plain-text e-mail over SMTP (MailKit) and as HTTP POSTs to webhooks.</summary>
internal sealed class NotificationSender(HttpClient http) : INotificationSender
{
    private static readonly TimeSpan MailTimeout = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan WebhookTimeout = TimeSpan.FromSeconds(20);

    public async Task SendMailAsync(MailServer server, string? password, IReadOnlyList<string> recipients, NotificationMessage message,
        CancellationToken cancellationToken)
    {
        if (!MailboxAddress.TryParse(server.From, out var from))
        {
            throw new NotificationException($"\"{server.From}\" is not an e-mail address.");
        }

        var mail = new MimeMessage();
        mail.From.Add(from);
        foreach (var recipient in recipients)
        {
            if (!MailboxAddress.TryParse(recipient, out var to))
            {
                throw new NotificationException($"\"{recipient}\" is not an e-mail address.");
            }

            mail.To.Add(to);
        }

        mail.Subject = $"[{(message.Server.Length > 0 ? message.Server : "BorgStudio Server")}] {message.Title}";
        mail.Date = message.Time;
        mail.Body = new TextPart("plain") { Text = MailText(message) };

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(MailTimeout);
        using var smtp = new SmtpClient { Timeout = (int)MailTimeout.TotalMilliseconds };
        try
        {
            await smtp.ConnectAsync(server.Host, server.Port, Options(server.Security), timeout.Token);
            if (server.UserName is { Length: > 0 } user)
            {
                await smtp.AuthenticateAsync(user, password ?? string.Empty, timeout.Token);
            }

            await smtp.SendAsync(mail, timeout.Token);
            await smtp.DisconnectAsync(quit: true, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new NotificationException($"{server.Host} did not answer within {MailTimeout.TotalSeconds:0} seconds.");
        }
        catch (AuthenticationException exception)
        {
            throw new NotificationException($"Login failed: {exception.Message}", exception);
        }
        catch (Exception exception) when (exception is SocketException or IOException or SslHandshakeException or ProtocolException
                                              or CommandException or ServiceNotConnectedException or NotSupportedException)
        {
            throw new NotificationException(exception.Message, exception);
        }
    }

    internal static string MailText(NotificationMessage message)
    {
        var text = new StringBuilder(message.Body).Append("\n\n-- \nBorgStudio Server");
        if (message.Server.Length > 0)
        {
            text.Append(" · ").Append(message.Server);
        }

        if (message.Link is { } link)
        {
            text.Append('\n').Append(link);
        }

        return text.Append('\n').ToString();
    }

    internal static SecureSocketOptions Options(SmtpSecurity security) => security switch
    {
        SmtpSecurity.StartTls => SecureSocketOptions.StartTls,
        SmtpSecurity.SslOnConnect => SecureSocketOptions.SslOnConnect,
        SmtpSecurity.None => SecureSocketOptions.None,
        _ => SecureSocketOptions.Auto,
    };

    public async Task SendWebhookAsync(WebhookFormat format, string url, string? headerName, string? headerValue, NotificationMessage message,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new NotificationException("The webhook needs an http:// or https:// URL.");
        }

        var (target, body) = Request(format, uri, message);
        using var request = new HttpRequestMessage(HttpMethod.Post, target)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        if (headerName is { Length: > 0 } && !string.IsNullOrEmpty(headerValue) && !request.Headers.TryAddWithoutValidation(headerName, headerValue))
        {
            throw new NotificationException($"The header \"{headerName}\" cannot be set.");
        }

        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("BorgStudio-Server", null));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(WebhookTimeout);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new NotificationException($"{uri.Host} did not answer within {WebhookTimeout.TotalSeconds:0} seconds.");
        }
        catch (HttpRequestException exception)
        {
            throw new NotificationException(exception.Message, exception);
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
            {
                return;
            }

            var text = (await response.Content.ReadAsStringAsync(cancellationToken)).Trim();
            if (text.Length > 300)
            {
                text = text[..300] + "…";
            }

            throw new NotificationException($"{(int)response.StatusCode} {response.ReasonPhrase}{(text.Length > 0 ? $": {text}" : string.Empty)}");
        }
    }

    /// <summary>Where to post and what.</summary>
    internal static (Uri Target, JsonObject Body) Request(WebhookFormat format, Uri url, NotificationMessage message) => format switch
    {
        WebhookFormat.Ntfy => Ntfy(url, message),
        WebhookFormat.Discord => (url, new JsonObject
        {
            ["username"] = "BorgStudio Server",
            ["embeds"] = new JsonArray(new JsonObject
            {
                ["title"] = Limit(message.Title, 256),
                ["description"] = Limit(message.Body + (message.Link is { } link ? $"\n{link}" : string.Empty), 4000),
                ["color"] = message.Kind switch
                {
                    NotificationKind.Problem => message.Event == NotificationEvent.Overdue ? 0xFF9800 : 0xD64545,
                    NotificationKind.Recovered => 0x01FF95,
                    _ => 0x9C9C9C,
                },
            }),
        }),
        WebhookFormat.Slack => (url, new JsonObject { ["text"] = Limit($"*{message.Title}*\n{message.Body}", 3000) }),
        WebhookFormat.Gotify => (url, new JsonObject
        {
            ["title"] = message.Title,
            ["message"] = message.Body,
            ["priority"] = message.IsProblem ? 8 : 5,
        }),
        _ => (url, Json(message)),
    };

    /// <summary>
    /// ntfy takes JSON at its root URL, with the topic inside – so titles with umlauts need no header encoding.
    /// https://ntfy.sh/backups → POST https://ntfy.sh/ {"topic": "backups", …}.
    /// </summary>
    private static (Uri, JsonObject) Ntfy(Uri url, NotificationMessage message)
    {
        var path = url.AbsolutePath.TrimEnd('/');
        var slash = path.LastIndexOf('/');
        var topic = Uri.UnescapeDataString(path[(slash + 1)..]);
        if (topic.Length == 0)
        {
            throw new NotificationException("The ntfy URL needs the topic at its end, e.g. https://ntfy.sh/my-backups.");
        }

        var root = new UriBuilder(url) { Path = path[..(slash + 1)], Query = string.Empty }.Uri;
        var body = new JsonObject
        {
            ["topic"] = topic,
            ["title"] = message.Title,
            ["message"] = message.Body,
            ["priority"] = message.IsProblem ? 4 : 3,
            ["tags"] = new JsonArray(message.Kind switch
            {
                NotificationKind.Problem => message.Event == NotificationEvent.Overdue ? "warning" : "x",
                NotificationKind.Recovered => "white_check_mark",
                _ => "information_source",
            }),
        };
        if (message.Link is { } link)
        {
            body["click"] = link;
        }

        return (root, body);
    }

    /// <summary>BorgStudio Server's own format, with stable names for scripts.</summary>
    internal static JsonObject Json(NotificationMessage message) => new()
    {
        ["app"] = "BorgStudio Server",
        ["kind"] = message.Kind.ToString().ToLowerInvariant(),
        ["event"] = message.Event is { } notificationEvent ? EventName(notificationEvent) : null,
        ["test"] = message.Kind == NotificationKind.Test,
        ["title"] = message.Title,
        ["message"] = message.Body,
        ["server"] = message.Server,
        ["repository"] = message.Repository,
        ["repositoryId"] = message.RepositoryId?.ToString(),
        ["device"] = message.Device,
        ["job"] = message.Job,
        ["link"] = message.Link,
        ["time"] = message.Time.ToString("O"),
    };

    public static string EventName(NotificationEvent notificationEvent) => notificationEvent switch
    {
        NotificationEvent.Overdue => "overdue",
        NotificationEvent.BackupFailed => "backup-failed",
        NotificationEvent.MaintenanceFailed => "maintenance-failed",
        NotificationEvent.StorageLow => "storage-low",
        _ => notificationEvent.ToString().ToLowerInvariant(),
    };

    private static string Limit(string text, int length) => text.Length <= length ? text : text[..(length - 1)] + "…";
}
