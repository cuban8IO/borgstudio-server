using BorgStudio.Server.Application.Abstractions.Accounts;
using BorgStudio.Server.Application.Abstractions.Messaging;
using BorgStudio.Server.Application.Abstractions.Notifications;
using BorgStudio.Server.Application.Abstractions.Settings;
using BorgStudio.Server.Application.Users;
using BorgStudio.Server.Domain.Notifications;

namespace BorgStudio.Server.Application.Notifications;

/// <summary>The mail server as administrators see it (without its password).</summary>
public sealed record MailServerInfo(string Host, int Port, SmtpSecurity Security, string? UserName, bool HasPassword, string From);

/// <summary>The mail server, or <c>null</c> when none is set up (administrators only).</summary>
public sealed record GetMailServerQuery(string ActingUserId) : IQuery<MailServerInfo?>;

internal sealed class GetMailServerQueryHandler(UserAdministration admin, IServerSettingsStore settings)
    : IQueryHandler<GetMailServerQuery, MailServerInfo?>
{
    public async Task<MailServerInfo?> HandleAsync(GetMailServerQuery query, CancellationToken cancellationToken)
    {
        await admin.RequireAdministratorAsync(query.ActingUserId, cancellationToken);
        return (await settings.GetAsync(cancellationToken)).Mail is { } mail
            ? new MailServerInfo(mail.Host, mail.Port, mail.Security, mail.UserName, mail.ProtectedPassword is not null, mail.From)
            : null;
    }
}

/// <summary>
/// Sets up the mail server (administrators only); an empty <paramref name="Host"/> removes it.
/// <paramref name="Password"/>: <c>null</c> keeps the stored one, empty removes it.
/// </summary>
public sealed record SetMailServerCommand(
    string ActingUserId, string? Host, int Port, SmtpSecurity Security, string? UserName, string? Password, string? From)
    : ICommand<AccountResult>;

internal sealed class SetMailServerCommandHandler(UserAdministration admin, IServerSettingsStore store, INotificationSecrets secrets, INotificationTexts texts)
    : ICommandHandler<SetMailServerCommand, AccountResult>
{
    public async Task<AccountResult> HandleAsync(SetMailServerCommand command, CancellationToken cancellationToken)
    {
        await admin.RequireAdministratorAsync(command.ActingUserId, cancellationToken);
        var settings = await store.GetAsync(cancellationToken);
        var host = NotificationInput.Trimmed(command.Host);
        if (host is null)
        {
            settings.SetMail(null);
            await store.SaveAsync(settings, cancellationToken);
            return AccountResult.Success;
        }

        var errors = new List<string>();
        if (host.Length > MailServer.MaxHostLength || Uri.CheckHostName(host) == UriHostNameType.Unknown)
        {
            errors.Add(texts.MailHostMissing);
        }

        if (command.Port is < 1 or > 65535)
        {
            errors.Add(texts.MailPortInvalid);
        }

        var from = NotificationInput.Trimmed(command.From);
        if (!NotificationInput.IsEmailAddress(from) && !IsNamedAddress(from))
        {
            errors.Add(texts.MailFromInvalid);
        }

        if (errors.Count > 0)
        {
            return AccountResult.Failed([.. errors]);
        }

        var userName = NotificationInput.Trimmed(command.UserName);
        var protectedPassword = command.Password switch
        {
            null => settings.Mail?.ProtectedPassword,
            "" => null,
            var password => secrets.Protect(password),
        };
        settings.SetMail(new MailServer(host, command.Port, command.Security, userName?[..Math.Min(userName.Length, MailServer.MaxUserNameLength)],
            userName is null ? null : protectedPassword, from!));
        await store.SaveAsync(settings, cancellationToken);
        return AccountResult.Success;
    }

    /// <summary>"BorgStudio &lt;backup@example.org&gt;" works as a sender too.</summary>
    private static bool IsNamedAddress(string? text) =>
        text is { Length: <= MailServer.MaxAddressLength } && System.Net.Mail.MailAddress.TryCreate(text, out var address)
        && NotificationInput.IsEmailAddress(address.Address);
}

/// <summary>Sends a test e-mail through the stored mail server (administrators only).</summary>
public sealed record SendTestMailCommand(string ActingUserId, string? To) : ICommand<AccountResult>;

internal sealed class SendTestMailCommandHandler(UserAdministration admin, Notifier notifier)
    : ICommandHandler<SendTestMailCommand, AccountResult>
{
    public async Task<AccountResult> HandleAsync(SendTestMailCommand command, CancellationToken cancellationToken)
    {
        await admin.RequireAdministratorAsync(command.ActingUserId, cancellationToken);
        var account = await notifier.RequireUserAsync(command.ActingUserId, cancellationToken);
        if (await notifier.MailServerAsync(cancellationToken) is not { } mail)
        {
            return AccountResult.Failed(notifier.Texts.MailNotConfigured);
        }

        var to = NotificationInput.Trimmed(command.To);
        if (!NotificationInput.IsEmailAddress(to))
        {
            return AccountResult.Failed(notifier.Texts.EmailAddressInvalid);
        }

        var problem = await notifier.SendMailAsync(mail, to!, await TestMessage.CreateAsync(notifier, account, cancellationToken), cancellationToken);
        return problem is null ? AccountResult.Success : AccountResult.Failed(problem);
    }
}

