using System.Globalization;

using BorgStudio.Server.Application.Notifications;
using BorgStudio.Server.Domain.Monitoring;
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

    public string MonitoringOutOfRange => Strings.ErrorMonitoringRange;

    public IDisposable UseLanguage(string? language) => new CultureScope(language);

    public string ProblemTitle(ProblemKind kind, ProblemFacts facts) => ProblemTexts.Title(kind, facts);

    public string ProblemBody(ProblemKind kind, ProblemFacts facts) => ProblemTexts.Body(kind, facts);

    public string RecoveredTitle(ProblemKind kind, ProblemFacts facts) => ProblemTexts.RecoveredTitle(kind, facts);

    public string RecoveredBody(ProblemKind kind, ProblemFacts facts, TimeSpan lasted) => ProblemTexts.RecoveredBody(lasted);

    public string SummaryTitle(string serverName, int count) => ProblemTexts.SummaryTitle(serverName, count);

    public string SummaryLine(ProblemKind kind, ProblemFacts facts, DateTimeOffset openedAt) => ProblemTexts.SummaryLine(kind, facts, openedAt);

    /// <summary>Texts and formats in one of the server's languages (the default for anything else) until disposed.</summary>
    private sealed class CultureScope : IDisposable
    {
        private readonly CultureInfo culture = CultureInfo.CurrentCulture;
        private readonly CultureInfo uiCulture = CultureInfo.CurrentUICulture;

        public CultureScope(string? language)
        {
            var name = SupportedCultures.Names.FirstOrDefault(n =>
                language is not null && (string.Equals(language, n, StringComparison.OrdinalIgnoreCase)
                    || language.StartsWith(n + "-", StringComparison.OrdinalIgnoreCase)));
            var chosen = CultureInfo.GetCultureInfo(name is null ? SupportedCultures.Default : language!);
            CultureInfo.CurrentCulture = chosen;
            CultureInfo.CurrentUICulture = chosen;
        }

        public void Dispose()
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = uiCulture;
        }
    }
}
