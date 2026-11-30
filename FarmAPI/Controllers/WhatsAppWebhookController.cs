
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;

namespace FarmApi.Controllers;

[ApiController]
[Route("api/whatsapp/webhook")]
public class WhatsAppWebhookController : ControllerBase
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<WhatsAppWebhookController> _logger;

    public WhatsAppWebhookController(
        IConfiguration configuration,
        ILogger<WhatsAppWebhookController> logger)
    {
        _configuration = configuration;
        _logger = logger;
    }

    // Meta webhook verification
    [HttpGet]
    public IActionResult VerifyWebhook()
    {
        var mode = Request.Query["hub.mode"].ToString();
        var token = Request.Query["hub.verify_token"].ToString();
        var challenge = Request.Query["hub.challenge"].ToString();

        var verifyToken =
            _configuration["WhatsApp:VerifyToken"];

        if (mode == "subscribe" &&
            !string.IsNullOrWhiteSpace(verifyToken) &&
            token == verifyToken &&
            !string.IsNullOrWhiteSpace(challenge))
        {
            _logger.LogInformation(
                "WhatsApp webhook verification successful.");

            return Content(challenge, "text/plain");
        }

        _logger.LogWarning(
            "WhatsApp webhook verification failed.");

        return Unauthorized();
    }

    // Receive WhatsApp webhook events
    [HttpPost]
    public async Task<IActionResult> ReceiveWebhook()
    {
        var appSecret =
            _configuration["WhatsApp:AppSecret"];

        if (string.IsNullOrWhiteSpace(appSecret))
            return StatusCode(500);

        // Read the original request bytes before JSON parsing.
        using var memoryStream = new MemoryStream();

        await Request.Body.CopyToAsync(memoryStream);

        var rawBody = memoryStream.ToArray();

        // Validate Meta's request signature.
        var signature =
            Request.Headers["X-Hub-Signature-256"].ToString();

        if (!IsValidSignature(rawBody, signature, appSecret))
        {
            _logger.LogWarning(
                "Invalid WhatsApp webhook signature.");

            return Unauthorized();
        }

        try
        {
            using var document = JsonDocument.Parse(rawBody);

            var root = document.RootElement;

            var objectType = root.TryGetProperty(
                "object", out var objectElement)
                ? objectElement.GetString()
                : null;

            if (objectType != "whatsapp_business_account")
                return BadRequest();

            _logger.LogInformation(
                "Valid WhatsApp webhook received.");

            // TODO:
            // 1. Extract incoming messages.
            // 2. Extract message delivery statuses.
            // 3. Save events into PostgreSQL.
            // 4. Update the corresponding bill message status.

            return Ok();
        }
        catch (JsonException)
        {
            _logger.LogWarning(
                "Invalid JSON in WhatsApp webhook.");

            return BadRequest();
        }
    }

    private static bool IsValidSignature(
        byte[] rawBody,
        string signature,
        string appSecret)
    {
        if (string.IsNullOrWhiteSpace(signature) ||
            !signature.StartsWith(
                "sha256=", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var receivedSignature =
                Convert.FromHexString(signature[7..]);

            using var hmac = new HMACSHA256(
                Encoding.UTF8.GetBytes(appSecret));

            var expectedSignature =
                hmac.ComputeHash(rawBody);

            return CryptographicOperations.FixedTimeEquals(
                expectedSignature,
                receivedSignature);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