/// <summary>A webhook as its owner sees it: the URL in clear text, the header value only as "set".</summary>
public sealed record WebhookInfo(Guid Id, string Name, WebhookFormat Format, string? Url, string? HeaderName, bool HasHeaderValue, bool Enabled);

public sealed record NotificationSettingsInfo(
    bool EmailEnabled,
    string? EmailAddress,
    string? AccountEmail,
    bool MailServerConfigured,
    IReadOnlyList<WebhookInfo> Webhooks,
    IReadOnlyList<NotificationEvent> Events,
    TimeOnly SummaryTime,
    bool AllRepositories,
    bool SharedRepositories,
    bool IsAdministrator);

/// <summary>A user's own notification settings.</summary>
public sealed record GetNotificationSettingsQuery(string UserId) : IQuery<NotificationSettingsInfo>;

internal sealed class GetNotificationSettingsQueryHandler(Notifier notifier)
    : IQueryHandler<GetNotificationSettingsQuery, NotificationSettingsInfo>
{
    public async Task<NotificationSettingsInfo> HandleAsync(GetNotificationSettingsQuery query, CancellationToken cancellationToken)
    {
        var account = await notifier.RequireUserAsync(query.UserId, cancellationToken);
        var settings = await notifier.GetSettingsAsync(query.UserId, cancellationToken);
        return new NotificationSettingsInfo(
            settings.EmailEnabled,
            settings.EmailAddress,
            NotificationInput.Trimmed(account.Email),
            await notifier.MailServerAsync(cancellationToken) is not null,
            [.. settings.Webhooks.Select(w => new WebhookInfo(
                w.Id, w.Name, w.Format, notifier.Unprotect(w.ProtectedUrl), w.HeaderName, w.ProtectedHeaderValue is not null, w.Enabled))],
            settings.Events,
            settings.SummaryTime,
            settings.AllRepositories,
            settings.SharedRepositories,
            account.IsAdministrator);
    }
}

/// <summary>Changes what a user hears about and where e-mail goes. <paramref name="Language"/>: the one messages are written in.</summary>
public sealed record SaveNotificationSettingsCommand(
    string UserId,
    bool EmailEnabled,
    string? EmailAddress,
    IReadOnlyList<NotificationEvent> Events,
    TimeOnly SummaryTime,
    bool AllRepositories,
    bool SharedRepositories,
    string? Language) : ICommand<AccountResult>;

internal sealed class SaveNotificationSettingsCommandHandler(Notifier notifier)
    : ICommandHandler<SaveNotificationSettingsCommand, AccountResult>
{
    public async Task<AccountResult> HandleAsync(SaveNotificationSettingsCommand command, CancellationToken cancellationToken)
    {
        var account = await notifier.RequireUserAsync(command.UserId, cancellationToken);
        var address = NotificationInput.Trimmed(command.EmailAddress);
        if (address is not null && !NotificationInput.IsEmailAddress(address))
        {
            return AccountResult.Failed(notifier.Texts.EmailAddressInvalid);
        }

        var settings = await notifier.GetForChangeAsync(command.UserId, cancellationToken);
        settings.EmailEnabled = command.EmailEnabled;
        // The account's own address is not copied: it follows when the account's address changes.
        settings.EmailAddress = string.Equals(address, NotificationInput.Trimmed(account.Email), StringComparison.OrdinalIgnoreCase) ? null : address;
        settings.SetEvents(command.Events);
        settings.SummaryTime = new TimeOnly(command.SummaryTime.Hour, command.SummaryTime.Minute);
        settings.AllRepositories = !account.IsAdministrator || command.AllRepositories;
        settings.SharedRepositories = command.SharedRepositories;
        settings.Language = NotificationInput.Trimmed(command.Language) is { Length: <= NotificationSettings.MaxLanguageLength } language ? language : null;
        await notifier.SaveAsync(cancellationToken);
        return AccountResult.Success;
    }
}

/// <summary>
/// Adds a webhook (<paramref name="Id"/> <c>null</c>) or changes one.
/// <paramref name="HeaderValue"/>: <c>null</c> keeps the stored one, empty removes it.
/// </summary>
public sealed record SaveWebhookCommand(
    string UserId, Guid? Id, string? Name, WebhookFormat Format, string? Url, string? HeaderName, string? HeaderValue, bool Enabled = true)
    : ICommand<AccountResult<Guid>>;

