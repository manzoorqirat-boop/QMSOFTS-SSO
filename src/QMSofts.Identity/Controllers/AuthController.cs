using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using QMSofts.Identity.Services;
using QMSofts.Shared.Auth;
using QMSofts.Shared.Contracts;

namespace QMSofts.Identity.Controllers;

[ApiController]
[Route("api/auth")]
public class AuthController : ControllerBase
{
    private readonly AuthService _auth;

    public AuthController(AuthService auth) => _auth = auth;

    [HttpPost("login")]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> Login([FromBody] LoginRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Email) || string.IsNullOrWhiteSpace(req.Password))
            return BadRequest(new { error = "Email and password are required." });

        var result = await _auth.LoginAsync(req, ct);
        if (!result.Succeeded)
            return Unauthorized(new { error = result.Error });

        // Tell the Portal when it must make the user choose a new password before anything else.
        var t = result.Tokens!;
        return Ok(new
        {
            t.AccessToken,
            t.RefreshToken,
            t.ExpiresAt,
            t.User,
            mustChangePassword = result.MustChangePassword,
            reason = result.Reason,
        });
    }

    [HttpPost("refresh")]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> Refresh([FromBody] RefreshRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.RefreshToken))
            return BadRequest(new { error = "Refresh token is required." });

        var result = await _auth.RefreshAsync(req, ct);
        return result.Succeeded
            ? Ok(result.Tokens)
            : Unauthorized(new { error = result.Error });
    }

    /// <summary>Ends the user's sign-in session, which signs them out of every QMSofts app.</summary>
    [HttpPost("logout")]
    [Authorize]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        if (UserId() is not { } id) return Unauthorized();
        await _auth.LogoutAsync(id, ct);
        return NoContent();
    }

    [HttpPut("change-password")]
    [Authorize]
    public async Task<IActionResult> ChangePassword([FromBody] ChangePasswordRequest req, CancellationToken ct)
    {
        if (UserId() is not { } id) return Unauthorized();
        if (string.IsNullOrEmpty(req.CurrentPassword) || string.IsNullOrEmpty(req.NewPassword))
            return BadRequest(new { error = "Current and new password are required." });

        var result = await _auth.ChangePasswordAsync(id, req.CurrentPassword, req.NewPassword, ct);
        return result.Succeeded ? NoContent() : BadRequest(new { error = result.Error });
    }

    [HttpGet("me")]
    [Authorize]
    public async Task<IActionResult> Me(CancellationToken ct)
    {
        if (UserId() is not { } id) return Unauthorized();
        var me = await _auth.GetMeAsync(id, ct);
        return me is null ? Unauthorized() : Ok(me);
    }

    /// <summary>
    /// Called by the Portal for a signed-in user: a one-time code that the app named in the request exchanges at
    /// /api/auth/token. The code is bound to the app's return address and to the PKCE challenge.
    /// </summary>
    [HttpPost("authorize")]
    [Authorize]
    public async Task<IActionResult> Authorize([FromBody] AuthorizeRequest req, CancellationToken ct)
    {
        if (UserId() is not { } id) return Unauthorized();
        var result = await _auth.AuthorizeAsync(id, SessionId(), req, ct);
        return ToHttp(result);
    }

    /// <summary>Called by an app's web page with its one-time code and PKCE verifier.</summary>
    [HttpPost("token")]
    [EnableRateLimiting("auth")]
    public async Task<IActionResult> Token([FromBody] TokenRequest req, CancellationToken ct)
    {
        var result = await _auth.ExchangeCodeAsync(req, ct);
        return ToHttp(result);
    }

    /// <summary>
    /// Called by an app's backend at an electronic signature, with the signer's own access token and the password
    /// they typed. 200 verified, 401 wrong password, 423 account locked.
    /// </summary>
    [HttpPost("reauthenticate")]
    [Authorize]
    [EnableRateLimiting("signing")]
    public async Task<IActionResult> Reauthenticate([FromBody] ReauthenticateRequest req, CancellationToken ct)
    {
        if (UserId() is not { } id) return Unauthorized();
        var result = await _auth.ReauthenticateAsync(id, SessionId(), req, ct);
        return ToHttp(result);
    }

    private Guid? UserId() =>
        Guid.TryParse(User.FindFirst(QmsClaimTypes.UserId)?.Value, out var id) ? id : null;

    private string? SessionId() => User.FindFirst(QmsClaimTypes.SessionId)?.Value;

    private IActionResult ToHttp<T>(SuiteResult<T> result) =>
        result.Succeeded
            ? Ok(result.Value)
            : StatusCode(result.Status, result.RemainingAttempts is { } left
                ? new { error = result.Error, remainingAttempts = left }
                : new { error = result.Error });
}
