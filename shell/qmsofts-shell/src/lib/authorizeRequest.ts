// An app's request to sign in through the Portal (OAuth 2.0 authorization code
// with PKCE). The app sends the browser to
//   {PORTAL}/?authorize=1&app=qms&redirect_uri=...&state=...&code_challenge=...&code_challenge_method=S256
// The Portal signs the user in (or reuses the session), asks Identity for a
// one-time code and sends the browser back to redirect_uri?code=...&state=...
// Identity checks that redirect_uri is registered for the app.

export interface AuthorizeRequest {
  app: string;
  redirectUri: string;
  state: string | null;
  codeChallenge: string;
  codeChallengeMethod: string;
}

const KEY = "qms.authorize";

/** Reads a request from the address, or one kept from before a sign-in. */
export function readAuthorizeRequest(search: string = window.location.search): AuthorizeRequest | null {
  const q = new URLSearchParams(search);
  if (q.get("authorize") === "1") {
    const req: AuthorizeRequest = {
      app: q.get("app") ?? "",
      redirectUri: q.get("redirect_uri") ?? "",
      state: q.get("state"),
      codeChallenge: q.get("code_challenge") ?? "",
      codeChallengeMethod: q.get("code_challenge_method") ?? "S256",
    };
    sessionStorage.setItem(KEY, JSON.stringify(req));
    // Keep the address bar clean; the request lives in this tab only.
    window.history.replaceState(null, "", window.location.pathname);
    return req;
  }
  const kept = sessionStorage.getItem(KEY);
  if (!kept) return null;
  try {
    return JSON.parse(kept) as AuthorizeRequest;
  } catch {
    return null;
  }
}

export function clearAuthorizeRequest() {
  sessionStorage.removeItem(KEY);
}

/** The address the browser goes back to, with the code and the app's state. */
export function returnAddress(redirectUri: string, code: string, state: string | null): string {
  const url = new URL(redirectUri);
  url.searchParams.set("code", code);
  if (state) url.searchParams.set("state", state);
  return url.toString();
}
