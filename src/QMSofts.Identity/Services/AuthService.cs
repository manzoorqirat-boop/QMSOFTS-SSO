using Microsoft.EntityFrameworkCore;
using QMSofts.Identity.Data;
using QMSofts.Identity.Models;
using QMSofts.Shared.Audit;
using QMSofts.Shared.Auth;
using QMSofts.Shared.Contracts;

namespace QMSofts.Identity.Services;

public sealed class AuthResult
{
    public bool Succeeded { get; init; }
    public string? Error { get; init; }
    public TokenResponse? Tokens { get; init; }

    // ERES-parity signals the client may act on:
    public bool RequiresSessionDecision { get; init; } // concurrent login
    public string? ActiveSessionIp { get; init; }
    public bool MustChangePassword { get; init; }
    public string? Reason { get; init; }               // e.g. PASSWORD_EXPIRED
    public bool LoggedOutAll { get; init; }            // user chose "log out all"

    public static AuthResult Fail(string error) => new() { Succeeded = false, Error = error };
    public static AuthResult Ok(TokenResponse tokens, bool mustChange = false, string? reason = null)
        => new() { Succeeded = true, Tokens = tokens, MustChangePassword = mustChange, Reason = reason };
    public static AuthResult NeedSessionDecision(string? activeIp) => new()
    {
        Succeeded = false, RequiresSessionDecision = true,
        Error = "You are already logged in on another session.", ActiveSessionIp = activeIp
    };
    public static AuthResult LoggedOut() => new() { Succeeded = false, LoggedOutAll = true };
}

/// <summary>Outcome of a suite sign-in call: an HTTP status, and either a value or an error message.</summary>
public sealed record SuiteResult<T>(int Status, T? Value, string? Error, int? RemainingAttempts = null)
{
    public bool Succeeded => Status is >= 200 and < 300;
    public static SuiteResult<T> Ok(T value) => new(200, value, null);
    public static SuiteResult<T> Fail(int status, string error, int? remaining = null) => new(status, default, error, remaining);
}

public sealed class AuthService
{
    private readonly IdentityDbContext _db;
    private readonly TokenService _tokens;
    private readonly AuditService _audit;
    private readonly SettingsService _settings;
    private readonly IConfiguration _config;

    public AuthService(
        IdentityDbContext db, TokenService tokens, AuditService audit,
        SettingsService settings, IConfiguration config)
    {
        _db = db;
        _tokens = tokens;
        _audit = audit;
        _settings = settings;
        _config = config;
    }

    private int RefreshDays => _config.GetValue<int?>("QmsAuth:RefreshTokenDays") ?? 7;

