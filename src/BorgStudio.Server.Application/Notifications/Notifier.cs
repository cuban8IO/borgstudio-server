using System.ComponentModel.DataAnnotations;

using BorgStudio.Server.Application.Abstractions.Accounts;
using BorgStudio.Server.Application.Abstractions.Notifications;
using BorgStudio.Server.Application.Abstractions.Settings;
using BorgStudio.Server.Domain.Monitoring;
using BorgStudio.Server.Domain.Notifications;

using Microsoft.Extensions.Logging;

namespace BorgStudio.Server.Application.Notifications;

/// <summary>Texts of notification settings and messages, in the current UI culture.</summary>
public interface INotificationTexts
{
    string MailHostMissing { get; }

    string MailPortInvalid { get; }

    string MailFromInvalid { get; }

    string MailNotConfigured { get; }

    string EmailAddressInvalid { get; }

    string NoEmailAddress { get; }

    string WebhookNameMissing { get; }

    string WebhookUrlInvalid { get; }

    string NtfyTopicMissing { get; }

    string HeaderNameInvalid { get; }

    string TooManyWebhooks { get; }

    /// <summary>A stored secret cannot be decrypted any more (the server's key ring changed): enter it again.</summary>
    string SecretLost { get; }

    /// <summary>The tolerance or the days of a repository's monitoring are out of range.</summary>
    string MonitoringOutOfRange { get; }

    string TestTitle(string serverName);

    string TestBody(string serverName, string userName);

    /// <summary>Switches texts and formats to <paramref name="language"/> until disposed; unknown or <c>null</c>: the server's.</summary>
    IDisposable UseLanguage(string? language);

    /// <summary>E.g. "Overdue: Documents on laptop".</summary>
    string ProblemTitle(ProblemKind kind, ProblemFacts facts);

    /// <summary>What happened, in a sentence or two (with borg's message, if any).</summary>
    string ProblemBody(ProblemKind kind, ProblemFacts facts);

    /// <summary>E.g. "OK again: Documents on laptop".</summary>
    string RecoveredTitle(ProblemKind kind, ProblemFacts facts);

    string RecoveredBody(ProblemKind kind, ProblemFacts facts, TimeSpan lasted);

    string SummaryTitle(string serverName, int count);

    /// <summary>One problem in the daily summary.</summary>
    string SummaryLine(ProblemKind kind, ProblemFacts facts, DateTimeOffset openedAt);
}

/// <summary>Rules for what users enter.</summary>
internal static class NotificationInput
{
    private static readonly EmailAddressAttribute Email = new();

    public static bool IsEmailAddress(string? text) =>
        text is { Length: > 0 and <= MailServer.MaxAddressLength } && Email.IsValid(text) && System.Net.Mail.MailAddress.TryCreate(text, out _);

    /// <summary>Whether the URL can take the format's messages; <c>null</c>: yes, otherwise the error.</summary>
    public static string? UrlError(WebhookFormat format, string? url, INotificationTexts texts)
    {
        if (url is not { Length: > 0 and <= WebhookTarget.MaxUrlLength }
            || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return texts.WebhookUrlInvalid;
        }

        return format == WebhookFormat.Ntfy && uri.AbsolutePath.Trim('/').Length == 0 ? texts.NtfyTopicMissing : null;
    }

    /// <summary>An HTTP header name: letters, digits and the few signs RFC 9110 allows.</summary>
    public static bool IsHeaderName(string name) =>
        name.Length is > 0 and <= WebhookTarget.MaxHeaderNameLength
        && name.All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c));

    public static string? Trimmed(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
}

