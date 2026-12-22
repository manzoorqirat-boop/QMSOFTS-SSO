using Microsoft.Extensions.Configuration;
using QMSofts.Identity.Services;
using QMSofts.Shared.Auth;
using Xunit;

namespace QMSofts.Identity.Tests;

public class SuiteSignInTests
{
    // RFC 7636 appendix B.
    private const string RfcVerifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
    private const string RfcChallenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";

    [Fact]
    public void Challenge_matches_rfc_7636_example()
    {
        Assert.Equal(RfcChallenge, SuiteSignIn.ChallengeFor(RfcVerifier));
        Assert.True(SuiteSignIn.VerifierMatches(RfcVerifier, RfcChallenge));
        Assert.True(SuiteSignIn.IsValidChallenge(RfcChallenge));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("too-short")]
    [InlineData("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk!")]
    public void Bad_or_wrong_verifiers_are_refused(string? verifier) =>
        Assert.False(SuiteSignIn.VerifierMatches(verifier, RfcChallenge));

    [Fact]
    public void A_different_valid_verifier_does_not_match() =>
        Assert.False(SuiteSignIn.VerifierMatches(RfcVerifier.Replace('d', 'e'), RfcChallenge));

    [Theory]
    [InlineData("https://qms.qmsofts.com/", true)]
    [InlineData("https://qms.qmsofts.com/sso/callback", true)]
    [InlineData("https://QMS.qmsofts.com/sso/callback", true)]
    [InlineData("https://qms.qmsofts.com.evil.com/sso/callback", false)]
    [InlineData("https://evil.com/?https://qms.qmsofts.com/", false)]
    [InlineData("http://qms.qmsofts.com/sso/callback", false)]
    [InlineData("https://qms.qmsofts.com:8443/sso/callback", false)]
    [InlineData("https://user@qms.qmsofts.com/sso/callback", false)]
    [InlineData("https://qms.qmsofts.com/#/x", false)]
    [InlineData("/sso/callback", false)]
    [InlineData("", false)]
    public void Return_address_must_sit_under_a_registered_one(string uri, bool allowed) =>
        Assert.Equal(allowed, SuiteSignIn.IsAllowedRedirect(uri, new[] { "https://qms.qmsofts.com/" }));

    [Theory]
    [InlineData("https://docm.qmsofts.com/sso/callback", true)]
    [InlineData("https://docm.qmsofts.com/sso/callback-other", false)]
    [InlineData("https://docm.qmsofts.com/sso", false)]
    public void Path_prefix_stops_at_a_segment_boundary(string uri, bool allowed) =>
        Assert.Equal(allowed, SuiteSignIn.IsAllowedRedirect(uri, new[] { "https://docm.qmsofts.com/sso/callback" }));

    [Fact]
    public void Plain_http_only_for_localhost() =>
        Assert.True(SuiteSignIn.IsAllowedRedirect("http://localhost:5173/sso/callback", new[] { "http://localhost:5173/" }));

    [Fact]
    public void Registered_addresses_come_from_configuration()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["QmsAuth:Apps:qms:RedirectUris:0"] = "https://qms.qmsofts.com/",
            ["QmsAuth:Apps:qms:RedirectUris:1"] = " ",
        }).Build();

        Assert.Equal(new[] { "https://qms.qmsofts.com/" }, SuiteSignIn.RegisteredRedirects(config, "qms"));
        Assert.Empty(SuiteSignIn.RegisteredRedirects(config, "docm"));
    }

    [Fact]
    public void Codes_are_random_and_only_the_hash_is_kept()
    {
        var (a, hashA) = SuiteSignIn.NewCode();
        var (b, _) = SuiteSignIn.NewCode();
        Assert.NotEqual(a, b);
        Assert.Equal(hashA, SuiteSignIn.HashCode(a));
        Assert.DoesNotContain(a, hashA);
    }

    [Fact]
    public void Several_roles_per_app_become_one_claim_each()
    {
        var grants = new (string AppKey, string? Roles)[]
        {
            ("qms", "QualityUser, TrainingCoordinator,qualityuser"),
            ("docm", null),
            ("parakh", "Auditor"),
        };
        var values = AppRoleList.ClaimValues(grants).ToList();

        Assert.Equal(new[] { "qms:QualityUser", "qms:TrainingCoordinator", "parakh:Auditor" }, values);
        Assert.Equal("A,B", AppRoleList.Join(new[] { " A ", "B", "a", "" }));
        Assert.Null(AppRoleList.Join(Array.Empty<string>()));
    }

    [Fact]
    public void Origin_of_an_address() =>
        Assert.Equal("https://qms.qmsofts.com", SuiteSignIn.OriginOf("https://qms.qmsofts.com/sso/callback?x=1"));
}