    public async Task<AuthResult> LoginAsync(LoginRequest req, CancellationToken ct = default)
    {
        var normalized = req.Email.Trim().ToLowerInvariant();

        var user = await _db.Users
            .Include(u => u.UserRoles).ThenInclude(ur => ur.Role)
            .Include(u => u.AppEntitlements)
            .FirstOrDefaultAsync(u => u.NormalizedEmail == normalized, ct);

        var (maxAttempts, lockoutDuration) = await _settings.GetLockoutConfigAsync(ct);

        // Unknown user: audit and return generic error (no enumeration).
        if (user is null)
        {
            await _audit.RecordAsync(AuthAuditEventType.LoginFailed,
                identifier: req.Email, detail: "unknown user", ct: ct);
            return AuthResult.Fail("Invalid email or password.");
        }

        // Locked?
        if (user.LockedUntil is { } until && until > DateTimeOffset.UtcNow)
        {
            var minsLeft = (int)Math.Ceiling((until - DateTimeOffset.UtcNow).TotalMinutes);
            await _audit.RecordAsync(AuthAuditEventType.LoginBlocked,
                user.Id, req.Email, detail: $"account locked ({minsLeft} min remaining)", ct: ct);
            return AuthResult.Fail($"Account is temporarily locked. Try again in {minsLeft} minute(s).");
        }

        // Verify password.
        var passwordOk = BCrypt.Net.BCrypt.Verify(req.Password, user.PasswordHash);

        if (!passwordOk)
        {
            user.FailedLoginCount++;
            if (user.FailedLoginCount >= maxAttempts)
            {
                user.LockedUntil = DateTimeOffset.UtcNow.Add(lockoutDuration);
                await _db.SaveChangesAsync(ct);
                await _audit.RecordAsync(AuthAuditEventType.AccountLocked,
                    user.Id, req.Email, detail: $"locked after {maxAttempts} failed attempts", ct: ct);
                var mins = (int)Math.Round(lockoutDuration.TotalMinutes);
                return AuthResult.Fail($"Account locked due to too many failed attempts. Try again in {mins} minute(s).");
            }
            await _db.SaveChangesAsync(ct);
            await _audit.RecordAsync(AuthAuditEventType.LoginFailed,
                user.Id, req.Email, detail: $"failed attempt {user.FailedLoginCount} of {maxAttempts}", ct: ct);
            return AuthResult.Fail("Invalid email or password.");
        }

        // Status gates (after password check, matching ERES).
        if (user.Status == UserStatus.Inactive)
        {
            await _audit.RecordAsync(AuthAuditEventType.LoginBlocked, user.Id, req.Email, detail: "account inactive", ct: ct);
            return AuthResult.Fail("Account is inactive. Contact your administrator.");
        }
        if (user.Status == UserStatus.Disabled)
        {
            await _audit.RecordAsync(AuthAuditEventType.LoginBlocked, user.Id, req.Email, detail: "account disabled", ct: ct);
            return AuthResult.Fail("Account has been disabled. Contact your administrator.");
        }

        // Password expiry → force change (short-lived token, mustChange flag).
        var expiryDays = await _settings.GetIntAsync("passwordExpiry", 60, ct);
        if (expiryDays > 0)
        {
            var daysSince = (DateTimeOffset.UtcNow - user.PasswordLastChanged).TotalDays;
            if (daysSince >= expiryDays || user.MustChangePassword)
            {
                await _audit.RecordAsync(AuthAuditEventType.PasswordExpired, user.Id, req.Email,
                    detail: $"password age {Math.Floor(daysSince)}d, policy {expiryDays}d", ct: ct);
                // Issue a token so the client can call change-password, but flag it.
                var (shortTok, shortExp) = IssueToken(user, sid: null);
                await _db.SaveChangesAsync(ct);
                var prof0 = ToProfile(user);
                return AuthResult.Ok(new TokenResponse(shortTok, "", shortExp, prof0),
                    mustChange: true, reason: "PASSWORD_EXPIRED");
            }
        }

        // Successful credentials: reset counters.
        if (user.LockedUntil is not null)
            await _audit.RecordAsync(AuthAuditEventType.AccountAutoUnlocked, user.Id, req.Email,
                detail: "lockout window elapsed", ct: ct);
        user.FailedLoginCount = 0;
        user.LockedUntil = null;

        // ── Single active session: a new login always wins ──
        // If another session is active, we automatically log it out and open a
        // fresh one. The previous session's token is invalidated (its sid stops
        // matching, and ForceLogoutAt predates only older tokens). No prompt.
        var now = DateTimeOffset.UtcNow;
        var hadActive = user.ActiveSessionId is not null
            && user.SessionExpiresAt is { } exp && exp > now;

        if (hadActive)
        {
            await _audit.RecordAsync(AuthAuditEventType.SessionReplaced, user.Id, req.Email,
                detail: $"previous session from {user.SessionIp ?? "unknown"} logged out by new login", ct: ct);
        }

        // Open a fresh session (this replaces any previous one).
        var timeoutMins = Math.Max(1, await _settings.GetIntAsync("sessionTimeout", 480, ct));
        var sid = Guid.NewGuid().ToString("N");
        user.ForceLogoutAt = null;
        user.ActiveSessionId = sid;
        user.SessionIssuedAt = now;
        user.SessionExpiresAt = now.AddMinutes(timeoutMins);
        user.SessionIp = _audit.CurrentIp();

        var (access, expiresAt) = IssueToken(user, sid, timeoutMins);
        var (rawRefresh, refreshHash) = _tokens.CreateRefreshToken();
        _db.RefreshTokens.Add(new RefreshToken
        {
            UserId = user.Id,
            TokenHash = refreshHash,
            SessionId = sid,
            AppKey = "portal",
            ExpiresAt = RefreshExpiry(user, now)
        });
        await _db.SaveChangesAsync(ct);

        await _audit.RecordAsync(AuthAuditEventType.LoginSucceeded, user.Id, req.Email, ct: ct);

        return AuthResult.Ok(new TokenResponse(access, rawRefresh, expiresAt, ToProfile(user)),
            mustChange: user.MustChangePassword);
    }

