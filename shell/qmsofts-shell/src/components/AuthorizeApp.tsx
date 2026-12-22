import { useEffect, useState } from "react";
import { useAuth } from "../lib/AuthContext";
import * as api from "../lib/identityApi";
import { APP_REGISTRY } from "../lib/appRegistry";
import { clearAuthorizeRequest, returnAddress, type AuthorizeRequest } from "../lib/authorizeRequest";
import { BrandHeader } from "./BrandHeader";

// Shown when an app sent the user here to sign in. The user is already signed
// in to the Portal at this point, so the app is opened without a second password.
export function AuthorizeApp({ request, onCancel }: { request: AuthorizeRequest; onCancel: () => void }) {
  const { accessToken } = useAuth();
  const [error, setError] = useState<string | null>(null);
  const appName = APP_REGISTRY.find((a) => a.key === request.app)?.name ?? request.app;

  useEffect(() => {
    if (!accessToken) return;
    let cancelled = false;
    api
      .authorize(accessToken, request)
      .then((res) => {
        if (cancelled) return;
        clearAuthorizeRequest();
        window.location.replace(returnAddress(res.redirectUri, res.code, res.state));
      })
      .catch((e) => {
        if (cancelled) return;
        clearAuthorizeRequest();
        setError(e instanceof Error ? e.message : "Could not open the app.");
      });
    return () => {
      cancelled = true;
    };
  }, [accessToken, request]);

  return (
    <div className="frame">
      <div className="page">
        <BrandHeader subtitle="Quality &amp; Compliance Suite" />
        {error ? (
          <div className="login">
            <p className="error-note">{error}</p>
            <button className="btn-primary" onClick={onCancel}>Go to my apps</button>
          </div>
        ) : (
          <div className="loading">Opening {appName}…</div>
        )}
      </div>
    </div>
  );
}
