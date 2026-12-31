using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Team1.Entities;
using Team1.Model;
using Team1.Model.Enums;

namespace Team1.Web.Endpoints;

public static class ZeffyWebhookEndpoint
{
  public static IEndpointConventionBuilder MapZeffyWebhook(this WebApplication app)
  {
    return app.MapPost("/api/webhooks/zeffy", async (
      HttpRequest request,
      IConfiguration configuration,
      ILogger<Program> logger,
      DataContext dataContext) =>
    {
      if (!request.HasJsonContentType())
      {
        logger.LogWarning("Rejected Zeffy webhook with unsupported content type {ContentType}.", request.ContentType);
        return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
      }

      var secret = configuration["Zeffy:WebhookSecret"];
      if (string.IsNullOrWhiteSpace(secret))
      {
        logger.LogError("Zeffy webhook signing secret is not configured.");
        return Results.Unauthorized();
      }

      var campaignId = configuration["Zeffy:CampaignId"];
      if (string.IsNullOrWhiteSpace(campaignId))
      {
        logger.LogError("Zeffy campaign ID is not configured.");
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
      }

      request.EnableBuffering();
      using var reader = new StreamReader(request.Body, Encoding.UTF8, true, 1024, true);
      var rawBody = await reader.ReadToEndAsync();
      request.Body.Position = 0;

      if (configuration.GetValue<bool>("Zeffy:LogRawbodyToDB"))
      {
        dataContext.SystemLogs.Add(new SystemLog
        {
          EventDateTime = DateTimeOffset.UtcNow,
          EventDescription = $"Zeffy webhook raw body: {rawBody}",
          LogTypeId = LogTypeEnum.Unknown
        });
        await dataContext.SaveChangesAsync();
      }

      logger.LogInformation("Received Zeffy webhook raw body: {RawBody}", rawBody);

      if (!TryVerifySignature(request.Headers, secret, rawBody, out var signatureError))
      {
        logger.LogWarning("Rejected Zeffy webhook: {SignatureError}", signatureError);
        return Results.Unauthorized();
      }

      using var document = JsonDocument.Parse(rawBody);
      var root = document.RootElement;
      if (root.ValueKind != JsonValueKind.Object
          || !TryGetRequiredString(root, "id", out var eventId)
          || !TryGetRequiredString(root, "type", out var eventType)
          || !root.TryGetProperty("version", out var version)
          || version.ValueKind != JsonValueKind.Number
          || !TryGetRequiredString(root, "dispatchedAt", out var dispatchedAt)
          || !TryGetRequiredObject(root, "data", out var data))
      {
        logger.LogWarning("Rejected Zeffy webhook with an invalid event envelope.");
        return Results.BadRequest("Invalid Zeffy webhook envelope.");
      }

      if (!TryGetRequiredString(data, "campaign_id", out var paymentCampaignId)
            || !string.Equals(paymentCampaignId.Trim(), campaignId.Trim(), StringComparison.OrdinalIgnoreCase))
      {
        logger.LogWarning("Skipped Zeffy payment.completed because its campaign_id did not match the configured campaign.");
      }

      var supportedTypes = new HashSet<string>(StringComparer.Ordinal)
      {
        "payment.completed",
        "payment.created",
        "payment.updated",
        "payment.deleted"
      };

      if (!supportedTypes.Contains(eventType))
      {
        logger.LogWarning("Rejected unsupported Zeffy webhook event type {EventType}.", eventType);
        return Results.BadRequest("Unsupported Zeffy webhook event type.");
      }

      if (eventType == "payment.completed")
      {
        
          await UpdateMembershipAsync(dataContext, logger, data, dispatchedAt);
        
      }

      logger.LogInformation("Received Zeffy webhook event {EventType} with id {EventId}.", eventType, eventId);
      return Results.Ok(new { received = true, eventId, eventType });
    })
    .Accepts<JsonElement>("application/json")
    .Produces(StatusCodes.Status200OK)
    .Produces(StatusCodes.Status400BadRequest)
    .Produces(StatusCodes.Status401Unauthorized)
    .Produces(StatusCodes.Status415UnsupportedMediaType)
    .Produces(StatusCodes.Status503ServiceUnavailable)
    .WithName("ReceiveZeffyWebhook")
    .WithTags("Webhooks")
    .DisableAntiforgery();
  }