    public async Task<AuthResult> RefreshAsync(RefreshRequest req, CancellationToken ct = default)
    {
        var hash = TokenService.HashRefreshToken(req.RefreshToken);
        var stored = await _db.RefreshTokens
            .Include(rt => rt.User).ThenInclude(u => u.UserRoles).ThenInclude(ur => ur.Role)
            .Include(rt => rt.User).ThenInclude(u => u.AppEntitlements)
            .FirstOrDefaultAsync(rt => rt.TokenHash == hash, ct);

        if (stored is null || !stored.IsActive)
            return AuthResult.Fail("Invalid or expired refresh token.");

        var user = stored.User;
        if (user.Status != UserStatus.Active)
            return AuthResult.Fail("Account is not active.");

        // The token only lives as long as the sign-in session it came from. Signing out, a newer sign-in or an admin
        // force-logout ends that session, and with it every app's ability to refresh.
        if (!SessionIsLive(user, stored.SessionId))
        {
            stored.RevokedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
            await _audit.RecordAsync(AuthAuditEventType.SessionExpired, user.Id, user.Email, appKey: stored.AppKey,
                detail: "refresh refused: session ended", ct: ct);
            return AuthResult.Fail("Your session has ended. Please sign in again.");
        }

        stored.RevokedAt = DateTimeOffset.UtcNow;

        var timeoutMins = Math.Max(1, await _settings.GetIntAsync("sessionTimeout", 480, ct));
        var (access, expiresAt) = IssueToken(user, user.ActiveSessionId, timeoutMins);
        var (rawRefresh, refreshHash) = _tokens.CreateRefreshToken();
        _db.RefreshTokens.Add(new RefreshToken
        {
            UserId = user.Id,
            TokenHash = refreshHash,
            SessionId = stored.SessionId,
            AppKey = stored.AppKey,
            ExpiresAt = RefreshExpiry(user, DateTimeOffset.UtcNow)
        });
        await _db.SaveChangesAsync(ct);

        await _audit.RecordAsync(AuthAuditEventType.TokenRefreshed, user.Id, user.Email, appKey: stored.AppKey, ct: ct);
        return AuthResult.Ok(new TokenResponse(access, rawRefresh, expiresAt, ToProfile(user)));
    }

    public async Task LogoutAsync(Guid userId, CancellationToken ct = default)
    {
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return;
        user.ActiveSessionId = null;
        user.SessionExpiresAt = null;
        var now = DateTimeOffset.UtcNow;
        var live = await _db.RefreshTokens.Where(t => t.UserId == userId && t.RevokedAt == null).ToListAsync(ct);
        foreach (var t in live) t.RevokedAt = now;
        await _db.SaveChangesAsync(ct);
        await _audit.RecordAsync(AuthAuditEventType.Logout, user.Id, user.Email,
            detail: "signed out of every QMSofts app", ct: ct);
    }

    // ── Change password (history + reuse + complexity, mirrors ERES) ──
    public async Task<AuthResult> ChangePasswordAsync(
        Guid userId, string currentPassword, string newPassword, CancellationToken ct = default)
    {
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return AuthResult.Fail("User not found.");

        if (!BCrypt.Net.BCrypt.Verify(currentPassword, user.PasswordHash))
        {
            await _audit.RecordAsync(AuthAuditEventType.PasswordChangeFailed, user.Id, user.Email,
                detail: "current password incorrect", ct: ct);
            return AuthResult.Fail("Current password is incorrect.");
        }

        var policyError = await _settings.ValidatePasswordAsync(newPassword, ct);
        if (policyError is not null)
        {
            await _audit.RecordAsync(AuthAuditEventType.PasswordChangeFailed, user.Id, user.Email,
                detail: $"policy: {policyError}", ct: ct);
            return AuthResult.Fail(policyError);
        }

        if (BCrypt.Net.BCrypt.Verify(newPassword, user.PasswordHash))
        {
            await _audit.RecordAsync(AuthAuditEventType.PasswordChangeFailed, user.Id, user.Email,
                detail: "new password same as current", ct: ct);
            return AuthResult.Fail("New password must be different from your current password.");
        }

        var historyLimit = Math.Max(1, await _settings.GetIntAsync("passwordHistory", 3, ct));
        foreach (var oldHash in user.PasswordHistory.TakeLast(historyLimit))
        {
            if (BCrypt.Net.BCrypt.Verify(newPassword, oldHash))
            {
                await _audit.RecordAsync(AuthAuditEventType.PasswordChangeFailed, user.Id, user.Email,
                    detail: $"reuse of last {historyLimit}", ct: ct);
                return AuthResult.Fail($"Password was used recently. You cannot reuse your last {historyLimit} password(s).");
            }
        }

        // Push current hash into history (cap 10), set new hash.
        user.PasswordHistory.Add(user.PasswordHash);
        if (user.PasswordHistory.Count > 10)
            user.PasswordHistory = user.PasswordHistory.TakeLast(10).ToList();
        user.PasswordHash = BCrypt.Net.BCrypt.HashPassword(newPassword, workFactor: 12);
        user.PasswordLastChanged = DateTimeOffset.UtcNow;
        user.MustChangePassword = false;
        await _db.SaveChangesAsync(ct);

        await _audit.RecordAsync(AuthAuditEventType.PasswordChanged, user.Id, user.Email,
            detail: $"history limit {historyLimit}", ct: ct);
        return AuthResult.Ok(null!);
    }

