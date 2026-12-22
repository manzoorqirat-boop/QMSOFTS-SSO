import { useState } from "react";
import { AuthProvider, useAuth } from "./lib/AuthContext";
import { LoginScreen } from "./components/LoginScreen";
import { Launcher } from "./components/Launcher";
import { UserAdmin } from "./components/UserAdmin";
import { SecuritySettings } from "./components/SecuritySettings";
import { AuditViewer } from "./components/AuditViewer";
import { ChangePassword } from "./components/ChangePassword";
import { AuthorizeApp } from "./components/AuthorizeApp";
import { clearAuthorizeRequest, readAuthorizeRequest } from "./lib/authorizeRequest";

type View = "launcher" | "admin" | "settings" | "audit" | "password";

function Gate() {
  const { user, loading, mustChangePassword, clearMustChange } = useAuth();
  const [view, setView] = useState<View>("launcher");
  // An app (QMS, DocM, Parakh) sent the user here to sign in.
  const [authorizeRequest, setAuthorizeRequest] = useState(() => readAuthorizeRequest());

  if (loading) return <div className="loading">Initializing secure session…</div>;
  if (!user) return <LoginScreen />;

  // Forced password change blocks everything until done.
  if (mustChangePassword) {
    return <ChangePassword forced onDone={clearMustChange} />;
  }

  if (authorizeRequest) {
    return (
      <AuthorizeApp
        request={authorizeRequest}
        onCancel={() => {
          clearAuthorizeRequest();
          setAuthorizeRequest(null);
        }}
      />
    );
  }

  switch (view) {
    case "admin":
      return <UserAdmin onBack={() => setView("launcher")} />;
    case "settings":
      return <SecuritySettings onBack={() => setView("launcher")} />;
    case "audit":
      return <AuditViewer onBack={() => setView("launcher")} />;
    case "password":
      return (
        <ChangePassword
          onDone={() => setView("launcher")}
          onCancel={() => setView("launcher")}
        />
      );
    default:
      return (
        <Launcher
          onOpenAdmin={() => setView("admin")}
          onOpenSettings={() => setView("settings")}
          onOpenAudit={() => setView("audit")}
          onChangePassword={() => setView("password")}
        />
      );
  }
}

export default function App() {
  return (
    <AuthProvider>
      <Gate />
    </AuthProvider>
  );
}