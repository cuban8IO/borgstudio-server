using BorgStudio.Server.Application.Notifications;
using BorgStudio.Server.Web.Resources;

namespace BorgStudio.Server.Web.Localization;

internal sealed class NotificationTexts : INotificationTexts
{
    public string MailHostMissing => Strings.ErrorMailHost;

    public string MailPortInvalid => Strings.ErrorMailPort;

    public string MailFromInvalid => Strings.ErrorMailFrom;

    public string MailNotConfigured => Strings.ErrorMailNotConfigured;

    public string EmailAddressInvalid => Strings.ErrorEmailAddressInvalid;

    public string NoEmailAddress => Strings.ErrorNoEmailAddress;

    public string WebhookNameMissing => Strings.ErrorWebhookName;

    public string WebhookUrlInvalid => Strings.ErrorWebhookUrl;

    public string NtfyTopicMissing => Strings.ErrorNtfyTopic;

    public string HeaderNameInvalid => Strings.ErrorHeaderName;

    public string TooManyWebhooks => Strings.ErrorTooManyWebhooks;

    public string SecretLost => Strings.ErrorSecretLost;

    public string TestTitle(string serverName) => string.Format(Strings.NotificationTestTitle, serverName);

    public string TestBody(string serverName, string userName) => string.Format(Strings.NotificationTestBody, serverName, userName);
}