    // ── One sign-in across the suite ──

    /// <summary>
    /// Issues a one-time code for an app to the user signed in to the Portal. The app must be registered with the
    /// return address, the user must hold access to the app, and the Portal session must still be live.
    /// </summary>
    public async Task<SuiteResult<AuthorizeResponse>> AuthorizeAsync(
        Guid userId, string? sid, AuthorizeRequest req, CancellationToken ct = default)
    {
        var app = (req.App ?? "").Trim().ToLowerInvariant();
        if (!string.Equals(req.CodeChallengeMethod ?? "S256", "S256", StringComparison.Ordinal))
            return SuiteResult<AuthorizeResponse>.Fail(400, "Only the S256 code challenge method is accepted.");
        if (!SuiteSignIn.IsValidChallenge(req.CodeChallenge))
            return SuiteResult<AuthorizeResponse>.Fail(400, "The code challenge is not valid.");

        var registered = SuiteSignIn.RegisteredRedirects(_config, app);
        if (registered.Count == 0)
            return SuiteResult<AuthorizeResponse>.Fail(400, $"The app \"{app}\" is not registered for sign-in.");
        if (!SuiteSignIn.IsAllowedRedirect(req.RedirectUri, registered))
        {
            await _audit.RecordAsync(AuthAuditEventType.AppSignInRefused, userId, appKey: app,
                detail: "return address not registered", ct: ct);
            return SuiteResult<AuthorizeResponse>.Fail(400, "This return address is not registered for the app.");
        }

        var user = await _db.Users.Include(u => u.AppEntitlements).FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null || user.Status != UserStatus.Active)
            return SuiteResult<AuthorizeResponse>.Fail(401, "Please sign in again.");
        if (!SessionIsLive(user, sid))
            return SuiteResult<AuthorizeResponse>.Fail(401, "Your session has ended. Please sign in again.");
        if (user.MustChangePassword)
            return SuiteResult<AuthorizeResponse>.Fail(403, "Choose a new password first.");
        if (!user.AppEntitlements.Any(a => a.AppKey == app))
        {
            await _audit.RecordAsync(AuthAuditEventType.AppEntryDenied, user.Id, user.Email, app,
                detail: "no access to this app", ct: ct);
            return SuiteResult<AuthorizeResponse>.Fail(403, "You don't have access to this app. Ask your administrator.");
        }

        var (code, hash) = SuiteSignIn.NewCode();
        var now = DateTimeOffset.UtcNow;
        _db.AuthorizationCodes.Add(new AuthorizationCode
        {
            CodeHash = hash,
            UserId = user.Id,
            AppKey = app,
            RedirectUri = req.RedirectUri,
            CodeChallenge = req.CodeChallenge,
            SessionId = sid,
            CreatedAt = now,
            ExpiresAt = now.AddSeconds(SuiteSignIn.CodeLifetimeSeconds),
        });

        // Old codes are useless after a minute; keep the table small.
        var stale = await _db.AuthorizationCodes.Where(c => c.ExpiresAt < now.AddHours(-1)).ToListAsync(ct);
        _db.AuthorizationCodes.RemoveRange(stale);
        await _db.SaveChangesAsync(ct);

