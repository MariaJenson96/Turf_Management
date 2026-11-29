using System.Net;
using System.Net.Http.Headers;
using System.Net.Mail;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace TurfCoaching.Web.Infrastructure.Notifications;

public record SendResult(bool Success, bool IsTransient, string? ProviderReference, string? Error)
{
    public static SendResult Ok(string? reference) => new(true, false, reference, null);
    public static SendResult Transient(string error) => new(false, true, null, error);
    public static SendResult Permanent(string error) => new(false, false, null, error);
}

public record EmailMessage(string To, string Subject, string Body);

/// <summary>WhatsApp Business Platform template message (business-initiated messages must use approved templates).</summary>
public record WhatsAppTemplateMessage(string ToE164, string TemplateName, string LanguageCode, IReadOnlyList<string> BodyParameters);

public interface IEmailProvider { Task<SendResult> SendAsync(EmailMessage message, CancellationToken ct); }
public interface IWhatsAppProvider { Task<SendResult> SendTemplateAsync(WhatsAppTemplateMessage message, CancellationToken ct); }

public class NotificationOptions
{
    public const string Section = "Notifications";
    /// <summary>"Smtp" or "Log" (development: writes to the application log and records as Sent).</summary>
    public string EmailProvider { get; set; } = "Log";
    /// <summary>"CloudApi" (Meta WhatsApp Business Platform) or "Log".</summary>
    public string WhatsAppProvider { get; set; } = "Log";
    public int WorkerIntervalSeconds { get; set; } = 30;
    public SmtpOptions Smtp { get; set; } = new();
    public WhatsAppCloudOptions WhatsApp { get; set; } = new();
}

public class SmtpOptions
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;
    public bool EnableSsl { get; set; } = true;
    public string? UserName { get; set; }
    /// <summary>Supply via user-secrets / environment variable (Notifications__Smtp__Password). Never commit.</summary>
    public string? Password { get; set; }
    public string FromAddress { get; set; } = "";
    public string FromName { get; set; } = "Turf & Coaching";
}

public class WhatsAppCloudOptions
{
    public string ApiBaseUrl { get; set; } = "https://graph.facebook.com/v20.0";
    public string PhoneNumberId { get; set; } = "";
    /// <summary>Supply via user-secrets / environment variable (Notifications__WhatsApp__AccessToken). Never commit.</summary>
    public string? AccessToken { get; set; }
}

public class LogEmailProvider(ILogger<LogEmailProvider> log) : IEmailProvider
{
    public Task<SendResult> SendAsync(EmailMessage m, CancellationToken ct)
    {
        log.LogInformation("[Email:Log] To={To} Subject={Subject}", m.To, m.Subject);
        return Task.FromResult(SendResult.Ok("log-" + Guid.NewGuid().ToString("N")[..12]));
    }
}

public class LogWhatsAppProvider(ILogger<LogWhatsAppProvider> log) : IWhatsAppProvider
{
    public Task<SendResult> SendTemplateAsync(WhatsAppTemplateMessage m, CancellationToken ct)
    {
        log.LogInformation("[WhatsApp:Log] To={To} Template={Template} Params={Params}", m.ToE164, m.TemplateName, string.Join("|", m.BodyParameters));
        return Task.FromResult(SendResult.Ok("log-" + Guid.NewGuid().ToString("N")[..12]));
    }
}

public class SmtpEmailProvider(IOptions<NotificationOptions> options) : IEmailProvider
{
    public async Task<SendResult> SendAsync(EmailMessage m, CancellationToken ct)
    {
        var o = options.Value.Smtp;
        if (string.IsNullOrWhiteSpace(o.Host) || string.IsNullOrWhiteSpace(o.FromAddress))
            return SendResult.Permanent("SMTP is not configured.");
        try
        {
            using var client = new SmtpClient(o.Host, o.Port) { EnableSsl = o.EnableSsl };
            if (!string.IsNullOrEmpty(o.UserName)) client.Credentials = new NetworkCredential(o.UserName, o.Password);
            using var mail = new MailMessage(new MailAddress(o.FromAddress, o.FromName), new MailAddress(m.To))
            {
                Subject = m.Subject, Body = m.Body
            };
            var id = $"<{Guid.NewGuid():N}@turfcoaching>";
            mail.Headers.Add("Message-ID", id);
            await client.SendMailAsync(mail, ct);
            return SendResult.Ok(id);
        }
        catch (SmtpFailedRecipientException ex) { return SendResult.Permanent(ex.Message); }
        catch (FormatException ex) { return SendResult.Permanent(ex.Message); }
        catch (Exception ex) when (ex is SmtpException or IOException or TimeoutException) { return SendResult.Transient(ex.Message); }
    }
}

/// <summary>Meta WhatsApp Business Platform (Cloud API) adapter. External provider call, not an internal API.</summary>
public class WhatsAppCloudApiProvider(HttpClient http, IOptions<NotificationOptions> options) : IWhatsAppProvider
{
    public async Task<SendResult> SendTemplateAsync(WhatsAppTemplateMessage m, CancellationToken ct)
    {
        var o = options.Value.WhatsApp;
        if (string.IsNullOrWhiteSpace(o.PhoneNumberId) || string.IsNullOrWhiteSpace(o.AccessToken))
            return SendResult.Permanent("WhatsApp Business Platform is not configured.");
        var payload = new
        {
            messaging_product = "whatsapp",
            to = m.ToE164.TrimStart('+'),
            type = "template",
            template = new
            {
                name = m.TemplateName,
                language = new { code = m.LanguageCode },
                components = new object[]
                {
                    new { type = "body", parameters = m.BodyParameters.Select(p => new { type = "text", text = p }).ToArray() }
                }
            }
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{o.ApiBaseUrl.TrimEnd('/')}/{o.PhoneNumberId}/messages")
        {
            Content = JsonContent.Create(payload)
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", o.AccessToken);
        try
        {
            using var res = await http.SendAsync(req, ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            if (res.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(body);
                var id = doc.RootElement.TryGetProperty("messages", out var msgs) && msgs.GetArrayLength() > 0
                    ? msgs[0].GetProperty("id").GetString() : null;
                return SendResult.Ok(id);
            }
            var transient = (int)res.StatusCode is 408 or 429 || (int)res.StatusCode >= 500;
            var error = $"HTTP {(int)res.StatusCode}: {body[..Math.Min(body.Length, 500)]}";
            return transient ? SendResult.Transient(error) : SendResult.Permanent(error);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return SendResult.Transient(ex.Message); }
    }
}
