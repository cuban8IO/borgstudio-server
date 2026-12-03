using System.Net;
using System.Text.Json.Nodes;

using BorgStudio.Server.Application.Abstractions.Notifications;
using BorgStudio.Server.Domain.Notifications;
using BorgStudio.Server.Infrastructure.Notifications;

using MailKit.Security;

namespace BorgStudio.Server.Tests.Infrastructure;

/// <summary>What webhooks receive in each format, and how e-mail looks.</summary>
public sealed class NotificationSenderTests
{
    private static readonly DateTimeOffset Time = new(2026, 12, 3, 8, 0, 0, TimeSpan.Zero);

    private static NotificationMessage Problem => new(NotificationKind.Problem, "Überfällig: Documents", "laptop has not backed up for 2 days.", Time)
    {
        Event = NotificationEvent.Overdue,
        Server = "Backups at home",
        Repository = "laptop",
        RepositoryId = Guid.Parse("11111111-2222-3333-4444-555555555555"),
        Device = "laptop",
        Job = "Documents",
        Link = "https://backup.example.org/repositories/11111111-2222-3333-4444-555555555555",
    };

    [Fact]
    public void Ntfy_GetsJsonAtItsRoot_WithTheTopicInside()
    {
        var (target, body) = NotificationSender.Request(WebhookFormat.Ntfy, new Uri("https://ntfy.example.org/sub/backups?x=1"), Problem);

        Assert.Equal("https://ntfy.example.org/sub/", target.ToString());
        Assert.Equal("backups", body["topic"]!.GetValue<string>());
        Assert.Equal("Überfällig: Documents", body["title"]!.GetValue<string>());
        Assert.Equal(4, body["priority"]!.GetValue<int>());
        Assert.Equal("warning", body["tags"]![0]!.GetValue<string>());
        Assert.Equal(Problem.Link, body["click"]!.GetValue<string>());
    }

    [Fact]
    public void Discord_Gotify_Slack_AndOwnJson_GetTheirShapes()
    {
        var url = new Uri("https://hooks.example.org/x");
        var discord = NotificationSender.Request(WebhookFormat.Discord, url, Problem).Body;
        Assert.Equal(0xFF9800, discord["embeds"]![0]!["color"]!.GetValue<int>());
        Assert.Contains(Problem.Link!, discord["embeds"]![0]!["description"]!.GetValue<string>());

        var recovered = Problem with { Kind = NotificationKind.Recovered };
        Assert.Equal(5, NotificationSender.Request(WebhookFormat.Gotify, url, recovered).Body["priority"]!.GetValue<int>());
        Assert.StartsWith("*Überfällig: Documents*\n", NotificationSender.Request(WebhookFormat.Slack, url, Problem).Body["text"]!.GetValue<string>());

        var json = NotificationSender.Request(WebhookFormat.Json, url, Problem).Body;
        Assert.Equal("problem", json["kind"]!.GetValue<string>());
        Assert.Equal("overdue", json["event"]!.GetValue<string>());
        Assert.Equal("Backups at home", json["server"]!.GetValue<string>());
        Assert.Equal("Documents", json["job"]!.GetValue<string>());
        Assert.Equal("11111111-2222-3333-4444-555555555555", json["repositoryId"]!.GetValue<string>());
        Assert.False(json["test"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Webhooks_ArePosted_WithTheirToken_AndRefusalsExplained()
    {
        var handler = new RecordingHandler(HttpStatusCode.NoContent);
        var sender = new NotificationSender(new HttpClient(handler));
        await sender.SendWebhookAsync(WebhookFormat.Gotify, "https://gotify.example.org/message", "X-Gotify-Key", "app-token", Problem, CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("app-token", request.Headers.GetValues("X-Gotify-Key").Single());
        Assert.Equal(8, JsonNode.Parse(handler.Bodies.Single())!["priority"]!.GetValue<int>());

        var refusing = new NotificationSender(new HttpClient(new RecordingHandler(HttpStatusCode.Unauthorized, "invalid token")));
        var exception = await Assert.ThrowsAsync<NotificationException>(() => refusing.SendWebhookAsync(
            WebhookFormat.Json, "https://hooks.example.org/x", null, null, Problem, CancellationToken.None));
        Assert.Equal("401 Unauthorized: invalid token", exception.Message);
    }

    [Fact]
    public void Mail_EndsWithTheServerAndTheLink_AndMapsItsSecurity()
    {
        Assert.Equal("laptop has not backed up for 2 days.\n\n-- \nBorgStudio Server · Backups at home\n" + Problem.Link + "\n",
            NotificationSender.MailText(Problem));
        Assert.Equal(SecureSocketOptions.SslOnConnect, NotificationSender.Options(SmtpSecurity.SslOnConnect));
        Assert.Equal(SecureSocketOptions.StartTls, NotificationSender.Options(SmtpSecurity.StartTls));
        Assert.Equal(SecureSocketOptions.None, NotificationSender.Options(SmtpSecurity.None));
        Assert.Equal(SecureSocketOptions.Auto, NotificationSender.Options(SmtpSecurity.Auto));
    }

    private sealed class RecordingHandler(HttpStatusCode status, string body = "") : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(status) { Content = new StringContent(body), ReasonPhrase = status.ToString() };
        }
    }
}
