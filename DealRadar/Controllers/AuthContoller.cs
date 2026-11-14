using DealRadar.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;

namespace DealRadar.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AuthController : ControllerBase
{
    private readonly IMemoryCache _cache;
    private readonly TelegramNotificationService _telegram;
    private readonly string _expectedUsername;

    public AuthController(
        IMemoryCache cache,
        TelegramNotificationService telegram,
        IConfiguration config)
    {
        _cache = cache;
        _telegram = telegram;
        _expectedUsername = config["Auth:AdminUsername"] ?? "DealRadarBot";
    }

    [HttpPost("send-otp")]
    public async Task<IActionResult> SendOtp([FromBody] SendOtpRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Username))
            return BadRequest(new { message = "Username is required." });

        string enteredUsername = request.Username.Trim().TrimStart('@');
        string cleanExpected = _expectedUsername.Trim().TrimStart('@');

        if (!string.Equals(enteredUsername, cleanExpected, StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new { message = "Invalid Username." });
        }

        // Generate 4-digit OTP
        string otp = Random.Shared.Next(1000, 9999).ToString();

        // Store OTP in cache for 5 minutes
        string cacheKey = $"OTP_{cleanExpected.ToLowerInvariant()}";
        _cache.Set(cacheKey, otp, TimeSpan.FromMinutes(5));

        // Send OTP via Telegram Bot to ALL configured Chat IDs (including 8874381531)
        string telegramMessage = $"""
            🔐 <b>DealRadar Admin Login</b>

            Your 4-digit Login OTP is: <b>{otp}</b>

            ⏰ Valid for 5 minutes. Do not share this with anyone.
            """;

        bool sent = await _telegram.SendMessageToAllAsync(telegramMessage);

        if (!sent)
        {
            return StatusCode(500, new { message = "Failed to send OTP to Telegram bot. Check your BotToken/ChatId." });
        }

        return Ok(new { success = true, message = "4-digit OTP sent to your Telegram bot!" });
    }

    [HttpPost("verify-otp")]
    public IActionResult VerifyOtp([FromBody] VerifyOtpRequest request)
    {
        string enteredUsername = (request.Username ?? "").Trim().TrimStart('@');
        string cleanExpected = _expectedUsername.Trim().TrimStart('@');

        string cacheKey = $"OTP_{cleanExpected.ToLowerInvariant()}";

        if (!_cache.TryGetValue(cacheKey, out string? cachedOtp) || string.IsNullOrWhiteSpace(cachedOtp))
        {
            return BadRequest(new { message = "OTP has expired. Please click 'Send OTP' again." });
        }

        if (cachedOtp != request.Otp?.Trim())
        {
            return BadRequest(new { message = "Invalid OTP entered." });
        }

        _cache.Remove(cacheKey);

        return Ok(new
        {
            success = true,
            token = Guid.NewGuid().ToString("N"),
            message = "Login successful!"
        });
    }
}

public class SendOtpRequest
{
    public string Username { get; set; } = string.Empty;
}

public class VerifyOtpRequest
{
    public string Username { get; set; } = string.Empty;
    public string Otp { get; set; } = string.Empty;
}