        return SuiteResult<AuthorizeResponse>.Ok(new AuthorizeResponse(code, req.RedirectUri, req.State));
    }

    /// <summary>Exchanges a one-time code for the app's own tokens. The code works once, for 60 seconds.</summary>
    public async Task<SuiteResult<TokenResponse>> ExchangeCodeAsync(TokenRequest req, CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(req.GrantType) && req.GrantType != "authorization_code")
            return SuiteResult<TokenResponse>.Fail(400, "Unsupported grant type.");
        if (string.IsNullOrWhiteSpace(req.Code))
            return SuiteResult<TokenResponse>.Fail(400, "The sign-in code is missing.");

        var app = (req.App ?? "").Trim().ToLowerInvariant();
        var hash = SuiteSignIn.HashCode(req.Code);
        var stored = await _db.AuthorizationCodes.FirstOrDefaultAsync(c => c.CodeHash == hash, ct);
        var now = DateTimeOffset.UtcNow;

        string? problem = stored switch
        {
            null => "unknown code",
            { UsedAt: not null } => "code already used",
            _ when stored.ExpiresAt <= now => "code expired",
            _ when stored.AppKey != app => "code issued to another app",
            _ when !string.Equals(stored.RedirectUri, req.RedirectUri, StringComparison.Ordinal) => "return address differs",
            _ when !SuiteSignIn.VerifierMatches(req.CodeVerifier, stored.CodeChallenge) => "code verifier does not match",
            _ => null,
        };

        if (stored is not null && stored.UsedAt is null)
        {
            // Any attempt uses the code up, so it cannot be guessed at.
            stored.UsedAt = now;
            await _db.SaveChangesAsync(ct);
        }

        if (problem is not null)
        {
            await _audit.RecordAsync(AuthAuditEventType.AppSignInRefused, stored?.UserId, appKey: app, detail: problem, ct: ct);
            return SuiteResult<TokenResponse>.Fail(400, "This sign-in link has expired. Please sign in again.");
        }

        var user = await _db.Users
            .Include(u => u.UserRoles).ThenInclude(ur => ur.Role)
            .Include(u => u.AppEntitlements)
            .FirstOrDefaultAsync(u => u.Id == stored!.UserId, ct);
        if (user is null || user.Status != UserStatus.Active || !SessionIsLive(user, stored!.SessionId))
            return SuiteResult<TokenResponse>.Fail(401, "Your session has ended. Please sign in again.");
        if (!user.AppEntitlements.Any(a => a.AppKey == app))
            return SuiteResult<TokenResponse>.Fail(403, "You don't have access to this app.");

        var timeoutMins = Math.Max(1, await _settings.GetIntAsync("sessionTimeout", 480, ct));
        var (access, expiresAt) = IssueToken(user, user.ActiveSessionId, timeoutMins);
        var (rawRefresh, refreshHash) = _tokens.CreateRefreshToken();
        _db.RefreshTokens.Add(new RefreshToken
        {
            UserId = user.Id,
            TokenHash = refreshHash,
            SessionId = stored.SessionId,
            AppKey = app,
            ExpiresAt = RefreshExpiry(user, now)
        });
        await _db.SaveChangesAsync(ct);
        await _audit.RecordAsync(AuthAuditEventType.AppSignIn, user.Id, user.Email, app, ct: ct);

        return SuiteResult<TokenResponse>.Ok(new TokenResponse(access, rawRefresh, expiresAt, ToProfile(user)));
    }

    /// <summary>
    /// Checks the password typed at an electronic signature in any app. Wrong passwords count toward the same lockout
    /// as sign-in, and every attempt is in the sign-in audit trail with the app, the meaning and what was signed.
    /// </summary>
    public async Task<SuiteResult<ReauthenticateResponse>> ReauthenticateAsync(
        Guid userId, string? sid, ReauthenticateRequest req, CancellationToken ct = default)
    {
        var app = (req.App ?? "").Trim().ToLowerInvariant();
        var what = $"{Trim(req.Meaning, 100) ?? "signature"}: {Trim(req.Subject, 300) ?? "-"}";
        var user = await _db.Users.Include(u => u.AppEntitlements).FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null || user.Status != UserStatus.Active)
            return SuiteResult<ReauthenticateResponse>.Fail(401, "Please sign in again.");
        if (!SessionIsLive(user, sid))
            return SuiteResult<ReauthenticateResponse>.Fail(401, "Your session has ended. Please sign in again.");
        if (!user.AppEntitlements.Any(a => a.AppKey == app))
            return SuiteResult<ReauthenticateResponse>.Fail(403, "You don't have access to this app.");

        if (user.LockedUntil is { } until && until > DateTimeOffset.UtcNow)
        {
            await _audit.RecordAsync(AuthAuditEventType.SignatureAuthentication, user.Id, user.Email, app,
                detail: $"refused, account locked. {what}", ct: ct);
            return SuiteResult<ReauthenticateResponse>.Fail(423,
                "Your account is locked after too many wrong passwords. Try again later or ask an administrator.");
        }

        var (maxAttempts, lockoutDuration) = await _settings.GetLockoutConfigAsync(ct);
        if (string.IsNullOrEmpty(req.Password) || !BCrypt.Net.BCrypt.Verify(req.Password, user.PasswordHash))
        {
            user.FailedLoginCount++;
            var remaining = Math.Max(0, maxAttempts - user.FailedLoginCount);
            if (user.FailedLoginCount >= maxAttempts)
            {
                user.LockedUntil = DateTimeOffset.UtcNow.Add(lockoutDuration);
                await _db.SaveChangesAsync(ct);
                await _audit.RecordAsync(AuthAuditEventType.SignatureAuthentication, user.Id, user.Email, app,
                    detail: $"failed, wrong password. {what}", ct: ct);
                await _audit.RecordAsync(AuthAuditEventType.AccountLocked, user.Id, user.Email, app,
                    detail: $"locked after {maxAttempts} failed attempts while signing", ct: ct);
                return SuiteResult<ReauthenticateResponse>.Fail(423,
                    "Wrong password. Your account is now locked; try again later or ask an administrator.");
            }

            await _db.SaveChangesAsync(ct);
            await _audit.RecordAsync(AuthAuditEventType.SignatureAuthentication, user.Id, user.Email, app,
                detail: $"failed, wrong password ({user.FailedLoginCount} of {maxAttempts}). {what}", ct: ct);
            return SuiteResult<ReauthenticateResponse>.Fail(401, "Wrong password.", remaining);
        }

        user.FailedLoginCount = 0;
        user.LockedUntil = null;
        await _db.SaveChangesAsync(ct);
        var at = DateTimeOffset.UtcNow;
        await _audit.RecordAsync(AuthAuditEventType.SignatureAuthentication, user.Id, user.Email, app,
            detail: $"verified. {what}", ct: ct);
        return SuiteResult<ReauthenticateResponse>.Ok(new ReauthenticateResponse(true, user.Id, user.Name, user.Email, at));
    }

    public async Task<MeResponse?> GetMeAsync(Guid userId, CancellationToken ct = default)
    {
        var user = await _db.Users
            .Include(u => u.UserRoles).ThenInclude(ur => ur.Role)
            .Include(u => u.AppEntitlements)
            .FirstOrDefaultAsync(u => u.Id == userId, ct);
        return user is null
            ? null
            : new MeResponse(user.Id, user.Email, user.Name, user.EmployeeId,
                user.UserRoles.Select(ur => ur.Role.Name).ToList(),
                user.AppEntitlements.Select(a => new AppGrant(a.AppKey, a.Role)).ToList(),
                user.SessionExpiresAt);
    }

    // ── Helpers ──

    /// <summary>
    /// A session is live while it is the user's active one and has not timed out. Tokens from before this change
    /// carry no session id and are treated as live only while the user has some active session.
    /// </summary>
    private static bool SessionIsLive(User user, string? sid)
    {
        if (user.ActiveSessionId is null || user.SessionExpiresAt is not { } exp || exp <= DateTimeOffset.UtcNow)
            return false;
        return sid is null || sid == user.ActiveSessionId;
    }

    /// <summary>A refresh token never outlives the session it belongs to.</summary>
    private DateTimeOffset RefreshExpiry(User user, DateTimeOffset now)
    {
        var byDays = now.AddDays(RefreshDays);
        return user.SessionExpiresAt is { } exp && exp < byDays ? exp : byDays;
    }

    private static string? Trim(string? value, int max) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Length <= max ? value.Trim() : value[..max].Trim();

    private (string token, DateTimeOffset expiresAt) IssueToken(User user, string? sid, int? timeoutMins = null)
    {
        var roles = user.UserRoles.Select(ur => ur.Role.Name).ToList();
        var apps = user.AppEntitlements.Select(a => a.AppKey).ToList();
        var appRoles = AppRoleList.ClaimValues(user.AppEntitlements.Select(a => (a.AppKey, a.Role)));
        return _tokens.CreateAccessToken(user, roles, apps, appRoles, sid, timeoutMins);
    }

    private static UserProfile ToProfile(User user) => new(
        user.Id, user.Email, user.Name,
        user.UserRoles.Select(ur => ur.Role.Name).ToList(),
        user.AppEntitlements.Select(a => a.AppKey).ToList());
}