internal sealed class SaveWebhookCommandHandler(Notifier notifier)
    : ICommandHandler<SaveWebhookCommand, AccountResult<Guid>>
{
    public async Task<AccountResult<Guid>> HandleAsync(SaveWebhookCommand command, CancellationToken cancellationToken)
    {
        await notifier.RequireUserAsync(command.UserId, cancellationToken);
        var texts = notifier.Texts;
        var errors = new List<string>();
        var name = NotificationInput.Trimmed(command.Name);
        if (name is null || name.Length > WebhookTarget.MaxNameLength)
        {
            errors.Add(texts.WebhookNameMissing);
        }

        var url = NotificationInput.Trimmed(command.Url);
        if (NotificationInput.UrlError(command.Format, url, texts) is { } urlError)
        {
            errors.Add(urlError);
        }

        var headerName = NotificationInput.Trimmed(command.HeaderName);
        if (headerName is not null && !NotificationInput.IsHeaderName(headerName))
        {
            errors.Add(texts.HeaderNameInvalid);
        }

        if (command.HeaderValue is { Length: > WebhookTarget.MaxHeaderValueLength } || command.HeaderValue?.IndexOfAny(['\r', '\n']) >= 0)
        {
            errors.Add(texts.HeaderNameInvalid);
        }

        var settings = await notifier.GetForChangeAsync(command.UserId, cancellationToken);
        var existing = command.Id is { } id ? settings.Webhooks.FirstOrDefault(w => w.Id == id) : null;
        if (command.Id is not null && existing is null)
        {
            throw new InvalidOperationException("The webhook does not exist.");
        }

        if (existing is null && settings.Webhooks.Count >= NotificationSettings.MaxWebhooks)
        {
            errors.Add(texts.TooManyWebhooks);
        }

        if (errors.Count > 0)
        {
            return AccountResult<Guid>.Failed([.. errors]);
        }

        var protectedValue = headerName is null
            ? null
            : command.HeaderValue switch
            {
                null => existing?.ProtectedHeaderValue,
                "" => null,
                var value => notifier.Protect(value),
            };
        var webhook = new WebhookTarget(existing?.Id ?? Guid.NewGuid(), name!, command.Format, notifier.Protect(url!), headerName, protectedValue, command.Enabled);
        settings.SetWebhook(webhook);
        await notifier.SaveAsync(cancellationToken);
        return AccountResult<Guid>.Ok(webhook.Id);
    }
}

public sealed record RemoveWebhookCommand(string UserId, Guid Id) : ICommand<AccountResult>;

internal sealed class RemoveWebhookCommandHandler(Notifier notifier)
    : ICommandHandler<RemoveWebhookCommand, AccountResult>
{
    public async Task<AccountResult> HandleAsync(RemoveWebhookCommand command, CancellationToken cancellationToken)
    {
        await notifier.RequireUserAsync(command.UserId, cancellationToken);
        var settings = await notifier.GetForChangeAsync(command.UserId, cancellationToken);
        if (settings.RemoveWebhook(command.Id))
        {
            await notifier.SaveAsync(cancellationToken);
        }

        return AccountResult.Success;
    }
}

/// <summary>Sends a test message to the user's e-mail address (<paramref name="WebhookId"/> <c>null</c>) or one of their webhooks.</summary>
public sealed record SendTestNotificationCommand(string UserId, Guid? WebhookId) : ICommand<AccountResult>;

internal sealed class SendTestNotificationCommandHandler(Notifier notifier)
    : ICommandHandler<SendTestNotificationCommand, AccountResult>
{
    public async Task<AccountResult> HandleAsync(SendTestNotificationCommand command, CancellationToken cancellationToken)
    {
        var account = await notifier.RequireUserAsync(command.UserId, cancellationToken);
        var settings = await notifier.GetSettingsAsync(command.UserId, cancellationToken);
        var message = await TestMessage.CreateAsync(notifier, account, cancellationToken);
        string? problem;
        if (command.WebhookId is { } id)
        {
            var webhook = settings.Webhooks.FirstOrDefault(w => w.Id == id) ?? throw new InvalidOperationException("The webhook does not exist.");
            problem = await notifier.SendWebhookAsync(webhook, message, cancellationToken);
        }
        else if (await notifier.MailServerAsync(cancellationToken) is not { } mail)
        {
            problem = notifier.Texts.MailNotConfigured;
        }
        else if (Notifier.EmailAddressOf(settings, account) is not { } address)
        {
            problem = notifier.Texts.NoEmailAddress;
        }
        else
        {
            problem = await notifier.SendMailAsync(mail, address, message, cancellationToken);
        }

        return problem is null ? AccountResult.Success : AccountResult.Failed(problem);
    }
}

internal static class TestMessage
{
    public static async Task<NotificationMessage> CreateAsync(Notifier notifier, AccountInfo account, CancellationToken cancellationToken)
    {
        var server = await notifier.ServerNameAsync(cancellationToken);
        return new NotificationMessage(NotificationKind.Test, notifier.Texts.TestTitle(server), notifier.Texts.TestBody(server, account.UserName), notifier.Now)
        {
            Server = server,
        };
    }
}
