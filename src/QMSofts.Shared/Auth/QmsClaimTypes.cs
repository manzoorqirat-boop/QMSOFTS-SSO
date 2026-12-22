namespace QMSofts.Shared.Auth;

/// <summary>
/// The canonical claim contract issued by QMSofts.Identity and consumed by
/// every app (Parakh, ERES, future modules). Keep this DELIBERATELY THIN.
/// Identity owns: who the user is + their global roles + which apps they may enter.
/// Each app owns: mapping roles -> its own permissions (locally, via config table).
/// </summary>
public static class QmsClaimTypes
{
    /// <summary>Stable user id (GUID string). Maps to standard "sub".</summary>
    public const string UserId = "sub";

    public const string Email = "email";

    /// <summary>Display name, used for dropdowns/audit (e.g. Parakh lead-auditor).</summary>
    public const string Name = "name";

    /// <summary>Global role. Repeatable. e.g. Admin, QualityManager, Auditor.</summary>
    public const string Role = "role";

    /// <summary>
    /// App entitlement. Repeatable. The keys of apps this user may launch,
    /// e.g. "parakh", "eres". Drives which tiles render in the Shell AND
    /// is enforced by each app on token validation.
    /// </summary>
    public const string AppAccess = "qms_app";

    /// <summary>Token version, for forced-revocation scenarios.</summary>
    public const string TokenVersion = "qms_tv";

    /// <summary>Per-app role assignment, value "app:role" e.g. "eres:Approver". Repeatable.</summary>
    public const string AppRole = "qms_approle";

    /// <summary>Single-session id; apps may reject tokens whose sid is superseded.</summary>
    public const string SessionId = "qms_sid";

    /// <summary>Organisation staff id, when the user has one.</summary>
    public const string EmployeeId = "employee_id";
}

/// <summary>Well-known app keys for the QMSofts suite.</summary>
public static class QmsApps
{
    public const string Parakh = "parakh";
    public const string Eres = "eres";

    /// <summary>The QMS: deviations, CAPA, change control, complaints, audits, risk and training.</summary>
    public const string Qms = "qms";

    /// <summary>DocM, the controlled document management system.</summary>
    public const string Docm = "docm";
}

/// <summary>
/// An app grant can hold several roles inside that app (a QA person may be both "QualityUser" and
/// "TrainingCoordinator" in the QMS). They are stored comma-separated on the grant and issued as one
/// <c>qms_approle = "app:Role"</c> claim each.
/// </summary>
public static class AppRoleList
{
    public static IReadOnlyList<string> Split(string? stored) =>
        string.IsNullOrWhiteSpace(stored)
            ? Array.Empty<string>()
            : stored.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

    public static string? Join(IEnumerable<string>? roles)
    {
        var list = roles?.Select(r => r.Trim()).Where(r => r.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? Array.Empty<string>();
        return list.Length == 0 ? null : string.Join(",", list);
    }

    /// <summary>The <c>qms_approle</c> values for a set of grants: "app:Role" for every role of every grant.</summary>
    public static IEnumerable<string> ClaimValues(IEnumerable<(string AppKey, string? Roles)> grants) =>
        grants.SelectMany(g => Split(g.Roles).Select(r => $"{g.AppKey}:{r}"));
}

/// <summary>Global roles owned by Identity. Apps map these to local permissions.</summary>
public static class QmsRoles
{
    public const string Admin = "Admin";
    public const string QualityManager = "QualityManager";
    public const string Auditor = "Auditor";
    public const string Reviewer = "Reviewer";
    public const string User = "User";
}
