using System.Security.Cryptography;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace QMSofts.Identity.Services;

/// <summary>
/// The rules behind one sign-in for every QMSofts app: which return addresses an app may receive a sign-in code at,
/// and the PKCE check (RFC 7636) that ties a code to the browser that asked for it. Pure functions, so they are tested
/// without a database.
/// </summary>
public static class SuiteSignIn
{
    public const int CodeLifetimeSeconds = 60;

    /// <summary>
    /// The return addresses registered for an app, from <c>QmsAuth:Apps:{app}:RedirectUris</c>
    /// (e.g. <c>QmsAuth__Apps__qms__RedirectUris__0=https://qms.qmsofts.com/</c>).
    /// </summary>
    public static IReadOnlyList<string> RegisteredRedirects(IConfiguration config, string appKey) =>
        config.GetSection($"QmsAuth:Apps:{appKey}:RedirectUris").Get<string[]>()?
            .Where(u => !string.IsNullOrWhiteSpace(u)).ToArray()
        ?? Array.Empty<string>();

    /// <summary>
    /// A return address is allowed when it is an absolute http(s) address with no fragment and no user info, and it
    /// equals a registered address or sits below one at a path boundary (registered <c>https://a.com/app/</c> allows
    /// <c>https://a.com/app/sso/callback</c> but never <c>https://a.com/application</c> or another host). Plain http is
    /// allowed only for localhost, for development.
    /// </summary>
    public static bool IsAllowedRedirect(string? redirectUri, IEnumerable<string> registered)
    {
        if (string.IsNullOrWhiteSpace(redirectUri)
            || !Uri.TryCreate(redirectUri, UriKind.Absolute, out var target)
            || !string.IsNullOrEmpty(target.Fragment)
            || !string.IsNullOrEmpty(target.UserInfo))
        {
            return false;
        }

        if (target.Scheme != Uri.UriSchemeHttps && !(target.Scheme == Uri.UriSchemeHttp && target.IsLoopback))
        {
            return false;
        }

        foreach (var entry in registered)
        {
            if (!Uri.TryCreate(entry.Trim(), UriKind.Absolute, out var allowed))
            {
                continue;
            }

            if (!string.Equals(allowed.Scheme, target.Scheme, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(allowed.Host, target.Host, StringComparison.OrdinalIgnoreCase)
                || allowed.Port != target.Port)
            {
                continue;
            }

            var allowedPath = allowed.AbsolutePath;
            var targetPath = target.AbsolutePath;
            if (string.Equals(allowedPath, targetPath, StringComparison.Ordinal))
            {
                return true;
            }

            var prefix = allowedPath.EndsWith('/') ? allowedPath : allowedPath + "/";
            if (targetPath.StartsWith(prefix, StringComparison.Ordinal) && !targetPath.Contains("/../")
                && !targetPath.Contains("/./"))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A code challenge must be the 43-character BASE64URL encoding of a SHA-256 hash.</summary>
    public static bool IsValidChallenge(string? challenge) =>
        challenge is { Length: 43 } && challenge.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>RFC 7636 verifier: 43 to 128 characters of [A-Z a-z 0-9 - . _ ~].</summary>
    public static bool IsValidVerifier(string? verifier) =>
        verifier is { Length: >= 43 and <= 128 }
        && verifier.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~');

    /// <summary>BASE64URL(SHA256(ASCII(verifier))), the S256 method.</summary>
    public static string ChallengeFor(string verifier) =>
        Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    /// <summary>True when the verifier hashes to the challenge. Compared in constant time.</summary>
    public static bool VerifierMatches(string? verifier, string challenge)
    {
        if (!IsValidVerifier(verifier))
        {
            return false;
        }

        var actual = Encoding.ASCII.GetBytes(ChallengeFor(verifier!));
        var expected = Encoding.ASCII.GetBytes(challenge);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    /// <summary>A fresh one-time code and the hash that is stored for it.</summary>
    public static (string Code, string Hash) NewCode()
    {
        var code = Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(32));
        return (code, HashCode(code));
    }

    public static string HashCode(string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code)));

    /// <summary>The origin (scheme://host[:port]) of an address, for CORS lists.</summary>
    public static string? OriginOf(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var u) ? u.GetLeftPart(UriPartial.Authority) : null;
}