  private static bool TryVerifySignature(IHeaderDictionary headers, string secret, string rawBody, out string error)
  {
    error = "Missing or invalid signature header.";
    if (!headers.TryGetValue("Zeffy-Signature", out var signatureHeader)
        || !TryParseSignature(signatureHeader.ToString(), out var timestamp, out var signature))
      return false;

    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    if (Math.Abs(now - timestamp) > 300)
    {
      error = "Signature timestamp is outside the allowed tolerance.";
      return false;
    }

    var signedPayload = Encoding.UTF8.GetBytes($"{timestamp}.{rawBody}");
    var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), signedPayload);

    if (signature.Length != expected.Length * 2)
      return false;

    try
    {
      var supplied = Convert.FromHexString(signature);
      if (!CryptographicOperations.FixedTimeEquals(expected, supplied))
        return false;
    }
    catch (FormatException)
    {
      return false;
    }

    error = string.Empty;
    return true;
  }

  private static bool TryParseSignature(string header, out long timestamp, out string signature)
  {
    timestamp = 0;
    signature = string.Empty;

    var parts = header.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    foreach (var part in parts)
    {
      var separator = part.IndexOf('=');
      if (separator <= 0)
        continue;

      var key = part[..separator].Trim();
      var value = part[(separator + 1)..].Trim();
      if (key == "t" && !long.TryParse(value, out timestamp))
        return false;
      if (key == "v1")
        signature = value;
    }

    return timestamp != 0 && !string.IsNullOrEmpty(signature);
  }

  private static async Task UpdateMembershipAsync(
    DataContext dataContext,
    ILogger<Program> logger,
    JsonElement data,
    string dispatchedAt)
  {
    if (!data.TryGetProperty("status", out var status)
        || status.ValueKind != JsonValueKind.String
        || !string.Equals(status.GetString(), "succeeded", StringComparison.OrdinalIgnoreCase))
    {
      logger.LogWarning("Skipped Zeffy payment.completed because its payment status was not succeeded.");
      return;
    }

    if (!TryGetBuyerEmail(data, out var email))
    {
      logger.LogWarning("Zeffy payment.completed payload did not contain data.buyer.email.");
      return;
    }

    var normalizedEmail = email.Trim().ToUpperInvariant();
    var user = await dataContext.Users
      .FirstOrDefaultAsync(u => u.NormalizedEmail == normalizedEmail);

    if (user == null)
    {
      logger.LogWarning("Zeffy payment.completed could not find an active user with email {Email}.", email);
      return;
    }

    var paymentDate = DateTimeOffset.TryParse(dispatchedAt, out var dispatchedDate)
      ? dispatchedDate
      : DateTimeOffset.UtcNow;
    var paidThroughYear = paymentDate.Month is 11 or 12
      ? paymentDate.Year + 1
      : paymentDate.Year;

    if (user.PaidThroughYear >= paidThroughYear)
      return;

    user.PaidThroughYear = paidThroughYear;
    await dataContext.SaveChangesAsync();

    logger.LogInformation("Updated user {UserId} PaidThroughYear to {PaidThroughYear} after Zeffy payment.completed.",
      user.UserId,
      paidThroughYear);
  }

  private static bool TryGetBuyerEmail(JsonElement data, out string email)
  {
    email = string.Empty;
    if (!data.TryGetProperty("buyer", out var buyer)
        || buyer.ValueKind != JsonValueKind.Object
        || !buyer.TryGetProperty("email", out var emailProperty)
        || emailProperty.ValueKind != JsonValueKind.String)
      return false;

    email = emailProperty.GetString() ?? string.Empty;
    return !string.IsNullOrWhiteSpace(email);
  }

  private static bool TryGetRequiredString(JsonElement root, string propertyName, out string value)
  {
    value = string.Empty;
    if (!root.TryGetProperty(propertyName, out var property)
        || property.ValueKind != JsonValueKind.String)
      return false;

    value = property.GetString() ?? string.Empty;
    return !string.IsNullOrWhiteSpace(value);
  }

  private static bool TryGetRequiredObject(JsonElement root, string propertyName, out JsonElement value)
  {
    value = default;
    return root.TryGetProperty(propertyName, out value)
      && value.ValueKind == JsonValueKind.Object;
  }
}