/// <summary>Delivers messages to a user's e-mail address and webhooks.</summary>
internal sealed class Notifier(
    IServerSettingsStore serverSettings,
    INotificationStore store,
    IAccountService accounts,
    INotificationSender sender,
    INotificationSecrets secrets,
    INotificationTexts texts,
    TimeProvider time,
    ILogger<Notifier> logger)
{
    public INotificationTexts Texts => texts;

    public DateTimeOffset Now => time.GetUtcNow();

    /// <summary>The user's settings, or the defaults if they never saved any.</summary>
    public async Task<NotificationSettings> GetSettingsAsync(string userId, CancellationToken cancellationToken) =>
        await store.GetAsync(userId, cancellationToken) ?? NotificationSettings.Default(userId);

    /// <summary>The user's settings to change (added to the store when new).</summary>
    public async Task<NotificationSettings> GetForChangeAsync(string userId, CancellationToken cancellationToken)
    {
        var settings = await store.GetAsync(userId, cancellationToken);
        if (settings is null)
        {
            settings = NotificationSettings.Default(userId);
            store.Add(settings);
        }

        return settings;
    }

    public Task SaveAsync(CancellationToken cancellationToken) => store.SaveChangesAsync(cancellationToken);

    /// <summary>The acting user, enabled; anything else is a programming or forging error.</summary>
    public async Task<AccountInfo> RequireUserAsync(string userId, CancellationToken cancellationToken)
    {
        var account = await accounts.GetAsync(userId, cancellationToken);
        return account is { IsDisabled: false } ? account : throw new UnauthorizedAccessException("Unknown or disabled user.");
    }

    public async Task<string> ServerNameAsync(CancellationToken cancellationToken) =>
        (await serverSettings.GetAsync(cancellationToken)).ServerName;

    public async Task<MailServer?> MailServerAsync(CancellationToken cancellationToken) =>
        (await serverSettings.GetAsync(cancellationToken)).Mail;

    /// <summary>Where the user's e-mail goes: the address they entered, else their account's.</summary>
    public static string? EmailAddressOf(NotificationSettings settings, AccountInfo account) =>
        settings.EmailAddress ?? NotificationInput.Trimmed(account.Email);

    /// <summary>Sends <paramref name="message"/> to every channel the user switched on; returns the problems (empty: all delivered).</summary>
    public async Task<IReadOnlyList<string>> SendAsync(string userId, NotificationMessage message, CancellationToken cancellationToken)
    {
        var account = await accounts.GetAsync(userId, cancellationToken);
        if (account is null || account.IsDisabled)
        {
            return [];
        }

        var settings = await GetSettingsAsync(userId, cancellationToken);
        var problems = new List<string>();
        if (settings.EmailEnabled && EmailAddressOf(settings, account) is { } address && await MailServerAsync(cancellationToken) is { } mail)
        {
            Add(problems, await SendMailAsync(mail, address, message, cancellationToken));
        }

        foreach (var webhook in settings.Webhooks.Where(w => w.Enabled))
        {
            Add(problems, await SendWebhookAsync(webhook, message, cancellationToken));
        }

        foreach (var problem in problems)
        {
            logger.LogWarning("A notification for {User} was not delivered: {Problem}", account.UserName, problem);
        }

        return problems;
    }

    /// <returns><c>null</c> when delivered, otherwise why not.</returns>
    public async Task<string?> SendMailAsync(MailServer mail, string address, NotificationMessage message, CancellationToken cancellationToken)
    {
        string? password = null;
        if (mail.ProtectedPassword is { } protectedPassword && (password = secrets.Unprotect(protectedPassword)) is null)
        {
            return texts.SecretLost;
        }

        try
        {
            await sender.SendMailAsync(mail, password, [address], message, cancellationToken);
            return null;
        }
        catch (NotificationException exception)
        {
            return exception.Message;
        }
    }

    /// <returns><c>null</c> when delivered, otherwise why not.</returns>
    public async Task<string?> SendWebhookAsync(WebhookTarget webhook, NotificationMessage message, CancellationToken cancellationToken)
    {
        var url = secrets.Unprotect(webhook.ProtectedUrl);
        string? headerValue = null;
        if (url is null || (webhook.ProtectedHeaderValue is { } protectedValue && (headerValue = secrets.Unprotect(protectedValue)) is null))
        {
            return $"{webhook.Name}: {texts.SecretLost}";
        }

        try
        {
            await sender.SendWebhookAsync(webhook.Format, url, webhook.HeaderName, headerValue, message, cancellationToken);
            return null;
        }
        catch (NotificationException exception)
        {
            return $"{webhook.Name}: {exception.Message}";
        }
    }

    public string Protect(string secret) => secrets.Protect(secret);

    public string? Unprotect(string protectedSecret) => secrets.Unprotect(protectedSecret);

    private static void Add(List<string> problems, string? problem)
    {
        if (problem is not null)
        {
            problems.Add(problem);
        }
    }
}
