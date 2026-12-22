import type { AppDefinition } from "../types";

// Opens a suite app from its tile. Nothing is carried in the URL: the app
// starts its own sign-in (authorization code + PKCE), which comes straight back
// to this Portal and is answered without asking for the password again.
export function launchApp(app: AppDefinition) {
  if (!app.url || app.url === "#") {
    console.warn(`No URL configured for app "${app.key}".`);
    return;
  }
  window.location.assign(new URL(app.url).toString());
}
